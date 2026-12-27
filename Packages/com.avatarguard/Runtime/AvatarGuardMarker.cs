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

        [Tooltip("Unix seconds when protection was applied in the editor.")]
        public long protectedAtUnix;
    }
}
