#if AG_HAS_VRCSDK
using System;
using System.Reflection;
using AvatarGuard;
using UnityEditor;
using UnityEngine;
using VRC.SDKBase.Editor.BuildPipeline;

namespace AvatarGuard.Editor.Vrc
{
    /// <summary>
    /// VRChat SDK preprocess-avatar callback. Gates every VRChat avatar upload
    /// on an AvatarGuardMarker having been stamped on the avatar root by the
    /// out-of-band /protect flow (Tools → AvatarGuard → Protect Selected
    /// Avatar). Protection cannot run inline because it requires a human email
    /// approval that takes seconds-to-minutes; this callback just VERIFIES the
    /// user ran it recently for this exact blueprint, then strips the marker
    /// so it does not ship inside the uploaded bundle.
    ///
    /// callbackOrder = -100 so this runs BEFORE VRChat SDK's own avatar
    /// preprocess steps (strip EditorOnly, etc.); ordering only matters
    /// for consistent error-vs-upload behavior — the gate itself is independent.
    /// </summary>
    public sealed class VRCPreprocessAdapter : IVRCSDKPreprocessAvatarCallback
    {
        public int callbackOrder => -100;

        /// <summary>Opt-out EditorPref: disable the gate (not recommended, surfaces warning).</summary>
        public const string DisableGatePref = "AvatarGuard.VRC.DisableGate";

        // Older name kept for backward-compat with existing user configs.
        private const string LegacyDisableGatePref = "AvatarGuard.VRC.BypassGate";

        /// <summary>Max allowed age for a stamp before upload is refused. 24h by default.</summary>
        public const long MaxStampAgeSeconds = 60 * 60 * 24;

