using System;
using System.Collections.Generic;
using System.IO;
using AvatarGuard.Editor.Owner;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace AvatarGuard.Editor.Upload
{
    /// <summary>
    /// Applies an impostor (/protect-impostor) response to the avatar.
    ///
    /// Replaces the first mesh renderer with a dummy bounding-cube MeshRenderer + a
    /// Texture3D containing the encrypted SDF volume + the raymarch shader. At runtime
    /// the fragment shader samples the SDF for each on-screen pixel, finds the surface,
    /// computes a normal from the SDF gradient, and shades.
    ///
    /// Capture resistance: no mesh is submitted to the pipeline. RenderDoc captures
    /// 8 cube vertices + the rendered pixels. Extracting geometry requires multi-view
    /// photogrammetry (hours to days for a visual rip, with no rig, no materials, no UVs).
    ///
    /// Limitations in this MVP (loud):
    ///   - Static pose. Animator layers, blendshapes, PhysBones don't apply to the
    ///     cube renderer; the avatar WILL NOT animate.
    ///   - Grayscale normal shading. No textures, no multi-material.
    ///   - Replaces the SkinnedMeshRenderer with a MeshRenderer: VRChat humanoid
    ///     face/eye tracking won't work.
    ///   - Expect VRChat "Very Poor" performance rank. Many viewers won't see the
    ///     avatar unless they've enabled Very Poor display.
    /// </summary>
    public static class ImpostorInstaller
    {
        public static string GeneratedRoot = "Assets/AvatarGuard/GeneratedImpostor";

        [Serializable]
        public class Response
        {
            public string mode;
            public string shaderName;
            public string vertexHlsl;
            public string fragmentHlsl;
            public string tag;
            public string sdfTextureName;
            public string materialKeyPropertyName;
            public string boundsMinPropertyName;
            public string boundsMaxPropertyName;
            public string sdfRangePropertyName;
            public string sdfSizePropertyName;
            public int sdfSize;
            public string sdfBytes;
            public uint[] materialKey;
            public float[] boundsMin;
            public float[] boundsMax;
            public float sdfRange;
            public string stepsPropertyName;
            public string colorVolumePropertyName;
            public string hasColorPropertyName;
            public int defaultSteps;
            public string ownerLicense;
            public string ownerVrcUserId;
        }

        public static void Install(Response r, IList<Renderer> renderers, Transform avatarRoot = null)
        {
            if (r == null) throw new ArgumentNullException(nameof(r));
            if (r.mode != "impostor") throw new Exception("response is not an impostor response");

            string folder = GeneratedRoot + "/" + (string.IsNullOrEmpty(r.tag) ? "avatar" : r.tag);
            EnsureFolder(folder);

            // 1. Write + import the shader.
            string shaderPath = folder + "/impostor.shader";
            File.WriteAllText(shaderPath, WrapShader(r));
            AssetDatabase.ImportAsset(shaderPath, ImportAssetOptions.ForceSynchronousImport);
            var sh = AssetDatabase.LoadAssetAtPath<Shader>(shaderPath);
            if (sh == null) throw new Exception("impostor shader failed to import");
            var impMsgs = UnityEditor.ShaderUtil.GetShaderMessages(sh);
            int errCount = 0;
            if (impMsgs != null) foreach (var m in impMsgs) {
                if (m.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error) {
                    errCount++; Debug.LogError("[AvatarGuard] impostor shader ERR line " + m.line + ": " + m.message);
                } else Debug.LogWarning("[AvatarGuard] impostor shader warn line " + m.line + ": " + m.message);
            }
            if (errCount > 0) throw new Exception("impostor shader has " + errCount + " compile errors (see earlier log lines)");

            // 2. Decode + decrypt-ready SDF bytes (encryption is already applied server-side;
            //    the shader does the XOR undo at sample time using the material key).
            byte[] sdf = Convert.FromBase64String(r.sdfBytes);
            int N = r.sdfSize;
            if (sdf.Length != N * N * N) throw new Exception("sdf length mismatch: got " + sdf.Length + " expected " + (N*N*N));

            var tex = new Texture3D(N, N, N, GraphicsFormat.R8_UNorm, TextureCreationFlags.None);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            tex.SetPixelData(sdf, 0);
            tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
            string texPath = folder + "/sdf.asset";
            AssetDatabase.CreateAsset(tex, texPath);

            // 3. Build a skinned CAGE mesh covering the baked region. Each vertex is weighted
            //    to the nearest bones of the host SkinnedMeshRenderer (if any), so Unity's GPU
            //    skinning deforms the cage with the avatar's pose. The fragment shader uses the
            //    cage vertices' UV1 (bind-pose world coord) to raymarch the bind-pose SDF.
            SkinnedMeshRenderer templateSmr = null;
            if (renderers != null)
            {
                foreach (var rr in renderers) { if (rr is SkinnedMeshRenderer _s) { templateSmr = _s; break; } }
            }
            Transform[] bones = templateSmr != null ? templateSmr.bones : null;
            Matrix4x4[] bindposes = (templateSmr != null && templateSmr.sharedMesh != null) ? templateSmr.sharedMesh.bindposes : null;
            Transform rootBone = templateSmr != null ? templateSmr.rootBone : null;
            Mesh mesh;
            // Default: STATIC cube MeshRenderer parented under the avatar root → root-follow
            // animation (whole-body translate/rotate with the avatar). Opt in to the research-grade
            // cage-skinning path by setting AG_IMPOSTOR_CAGE=1; it currently has per-pixel interp
            // artifacts and is kept only for continued R&D on per-bone deformation.
            bool _tempForceStaticCube = System.Environment.GetEnvironmentVariable("AG_IMPOSTOR_CAGE") != "1";
            if (!_tempForceStaticCube && bones != null && bones.Length > 0 && bindposes != null && bindposes.Length > 0)
            {
                mesh = CageBuilder.BuildCage(bones, bindposes,
                    new Vector3(r.boundsMin[0], r.boundsMin[1], r.boundsMin[2]),
                    new Vector3(r.boundsMax[0], r.boundsMax[1], r.boundsMax[2]),
                    rootBone);
            }
            else
            {
                mesh = CageBuilder.BuildStaticBoundsCube(
                    new Vector3(r.boundsMin[0], r.boundsMin[1], r.boundsMin[2]),
                    new Vector3(r.boundsMax[0], r.boundsMax[1], r.boundsMax[2]));
            }
            if (_tempForceStaticCube) Debug.Log("[AvatarGuard] TEMP static cube forced via AG_IMPOSTOR_STATIC=1");
            string meshPath = folder + "/cage.asset";
            AssetDatabase.CreateAsset(mesh, meshPath);

            // 4. Material + property bindings.
            var mat = new Material(sh);
            mat.SetTexture(r.sdfTextureName, tex);
            mat.SetVector(r.materialKeyPropertyName, new Vector4(
                BitConverter.Int32BitsToSingle((int)r.materialKey[0]),
                BitConverter.Int32BitsToSingle((int)r.materialKey[1]),
                BitConverter.Int32BitsToSingle((int)r.materialKey[2]),
                BitConverter.Int32BitsToSingle((int)r.materialKey[3])));
            mat.SetVector(r.boundsMinPropertyName, new Vector4(r.boundsMin[0], r.boundsMin[1], r.boundsMin[2], 0));
            mat.SetVector(r.boundsMaxPropertyName, new Vector4(r.boundsMax[0], r.boundsMax[1], r.boundsMax[2], 0));
            mat.SetFloat(r.sdfRangePropertyName, r.sdfRange);
            mat.SetFloat(r.sdfSizePropertyName, r.sdfSize);
            // Raymarch step budget: Quest-tier avatars should ship with 16-24; PC can afford 48-64.
            int steps = r.defaultSteps > 0 ? r.defaultSteps : 48;
            if (!string.IsNullOrEmpty(r.stepsPropertyName)) mat.SetFloat(r.stepsPropertyName, steps);
            if (!string.IsNullOrEmpty(r.hasColorPropertyName)) mat.SetFloat(r.hasColorPropertyName, 0f);

            // --- Client-side color volume baking (uses the project-side textures the backend
            //     never saw). Pick the BIGGEST SkinnedMeshRenderer (usually the body) so the
            //     color volume matches what we baked the SDF from; the baker transforms the
            //     chosen mesh's vertices into the same world-space as the SDF bounds.
            Mesh colorSrcMesh = null; Material[] colorSrcMats = null; Matrix4x4 colorSrcL2W = Matrix4x4.identity;
            if (renderers != null)
            {
                int bestVerts = 0;
                foreach (var rr in renderers)
                {
                    if (rr == null) continue;
                    Mesh mm = null; Matrix4x4 l2w = rr.transform.localToWorldMatrix;
                    if (rr is SkinnedMeshRenderer _smr2) mm = _smr2.sharedMesh;
                    else { var mf2 = rr.GetComponent<MeshFilter>(); if (mf2 != null) mm = mf2.sharedMesh; }
                    if (mm != null && mm.vertexCount > bestVerts) {
                        bestVerts = mm.vertexCount; colorSrcMesh = mm; colorSrcMats = rr.sharedMaterials; colorSrcL2W = l2w;
                    }
                }
            }
            if (colorSrcMesh != null && !string.IsNullOrEmpty(r.colorVolumePropertyName))
            {
                try
                {
                    var colorVol = ColorVolumeBaker.Bake(colorSrcMesh, colorSrcMats, r.sdfSize,
                        new Vector3(r.boundsMin[0], r.boundsMin[1], r.boundsMin[2]),
                        new Vector3(r.boundsMax[0], r.boundsMax[1], r.boundsMax[2]),
                        neighborhoodRadiusVoxels: 3f,
                        localToWorld: colorSrcL2W);
                    string colorPath = folder + "/color.asset";
                    AssetDatabase.CreateAsset(colorVol, colorPath);
                    mat.SetTexture(r.colorVolumePropertyName, colorVol);
                    mat.SetFloat(r.hasColorPropertyName, 1f);
                    Debug.Log("[AvatarGuard] Color volume baked from " + colorSrcMesh.name + " (" + colorSrcMesh.vertexCount + " verts)");
                }
                catch (Exception ce)
                {
                    Debug.LogWarning("[AvatarGuard] Color volume bake failed: " + ce.Message + "\n" + ce.StackTrace);
                }
            }
            string matPath = folder + "/impostor.mat";
            AssetDatabase.CreateAsset(mat, matPath);

            // 5. Hybrid install: KEEP the SkinnedMeshRenderer alive (invisible) so the humanoid
            //    animator, PhysBones, and face/eye tracking keep driving bones. Spawn a sibling
            //    GameObject carrying the impostor cube + raymarch material. Parent it to the
            //    avatar root (item 5 approximation: root-bone follow — the avatar's whole
            //    position/rotation translates the impostor, but per-bone deformation is not
            //    reconstructed per-pixel; that remains a research-grade problem and is left to
            //    item 5b below).
            Transform rootXform = avatarRoot;
            if (rootXform == null && renderers != null)
            {
                foreach (var rr in renderers) { if (rr != null) { rootXform = rr.transform.root; break; } }
            }
            if (rootXform != null)
            {
                // Clear any previous impostor child from a prior protect pass.
                var existing = rootXform.Find("AvatarGuard_Impostor");
                if (existing != null) UnityEngine.Object.DestroyImmediate(existing.gameObject);
                var impostorGO = new GameObject("AvatarGuard_Impostor");
                impostorGO.transform.SetParent(rootXform, worldPositionStays: false);
                impostorGO.transform.localPosition = Vector3.zero;
                impostorGO.transform.localRotation = Quaternion.identity;
                impostorGO.transform.localScale = Vector3.one;
                Renderer mr;
                if (!_tempForceStaticCube && bones != null && bones.Length > 0 && bindposes != null && bindposes.Length > 0)
                {
                    // Cage path: SkinnedMeshRenderer so Unity GPU-skins the cage with the avatar
                    // bones each frame → impostor DEFORMS per-bone, not just root-follow.
                    var smr = impostorGO.AddComponent<SkinnedMeshRenderer>();
                    smr.sharedMesh = mesh;
                    smr.bones = bones;
                    smr.rootBone = rootBone != null ? rootBone : bones[0];
                    smr.sharedMaterial = mat;
                    smr.updateWhenOffscreen = true;
                    smr.quality = SkinQuality.Bone4;
                    mr = smr;
                }
                else
                {
                    var mf = impostorGO.AddComponent<MeshFilter>();
                    var mrNS = impostorGO.AddComponent<MeshRenderer>();
                    mf.sharedMesh = mesh;
                    mrNS.sharedMaterial = mat;
                    mr = mrNS;
                }
                mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                mr.receiveShadows = false;
                // Hide originals with a shader that writes NOTHING: ColorMask 0 plus `discard`.
                // The SMR stays alive so humanoid animator, PhysBones and face/eye tracking keep
                // driving bones, but no pixel from the original mesh ever hits the framebuffer
                // (no texture leak, no outline, no transparency ghost). Written as multi-line so
                // `#pragma` directives land at the start of their own lines, which ShaderLab
                // requires — single-line writes silently produce an error-shader fallback.
                string invisibleShaderPath = folder + "/Invisible.shader";
                string invisibleSrc =
                    "Shader \"Hidden/AvatarGuard/Invisible_" + r.tag + "\" {\n" +
                    "  SubShader {\n" +
                    "    Tags { \"Queue\"=\"Geometry-500\" \"RenderType\"=\"Transparent\" \"IgnoreProjector\"=\"True\" }\n" +
                    "    Pass {\n" +
                    "      ZWrite Off ColorMask 0 Cull Off\n" +
                    "      CGPROGRAM\n" +
                    "      #pragma vertex AG_InvVert\n" +
                    "      #pragma fragment AG_InvFrag\n" +
                    "      #include \"UnityCG.cginc\"\n" +
                    "      struct AG_InvIn  { float4 pos : POSITION; };\n" +
                    "      struct AG_InvOut { float4 pos : SV_POSITION; };\n" +
                    "      AG_InvOut AG_InvVert(AG_InvIn i) { AG_InvOut o; o.pos = UnityObjectToClipPos(i.pos); return o; }\n" +
                    "      fixed4 AG_InvFrag(AG_InvOut i) : SV_Target { discard; return fixed4(0,0,0,0); }\n" +
                    "      ENDCG\n" +
                    "    }\n" +
                    "  }\n" +
                    "}\n";
                File.WriteAllText(invisibleShaderPath, invisibleSrc);
                AssetDatabase.ImportAsset(invisibleShaderPath, ImportAssetOptions.ForceSynchronousImport);
                var invisibleShader = AssetDatabase.LoadAssetAtPath<Shader>(invisibleShaderPath);
                if (invisibleShader == null) throw new Exception("Invisible stub shader failed to import");
                var invMsgs = UnityEditor.ShaderUtil.GetShaderMessages(invisibleShader);
                if (invMsgs != null && invMsgs.Length > 0)
                    foreach (var m in invMsgs) Debug.LogWarning("[AvatarGuard] invisible shader msg: " + m.severity + " " + m.message + " @" + m.line);
                var invisibleMat = new Material(invisibleShader);
                string invisiblePath = folder + "/invisible.mat";
                AssetDatabase.DeleteAsset(invisiblePath);
                AssetDatabase.CreateAsset(invisibleMat, invisiblePath);
                foreach (var old in renderers)
                {
                    if (old == null) continue;
                    var slots = old.sharedMaterials;
                    for (int i = 0; i < slots.Length; i++) slots[i] = invisibleMat;
                    old.sharedMaterials = slots;
                    old.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    old.receiveShadows = false;
                    EditorUtility.SetDirty(old);
                }
            }
            else if (renderers != null && renderers.Count > 0)
            {
                // Fallback if we could not resolve a root: replace the first renderer in-place.
                var host = renderers[0]!.gameObject;
                foreach (var old in renderers) if (old != null) old.enabled = false;
                var mf = host.GetComponent<MeshFilter>(); if (mf == null) mf = host.AddComponent<MeshFilter>();
                var mr = host.GetComponent<MeshRenderer>(); if (mr == null) mr = host.AddComponent<MeshRenderer>();
                var smr = host.GetComponent<SkinnedMeshRenderer>(); if (smr != null) smr.enabled = false;
                mf.sharedMesh = mesh;
                mr.sharedMaterial = mat;
                mr.enabled = true;
                EditorUtility.SetDirty(host);
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            if (!string.IsNullOrEmpty(r.ownerLicense))
                OwnerLicense.Save(folder, r.ownerLicense, r.ownerVrcUserId);

            Debug.Log("[AvatarGuard] Impostor installed at " + folder
                + " | SDF " + N + "^3 (" + (sdf.Length/1024) + " KB)"
                + " | shader " + r.shaderName);
        }

        private static string WrapShader(Response r)
        {
            return $@"Shader ""{r.shaderName}"" {{
    Properties {{
        [NoScaleOffset] {r.sdfTextureName} (""SDF Volume"", 3D) = """" {{}}
        [NoScaleOffset] {r.colorVolumePropertyName} (""Color Volume"", 3D) = """" {{}}
        {r.materialKeyPropertyName} (""Material Key"", Vector) = (0,0,0,0)
        {r.boundsMinPropertyName} (""Bounds Min"", Vector) = (-1,-1,-1,0)
        {r.boundsMaxPropertyName} (""Bounds Max"", Vector) = ( 1, 1, 1,0)
        {r.sdfRangePropertyName} (""SDF Range"", Float) = 1
        {r.sdfSizePropertyName} (""SDF Size"", Float) = {r.sdfSize}
        {r.stepsPropertyName} (""Raymarch Steps"", Float) = 48
        {r.hasColorPropertyName} (""Has Color"", Float) = 0
    }}
    SubShader {{
        Tags {{ ""RenderType""=""Opaque"" ""Queue""=""Geometry"" }}
        Pass {{
            ZWrite On Cull Front
            CGPROGRAM
            #pragma vertex AG_{r.tag}_vert
            #pragma fragment AG_{r.tag}_frag
            #pragma target 3.5
            #include ""UnityCG.cginc""
{r.vertexHlsl}
{r.fragmentHlsl}
            ENDCG
        }}
    }}
}}
";
        }

        [System.Obsolete("Use CageBuilder.BuildStaticBoundsCube")]
        private static Mesh BuildBoundsCube(float[] mn, float[] mx)
        {
            var mesh = new Mesh { name = "AG_ImpostorBounds" };
            var v = new Vector3[]
            {
                new Vector3(mn[0], mn[1], mn[2]), new Vector3(mx[0], mn[1], mn[2]),
                new Vector3(mx[0], mx[1], mn[2]), new Vector3(mn[0], mx[1], mn[2]),
                new Vector3(mn[0], mn[1], mx[2]), new Vector3(mx[0], mn[1], mx[2]),
                new Vector3(mx[0], mx[1], mx[2]), new Vector3(mn[0], mx[1], mx[2]),
            };
            // Flip winding (Cull Front) so we draw the back faces of the cube — the
            // fragment shader still runs for every pixel the cube covers, and the
            // camera being INSIDE the cube still produces a correct ray-start.
            var t = new int[]
            {
                0,1,2, 0,2,3,  5,4,7, 5,7,6,
                4,0,3, 4,3,7,  1,5,6, 1,6,2,
                3,2,6, 3,6,7,  4,5,1, 4,1,0,
            };
            mesh.vertices = v; mesh.triangles = t; mesh.RecalculateBounds();
            return mesh;
        }

        private static void EnsureFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path)) return;
            var parts = path.Split('/');
            string cur = parts[0];
            for (int i = 1; i < parts.Length; i++)
            {
                string next = cur + "/" + parts[i];
                if (!AssetDatabase.IsValidFolder(next)) AssetDatabase.CreateFolder(cur, parts[i]);
                cur = next;
            }
        }
    }
}
