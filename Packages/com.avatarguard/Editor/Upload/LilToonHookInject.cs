using System;
using System.Text.RegularExpressions;

namespace AvatarGuard.Editor.Upload
{
    /// <summary>
    /// lilToon-specific preservation injector — the simple path.
    ///
    /// Unlike the shader-agnostic struct surgery in <see cref="ShaderInject"/>
    /// (which exists only for shaders that expose no hook), lilToon ships an
    /// official object-space vertex hook: LIL_CUSTOM_VERTEX_OS, invoked in
    /// Shader/Includes/lil_common_vert.hlsl:32-33. Preserving the creator's look
    /// is therefore a few-line insertion before each pass's BRP pipeline include
    /// (the point where lilToon pulls in the vertex path). Render-proven at 0.00
    /// pixel diff by AGInjectProof.
    ///
    /// Why this composes with locking: lilToon's "lock"/optimize
    /// (lilToon/Editor/lilOptimizer.cs, RewriteInputHLSL) rewrites a SEPARATE
    /// shared file, lil_common_input_opt.hlsl, baking material constants into it.
    /// It never touches the pass source or the hook site, so injecting the hook
    /// and then optimizing edit different files and do not collide. Sequence:
    /// inject this into the creator's (unlocked) lilToon pass shader, then run
    /// lilToon's own optimize to bake + strip unused variants, then upload.
    ///
    /// The VM block (<see cref="InjectParams.VmBlock"/>) is the self-contained
    /// /protect shaderHlsl: uniform decls + AG_&lt;tag&gt;_Unscramble(float3, uint).
    /// LIL_APP_VERTEXID makes lilToon add input.vertexID to its appdata, which
    /// the hook feeds to the VM.
    ///
    /// Pure string transform, no UnityEngine dependency, verified standalone
    /// (dotnet) against the real lilToon 2.3.2 pass source in the repo.
    ///
    /// NOTE (UV0): the hook reconstructs object-space POSITION only. If the
    /// /protect path also scrambles UV0, lilToon offers no equivalent clean UV
    /// hook, so the preserve path should ship with UV0 scrambling disabled
    /// (positions + the key-texture VM are the lock; UV scramble added little and
    /// blocks the hook approach). Tracked as an open decision, not handled here.
    /// </summary>
    public static class LilToonHookInject
    {
        public const string AG_PRESERVE_MARKER = ShaderInject.AG_PRESERVE_MARKER;

        /// <summary>lilToon pass shaders include the BRP pipeline here; the hook
        /// define must precede it so lil_common_vert.hlsl sees it.</summary>
        public const string PipelineAnchor = "#include \"Includes/lil_pipeline_brp.hlsl\"";

        // Start of a line only: most lilToon variants also name the include in a comment.
        private static readonly Regex LiveAnchor = new Regex("(?m)^[ \\t]*" + Regex.Escape(PipelineAnchor));

        /// <summary>Does this file contain lilToon passes, rather than only borrow them?</summary>
        public static bool HasPasses(string source) => LiveAnchor.IsMatch(source);

        /// <summary>
        /// Inject the hook + VM before every pipeline include in a lilToon pass
        /// shader. Idempotent (a source already carrying the marker is returned
        /// unchanged). PatchedPasses = number of pipeline includes patched.
        /// </summary>
        public static InjectResult Inject(string passSource, InjectParams p)
        {
            if (passSource == null) return InjectResult.Fail("null pass source");
            if (passSource.Contains(AG_PRESERVE_MARKER))
                return new InjectResult { Ok = true, Source = passSource, PatchedPasses = 0 };

            string entry = $"AG_{p.Tag}_Unscramble";
            if (string.IsNullOrEmpty(p.VmBlock) || !p.VmBlock.Contains(entry))
                return InjectResult.Fail($"vmBlock does not define {entry}");

            int count = CountOccurrences(passSource, PipelineAnchor);
            if (count == 0)
                return InjectResult.Fail("no lilToon BRP pipeline include anchor found");

            string block =
                $"            // {AG_PRESERVE_MARKER}: per-avatar reconstruction via lilToon hook (injected, do not edit)\n" +
                $"            #define LIL_APP_VERTEXID\n" +
                $"            #define LIL_CUSTOM_VERTEX_OS positionOS.xyz = {entry}(positionOS.xyz, input.vertexID);\n" +
                p.VmBlock + "\n" +
                "            ";
            string injected = passSource.Replace(PipelineAnchor, block + PipelineAnchor);
            return new InjectResult { Ok = true, Source = injected, PatchedPasses = count };
        }

        /// <summary>
        /// Skinning-covariant variant: reconstructs through lilToon's hook using
        /// the SKINNED normal/tangent so it works on animated SkinnedMeshRenderers
        /// (see <see cref="CovariantScramble"/>). Injects
        ///   #define LIL_CUSTOM_VERTEX_OS positionOS.xyz =
        ///       AG_&lt;tag&gt;_Reconstruct(positionOS.xyz, input.normalOS, input.tangentOS.xyz, input.vertexID);
        /// plus the emitted reconstruction function, before every pipeline anchor.
        /// input.normalOS (NORMAL) / input.tangentOS (TANGENT) / input.vertexID are
        /// all in scope at lilToon's object-space hook.
        /// </summary>
        public static InjectResult InjectCovariant(string passSource, string tag, uint seed32, double amp)
            => InjectCovariant(passSource, tag, seed32, amp, null);

        public static InjectResult InjectCovariant(string passSource, string tag, uint seed32, double amp, CovariantScramble.Harden? harden)
        {
            if (passSource == null) return InjectResult.Fail("null pass source");
            if (string.IsNullOrEmpty(tag)) return InjectResult.Fail("empty tag");
            if (passSource.Contains(AG_PRESERVE_MARKER))
                return new InjectResult { Ok = true, Source = passSource, PatchedPasses = 0 };

            if (Regex.IsMatch(passSource, "#pragma\\s+(hull|domain)\\b"))
                return InjectResult.Fail("tessellation adds vertices that can't be rebuilt");
            int count = LiveAnchor.Matches(passSource).Count;
            if (count == 0)
                return InjectResult.Fail("no lilToon BRP pipeline include anchor found");

            string vm = CovariantScramble.EmitReconstructHlsl(tag, seed32, amp, harden);
            // lilToon only puts normalOS/tangentOS/vertexID in appdata when the
            // matching LIL_REQUIRE_APP_* is defined (lil_common_appdata.hlsl:57-66).
            // Request all three BEFORE the pipeline include so the hook's
            // input.normalOS / input.tangentOS / input.vertexID exist in every pass.
            string block =
                $"            // {AG_PRESERVE_MARKER}: skinning-covariant reconstruction (injected, do not edit)\n" +
                $"            #define LIL_REQUIRE_APP_NORMAL\n" +
                $"            #define LIL_REQUIRE_APP_TANGENT\n" +
                $"            #define LIL_REQUIRE_APP_VERTEXID\n" +
                $"            #define LIL_CUSTOM_VERTEX_OS positionOS.xyz = AG_{tag}_Reconstruct(positionOS.xyz, input.normalOS, input.tangentOS.xyz, input.vertexID);\n" +
                vm + "\n" +
                "            ";
            string injected = LiveAnchor.Replace(passSource, _ => block + PipelineAnchor);
            return new InjectResult { Ok = true, Source = injected, PatchedPasses = count };
        }

        private static int CountOccurrences(string hay, string needle)
        {
            int n = 0, i = 0;
            while ((i = hay.IndexOf(needle, i, StringComparison.Ordinal)) != -1) { n++; i += needle.Length; }
            return n;
        }
    }
}