        public bool OnPreprocessAvatar(GameObject avatarGameObject)
        {
            if (avatarGameObject == null) return true;

            if (EditorPrefs.GetBool(DisableGatePref, false) || EditorPrefs.GetBool(LegacyDisableGatePref, false))
            {
                Debug.LogWarning("[AvatarGuard] gate disabled via EditorPref '" + DisableGatePref + "'. Uploading WITHOUT verified protection.");
                return true;
            }

            var marker = avatarGameObject.GetComponent<AvatarGuardMarker>();
            if (marker == null)
            {
                Fail(avatarGameObject,
                    "AvatarGuard protection not applied. Run Tools → AvatarGuard → Protect Selected Avatar before uploading, or set EditorPrefs bool '" + DisableGatePref + "' = true to disable the gate for this machine.");
                return false;
            }

            string liveBlueprint = ReadPipelineBlueprintId(avatarGameObject);
            if (string.IsNullOrEmpty(liveBlueprint))
            {
                Fail(avatarGameObject,
                    "VRChat SDK has not assigned a blueprint id to this avatar yet. Open the VRChat SDK control panel, build the avatar once, then re-run Tools → AvatarGuard → Protect Selected Avatar.");
                return false;
            }

            if (!string.Equals(marker.blueprintId, liveBlueprint, StringComparison.Ordinal))
            {
                Fail(avatarGameObject,
                    $"AvatarGuard stamp is for blueprint '{marker.blueprintId}', but this avatar's PipelineManager now has blueprint '{liveBlueprint}'. Re-protect for the new blueprint before uploading.");
                return false;
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (marker.protectedAtUnix > 0 && now - marker.protectedAtUnix > MaxStampAgeSeconds)
            {
                Fail(avatarGameObject,
                    $"AvatarGuard stamp is stale (protected {((now - marker.protectedAtUnix) / 3600)}h ago; max {MaxStampAgeSeconds / 3600}h). Re-protect before uploading so the upload authorization is fresh.");
                return false;
            }

            // Shader HLSL integrity check: re-hash the installed .shader files
            // and refuse the upload if they diverge from what /protect delivered.
            // Closes the "swap in attacker-authored HLSL under AvatarGuard's
            // allowlisted shader name" crasher vector — if ANY byte in either
            // generated shader was modified post-/protect (even a whitespace
            // tweak), the sha256 mismatches and the upload is blocked.
            if (!string.IsNullOrEmpty(marker.installedVertexShaderSha256) || !string.IsNullOrEmpty(marker.installedCrtShaderSha256))
            {
                string hashErr = VerifyShaderIntegrity(marker);
                if (hashErr != null)
                {
                    Fail(avatarGameObject, "AvatarGuard shader integrity check failed: " + hashErr
                        + "\n\nThis means the AG shader files on disk no longer match what the backend delivered. The upload is blocked so AvatarGuard cannot be used to ship a crasher under an allowlisted shader name. Re-run Tools → AvatarGuard → Protect Selected Avatar to get a fresh set.");
                    return false;
                }
            }

            string shipErr = VerifyProtectedAssetsSaved(avatarGameObject, marker);
            if (shipErr != null)
            {
                Fail(avatarGameObject, shipErr + " Re-run Tools → AvatarGuard → Protect Selected Avatar before uploading.");
                return false;
            }

            // Strip the marker so it does not ship. This runs on the VRChat
            // SDK's own clone of the avatar (OnPreprocessAvatar operates on a
            // temp GameObject), so DestroyImmediate is safe here.
            UnityEngine.Object.DestroyImmediate(marker, allowDestroyingAssets: false);

            Debug.Log("[AvatarGuard] gate pass: blueprint " + liveBlueprint + " (revision " + marker.revision + ", platform " + marker.platform + "). Marker stripped from uploaded bundle.");
            return true;
        }

        /// <summary>
        /// The upload is built from a saved prefab, which silently drops references to
        /// meshes and materials that exist only in memory. A protected renderer pointing
        /// at one would ship invisible, so refuse it here, along with an avatar whose
        /// protection was undone after it was stamped. Null when all is well.
        /// </summary>
        private static string VerifyProtectedAssetsSaved(GameObject avatar, AvatarGuardMarker marker)
        {
            bool any = false;
            foreach (var r in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                bool ours = false, saved = r.sharedMesh != null && AssetDatabase.Contains(r.sharedMesh);
                foreach (var m in r.sharedMaterials)
                {
                    if (m == null || m.shader == null || !m.shader.name.StartsWith("AvatarGuard/", StringComparison.Ordinal)) continue;
                    ours = true;
                    saved &= AssetDatabase.Contains(m);
                }
                any |= ours;
                if (ours && !saved) return $"'{r.name}' is protected but its mesh or material was never saved to disk, so it would upload invisible.";
            }
            if (!any && marker.installedShaderPaths != null && marker.installedShaderPaths.Length > 0)
                return "none of this avatar's meshes are protected any more.";
            return null;
        }

        private static void Fail(GameObject avatar, string message)
        {
            Debug.LogError("[AvatarGuard] upload blocked — " + message, avatar);
            EditorUtility.DisplayDialog("AvatarGuard — upload blocked", message, "OK");
        }

        /// <summary>
        /// Re-hash the installed .shader files byte-for-byte and compare
        /// against the hashes the plugin stamped at install time. Returns
        /// null on success, or a human-readable error on mismatch.
        ///
        /// Note: these are WHOLE-FILE hashes computed by the plugin right
        /// after ResponseInstaller wrote each .shader. They are a strictly
        /// stronger check than comparing against the backend-reported HLSL
        /// fragment hashes: any edit to the shader file — the body, the
        /// wrapper pragmas, the FallBack line, a stray whitespace tweak,
        /// anything — flips this hash. The backend-reported fragment hashes
        /// (shaderHlslSha256, crtHlslSha256) stay on the marker as a
        /// forensic cross-reference the server can verify later.
        /// </summary>
        private static string VerifyShaderIntegrity(AvatarGuardMarker marker)
        {
            // Protection injected into the creator's own shaders: no fixed file name,
            // the marker lists every generated file.
            if (marker.installedShaderPaths != null && marker.installedShaderPaths.Length > 0)
            {
                string all = AvatarGuardMarker.HashFiles(marker.installedShaderPaths);
                if (all == null) return "a generated shader file is missing under Assets/AvatarGuard/Generated/";
                return string.Equals(all, marker.installedVertexShaderSha256, StringComparison.OrdinalIgnoreCase)
                    ? null : "a generated shader file changed after protection was applied";
            }

            string[] guids = UnityEditor.AssetDatabase.FindAssets("avatarguard_vertex t:Shader");
            string vertexPath = null;
            foreach (var g in guids)
            {
                var p = UnityEditor.AssetDatabase.GUIDToAssetPath(g);
                if (p != null && p.EndsWith("/avatarguard_vertex.shader")) { vertexPath = p; break; }
            }
            if (vertexPath == null) return "vertex shader file not found under Assets/AvatarGuard/Generated/";
            string folder = System.IO.Path.GetDirectoryName(vertexPath);
            string crtPath = folder != null ? System.IO.Path.Combine(folder, "avatarguard_crt.shader").Replace('\\', '/') : null;
            if (crtPath == null || !System.IO.File.Exists(crtPath)) return "CRT shader file not found alongside vertex shader";

            if (!string.IsNullOrEmpty(marker.installedVertexShaderSha256))
            {
                string h = Sha256HexOfFile(vertexPath);
                if (!string.Equals(h, marker.installedVertexShaderSha256, StringComparison.OrdinalIgnoreCase))
                    return $"vertex .shader sha256 mismatch (file={h.Substring(0, 12)}…, stamp={marker.installedVertexShaderSha256.Substring(0, 12)}…)";
            }
            if (!string.IsNullOrEmpty(marker.installedCrtShaderSha256))
            {
                string h = Sha256HexOfFile(crtPath);
                if (!string.Equals(h, marker.installedCrtShaderSha256, StringComparison.OrdinalIgnoreCase))
                    return $"CRT .shader sha256 mismatch (file={h.Substring(0, 12)}…, stamp={marker.installedCrtShaderSha256.Substring(0, 12)}…)";
            }
            return null;
        }

        private static string Sha256HexOfFile(string path)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            using var f = System.IO.File.OpenRead(path);
            byte[] bytes = sha.ComputeHash(f);
            var sb = new System.Text.StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        private static string Sha256Hex(string s)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            byte[] bytes = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(s));
            var sb = new System.Text.StringBuilder(bytes.Length * 2);
            foreach (var by in bytes) sb.Append(by.ToString("x2"));
            return sb.ToString();
        }

        /// <summary>
        /// Reflection read of VRC.Core.PipelineManager.blueprintId from the
        /// avatar (component may live on the root or on a child). Returns
        /// empty string when the VRChat SDK has not yet assigned a blueprint.
        /// </summary>
        private static string ReadPipelineBlueprintId(GameObject avatar)
        {
            Type pmType = null;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try { var t = asm.GetType("VRC.Core.PipelineManager", false); if (t != null) { pmType = t; break; } }
                catch { }
            }
            if (pmType == null) return "";
            var pm = avatar.GetComponentInChildren(pmType, includeInactive: true);
            if (pm == null) return "";
            var field = pmType.GetField("blueprintId", BindingFlags.Instance | BindingFlags.Public);
            return field?.GetValue(pm) as string ?? "";
        }
    }
}
#endif
