using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using AvatarGuard.Editor.Api;
using UnityEngine;

namespace AvatarGuard.Editor.Upload
{
    /// <summary>
    /// End-to-end upload orchestration:
    ///   1. serialize meshes to MeshPackage bytes
    ///   2. POST /uploads/begin with meshHash preview
    ///   3. wait for user to click email approval link
    ///   4. poll /uploads/status until approved; receive uploadToken
    ///   5. POST /protect with mesh body + headers
    ///   6. apply the server's response: scrambled meshes + CRT shader +
    ///      key texture + animator key
    /// </summary>
    public static class UploadService
    {
        [System.Serializable]
        public class BeginRequest { public string vrcUserId; public string blueprintId; public string meshHash; }

        [System.Serializable]
        public class BeginResponse { public string authzId; public string status; public string expiresAt; }

        [System.Serializable]
        public class StatusBody { public string authzId; }

        [System.Serializable]
        public class StatusResponse { public string status; public string uploadToken; }

        [System.Serializable]
        public class ProtectResponse
        {
            public string scrambledMesh;
            public string shaderName;
            public string platform;
            public string vertexShaderName;
            public string shaderHlsl;
            public string shaderHlslSha256;
            public string crtHlsl;
            public string crtHlslSha256;
            public string keyTexture;
            public int keyTextureWidth;
            public int keyTextureHeight;
            public string keySamplerName;
            public string intermediateSamplerName;
            public string scrambledPosSamplerName;
            public int handoffWidth;
            public int handoffHeight;
            public uint[] animKey;
            public string animKeyPropertyName;
            public uint[] materialKey;
            public string materialKeyPropertyName;
            public float[] uvInv;
            public float[] uvInvOff;
            /** Server-signed license (hex) proving which account owns this protected avatar. */
            public string ownerLicense;
            /** VRChat user id baked into the license. */
            public string ownerVrcUserId;
            public int groupSize;
            public int revision;
            public PhaseInfo phase;
            /** Skinning-covariant preservation path (GPU-verified, mirror-safe). When
             *  present, the plugin scrambles each mesh along its tangent frame with
             *  this seed and injects AG_&lt;tag&gt;_Reconstruct into the creator's shader,
             *  preserving the real materials instead of the flat replacement. */
            public CovariantInfo covariant;
        }

        [System.Serializable]
        public class CovariantInfo
        {
            /** Per-avatar seed (polymorphic + forensic) for the (a,b) coefficients. */
            public uint seed32;
            /** Target WORLD-space scramble magnitude in metres; divided per renderer by lossy scale. */
            public float targetWorldAmp;
            /** Traceability watermark: re-embedded into final meshes before scrambling. */
            public CovariantWatermarkInfo watermark;
        }

        [System.Serializable]
        public class CovariantWatermarkInfo
        {
            /** Per-avatar QIM salt (hex). Server re-derives it from the blueprint key to detect. */
            public string saltHex;
            /** 16-byte issuance payload tag (hex) embedded as the signature. */
            public string payloadHex;
        }

        [System.Serializable]
        public class PhaseInfo
        {
            /** Number of phases to cycle through. Animator must step 0..count-1 over count frames. */
            public int count;
            /** Material Vector property name the animator drives (we only use .x). */
            public string propertyName;
            /** Max perturb magnitude per axis in metres (for the crash-safety manifest). */
            public float maxOffsetMetres;
        }

        public static string MeshHashHex(byte[] data)
        {
            using var h = SHA256.Create();
            byte[] digest = h.ComputeHash(data);
            var sb = new StringBuilder(digest.Length * 2);
            foreach (byte b in digest) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        public static async Task<BeginResponse> Begin(ApiClient api, string vrcUserId, string blueprintId, string meshHashHex)
        {
            var body = new BeginRequest { vrcUserId = vrcUserId, blueprintId = blueprintId, meshHash = meshHashHex };
            var resp = await api.PostJson<BeginRequest, BeginResponse>("/uploads/begin", body);
            if (!resp.Ok) throw new Exception("uploads/begin: " + resp.Error);
            return resp.Body;
        }

        public static async Task<string> WaitForApproval(ApiClient api, string authzId, int pollIntervalSec, int timeoutSec)
        {
            double started = (DateTime.UtcNow - new DateTime(1970,1,1)).TotalSeconds;
            while (true)
            {
                await Task.Delay(pollIntervalSec * 1000);
                var resp = await api.PostJson<StatusBody, StatusResponse>(
                    "/uploads/status", new StatusBody { authzId = authzId });
                if (!resp.Ok) throw new Exception("uploads/status: " + resp.Error);
                if (resp.Body.status == "approved") return resp.Body.uploadToken;
                if (resp.Body.status == "denied") throw new Exception("upload denied by user");
                if (resp.Body.status == "expired") throw new Exception("authz expired, start over");
                if ((DateTime.UtcNow - new DateTime(1970,1,1)).TotalSeconds - started > timeoutSec)
                    throw new Exception("timeout waiting for approval");
            }
        }

        public static async Task<ProtectResponse> Protect(
            ApiClient api, byte[] meshBytes, string authzId, string uploadToken,
            string vrcUserId, string blueprintId, string platform = null)
        {
            var headers = new Dictionary<string, string>
            {
                { "X-AG-AuthzId", authzId },
                { "X-AG-UploadToken", uploadToken },
                { "X-AG-VrcUserId", vrcUserId },
                { "X-AG-BlueprintId", blueprintId },
            };
            if (!string.IsNullOrEmpty(platform)) headers["X-AG-Platform"] = platform;
            var resp = await api.PostOctet<ProtectResponse>("/protect", meshBytes, headers);
            if (!resp.Ok) throw new Exception("protect: " + resp.Error);
            return resp.Body;
        }
    }
}
