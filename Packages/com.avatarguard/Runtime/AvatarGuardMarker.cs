using UnityEngine;

namespace AvatarGuard
{
    /// <summary>
    /// Stamp written onto the avatar root by the AvatarGuard preprocessor after
    /// a successful /protect call. The VRChat preprocess adapter reads this to
    /// verify protection was applied for the current blueprint before the SDK
    /// uploads the bundle, then strips the component so nothing ships. Also
    /// useful as a human-visible indicator in the hierarchy.
    ///
    /// Kept in a Runtime assembly (and not EditorOnly-tagged) so the component
    /// survives Play-mode and prefab round-trips; the preprocess adapter is
    /// what removes it from uploaded bundles.
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("AvatarGuard/AvatarGuard Marker")]
    public sealed class AvatarGuardMarker : MonoBehaviour
    {
        [Tooltip("VRChat blueprint id (avtr_...) this protection was minted for.")]
        public string blueprintId;

        [Tooltip("VRChat user id (usr_...) the blueprint was bound to at protection time.")]
        public string vrcUserId;

        [Tooltip("sha256 hex of the MeshPackage-encoded input meshes at protection time.")]
        public string inputMeshHashHex;

        [Tooltip("Backend-reported platform tag ('pc' or 'quest').")]
        public string platform;

        [Tooltip("Backend revision number reported by /protect (as string, for forward-compat).")]
        public string revision;

        [Tooltip("sha256 hex of the vertex-pass HLSL fragment the backend delivered. Forensic cross-reference — the server can verify this later against the /protect audit log.")]
        public string shaderHlslSha256;

        [Tooltip("sha256 hex of the CRT-pass HLSL fragment the backend delivered. Forensic cross-reference.")]
        public string crtHlslSha256;

        [Tooltip("sha256 hex of the ENTIRE avatarguard_vertex.shader file as the plugin wrote it. The VRCSDK preprocess adapter re-hashes the file at upload time and refuses the upload if it has changed — closes the 'edit the installed shader to ship a crasher under an allowlisted name' vector.")]
        public string installedVertexShaderSha256;

        [Tooltip("sha256 hex of the ENTIRE avatarguard_crt.shader file as the plugin wrote it. Verified at upload time together with installedVertexShaderSha256.")]
        public string installedCrtShaderSha256;

        [Tooltip("Every shader file the plugin generated for this avatar, when protection was injected into the creator's own shaders. installedVertexShaderSha256 then covers all of these files in this order instead of avatarguard_vertex.shader.")]
        public string[] installedShaderPaths;

        [Tooltip("Unix seconds when protection was applied in the editor.")]
        public long protectedAtUnix;

        /// <summary>sha256 hex over the files' bytes in order, or null when the list is
        /// empty or any file is missing. Used both to stamp and to verify, so the two
        /// can't disagree.</summary>
        public static string HashFiles(string[] paths)
        {
            if (paths == null || paths.Length == 0) return null;
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                foreach (var p in paths)
                {
                    if (!System.IO.File.Exists(p)) return null;
                    var bytes = System.IO.File.ReadAllBytes(p);
                    sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
                }
                sha.TransformFinalBlock(new byte[0], 0, 0);
                var sb = new System.Text.StringBuilder(64);
                foreach (var b in sha.Hash) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }
    }
}
