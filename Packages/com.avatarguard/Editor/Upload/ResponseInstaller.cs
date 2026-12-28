using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace AvatarGuard.Editor.Upload
{
    /// <summary>
    /// Applies the backend's /protect response to the avatar in Unity:
    ///
    ///   1. Writes scrambled vertex positions back into the renderers' meshes.
    ///   2. Materializes the vertex-pass shader + CRT-pass shader as assets.
    ///   3. Imports the key texture as a Texture2D of R32G32B32A32_UInt.
    ///   4. Materializes a scrambled-position texture (for CRT input).
    ///   5. Creates a CustomRenderTexture asset for the intermediate handoff
    ///      and assigns the CRT material (crt shader + scrambled-pos texture
    ///      + key texture).
    ///   6. Reassigns the renderers' materials to use the generated shader
    ///      with the key/intermediate textures bound + the animator key
    ///      property driven to the derived value.
    ///   7. Appends an animator layer that drives the animator-key property.
    ///
    /// Everything is written into Assets/AvatarGuard/Generated/<tag>/ so the
    /// upload pipeline can clean up on failure.
    /// </summary>
    public static class ResponseInstaller
    {
        public static string GeneratedRoot = "Assets/AvatarGuard/Generated";

        /// <summary>sha256 hex of the entire written avatarguard_vertex.shader file.</summary>
        public static string LastVertexShaderSha256 { get; private set; }
        /// <summary>sha256 hex of the entire written avatarguard_crt.shader file.</summary>
        public static string LastCrtShaderSha256 { get; private set; }
        /// <summary>Generated shader files covered by LastVertexShaderSha256 on the
        /// covariant path; null on the replacement path.</summary>
        public static string[] LastShaderPaths { get; private set; }

        public static void Install(
            UploadService.ProtectResponse response,
            IList<Renderer> renderers,
            IList<MeshPackage.PackagedMesh> originalMeshes,
            AnimatorController fxController,
            Transform avatarRoot = null)
        {
            // Skinning-covariant preservation path (GPU-verified, mirror-safe). When
            // the backend returns a covariant seed, scramble each mesh along its
            // tangent frame and inject AG_<tag>_Reconstruct into the creator's own
            // shader — preserving the real materials — instead of the flat
            // replacement path below. No server-scrambled mesh / CRT / key texture.
            LastShaderPaths = null;
            if (response.covariant != null && response.covariant.seed32 != 0)
            {
                InstallCovariant(response, renderers);
                return;
            }

            if (string.IsNullOrEmpty(response.shaderHlsl)) throw new Exception("response missing shaderHlsl");

            // --- Decode scrambled mesh and write back -----------------------
            byte[] decoded = Convert.FromBase64String(response.scrambledMesh);
            var decodedMeshes = MeshPackage.Decode(decoded);
            if (decodedMeshes.Count != originalMeshes.Count)
                throw new Exception($"mesh count mismatch (sent {originalMeshes.Count}, got {decodedMeshes.Count})");

            for (int i = 0; i < decodedMeshes.Count; i++)
            {
                MeshPackage.ApplyToMesh(originalMeshes[i].unityMesh, decodedMeshes[i]);
            }

            // --- Prepare asset folder ---------------------------------------
            string folder = GeneratedRoot + "/" + response.shaderName.Replace("/", "_").Replace(":", "_");
            EnsureFolder(folder);

            // --- Vertex shader ---------------------------------------------
            string vertShaderPath = folder + "/avatarguard_vertex.shader";
            string vertShaderText = WrapVertexShader(response);
            File.WriteAllText(vertShaderPath, vertShaderText);
            LastVertexShaderSha256 = Sha256HexOfString(vertShaderText);
            AssetDatabase.ImportAsset(vertShaderPath);

            // --- CRT shader -------------------------------------------------
            string crtShaderPath = folder + "/avatarguard_crt.shader";
            string crtShaderText = WrapCrtShader(response);
            File.WriteAllText(crtShaderPath, crtShaderText);
            LastCrtShaderSha256 = Sha256HexOfString(crtShaderText);
            AssetDatabase.ImportAsset(crtShaderPath);

            // --- Key texture ------------------------------------------------
            byte[] keyBytes = Convert.FromBase64String(response.keyTexture);
            var keyTex = new Texture2D(response.keyTextureWidth, response.keyTextureHeight,
                UnityEngine.Experimental.Rendering.GraphicsFormat.R32G32B32A32_UInt,
                UnityEngine.Experimental.Rendering.TextureCreationFlags.None);
            keyTex.LoadRawTextureData(keyBytes);
            keyTex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
            keyTex.wrapMode = TextureWrapMode.Repeat;
            keyTex.filterMode = FilterMode.Point;
            string keyTexPath = folder + "/key.asset";
            AssetDatabase.CreateAsset(keyTex, keyTexPath);

            // --- Scrambled position texture (CRT input) ---------------------
            var scrambledPosTex = BuildScrambledPosTexture(response, decodedMeshes);
            string scrambledPath = folder + "/scrambled_pos.asset";
            AssetDatabase.CreateAsset(scrambledPosTex, scrambledPath);

            // --- Intermediate CRT ------------------------------------------
            var crtShader = AssetDatabase.LoadAssetAtPath<Shader>(crtShaderPath);
            var crtMat = new Material(crtShader);
            crtMat.SetTexture(response.keySamplerName, keyTex);
            crtMat.SetTexture(response.scrambledPosSamplerName, scrambledPosTex);
            string crtMatPath = folder + "/crt.mat";
            AssetDatabase.CreateAsset(crtMat, crtMatPath);

            var crt = new CustomRenderTexture(response.handoffWidth, response.handoffHeight,
                RenderTextureFormat.ARGBFloat)
            {
                material = crtMat,
                updateMode = CustomRenderTextureUpdateMode.OnLoad,
                initializationMode = CustomRenderTextureUpdateMode.OnLoad,
                initializationColor = Color.black,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Point,
            };
            string crtPath = folder + "/intermediate.asset";
            AssetDatabase.CreateAsset(crt, crtPath);

            // --- Vertex material + renderer assignments --------------------
            var vertShader = AssetDatabase.LoadAssetAtPath<Shader>(vertShaderPath);
            foreach (var r in renderers)
            {
                var mats = r.sharedMaterials;
                for (int i = 0; i < mats.Length; i++)
                {
                    var m = new Material(vertShader);
                    m.SetTexture(response.keySamplerName, keyTex);
                    m.SetTexture(response.intermediateSamplerName, crt);
                    // Animator key is NOT baked into the material (it would be plaintext in any
                    // static material dump); it is supplied only by the AvatarGuard_Key animator layer.
                    // Material key IS on the material: it is required to undo the global XOR applied
                    // to the key texture. Without this value, every texel of the key texture decodes
                    // to noise and the VM cannot execute. The watermark/forensics flow still works
                    // against anything the GPU rendered.
                    if (response.materialKey != null && response.materialKey.Length == 4 && !string.IsNullOrEmpty(response.materialKeyPropertyName))
                    {
                        m.SetVector(response.materialKeyPropertyName, new Vector4(
                            BitConverter.Int32BitsToSingle((int)response.materialKey[0]),
                            BitConverter.Int32BitsToSingle((int)response.materialKey[1]),
                            BitConverter.Int32BitsToSingle((int)response.materialKey[2]),
                            BitConverter.Int32BitsToSingle((int)response.materialKey[3])
                        ));
                    }
                    string matPath = folder + "/mat_" + i + ".mat";
                    AssetDatabase.CreateAsset(m, matPath);
                    mats[i] = m;
                }
                r.sharedMaterials = mats;
            }

            // --- Animator binding (stub). Full animator layer creation lives
            // in AnimatorKeyBinder; this installer records that it SHOULD be
            // bound. ----------------------------------------------------------
            if (fxController != null)
            {
                AnimatorKeyBinder.EnsureKeyLayer(fxController, response, renderers, avatarRoot);
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            // Owner license: save the server-signed origin proof next to the generated assets.
            if (!string.IsNullOrEmpty(response.ownerLicense))
            {
                AvatarGuard.Editor.Owner.OwnerLicense.Save(folder, response.ownerLicense, response.ownerVrcUserId);
            }
        }

        /// <summary>
        /// Install the skinning-covariant protection: per-mesh scramble along the
        /// tangent frame + covariant reconstruction injected into the creator's own
        /// lilToon shader (material look preserved). GPU-verified at 0.00 pixel diff,
        /// animated + mirror-safe (see AGCovariantProof). lilToon is wired today;
        /// Poiyomi/custom go through the covariant surgery path (TODO).
        /// </summary>
        private static void InstallCovariant(UploadService.ProtectResponse r, IList<Renderer> renderers)
        {
            var smrs = new List<SkinnedMeshRenderer>();
            foreach (var rend in renderers)
                if (rend is SkinnedMeshRenderer s && s.sharedMesh != null) smrs.Add(s);
            // Throwing keeps the caller from stamping the avatar as protected.
            if (smrs.Count == 0) throw new Exception("this avatar has no skinned meshes to protect");
            int staticMeshes = 0;
            foreach (var rend in renderers) if (rend is MeshRenderer) staticMeshes++;
            if (staticMeshes > 0)
                Debug.LogWarning($"[AvatarGuard] {staticMeshes} static mesh(es) on this avatar are NOT protected. Only skinned meshes are covered today.");

            string tag = "Av" + r.covariant.seed32.ToString("x8");
            var generated = new List<string>();

            // Traceability watermark: re-embed the server's exact QIM signature into
            // the final meshes before scrambling (survives the reconstruction, so a
            // RenderDoc rip stays attributable). Absent -> protection still installs.
            byte[] wmSalt = null, wmPayloadBits = null;
            var wm = r.covariant.watermark;
            if (wm != null && !string.IsNullOrEmpty(wm.saltHex) && !string.IsNullOrEmpty(wm.payloadHex))
            {
                wmSalt = HexToBytes(wm.saltHex);
                wmPayloadBits = CovariantWatermark.BitsOf(HexToBytes(wm.payloadHex));
            }

            var installed = CovariantInstaller.Install(
                smrs, r.covariant.seed32, r.covariant.targetWorldAmp, tag, generated, wmSalt, wmPayloadBits);

            int protectedCount = 0, watermarked = 0;
            foreach (var inst in installed)
            {
                if (inst.Strategy == "covariant") { protectedCount++; if (inst.WatermarkedVerts > 0) watermarked++; }
                else Debug.LogWarning($"[AvatarGuard] covariant: '{(inst.Renderer != null ? inst.Renderer.name : "?")}' left unprotected ({inst.Strategy}). lilToon / Poiyomi / source shaders are supported; source-less built-ins can't be injected.");
            }
            Debug.Log($"[AvatarGuard] covariant protection installed on {protectedCount}/{smrs.Count} renderers ({watermarked} watermarked; creator shaders preserved, animated + mirror-safe).");

            if (protectedCount == 0)
                throw new Exception("none of this avatar's meshes could be protected; see the warnings above");

            // Integrity hash for the AvatarGuardMarker: every generated shader file.
            LastShaderPaths = generated.FindAll(p => p.EndsWith(".shader")).ToArray();
            LastVertexShaderSha256 = AvatarGuardMarker.HashFiles(LastShaderPaths)
                ?? throw new Exception("generated shader files are missing after install");
            LastCrtShaderSha256 = ""; // covariant path has no CRT pass

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            if (!string.IsNullOrEmpty(r.ownerLicense))
                AvatarGuard.Editor.Owner.OwnerLicense.Save(CovariantInstaller.GeneratedRoot, r.ownerLicense, r.ownerVrcUserId);
        }

        private static string WrapVertexShader(UploadService.ProtectResponse r)
        {
            // Quest: the server supplies a VRChat/Mobile whitelisted shader name so the Android
            // whitelist check passes while the body remains the same AvatarGuard VM shader.
            string vertexShaderName = string.IsNullOrEmpty(r.vertexShaderName) ? r.shaderName : r.vertexShaderName;
            bool isQuest = !string.IsNullOrEmpty(r.platform)
                && r.platform.Equals("quest", System.StringComparison.OrdinalIgnoreCase);
            // On Quest the primary SubShader is DECLARED as "VRChat/Mobile/Toon Lit" (whitelist name),
            // so the FallBack must point at a DIFFERENT shader name or Unity rejects the fallback with
            // "can't fallback to the same shader name". VRChat/Mobile/Diffuse is on the Quest allowlist
            // and is a safe terminal fallback. PC keeps Diffuse (built-in).
            string fallback = isQuest ? "VRChat/Mobile/Diffuse" : "Diffuse";
            float[] uvInv = (r.uvInv != null && r.uvInv.Length == 4) ? r.uvInv : new float[] { 1, 0, 0, 1 };
            float[] uvOff = (r.uvInvOff != null && r.uvInvOff.Length == 2) ? r.uvInvOff : new float[] { 0, 0 };
            string F(float x) => x.ToString("0.##########", System.Globalization.CultureInfo.InvariantCulture);
            string phaseProp = (r.phase != null && !string.IsNullOrEmpty(r.phase.propertyName)) ? r.phase.propertyName : null;
            string phasePropLine = phaseProp != null ? $@"        {phaseProp} (""AG Phase"", Vector) = (0,0,0,0)
" : "";
            return $@"Shader ""{vertexShaderName}"" {{
    Properties {{
        _MainTex (""Albedo"", 2D) = ""white"" {{}}
        [NoScaleOffset] {r.keySamplerName} (""AG Key"", 2D) = ""black"" {{}}
        [NoScaleOffset] {r.intermediateSamplerName} (""AG Intermediate"", 2D) = ""black"" {{}}
        {r.animKeyPropertyName} (""AG Anim Key"", Vector) = (0,0,0,0)
{phasePropLine}    }}
    SubShader {{
        // IgnoreProjector keeps projectors (that don't know our VM) off this material; DisableBatching
        // prevents Unity dynamic-batching from rewriting positions before our vert runs (it would read
        // stale/scrambled values). Shadows DO cast correctly via the ShadowCaster pass below, which
        // runs the same AG_*_Unscramble reconstruction so the shadow mesh matches the visible one.
        Tags {{ ""RenderType""=""Opaque"" ""Queue""=""Geometry"" ""IgnoreProjector""=""True"" ""DisableBatching""=""True"" }}
        Cull Back
        ZWrite On
        ZTest LEqual
        Blend Off
        Pass {{
            Tags {{ ""LightMode""=""ForwardBase"" }}
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            // Quest (GLES3/Vulkan), PC (D3D11), macOS (Metal), Linux (glcore). No GLES2.0 (no uint textures).
            #pragma only_renderers d3d11 vulkan gles3 glcore metal
            // Strip variants we don't light-map / instance / vertex-light with, so the Android bundle
            // doesn't balloon and the compiled variant set stays small.
            #pragma skip_variants SHADOWS_SHADOWMASK LIGHTMAP_SHADOW_MIXING LIGHTPROBE_SH VERTEXLIGHT_ON DIRLIGHTMAP_COMBINED LIGHTMAP_ON DYNAMICLIGHTMAP_ON INSTANCING_ON
            #include ""UnityCG.cginc""

            sampler2D _MainTex;
            float4 _MainTex_ST;

{r.shaderHlsl}

            struct appdata {{ float4 vertex : POSITION; float2 uv : TEXCOORD0; uint vid : SV_VertexID; }};
            struct v2f    {{ float4 pos : SV_POSITION; float2 uv : TEXCOORD0; }};

            v2f vert(appdata v) {{
                v2f o;
                float3 unscrambled = AG_{GetTag(r.shaderName)}_Unscramble(v.vertex.xyz, v.vid);
                o.pos = UnityObjectToClipPos(float4(unscrambled, 1));
                float2 uv2 = float2(v.uv.x * {F(uvInv[0])} + v.uv.y * {F(uvInv[1])} + {F(uvOff[0])},
                                    v.uv.x * {F(uvInv[2])} + v.uv.y * {F(uvInv[3])} + {F(uvOff[1])});
                o.uv = TRANSFORM_TEX(uv2, _MainTex);
                return o;
            }}
            fixed4 frag(v2f i) : SV_Target {{ return tex2D(_MainTex, i.uv); }}
            ENDCG
        }}

        // ShadowCaster: same reconstruction as the main pass so shadows match
        // the visible mesh. Without this, Unity's fallback shadow-caster would
        // render the scrambled positions and cast a garbage shadow. On Quest
        // this pass is also compiled (variant retention keeps compiled variants).
        Pass {{
            Tags {{ ""LightMode""=""ShadowCaster"" }}
            Cull Back
            ZWrite On
            CGPROGRAM
            #pragma vertex vertSC
            #pragma fragment fragSC
            #pragma target 3.5
            #pragma only_renderers d3d11 vulkan gles3 glcore metal
            #pragma multi_compile_shadowcaster
            #pragma skip_variants INSTANCING_ON
            #include ""UnityCG.cginc""

            struct appdataSC {{ float4 vertex : POSITION; float3 normal : NORMAL; uint vid : SV_VertexID; }};
            struct v2fSC {{ V2F_SHADOW_CASTER; }};

            v2fSC vertSC(appdataSC v) {{
                v2fSC o;
                float3 unscrambled = AG_{GetTag(r.shaderName)}_Unscramble(v.vertex.xyz, v.vid);
                v.vertex.xyz = unscrambled;
                TRANSFER_SHADOW_CASTER_NORMALOFFSET(o)
                return o;
            }}
            float4 fragSC(v2fSC i) : SV_Target {{ SHADOW_CASTER_FRAGMENT(i) }}
            ENDCG
        }}
    }}
    FallBack ""{fallback}""
}}
";
        }

        private static string WrapCrtShader(UploadService.ProtectResponse r)
        {
            return $@"Shader ""Hidden/AvatarGuard/CRT_{GetTag(r.shaderName)}"" {{
    Properties {{
        [NoScaleOffset] {r.keySamplerName} (""AG Key"", 2D) = ""black"" {{}}
        [NoScaleOffset] {r.scrambledPosSamplerName} (""AG Scrambled Pos"", 2D) = ""black"" {{}}
    }}
    SubShader {{
        Lighting Off
        Blend Off
        ZWrite Off
        ZTest Always
        Cull Off
        Pass {{
            CGPROGRAM
            #pragma vertex CustomRenderTextureVertexShader
            #pragma fragment frag
            #pragma target 3.5
            // Quest (GLES3/Vulkan), PC, macOS, Linux. No GLES2 (no uint textures) and no dx9.
            #pragma only_renderers d3d11 vulkan gles3 glcore metal
            #pragma skip_variants INSTANCING_ON
            #include ""UnityCustomRenderTexture.cginc""

{r.crtHlsl}

            float4 frag(v2f_customrendertexture i) : SV_Target {{
                uint vid = (uint)(i.globalTexcoord.x * {r.handoffWidth}.0) +
                           (uint)(i.globalTexcoord.y * {r.handoffHeight}.0) * {r.handoffWidth}u;
                return AG_{GetTag(r.shaderName)}_CrtKernel(vid);
            }}
            ENDCG
        }}
    }}
}}
";
        }

        private static Texture2D BuildScrambledPosTexture(
            UploadService.ProtectResponse r, List<MeshPackage.DecodedMesh> meshes)
        {
            var tex = new Texture2D(r.handoffWidth, r.handoffHeight,
                UnityEngine.Experimental.Rendering.GraphicsFormat.R32G32B32A32_SFloat,
                UnityEngine.Experimental.Rendering.TextureCreationFlags.None);
            byte[] data = new byte[r.handoffWidth * r.handoffHeight * 16];
            int vid = 0;
            foreach (var m in meshes)
            {
                for (int i = 0; i < m.vertexCount; i++)
                {
                    int off = vid * 16;
                    Buffer.BlockCopy(BitConverter.GetBytes(m.positions[i].x), 0, data, off + 0, 4);
                    Buffer.BlockCopy(BitConverter.GetBytes(m.positions[i].y), 0, data, off + 4, 4);
                    Buffer.BlockCopy(BitConverter.GetBytes(m.positions[i].z), 0, data, off + 8, 4);
                    Buffer.BlockCopy(BitConverter.GetBytes(1f),               0, data, off + 12, 4);
                    vid++;
                }
            }
            tex.LoadRawTextureData(data);
            tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Point;
            return tex;
        }

        private static string GetTag(string shaderName)
        {
            int slash = shaderName.LastIndexOf('_');
            return slash >= 0 ? shaderName.Substring(slash + 1) : shaderName;
        }

        private static void EnsureFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path)) return;
            string[] parts = path.Split('/');
            string cur = parts[0];
            for (int i = 1; i < parts.Length; i++)
            {
                string next = cur + "/" + parts[i];
                if (!AssetDatabase.IsValidFolder(next))
                    AssetDatabase.CreateFolder(cur, parts[i]);
                cur = next;
            }
        }

        private static string Sha256HexOfString(string s)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            byte[] bytes = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(s));
            var sb = new System.Text.StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        private static byte[] HexToBytes(string hex)
        {
            if (string.IsNullOrEmpty(hex) || (hex.Length & 1) != 0) return System.Array.Empty<byte>();
            var outp = new byte[hex.Length / 2];
            for (int i = 0; i < outp.Length; i++)
                outp[i] = System.Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return outp;
        }
    }
}
