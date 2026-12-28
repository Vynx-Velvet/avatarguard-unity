using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace AvatarGuard.Editor.Upload
{
    /// <summary>
    /// Shader-preservation injector (C# port of backend/src/lib/shaderInject.ts,
    /// which is the authoritative, unit-tested reference).
    ///
    /// Problem this solves (the "white ghost" blocker): the current protect flow
    /// (<see cref="ResponseInstaller.WrapVertexShader"/>) REPLACES every renderer
    /// material with a fresh AvatarGuard VM shader whose fragment is a flat
    /// tex2D(_MainTex, uv). That throws away every lilToon / Poiyomi look
    /// (matcaps, rim, emission, shading, outlines) so protected avatars render as
    /// a bald, untextured ghost.
    ///
    /// Fix: instead of replacing the shader, INJECT the per-avatar VM
    /// reconstruction into the creator's own (locked / standalone, include-
    /// flattened) shader, leaving every fragment / lighting path byte-identical.
    /// The mesh ships scrambled; the injected vertex hook restores the original
    /// object-space position (and un-transforms the scrambled UV0) before the
    /// host vertex function runs, so the host shader sees exactly the mesh it
    /// expects and shades it normally.
    ///
    /// This is a pure string transform with NO UnityEngine/UnityEditor
    /// dependency, so it compiles and is tested standalone (dotnet) against the
    /// same fixtures as the TS reference. Integration glue (locking the material,
    /// flattening includes, writing the asset, binding textures) lives in
    /// ResponseInstaller.
    ///
    /// Input contract: <paramref name="hostSource"/> is a single flattened
    /// ShaderLab translation unit (all #includes already resolved inline).
    /// <see cref="InjectParams"/> carry the exact symbol names the backend
    /// already returns in the /protect response so the declared uniforms bind to
    /// the ShaderLab properties by name.
    ///
    /// Design: we do NOT rewrite the host vertex function or copy its input
    /// struct. We only (a) APPEND one member (SV_VertexID) to the vertex input
    /// struct and (b) PREPEND a few statements to the top of the vertex function
    /// body. Appending is macro-safe (lilToon's appdata contains
    /// UNITY_VERTEX_INPUT_INSTANCE_ID and conditional members a field-by-field
    /// copy would choke on). Any shape we cannot patch cleanly fails LOUDLY
    /// (Ok=false) so the caller can fall back to full replacement rather than
    /// ship a broken shader.
    /// </summary>
    public sealed class InjectParams
    {
        /// <summary>Unique per-avatar tag, e.g. "EFF3E28211A6". Used to build the entry name.</summary>
        public string Tag;
        /// <summary>Self-contained VM HLSL (the /protect shaderHlsl): uniform decls +
        /// helpers + inline float3 AG_&lt;tag&gt;_Unscramble(float3, uint).</summary>
        public string VmBlock;
        public string KeySamplerName;
        public string IntermediateSamplerName;
        public string AnimKeyPropertyName;
        public string MaterialKeyPropertyName;
        /// <summary>Phase property name, or null when phased reconstruction is off.</summary>
        public string PhasePropertyName;
        /// <summary>Inverse UV affine: uv = uvInv*uv' + uvInvOff. [a,b,c,d].</summary>
        public double[] UvInv;
        /// <summary>[e,f].</summary>
        public double[] UvInvOff;
    }

    public sealed class InjectResult
    {
        public bool Ok;
        /// <summary>Patched ShaderLab source (present iff Ok).</summary>
        public string Source;
        /// <summary>Human-readable reason the injection could not be applied (iff !Ok).</summary>
        public string Error;
        /// <summary>Number of vertex-bearing programs patched (iff Ok).</summary>
        public int PatchedPasses;

        public static InjectResult Fail(string error) => new InjectResult { Ok = false, Error = error };
    }

    public static class ShaderInject
    {
        public const string AG_PRESERVE_MARKER = "AG_PRESERVE_MARKER";
        private const string AG_VID_FIELD = "agVid";

        /// <summary>Full-precision float literal. Shortest round-trip ("R" on
        /// .NET Core 3+ matches JS String()), with ".0" appended so it reads as a
        /// float, not an int, in HLSL.</summary>
        private static string Flit(double x)
        {
            string s = x.ToString("R", CultureInfo.InvariantCulture);
            return Regex.IsMatch(s, "[.eE]") ? s : s + ".0";
        }

        /// <summary>Scan from the index of an opening delimiter to its match,
        /// skipping string literals and comments.</summary>
        private static int MatchDelimiter(string src, int openIdx, char open, char close)
        {
            int depth = 0;
            for (int i = openIdx; i < src.Length; i++)
            {
                char c = src[i];
                if (c == '/' && i + 1 < src.Length && src[i + 1] == '/')
                {
                    int nl = src.IndexOf('\n', i + 2);
                    i = nl == -1 ? src.Length : nl;
                    continue;
                }
                if (c == '/' && i + 1 < src.Length && src[i + 1] == '*')
                {
                    int end = src.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = end == -1 ? src.Length : end + 1;
                    continue;
                }
                if (c == '"' || c == '\'')
                {
                    i++;
                    while (i < src.Length && src[i] != c)
                    {
                        if (src[i] == '\\') i++;
                        i++;
                    }
                    continue;
                }
                if (c == open) depth++;
                else if (c == close)
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
            return -1;
        }

        private sealed class Program
        {
            public int Start;     // first char of CGPROGRAM/HLSLPROGRAM
            public int End;        // just past ENDCG/ENDHLSL
            public int BodyStart;  // first newline after the opening keyword (VM insert point)
        }

        /// <summary>Enumerate CGPROGRAM..ENDCG and HLSLPROGRAM..ENDHLSL blocks in order.</summary>
        private static List<Program> FindPrograms(string src)
        {
            var outp = new List<Program>();
            var re = new Regex(@"\b(CGPROGRAM|HLSLPROGRAM)\b");
            int from = 0;
            while (true)
            {
                Match m = re.Match(src, from);
                if (!m.Success) break;
                bool isCg = m.Groups[1].Value == "CGPROGRAM";
                string endTok = isCg ? "ENDCG" : "ENDHLSL";
                int afterKw = m.Index + m.Length;
                int endIdx = src.IndexOf(endTok, afterKw, StringComparison.Ordinal);
                if (endIdx == -1) { from = afterKw; continue; }
                int nl = src.IndexOf('\n', m.Index);
                outp.Add(new Program
                {
                    Start = m.Index,
                    End = endIdx + endTok.Length,
                    BodyStart = nl == -1 ? m.Index + m.Groups[1].Length : nl + 1,
                });
                from = endIdx + endTok.Length;
            }
            return outp;
        }

        /// <summary>Locate `struct NAME { ... };`, returning the inner-brace open/close indices.</summary>
        private static (int open, int close)? FindStruct(string src, string name)
        {
            Match m = Regex.Match(src, $@"\bstruct\s+{name}\b");
            if (!m.Success) return null;
            int open = src.IndexOf('{', m.Index);
            if (open == -1) return null;
            int close = MatchDelimiter(src, open, '{', '}');
            if (close == -1) return null;
            return (open, close);
        }

        /// <summary>Find the member name carrying a given semantic inside a struct body.</summary>
        private static string MemberWithSemantic(string structBody, Regex semanticRe)
        {
            Match m = semanticRe.Match(structBody);
            return m.Success ? m.Groups[1].Value : null;
        }

        private sealed class VertexFn
        {
            public string StructType;
            public string ParamName;
            public int BodyOpen; // index of the `{` that opens the function body
        }

        /// <summary>Parse the vertex function fnName, returning its struct-typed
        /// first parameter and body-open index. Null if not parseable.</summary>
        private static VertexFn ParseVertexFn(string src, string fnName)
        {
            var re = new Regex($@"\b{fnName}\s*\(");
            int from = 0;
            while (true)
            {
                Match m = re.Match(src, from);
                if (!m.Success) break;
                from = m.Index + m.Length;
                int parenOpen = src.IndexOf('(', m.Index);
                int parenClose = MatchDelimiter(src, parenOpen, '(', ')');
                if (parenClose == -1) continue;
                // After the params there must be a `{` (definition) not `;` (prototype).
                int j = parenClose + 1;
                while (j < src.Length && char.IsWhiteSpace(src[j])) j++;
                // Allow a semantic on the return (`) : SV_POSITION {`).
                if (j < src.Length && src[j] == ':')
                {
                    int brace = src.IndexOf('{', j);
                    int semi = src.IndexOf(';', j);
                    if (brace == -1 || (semi != -1 && semi < brace)) continue;
                    j = brace;
                }
                if (j >= src.Length || src[j] != '{') continue; // prototype or call site.

                string paramsStr = src.Substring(parenOpen + 1, parenClose - (parenOpen + 1)).Trim();
                List<string> top = SplitTopLevel(paramsStr, ',');
                string first = top.Count > 0 ? top[0] : "";
                string cleaned = Regex.Replace(first,
                    @"\b(in|out|inout|const|precise|point|line|triangle)\b", " ").Trim();
                Match pm = Regex.Match(cleaned, @"^([A-Za-z_]\w*)\s+([A-Za-z_]\w*)$");
                if (!pm.Success) continue; // first param isn't a simple `Type name`.
                return new VertexFn { StructType = pm.Groups[1].Value, ParamName = pm.Groups[2].Value, BodyOpen = j };
            }
            return null;
        }

        /// <summary>Split s on sep at top paren/brace/angle/bracket depth 0.</summary>
        private static List<string> SplitTopLevel(string s, char sep)
        {
            var outp = new List<string>();
            int depth = 0, last = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '(' || c == '<' || c == '[' || c == '{') depth++;
                else if (c == ')' || c == '>' || c == ']' || c == '}') depth--;
                else if (c == sep && depth == 0) { outp.Add(s.Substring(last, i - last)); last = i + 1; }
            }
            outp.Add(s.Substring(last));
            return outp;
        }

        private static string PropertyLines(InjectParams p)
        {
            var lines = new List<string>
            {
                $"        [NoScaleOffset] {p.KeySamplerName} (\"AG Key\", 2D) = \"black\" {{}}",
                $"        [NoScaleOffset] {p.IntermediateSamplerName} (\"AG Intermediate\", 2D) = \"black\" {{}}",
                $"        {p.AnimKeyPropertyName} (\"AG Anim Key\", Vector) = (0,0,0,0)",
                $"        {p.MaterialKeyPropertyName} (\"AG Mat Key\", Vector) = (0,0,0,0)",
            };
            if (!string.IsNullOrEmpty(p.PhasePropertyName))
                lines.Add($"        {p.PhasePropertyName} (\"AG Phase\", Vector) = (0,0,0,0)");
            return "\n" + string.Join("\n", lines) + "\n";
        }

        /// <summary>
        /// Inject the VM reconstruction into a flattened host ShaderLab source.
        /// Idempotent: a source already carrying the marker is returned unchanged.
        /// </summary>
        public static InjectResult InjectUnscramble(string hostSource, InjectParams p)
        {
            if (hostSource.Contains(AG_PRESERVE_MARKER))
                return new InjectResult { Ok = true, Source = hostSource, PatchedPasses = 0 };

            string entry = $"AG_{p.Tag}_Unscramble";
            if (!p.VmBlock.Contains(entry))
                return InjectResult.Fail($"vmBlock does not define {entry}");

            // Collect edits as pure inserts {at, text}; apply descending so indices hold.
            var edits = new List<(int at, string text)>();

            // 1) Properties block.
            Match propKw = Regex.Match(hostSource, @"\bProperties\b");
            if (!propKw.Success) return InjectResult.Fail("no Properties block found");
            int propOpen = hostSource.IndexOf('{', propKw.Index);
            int propClose = propOpen == -1 ? -1 : MatchDelimiter(hostSource, propOpen, '{', '}');
            if (propOpen == -1 || propClose == -1)
                return InjectResult.Fail("malformed Properties block");
            edits.Add((propClose, PropertyLines(p)));

            // 2) Each vertex-bearing program.
            List<Program> programs = FindPrograms(hostSource);
            int patched = 0;
            foreach (Program prog in programs)
            {
                string slice = hostSource.Substring(prog.Start, prog.End - prog.Start);
                var pragmaRe = new Regex(@"#pragma\s+vertex\s+([A-Za-z_]\w*)");
                var vfns = new List<string>(); // ordered, unique
                foreach (Match pm in pragmaRe.Matches(slice))
                {
                    string nm = pm.Groups[1].Value;
                    if (!vfns.Contains(nm)) vfns.Add(nm);
                }
                if (vfns.Count == 0) continue; // fragment-only / CRT-only program: leave alone.

                // Insert the self-contained VM block once per program, right after
                // the opening keyword line. It declares its own uniforms (which
                // bind to the properties added above by name) and needs no UnityCG.
                edits.Add((prog.BodyStart,
                    $"\n            // {AG_PRESERVE_MARKER}: per-avatar reconstruction (injected, do not edit)\n{p.VmBlock}\n"));

                var patchedStructs = new HashSet<string>();
                foreach (string vfn in vfns)
                {
                    VertexFn fn = ParseVertexFn(slice, vfn);
                    if (fn == null)
                        return InjectResult.Fail($"could not parse vertex function '{vfn}'");
                    (int open, int close)? st = FindStruct(slice, fn.StructType);
                    if (st == null)
                        return InjectResult.Fail($"could not find vertex input struct '{fn.StructType}' for '{vfn}'");
                    string structBody = slice.Substring(st.Value.open + 1, st.Value.close - (st.Value.open + 1));
                    string posField = MemberWithSemantic(structBody,
                        new Regex(@"([A-Za-z_]\w*)\s*:\s*POSITION0?\b", RegexOptions.IgnoreCase));
                    if (posField == null)
                        return InjectResult.Fail($"no POSITION member in struct '{fn.StructType}'");
                    string uvField = MemberWithSemantic(structBody,
                        new Regex(@"([A-Za-z_]\w*)\s*:\s*TEXCOORD0\b", RegexOptions.IgnoreCase));

                    // Append SV_VertexID to the struct (once), or reuse an existing one.
                    string vid = MemberWithSemantic(structBody,
                        new Regex(@"([A-Za-z_]\w*)\s*:\s*SV_VertexID\b", RegexOptions.IgnoreCase));
                    if (vid == null)
                    {
                        vid = AG_VID_FIELD;
                        if (!patchedStructs.Contains(fn.StructType))
                            edits.Add((prog.Start + st.Value.close, $"    uint {AG_VID_FIELD} : SV_VertexID;\n"));
                    }
                    patchedStructs.Add(fn.StructType);

                    // Prepend the reconstruction to the top of the function body.
                    string v = fn.ParamName;
                    double a = p.UvInv[0], b = p.UvInv[1], c = p.UvInv[2], d = p.UvInv[3];
                    double e = p.UvInvOff[0], f = p.UvInvOff[1];
                    string rewrite =
                        $"\n                // {AG_PRESERVE_MARKER}: restore original object-space position\n" +
                        $"                {v}.{posField}.xyz = {entry}({v}.{posField}.xyz, {v}.{vid});\n";
                    if (uvField != null)
                    {
                        rewrite +=
                            $"                {v}.{uvField}.xy = float2(" +
                            $"{v}.{uvField}.x * {Flit(a)} + {v}.{uvField}.y * {Flit(b)} + {Flit(e)}, " +
                            $"{v}.{uvField}.x * {Flit(c)} + {v}.{uvField}.y * {Flit(d)} + {Flit(f)});\n";
                    }
                    edits.Add((prog.Start + fn.BodyOpen + 1, rewrite));
                }
                patched++;
            }

            if (patched == 0)
                return InjectResult.Fail("no vertex-bearing program found to inject into");

            // Apply inserts high-index-first so earlier offsets stay valid.
            // OrderByDescending is a stable sort (matches the TS Array.sort used by
            // the reference), so equal-index inserts keep their emission order.
            string outp = hostSource;
            foreach (var ed in edits.OrderByDescending(x => x.at))
                outp = outp.Substring(0, ed.at) + ed.text + outp.Substring(ed.at);

            return new InjectResult { Ok = true, Source = outp, PatchedPasses = patched };
        }

        /// <summary>
        /// Skinning-covariant surgery for ANY flattened shader with no vertex hook
        /// (Poiyomi locked, hand-written custom). Reconstructs through the SKINNED
        /// normal/tangent (see <see cref="CovariantScramble"/>) so it works on
        /// animated SkinnedMeshRenderers. Simpler than <see cref="InjectUnscramble"/>:
        /// no Properties/uniforms/textures — the per-avatar secret is the baked
        /// seed, so it only (a) appends SV_VertexID, (b) drops in the self-contained
        /// reconstruction function, and (c) rewrites position at the vertex top as
        ///   pos.xyz = AG_&lt;tag&gt;_Reconstruct(pos.xyz, normal.xyz, tangent.xyz, vid);
        /// Requires the vertex input struct to carry POSITION, NORMAL and TANGENT
        /// (true for any lit avatar shader). Fails loud otherwise so the caller can
        /// fall back rather than ship a broken shader.
        ///
        /// Every pass has to rebuild the mesh, so a pass we can't patch fails the whole
        /// shader. The exception is a ShadowCaster borrowed from another shader (UsePass
        /// or Fallback): <paramref name="castsShadow"/> says there is one, and it is
        /// replaced by our own. Left alone it would draw the scrambled mesh into shadows
        /// and the depth texture.
        /// </summary>
        public static InjectResult InjectCovariant(string hostSource, string tag, uint seed32, double amp)
            => InjectCovariant(hostSource, tag, seed32, amp, null);

        public static InjectResult InjectCovariant(string hostSource, string tag, uint seed32, double amp, CovariantScramble.Harden? harden, bool castsShadow = false, string vmOverride = null, string extraProperty = null)
        {
            if (hostSource == null) return InjectResult.Fail("null host source");
            if (string.IsNullOrEmpty(tag)) return InjectResult.Fail("empty tag");
            if (hostSource.Contains(AG_PRESERVE_MARKER))
                return new InjectResult { Ok = true, Source = hostSource, PatchedPasses = 0 };

            string entry = $"AG_{tag}_Reconstruct";
            // vmOverride = the #3 key-table decode HLSL (samples an encrypted key texture
            // instead of a readable formula). extraProperty binds that texture per material.
            string vm = vmOverride ?? CovariantScramble.EmitReconstructHlsl(tag, seed32, amp, harden);
            var edits = new List<(int at, string text)>();

            hostSource = Regex.Replace(hostSource, "(?mi)^[ \t]*UsePass\\s+\"[^\"]*/SHADOWCASTER\"", "");
            Match borrowed = Regex.Match(hostSource, "(?mi)^[ \t]*UsePass\\s+\"([^\"]*)\"");
            if (borrowed.Success) return InjectResult.Fail($"borrows pass '{borrowed.Groups[1].Value}' from another shader");
            foreach (var (open, close) in FindBlocks(hostSource, "Pass"))
                if (hostSource.IndexOf("PROGRAM", open, close - open, StringComparison.Ordinal) < 0)
                    return InjectResult.Fail("has a pass with no shader code");

            if (extraProperty != null)
            {
                Match propKw = Regex.Match(hostSource, @"\bProperties\b");
                int propOpen = propKw.Success ? hostSource.IndexOf('{', propKw.Index) : -1;
                int propClose = propOpen == -1 ? -1 : MatchDelimiter(hostSource, propOpen, '{', '}');
                if (propClose == -1) return InjectResult.Fail("key-table mode needs a Properties block to bind the key texture");
                edits.Add((propClose, "        " + extraProperty + "\n        "));
            }

            if (castsShadow && !Regex.IsMatch(hostSource, "\"LightMode\"\\s*=\\s*\"ShadowCaster\"", RegexOptions.IgnoreCase))
            {
                bool cutout = Regex.IsMatch(hostSource, "(?i)\\bFallback\\s+\"[^\"]*cutout") && hostSource.Contains("_Cutoff") && hostSource.Contains("_MainTex");
                foreach (var (_, close) in FindBlocks(hostSource, "SubShader"))
                    edits.Add((close, ShadowPass(entry, vm, cutout)));
            }

            List<Program> programs = FindPrograms(hostSource);
            int patched = 0;
            foreach (Program prog in programs)
            {
                string slice = hostSource.Substring(prog.Start, prog.End - prog.Start);
                var pragmaRe = new Regex(@"#pragma\s+vertex\s+([A-Za-z_]\w*)");
                var vfns = new List<string>();
                foreach (Match pm in pragmaRe.Matches(slice))
                {
                    string nm = pm.Groups[1].Value;
                    if (!vfns.Contains(nm)) vfns.Add(nm);
                }
                if (Regex.IsMatch(slice, @"#pragma\s+surface\b")) return InjectResult.Fail("is a surface shader");
                if (vfns.Count == 0) continue;

                edits.Add((prog.BodyStart,
                    $"\n            // {AG_PRESERVE_MARKER}: skinning-covariant reconstruction (injected, do not edit)\n{vm}\n"));

                var patchedStructs = new HashSet<string>();
                foreach (string vfn in vfns)
                {
                    VertexFn fn = ParseVertexFn(slice, vfn);
                    if (fn == null) return InjectResult.Fail($"could not parse vertex function '{vfn}'");
                    (int open, int close)? st = FindStruct(slice, fn.StructType);
                    if (st == null) return InjectResult.Fail($"could not find vertex input struct '{fn.StructType}' for '{vfn}'");
                    string body = slice.Substring(st.Value.open + 1, st.Value.close - (st.Value.open + 1));
                    string posField = MemberWithSemantic(body, new Regex(@"([A-Za-z_]\w*)\s*:\s*POSITION0?\b", RegexOptions.IgnoreCase));
                    if (posField == null) return InjectResult.Fail($"no POSITION member in struct '{fn.StructType}'");
                    // NORMAL/TANGENT/SV_VertexID: use the struct's own if present, else
                    // ADD them. The MESH carries normals/tangents; an unlit shader (e.g.
                    // VRChat/Mobile/Toon Lit) simply doesn't declare them. Adding the
                    // members makes Unity feed the SKINNED normal/tangent the covariant
                    // reconstruction rides — harmless to the shader's own (unlit) output.
                    string nrmField = MemberWithSemantic(body, new Regex(@"([A-Za-z_]\w*)\s*:\s*NORMAL0?\b", RegexOptions.IgnoreCase));
                    string tanField = MemberWithSemantic(body, new Regex(@"([A-Za-z_]\w*)\s*:\s*TANGENT0?\b", RegexOptions.IgnoreCase));
                    string vid = MemberWithSemantic(body, new Regex(@"([A-Za-z_]\w*)\s*:\s*SV_VertexID\b", RegexOptions.IgnoreCase));

                    string added = "";
                    if (vid == null) { vid = AG_VID_FIELD; added += $"    uint {AG_VID_FIELD} : SV_VertexID;\n"; }
                    if (nrmField == null) { nrmField = "agNrm"; added += "    float3 agNrm : NORMAL;\n"; }
                    if (tanField == null) { tanField = "agTan"; added += "    float4 agTan : TANGENT;\n"; }
                    if (added.Length > 0 && !patchedStructs.Contains(fn.StructType))
                        edits.Add((prog.Start + st.Value.close, added));
                    patchedStructs.Add(fn.StructType);

                    string v = fn.ParamName;
                    string rewrite =
                        $"\n                // {AG_PRESERVE_MARKER}: skinning-covariant restore (uses skinned normal+tangent)\n" +
                        $"                {v}.{posField}.xyz = {entry}({v}.{posField}.xyz, {v}.{nrmField}.xyz, {v}.{tanField}.xyz, {v}.{vid});\n";
                    edits.Add((prog.Start + fn.BodyOpen + 1, rewrite));
                }
                patched++;
            }

            if (patched == 0) return InjectResult.Fail("no vertex-bearing program found to inject into");

            string outp = hostSource;
            foreach (var ed in edits.OrderByDescending(x => x.at))
                outp = outp.Substring(0, ed.at) + ed.text + outp.Substring(ed.at);
            return new InjectResult { Ok = true, Source = outp, PatchedPasses = patched };
        }

        /// <summary>`KEYWORD { ... }` blocks that start a line, as brace positions.</summary>
        private static List<(int open, int close)> FindBlocks(string src, string keyword)
        {
            var blocks = new List<(int, int)>();
            foreach (Match m in Regex.Matches(src, $@"(?m)^[ \t]*{keyword}\s*\{{"))
            {
                int open = m.Index + m.Length - 1, close = MatchDelimiter(src, open, '{', '}');
                if (close != -1) blocks.Add((open, close));
            }
            return blocks;
        }

        /// <summary>A ShadowCaster pass that rebuilds the mesh before writing depth, so an
        /// injected shader whose creator borrowed its shadow pass still shadows correctly.
        /// cutout clips by _MainTex alpha against _Cutoff (for a cutout fallback).</summary>
        private static string ShadowPass(string entry, string vm, bool cutout) => $@"
        // {AG_PRESERVE_MARKER}: shadow + depth pass that rebuilds the mesh (injected, do not edit)
        Pass
        {{
            Name ""ShadowCaster""
            Tags {{ ""LightMode"" = ""ShadowCaster"" }}
            ZWrite On ZTest LEqual Cull Off
            CGPROGRAM
            #pragma vertex agShadowVert
            #pragma fragment agShadowFrag
            #pragma multi_compile_shadowcaster
            #pragma multi_compile_instancing
            #include ""UnityCG.cginc""
{vm}
            sampler2D _MainTex; float4 _MainTex_ST; float _Cutoff;
            struct agShadowIn {{ float4 vertex : POSITION; float3 normal : NORMAL; float4 tangent : TANGENT; float2 uv : TEXCOORD0; uint vid : SV_VertexID; UNITY_VERTEX_INPUT_INSTANCE_ID }};
            struct agShadowOut {{ V2F_SHADOW_CASTER; float2 uv : TEXCOORD1; UNITY_VERTEX_OUTPUT_STEREO }};
            agShadowOut agShadowVert(agShadowIn v)
            {{
                agShadowOut o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(agShadowOut, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                v.vertex.xyz = {entry}(v.vertex.xyz, v.normal, v.tangent.xyz, v.vid);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                TRANSFER_SHADOW_CASTER_NORMALOFFSET(o)
                return o;
            }}
            float4 agShadowFrag(agShadowOut i) : SV_Target
            {{
                {(cutout ? "clip(tex2D(_MainTex, i.uv).a - _Cutoff);" : "")}
                SHADOW_CASTER_FRAGMENT(i)
            }}
            ENDCG
        }}
    ";
    }
}
