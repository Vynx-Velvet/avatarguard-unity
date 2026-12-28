using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AvatarGuard;
using AvatarGuard.Editor.Api;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace AvatarGuard.Editor.Upload
{
    /// <summary>
    /// Avatar upload entrypoint. Protection runs OUT-OF-BAND from the VRChat
    /// SDK upload (it involves a human email approval that can take minutes,
    /// so it cannot be driven inline from an IVRCSDKPreprocessAvatarCallback).
    /// The menu action and the public ProtectAvatar entrypoint drive the
    /// backend pipeline to completion and then stamp an AvatarGuardMarker on
    /// the avatar root. The VRChat preprocess adapter (under AG_HAS_VRCSDK)
    /// then gates the upload on that marker being present + matching the
    /// current blueprint id, so users cannot accidentally ship an unprotected
    /// or mismatched-blueprint avatar.
    /// </summary>
    public static class UploadPreprocessor
    {
        [MenuItem("Tools/AvatarGuard/Protect Selected Avatar")]
        public static async void ProtectSelected()
        {
            var go = Selection.activeGameObject;
            if (go == null) { Debug.LogError("Select the avatar root."); return; }
            await ProtectAvatar(go);
        }

        /// <summary>
        /// Drive the full /protect pipeline for an avatar. Resolves the VRChat
        /// user id and blueprint id in this order: (1) explicit arguments,
        /// (2) a VRC PipelineManager / APIUser on the avatar via reflection
        /// (so the VRCSDK adapter does not need a hard SDK reference here),
        /// (3) EditorPrefs fallbacks. Stamps an AvatarGuardMarker on the root
        /// on success so the VRChat preprocess adapter can gate the upload.
        /// </summary>
        public static async Task ProtectAvatar(GameObject root, string vrcUserIdOverride = null, string blueprintIdOverride = null)
        {
            string vrcUserId = vrcUserIdOverride;
            string blueprintId = blueprintIdOverride;
            if (string.IsNullOrEmpty(blueprintId)) blueprintId = ReadBlueprintIdReflection(root);
            if (string.IsNullOrEmpty(vrcUserId)) vrcUserId = ReadVrcUserIdReflection();
            if (string.IsNullOrEmpty(vrcUserId)) vrcUserId = EditorPrefs.GetString("AvatarGuard.VrcUserId", "");
            if (string.IsNullOrEmpty(blueprintId)) blueprintId = EditorPrefs.GetString("AvatarGuard.BlueprintId." + root.name, "");
            if (string.IsNullOrEmpty(vrcUserId) || string.IsNullOrEmpty(blueprintId))
            {
                Debug.LogError("AvatarGuard: cannot resolve VRChat user id / blueprint id. Sign into the VRCSDK (so PipelineManager has a blueprint id and APIUser.CurrentUser is set), or set AvatarGuard.VrcUserId + AvatarGuard.BlueprintId.<avatarName> in EditorPrefs.");
                return;
            }

            // Gather renderers + their meshes.
            var renderers = new List<Renderer>();
            renderers.AddRange(root.GetComponentsInChildren<SkinnedMeshRenderer>(includeInactive: true));
            renderers.AddRange(root.GetComponentsInChildren<MeshRenderer>(includeInactive: true));

            var meshes = new List<MeshPackage.PackagedMesh>();
            foreach (var r in renderers)
            {
                Mesh m = null;
                if (r is SkinnedMeshRenderer smr) m = smr.sharedMesh;
                else if (r is MeshRenderer) m = r.GetComponent<MeshFilter>()?.sharedMesh;
                if (m == null) continue;
                // Protecting again: send the creator's mesh, not our scrambled copy of it.
                m = CovariantInstaller.SourceOf(m) ?? m;
                meshes.Add(new MeshPackage.PackagedMesh { name = r.gameObject.name, unityMesh = m });
            }
            if (meshes.Count == 0) { Debug.LogError("No meshes found on avatar."); return; }

            byte[] meshBytes = MeshPackage.EncodeFromMeshes(meshes);
            string meshHash = UploadService.MeshHashHex(meshBytes);

            // Load auth state from storage.
            var api = new ApiClient(Settings.ApiBaseUrl)
            {
                SessionJwt = CredentialStore.Read("session"),
                DeviceSecret = CredentialStore.Read("device"),
            };
            var (projectId, projectSecret) = ProjectSecretStore.TryLoad(api.DeviceSecret);
            api.ProjectSecret = projectSecret;
            if (string.IsNullOrEmpty(api.SessionJwt) || string.IsNullOrEmpty(api.DeviceSecret) || string.IsNullOrEmpty(projectSecret))
            {
                Debug.LogError("AvatarGuard isn't connected yet. Open Tools > AvatarGuard > Open Window and press Connect (one tap), then try again.");
                return;
            }

            // Ask before anything is sent, so cancelling never uses one of the month's avatars.
            // The target is read once: what the user agrees to is what gets protected.
            BuildTarget target = EditorUserBuildSettings.activeBuildTarget;
            if (!ConfirmMobileRisk(target))
            {
                Debug.Log("[AvatarGuard] Cancelled. Nothing was sent and none of your monthly avatars was used.");
                return;
            }

            // Begin -> approval -> protect pipeline.
            Debug.Log("[AvatarGuard] Requesting upload authorization...");
            var begin = await UploadService.Begin(api, vrcUserId, blueprintId, meshHash);
            Debug.Log("[AvatarGuard] Awaiting email approval for authz " + begin.authzId + ". Check your inbox.");
            string uploadToken = await UploadService.WaitForApproval(api, begin.authzId, 5, 600);
            Debug.Log("[AvatarGuard] Approved. Protecting...");
            string platform = target == BuildTarget.Android ? "quest" : null;
            var response = await UploadService.Protect(api, meshBytes, begin.authzId, uploadToken, vrcUserId, blueprintId, platform);
            Debug.Log("[AvatarGuard] Platform: " + (response.platform ?? "pc") + ", vertex shader name: " + (string.IsNullOrEmpty(response.vertexShaderName) ? response.shaderName : response.vertexShaderName));
            Debug.Log("[AvatarGuard] Protection pipeline ran. Installing artifacts...");

            // Find FX animator (optional — for animator key binding).
            AnimatorController fx = FindFxController(root);
            ResponseInstaller.Install(response, renderers, meshes, fx, root.transform);

            StampMarker(root, blueprintId, vrcUserId, meshHash, response.platform, response.revision.ToString(),
                        response.shaderHlslSha256, response.crtHlslSha256,
                        ResponseInstaller.LastVertexShaderSha256, ResponseInstaller.LastCrtShaderSha256,
                        ResponseInstaller.LastShaderPaths);

            Debug.Log("[AvatarGuard] Done. Upload via your SDK now.");
        }

        /// <summary>
        /// Quest, Android and iOS builds are experimental. Returns true for PC builds,
        /// or when the user accepts the risk. Batch mode has nobody to ask, so it declines.
        /// </summary>
        private static bool ConfirmMobileRisk(BuildTarget target)
        {
            if (target != BuildTarget.Android && target != BuildTarget.iOS) return true;
            if (Application.isBatchMode)
            {
                Debug.LogError("[AvatarGuard] Mobile protection is experimental and must be accepted in the Unity window. Switch the build platform to Windows to protect for PC.");
                return false;
            }
            return EditorUtility.DisplayDialog(
                "Quest protection is experimental",
                "Your build platform is set to " + (target == BuildTarget.iOS ? "iOS" : "Android (Quest)") + ".\n\n" +
                "This is an early beta, at your own risk. It has not been confirmed on a headset.\n\n" +
                "VRChat only allows its own shaders on mobile avatars. It may refuse the upload, show the avatar wrong, delete it, or take action on your account.\n\n" +
                "Continuing can use one of your avatars for this month, even if VRChat refuses the upload.\n\n" +
                "Use a test avatar and keep a backup. To protect a PC avatar, cancel and switch the platform to Windows in File > Build Settings.",
                "I accept the risk",
                "Cancel");
        }

        private static AnimatorController FindFxController(GameObject root)
        {
            var animators = root.GetComponentsInChildren<Animator>(includeInactive: true);
            foreach (var a in animators)
            {
                var c = a.runtimeAnimatorController as AnimatorController;
                if (c != null) return c;
            }
            return null;
        }

        private static void StampMarker(GameObject root, string blueprintId, string vrcUserId, string inputMeshHashHex, string platform, string revision,
                                        string shaderHlslSha256, string crtHlslSha256,
                                        string installedVertexShaderSha256, string installedCrtShaderSha256,
                                        string[] installedShaderPaths)
        {
            var marker = root.GetComponent<AvatarGuardMarker>();
            if (marker == null) marker = Undo.AddComponent<AvatarGuardMarker>(root);
            else Undo.RecordObject(marker, "AvatarGuard protect");
            marker.blueprintId = blueprintId ?? "";
            marker.vrcUserId = vrcUserId ?? "";
            marker.inputMeshHashHex = inputMeshHashHex ?? "";
            marker.platform = platform ?? "pc";
            marker.revision = revision ?? "";
            marker.shaderHlslSha256 = shaderHlslSha256 ?? "";
            marker.crtHlslSha256 = crtHlslSha256 ?? "";
            marker.installedVertexShaderSha256 = installedVertexShaderSha256 ?? "";
            marker.installedCrtShaderSha256 = installedCrtShaderSha256 ?? "";
            marker.installedShaderPaths = installedShaderPaths ?? new string[0];
            marker.protectedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            EditorUtility.SetDirty(marker);
            EditorUtility.SetDirty(root);
        }

        /// <summary>
        /// Reflection-based read of VRC.Core.PipelineManager.blueprintId on the
        /// avatar (so this editor assembly does not need to hard-reference the
        /// VRChat SDK). Returns empty string when PipelineManager is absent or
        /// blueprintId has not been minted yet in the SDK control panel.
        /// </summary>
        private static string ReadBlueprintIdReflection(GameObject root)
        {
            try
            {
                var pmType = FindType("VRC.Core.PipelineManager");
                if (pmType == null) return "";
                var pm = root.GetComponentInChildren(pmType, includeInactive: true);
                if (pm == null) return "";
                var field = pmType.GetField("blueprintId", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);
                if (field == null) return "";
                return field.GetValue(pm) as string ?? "";
            }
            catch (Exception e) { Debug.LogWarning("[AvatarGuard] PipelineManager read failed: " + e.Message); return ""; }
        }

        /// <summary>
        /// Reflection-based read of VRC.Core.APIUser.CurrentUser.id — the
        /// signed-in SDK account at upload time. Mirrors what VRCSDK records
        /// as the avatar's "authorId", which is exactly the identity that AG
        /// binds blueprints to.
        /// </summary>
        private static string ReadVrcUserIdReflection()
        {
            try
            {
                var userType = FindType("VRC.Core.APIUser");
                if (userType == null) return "";
                var cur = userType.GetProperty("CurrentUser", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
                if (cur == null) return "";
                var u = cur.GetValue(null);
                if (u == null) return "";
                var idField = userType.GetField("id", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public)
                    ?? userType.BaseType?.GetField("id", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);
                if (idField != null) return idField.GetValue(u) as string ?? "";
                var idProp = userType.GetProperty("id", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public)
                    ?? userType.BaseType?.GetProperty("id", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);
                if (idProp != null) return idProp.GetValue(u) as string ?? "";
                return "";
            }
            catch (Exception e) { Debug.LogWarning("[AvatarGuard] APIUser read failed: " + e.Message); return ""; }
        }

        private static Type FindType(string fullName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try { var t = asm.GetType(fullName, false); if (t != null) return t; }
                catch { }
            }
            return null;
        }
    }
}
