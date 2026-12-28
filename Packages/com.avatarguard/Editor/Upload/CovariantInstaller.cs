using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace AvatarGuard.Editor.Upload
{
    /// <summary>
    /// Productized skinning-covariant install path (GPU-verified, mirror-safe),
    /// universal across shaders so protection is genuinely one-click:
    ///
    ///   lilToon         -> official LIL_CUSTOM_VERTEX_OS hook (render-proven).
    ///   any other shader with editable source (Poiyomi locked, custom) -> covariant
    ///                      SURGERY (ShaderInject): find POSITION+NORMAL+TANGENT in the
    ///                      vertex struct, inject AG_<tag>_Reconstruct, fix include paths.
    ///   source-less (built-in Standard, VRChat/Mobile/*) -> cannot inject; that
    ///                      renderer is LEFT UNPROTECTED but visually correct (never
    ///                      shipped scrambled-and-broken).
    ///
    /// SAFETY RULE: a mesh is scrambled only if EVERY one of its materials can be
    /// reconstructed. A mesh with one un-injectable material is left intact, so the
    /// avatar never ships a scrambled mesh the shader can't rebuild.
    ///
    /// For each protected renderer: pick a per-mesh object-space amplitude from the
    /// renderer's lossy scale (consistent few-cm WORLD scramble on every mesh incl.
    /// 100x-scale clothing), scramble the mesh along each vertex's tangent frame,
    /// assign a COPY of each material (creator properties/textures preserved) with
    /// the covariant-injected shader. Driven by /protect { seed32, targetWorldAmp }.
    ///
    /// Render-validated end-to-end by AGCovariantProof (0.00 pixel diff, main+mirror).
    /// </summary>
    public static class CovariantInstaller
    {
        public static string GeneratedRoot = "Assets/AvatarGuard/Generated/Covariant";
        private static readonly string LilPkgShader = "Packages/jp.lilxyzw.liltoon/Shader";

        // Phased reconstruction (RenderDoc single/multi-frame hardening): verts
        // outside the active phase render a sub-perceptual, per-mesh-scaled offset,
        // so a geometry capture can't yield the exact mesh. Static (phase uniform
        // defaults to 0) — needs no material property or animator. PhaseWorldOffset
        // is the max WORLD displacement (<0.5mm, sub-pixel at any distance).
        public const uint PhaseCount = 4;
        public const float PhaseWorldOffset = 0.0004f;

        /// <summary>#3 — when true, the per-vertex offsets are decoded from an encrypted
        /// key texture by a per-avatar, MBA-obfuscated keystream (CovariantKeyTable)
        /// instead of a readable in-shader formula, so an offline reverse means dumping
        /// the texture + reversing the keystream per avatar. Surgery-path shaders only
        /// (lilToon-hook meshes keep the formula). GPU-validate before enabling for real
        /// uploads. Phasing is off in this mode (the key-table is the hardening).</summary>
        public static bool UseKeyTable = false;
        private const int KEY_WIDTH = 2048;

        public sealed class Installed
        {
            public SkinnedMeshRenderer Renderer;
            public int ScrambledVerts;
            public double Amp;
            public string Strategy;      // "covariant" | "skipped:<reason>"
            public Mesh Mesh;            // the generated, scrambled copy now on the renderer
            public int WatermarkedVerts; // marked-vertex count, 0 if no watermark issued
        }

        /// <summary>Install covariant protection on the given skinned renderers,
        /// universal across shaders. Legacy alias kept for callers.</summary>
        public static List<Installed> InstallLilToon(
            IList<SkinnedMeshRenderer> renderers, uint seed32, float targetWorldAmp,
            string baseTag, List<string> generatedAssetPaths)
            => Install(renderers, seed32, targetWorldAmp, baseTag, generatedAssetPaths);

        /// <summary>
        /// Everything the renderers end up pointing at is a NEW ASSET ON DISK; the
        /// creator's meshes and materials are never modified. Both halves matter:
        /// an upload builds from a saved prefab, which drops references to meshes and
        /// materials that exist only in memory (that shipped an avatar with no meshes
        /// at all), and edits to an FBX-imported mesh are lost on its next reimport.
        /// Every asset written is added to generatedAssetPaths.
        /// </summary>
        public static List<Installed> Install(
            IList<SkinnedMeshRenderer> renderers, uint seed32, float targetWorldAmp,
            string baseTag, List<string> generatedAssetPaths,
            byte[] watermarkSalt = null, byte[] watermarkPayloadBits = null)
        {
            EnsureFolder(GeneratedRoot);
            bool doWatermark = watermarkSalt != null && watermarkSalt.Length > 0
                && watermarkPayloadBits != null && watermarkPayloadBits.Length > 0;
            // Cache injected shaders by (creator shader name | amplitude): meshes of
            // the same scale using the same creator shader share one injected shader.
            var shaderCache = new Dictionary<string, Shader>();
            // Renderers sharing a mesh share its protected copy: scrambling it once per
            // renderer would stack offsets that the shader only removes once.
            var meshCache = new Dictionary<(Mesh, long), Installed>();
            // Key-table materials can't be shared across meshes of different vertex
            // counts (each binds its own count-sized key texture), so count is in the key.
            var matCache = new Dictionary<(Material, Shader, int), Material>();
            var tagOfShader = new Dictionary<Shader, string>();
            var keyTexByCount = new Dictionary<int, Texture2D>();
            string prefix = GeneratedRoot + "/AGCov_" + SanitizeTag(baseTag);
            var results = new List<Installed>();

            foreach (var smr in renderers)
            {
                var rec = new Installed { Renderer = smr };
                results.Add(rec);
                if (smr == null || smr.sharedMesh == null) { rec.Strategy = "skipped:no-mesh"; continue; }

                // Start from the creator's own mesh and materials, so protecting an
                // avatar again replaces the old protection instead of stacking on it.
                var srcMesh = SourceOf(smr.sharedMesh);
                var mats = smr.sharedMaterials;
                bool lostSource = srcMesh == null;
                for (int i = 0; i < mats.Length; i++)
                {
                    if (mats[i] == null) continue;
                    mats[i] = SourceOf(mats[i]);
                    if (mats[i] == null) lostSource = true;
                }
                if (lostSource)
                {
                    rec.Strategy = "skipped:original-missing";
                    Debug.LogWarning($"[AvatarGuard] covariant: '{smr.name}' keeps its earlier protection — its original mesh or material can't be found, so it can't be protected again.");
                    continue;
                }

                var ls = smr.transform.lossyScale;
                double lossyMax = Mathf.Max(Mathf.Abs(ls.x), Mathf.Max(Mathf.Abs(ls.y), Mathf.Abs(ls.z)));
                double amp = CovariantScramble.AmpForScale(targetWorldAmp, lossyMax);
                double phaseOffset = CovariantScramble.AmpForScale(PhaseWorldOffset, lossyMax);
                rec.Amp = amp;
                long ampKey = (long)System.Math.Round(amp * 1e7);

                // When the renderer casts shadows, the injected shader needs its own
                // mesh-rebuilding ShadowCaster: a shader with none borrows one via Fallback
                // (VRChat/Mobile/Toon Lit does) that would draw the scrambled mesh into
                // shadows and the depth texture.
                bool castsShadow = smr.shadowCastingMode != UnityEngine.Rendering.ShadowCastingMode.Off;

                // Build the injected shader for EVERY material FIRST (no scramble yet).
                var injectedFor = new Shader[mats.Length];
                bool anyMat = false, allInjectable = true;
                for (int i = 0; i < mats.Length; i++)
                {
                    if (mats[i] == null || mats[i].shader == null) continue;
                    anyMat = true;
                    string key = mats[i].shader.name + "|" + ampKey + "|" + castsShadow;
                    if (!shaderCache.TryGetValue(key, out var injected))
                    {
                        string tag = SanitizeTag(baseTag + "_s" + shaderCache.Count);
                        injected = BuildInjectedForShader(mats[i].shader, tag, seed32, amp, phaseOffset, castsShadow, generatedAssetPaths);
                        shaderCache[key] = injected;
                        if (injected != null) tagOfShader[injected] = tag;
                    }
                    injectedFor[i] = injected;
                    if (injected == null) allInjectable = false;
                }

                if (!anyMat) { rec.Strategy = "skipped:no-material"; continue; }
                if (!allInjectable)
                {
                    rec.Strategy = "skipped:shader-not-injectable";
                    Debug.LogWarning($"[AvatarGuard] covariant: '{smr.name}' left UNPROTECTED (visually correct) — a material's shader has no editable source or couldn't be injected. lilToon / Poiyomi / source shaders are supported.");
                    continue;
                }

                // Safe to scramble: every material will reconstruct.
                // Key-table mode bakes a plain scramble (no phasing term — the shader's
                // decode has none), so reconstruction stays exact.
                double bakePhase = UseKeyTable ? 0 : phaseOffset;
                if (!meshCache.TryGetValue((srcMesh, ampKey), out var built))
                {
                    built = BuildProtectedMesh(srcMesh, seed32, amp, bakePhase, lossyMax,
                        doWatermark ? watermarkSalt : null, watermarkPayloadBits,
                        $"{prefix}_mesh{meshCache.Count}.asset", generatedAssetPaths);
                    meshCache[(srcMesh, ampKey)] = built;
                }
                if (built.Mesh == null) { rec.Strategy = "skipped:unreadable-mesh"; continue; }
                rec.Mesh = built.Mesh; rec.ScrambledVerts = built.ScrambledVerts; rec.WatermarkedVerts = built.WatermarkedVerts;
                int vcount = built.Mesh.vertexCount;

                for (int i = 0; i < mats.Length; i++)
                {
                    if (injectedFor[i] == null) continue;
                    int matKeyCount = UseKeyTable ? vcount : 0;
                    if (!matCache.TryGetValue((mats[i], injectedFor[i], matKeyCount), out var copy))
                    {
                        copy = SaveGenerated(new Material(mats[i]) { shader = injectedFor[i] }, mats[i],
                            $"{prefix}_mat{matCache.Count}.mat", generatedAssetPaths);
                        if (UseKeyTable && tagOfShader.TryGetValue(injectedFor[i], out var ktag))
                        {
                            if (!keyTexByCount.TryGetValue(vcount, out var ktex))
                            {
                                ktex = CreateKeyTexture(seed32, vcount, $"{prefix}_key{keyTexByCount.Count}.asset", generatedAssetPaths);
                                keyTexByCount[vcount] = ktex;
                            }
                            copy.SetTexture("AG_" + ktag + "_Key", ktex);
                            EditorUtility.SetDirty(copy);
                        }
                        matCache[(mats[i], injectedFor[i], matKeyCount)] = copy;
                    }
                    mats[i] = copy;
                }

                smr.sharedMesh = built.Mesh;
                smr.sharedMaterials = mats;
                smr.updateWhenOffscreen = true;
                smr.forceMatrixRecalculationPerRender = true;
                EditorUtility.SetDirty(smr);
                // Without this a scene save drops the change on prefab instances.
                if (PrefabUtility.IsPartOfPrefabInstance(smr)) PrefabUtility.RecordPrefabInstancePropertyModifications(smr);
                rec.Strategy = "covariant";
            }
            AssetDatabase.SaveAssets();
            return results;
        }

        /// <summary>Watermark + scramble a COPY of the mesh and save it as an asset.
        /// Result.Mesh stays null when the mesh can't be read. The watermark goes into
        /// the bind positions and UV0 first: reconstruction restores the marked
        /// positions, and UVs are skinning-invariant, so a rip stays attributable.</summary>
        private static Installed BuildProtectedMesh(Mesh src, uint seed32, double amp, double phaseOffset, double lossyMax,
            byte[] watermarkSalt, byte[] watermarkPayloadBits, string path, List<string> generated)
        {
            var res = new Installed();
            if (!src.isReadable) return res;
            var copy = UnityEngine.Object.Instantiate(src);
            if (watermarkSalt != null)
                res.WatermarkedVerts = WatermarkMeshInPlace(copy, watermarkSalt, watermarkPayloadBits, lossyMax);
            res.ScrambledVerts = ScrambleMeshInPlace(copy, seed32, amp, out _, phaseOffset);
            if (res.ScrambledVerts < 0) { UnityEngine.Object.DestroyImmediate(copy); return res; }
            res.Mesh = SaveGenerated(copy, src, path, generated);
            return res;
        }

        private const string SourceTag = "agsrc:";

        /// <summary>Save a generated object as an asset and note, in its import
        /// settings, which creator asset it came from (see <see cref="SourceOf{T}"/>).</summary>
        private static T SaveGenerated<T>(T obj, UnityEngine.Object source, string path, List<string> generated) where T : UnityEngine.Object
        {
            AssetDatabase.CreateAsset(obj, path);
            generated.Add(path);
            if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(source, out string guid, out long id))
            {
                var importer = AssetImporter.GetAtPath(path);
                importer.userData = SourceTag + guid + ":" + id;
                importer.SaveAndReimport();
            }
            return AssetDatabase.LoadAssetAtPath<T>(path);
        }

        /// <summary>Create + save the encrypted key texture for a mesh's vertex count
        /// (#3). R32G32_UInt, point-sampled; the texel at the vertex id holds the
        /// encrypted (h0,h1) the decode shader XOR-decrypts (see CovariantKeyTable). The
        /// shader reads it with .Load(int3(vid % KEY_WIDTH, vid / KEY_WIDTH, 0)).</summary>
        private static Texture2D CreateKeyTexture(uint seed32, int count, string path, List<string> generated)
        {
            uint[] data = CovariantKeyTable.Encode(seed32, count); // count*2 uints (RG per vertex)
            int w = KEY_WIDTH, h = Mathf.Max(1, (count + w - 1) / w);
            // RGFloat (8 bytes/texel = 2 uints) holds the raw encrypted bits; the shader
            // reads them with asuint(.Load(...)). Integer texture formats aren't reliably
            // creatable as a Texture2D here, but RGFloat is, and .Load preserves the bits.
            var tex = new Texture2D(w, h, TextureFormat.RGFloat, false, true)
            { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, name = "AGKey" };
            var buf = new uint[w * h * 2];
            Array.Copy(data, buf, data.Length); // vertices beyond count stay 0 (never sampled)
            tex.SetPixelData(buf, 0);
            tex.Apply(false, false);
            AssetDatabase.CreateAsset(tex, path);
            generated.Add(path);
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        /// <summary>The creator's original behind one of our generated assets. Returns
        /// the object itself when it isn't ours, null when it is but the original is
        /// gone.</summary>
        public static T SourceOf<T>(T obj) where T : UnityEngine.Object
        {
            string path = AssetDatabase.GetAssetPath(obj);
            if (string.IsNullOrEmpty(path) || !path.StartsWith(GeneratedRoot + "/", StringComparison.Ordinal)) return obj;
            var importer = AssetImporter.GetAtPath(path);
            if (importer == null || importer.userData == null || !importer.userData.StartsWith(SourceTag, StringComparison.Ordinal)) return null;
            var parts = importer.userData.Substring(SourceTag.Length).Split(':');
            if (parts.Length != 2 || !long.TryParse(parts[1], out long id)) return null;
            foreach (var o in AssetDatabase.LoadAllAssetsAtPath(AssetDatabase.GUIDToAssetPath(parts[0])))
                if (o is T t && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(o, out _, out long oid) && oid == id) return t;
            return null;
        }

        /// <summary>Pick the injection strategy for a creator shader and build the
        /// covariant-injected shader. Returns null when the shader can't be injected
        /// (source-less built-in, or surgery can't find the vertex struct).</summary>
        /// <summary>Phasing-only harden for a tag (seed split omitted: safe, needs no
        /// material property; the phase uniform defaults to 0 = static phase 0).</summary>
        public static CovariantScramble.Harden PhasingHarden(string tag, double phaseOffset)
            => new CovariantScramble.Harden
            {
                SeedKeyProp = "", SeedMask = 0,
                PhaseCount = PhaseCount, PhaseOffset = phaseOffset,
                PhaseProp = "_AG_" + tag + "_Ph",
            };

        public static Shader BuildInjectedForShader(Shader creatorShader, string tag, uint seed32, double amp, double phaseOffset, bool castsShadow, List<string> generated)
        {
            string lname = creatorShader.name.ToLowerInvariant();
            // "liltoon" covers stock lilToon AND our own injected name
            // ("AvatarGuard/lilToon Protected/...") so a re-protect routes correctly.
            // lilToon's standalone material shader has its own ShadowCaster pass, so it
            // needs no injected one.
            if (lname.Contains("liltoon"))
                return BuildInjectedLilToon(tag, seed32, amp, phaseOffset, generated);

            // Surgery on the shader's own source.
            string path = AssetDatabase.GetAssetPath(creatorShader);
            if (string.IsNullOrEmpty(path) || !path.EndsWith(".shader", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            {
                Debug.LogWarning($"[AvatarGuard] covariant: shader '{creatorShader.name}' has no editable .shader source (built-in?). Cannot inject.");
                return null;
            }
            string src;
            try { src = File.ReadAllText(path); } catch { return null; }

            // #3 key-table: replace the readable reconstruction formula with the encrypted
            // texture decode + a property to bind the per-mesh key texture.
            string vmOverride = null, extraProperty = null;
            if (UseKeyTable)
            {
                vmOverride = CovariantKeyTable.EmitDecodeHlsl(tag, seed32, amp, KEY_WIDTH, new CovariantMba(seed32.ToString() + ":" + tag));
                extraProperty = "[NoScaleOffset] AG_" + tag + "_Key (\"AG Key\", 2D) = \"black\" {}";
            }
            var res = ShaderProtect.ProtectCovariant(creatorShader.name, src, tag, seed32, amp, PhasingHarden(tag, phaseOffset), castsShadow, vmOverride, extraProperty);
            if (!res.Ok)
            {
                Debug.LogWarning($"[AvatarGuard] covariant: could not inject into '{creatorShader.name}' ({res.Strategy}): {res.Error}. (vertex struct may live in an #include — flattening TODO.)");
                return null;
            }

            string newName = $"AvatarGuard/Covariant/{tag}";
            string injectedSource = RenameShader(res.Source, newName);
            string origDir = (Path.GetDirectoryName(path) ?? "").Replace("\\", "/");
            injectedSource = RewriteIncludes(injectedSource, origDir);

            string outPath = GeneratedRoot + "/AGCovSurg_" + tag + ".shader";
            File.WriteAllText(outPath, injectedSource); generated.Add(outPath); AssetDatabase.ImportAsset(outPath);
            AssetDatabase.Refresh();
            var sh = Shader.Find(newName);
            if (sh == null) Debug.LogWarning($"[AvatarGuard] covariant: injected shader '{newName}' failed to compile (from '{creatorShader.name}').");
            return sh;
        }

        /// <summary>Embed the QIM watermark into bind positions (3 bits/vertex) and
        /// UV0 (2 bits/vertex, skinning-invariant) in place. Returns the mesh vertex
        /// count on success, -1 if unreadable. Must run BEFORE scrambling.
        /// lossyScaleMax is required: the lattice step is an object-space length, so a
        /// fixed step moved vertices of 100x-scale clothing by over 1 cm in the world
        /// and visibly tore the mesh.</summary>
        public static int WatermarkMeshInPlace(Mesh mesh, byte[] salt, byte[] payloadBits, double lossyScaleMax)
        {
            if (!mesh.isReadable) return -1;
            var verts = mesh.vertices;
            int n = verts.Length;
            if (n == 0) return -1;
            var pos = new float[n * 3];
            for (int i = 0; i < n; i++) { pos[i * 3] = verts[i].x; pos[i * 3 + 1] = verts[i].y; pos[i * 3 + 2] = verts[i].z; }

            var uvList = new List<Vector2>();
            mesh.GetUVs(0, uvList);
            float[] uv = null;
            if (uvList.Count == n)
            {
                uv = new float[n * 2];
                for (int i = 0; i < n; i++) { uv[i * 2] = uvList[i].x; uv[i * 2 + 1] = uvList[i].y; }
            }

            CovariantWatermark.ApplyWatermark(pos, uv, n, payloadBits, salt,
                CovariantScramble.AmpForScale(CovariantWatermark.POS_Q, lossyScaleMax));

            // Vertices that share a point (UV seams, hard edges) must move together or
            // the seam opens, so each group takes the position of its first marked member.
            // Detection accepts either lattice coset, so this doesn't weaken the mark.
            var lead = new Dictionary<Vector3, int>(n);
            var marked = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                marked[i] = new Vector3(pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2]);
                if (!lead.TryGetValue(verts[i], out int g) || (marked[g].Equals(verts[g]) && !marked[i].Equals(verts[i]))) lead[verts[i]] = i;
            }
            for (int i = 0; i < n; i++) verts[i] = marked[lead[verts[i]]];
            mesh.vertices = verts;
            if (uv != null)
            {
                var uo = new Vector2[n];
                for (int i = 0; i < n; i++) uo[i] = new Vector2(uv[i * 2], uv[i * 2 + 1]);
                mesh.uv = uo;
            }
            return n;
        }

        /// <summary>Scramble one mesh in place along its tangent frame via the shared
        /// pure scrambler. -1 if unreadable / no normals. Fills savedVerts. Pass the
        /// shader's phaseOffset so seams can be kept closed (0 = shader has no phasing).</summary>
        public static int ScrambleMeshInPlace(Mesh mesh, uint seed32, double amp, out Vector3[] savedVerts, double phaseOffset = 0)
        {
            savedVerts = null;
            if (!mesh.isReadable) return -1;
            var verts = mesh.vertices;
            var norms = mesh.normals;
            var tans = mesh.tangents;
            if (tans == null || tans.Length != verts.Length) { mesh.RecalculateTangents(); tans = mesh.tangents; }
            if (norms == null || norms.Length != verts.Length) return -1;

            int n = verts.Length;
            savedVerts = (Vector3[])verts.Clone();
            var p = new float[n * 3]; var nn = new float[n * 3]; var tt = new float[n * 4];
            for (int i = 0; i < n; i++)
            {
                p[i * 3] = verts[i].x; p[i * 3 + 1] = verts[i].y; p[i * 3 + 2] = verts[i].z;
                nn[i * 3] = norms[i].x; nn[i * 3 + 1] = norms[i].y; nn[i * 3 + 2] = norms[i].z;
                tt[i * 4] = tans[i].x; tt[i * 4 + 1] = tans[i].y; tt[i * 4 + 2] = tans[i].z; tt[i * 4 + 3] = tans[i].w;
            }
            int sc = CovariantScramble.ScrambleInto(p, nn, tt, n, seed32, amp);
            for (int i = 0; i < n; i++) verts[i] = new Vector3(p[i * 3], p[i * 3 + 1], p[i * 3 + 2]);

            // Phasing nudges every vertex by its own amount along its own normal. Where
            // one point is split into several vertices that opened visible hairline gaps,
            // so bake the opposite nudge into those and leave the rest phased.
            var copies = new Dictionary<Vector3, int>(n);
            foreach (var v in savedVerts) { copies.TryGetValue(v, out int c); copies[v] = c + 1; }
            var alongNormal = new float[n]; var alongTangent = new float[n];
            for (int i = 0; i < n; i++)
            {
                CovariantScramble.CoeffsFor(seed32, (uint)i, amp, out double a, out double b);
                double nudge = phaseOffset > 0 && copies[savedVerts[i]] > 1
                    ? CovariantScramble.PhaseOffsetFor(seed32, (uint)i, PhaseCount, phaseOffset) : 0;
                verts[i] -= (float)nudge * norms[i];
                alongNormal[i] = (float)(a - nudge); alongTangent[i] = (float)b;
            }
            mesh.vertices = verts;
            ScrambleBlendShapes(mesh, alongNormal, alongTangent);
            mesh.RecalculateBounds(); mesh.UploadMeshData(false);
            return sc;
        }

        /// <summary>
        /// The shader removes the offset along the normal and tangent it RECEIVES, and an
        /// active blendshape has already changed both. Giving each shape's position delta
        /// the same offset along its normal/tangent deltas cancels that at every weight,
        /// since all three are linear in the weight. Without it, faces with a strong
        /// expression rebuilt with visible noise.
        /// </summary>
        private static void ScrambleBlendShapes(Mesh mesh, float[] alongNormal, float[] alongTangent)
        {
            if (mesh.blendShapeCount == 0) return;
            int n = mesh.vertexCount;
            var source = UnityEngine.Object.Instantiate(mesh); // shapes can only be cleared all at once
            mesh.ClearBlendShapes();
            var dv = new Vector3[n]; var dn = new Vector3[n]; var dt = new Vector3[n];
            for (int s = 0; s < source.blendShapeCount; s++)
                for (int f = 0; f < source.GetBlendShapeFrameCount(s); f++)
                {
                    source.GetBlendShapeFrameVertices(s, f, dv, dn, dt);
                    for (int i = 0; i < n; i++) dv[i] += alongNormal[i] * dn[i] + alongTangent[i] * dt[i];
                    mesh.AddBlendShapeFrame(source.GetBlendShapeName(s), source.GetBlendShapeFrameWeight(s, f), dv, dn, dt);
                }
            UnityEngine.Object.DestroyImmediate(source);
        }

        /// <summary>Generate a covariant-injected standalone lilToon shader.</summary>
        public static Shader BuildInjectedLilToon(string tag, uint seed32, double amp, double phaseOffset, List<string> generatedAssetPaths)
        {
            string passSrcPath = LilPkgShader + "/ltspass_opaque.shader";
            string ltsSrcPath = LilPkgShader + "/lts.shader";
            if (!File.Exists(passSrcPath) || !File.Exists(ltsSrcPath)) { Debug.LogError("AG lilToon package shaders not found"); return null; }

            string passSrc = File.ReadAllText(passSrcPath);
            passSrc = passSrc.Replace("Shader \"Hidden/ltspass_opaque\"", $"Shader \"Hidden/AGCov_{tag}_ltspass_opaque\"");
            var inj = LilToonHookInject.InjectCovariant(passSrc, tag, seed32, amp, PhasingHarden(tag, phaseOffset));
            if (!inj.Ok) { Debug.LogError("AG covariant inject failed: " + inj.Error); return null; }
            string passText = inj.Source.Replace("#include \"Includes/", $"#include \"{LilPkgShader}/Includes/");
            string passPath = GeneratedRoot + "/AGCov_" + tag + "_ltspass_opaque.shader";
            File.WriteAllText(passPath, passText); generatedAssetPaths.Add(passPath); AssetDatabase.ImportAsset(passPath);

            // The injected material shader name MUST contain "lilToon" so lilToon's
            // own build-time optimizer (lilMaterialUtils.CheckShaderIslilToon gates on
            // the name) recognizes it, scans our materials, and strips unused feature
            // variants — our protected avatar inherits lilToon's full optimization
            // (the 100-150 MB variant bloat) automatically at upload.
            string injectedName = $"AvatarGuard/lilToon Protected/{tag}";
            string ltsSrc = File.ReadAllText(ltsSrcPath);
            ltsSrc = Regex.Replace(ltsSrc, "^Shader \"lilToon\"", $"Shader \"{injectedName}\"");
            ltsSrc = ltsSrc.Replace("Hidden/ltspass_opaque/", $"Hidden/AGCov_{tag}_ltspass_opaque/");
            ltsSrc = ltsSrc.Replace("#include \"Includes/", $"#include \"{LilPkgShader}/Includes/");
            string ltsPath = GeneratedRoot + "/AGCov_" + tag + "_lts.shader";
            File.WriteAllText(ltsPath, ltsSrc); generatedAssetPaths.Add(ltsPath); AssetDatabase.ImportAsset(ltsPath);

            AssetDatabase.Refresh();
            return Shader.Find(injectedName);
        }

        /// <summary>Rewrite the first `Shader "..."` declaration to a unique name so
        /// the injected copy doesn't collide with the original.</summary>
        private static string RenameShader(string src, string newName)
        {
            var m = Regex.Match(src, "Shader\\s+\"[^\"]*\"");
            if (!m.Success) return src;
            return src.Substring(0, m.Index) + $"Shader \"{newName}\"" + src.Substring(m.Index + m.Length);
        }

        /// <summary>Rewrite project-relative `#include "X"` to an absolute project
        /// path (resolved against the original shader's folder), so the injected copy
        /// compiles from the generated folder. Built-in includes (UnityCG.cginc etc.,
        /// no file next to the original) and already-absolute paths are left alone.</summary>
        private static string RewriteIncludes(string src, string origDir)
        {
            return Regex.Replace(src, "#include\\s+\"([^\"]+)\"", mm =>
            {
                string inc = mm.Groups[1].Value;
                if (inc.StartsWith("Packages/") || inc.StartsWith("Assets/")) return mm.Value;
                string combined = NormalizePath(origDir + "/" + inc);
                if (File.Exists(combined)) return $"#include \"{combined}\"";
                return mm.Value; // built-in / unresolved: leave for the compiler's own search
            });
        }

        private static string NormalizePath(string p)
        {
            var parts = new List<string>();
            foreach (var seg in p.Replace("\\", "/").Split('/'))
            {
                if (seg == "" || seg == ".") continue;
                if (seg == ".." && parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                else parts.Add(seg);
            }
            return string.Join("/", parts);
        }

        private static string SanitizeTag(string s) => Regex.Replace(s, "[^A-Za-z0-9_]", "_");

        private static void EnsureFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path)) return;
            string[] parts = path.Split('/');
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
