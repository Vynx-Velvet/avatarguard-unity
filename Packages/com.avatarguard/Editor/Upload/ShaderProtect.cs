using System;

namespace AvatarGuard.Editor.Upload
{
    public enum ShaderFamily { LilToon, Poiyomi, Generic }

    public sealed class ProtectResult
    {
        public bool Ok;
        public ShaderFamily Family;
        /// <summary>"liltoon-hook" or "surgery".</summary>
        public string Strategy;
        public string Source;
        public string Error;
        public int PatchedPasses;
        /// <summary>True when the family-specific strategy could not apply and we
        /// fell back to the generic surgery path.</summary>
        public bool UsedFallback;

        public static ProtectResult Fail(ShaderFamily fam, string err)
            => new ProtectResult { Ok = false, Family = fam, Error = err };
    }

    /// <summary>
    /// One entry point that makes preservation work on ANY shader with no choice
    /// required from the avatar creator. It detects the shader family and routes:
    ///
    ///   lilToon  -> <see cref="LilToonHookInject"/> (official LIL_CUSTOM_VERTEX_OS
    ///               hook; render-proven). If the source has no hook anchor (e.g.
    ///               a variant that inlined the pipeline), it falls back to surgery.
    ///   Poiyomi  -> generic surgery on the locked+flattened standalone shader
    ///               (Poiyomi's Thry lock produces a standalone shader; it exposes
    ///               no stable public vertex-hook macro, so we do not invent one).
    ///   Generic  -> generic surgery (<see cref="ShaderInject.InjectUnscramble"/>).
    ///
    /// Everything here is pure string logic (no UnityEngine), so the whole routing
    /// + both strategies are validated standalone with dotnet. The Unity side only
    /// supplies the already-locked/flattened source and applies the result.
    ///
    /// Universality note: the generic surgery path works on any flattened
    /// standalone ShaderLab unit (lilToon locked, Poiyomi locked, hand-written
    /// custom). The lilToon hook is purely a robustness/simplicity win for the
    /// most common case; it is never the ONLY way to cover a shader.
    /// </summary>
    public static class ShaderProtect
    {
        public static ShaderFamily Detect(string shaderNameOrSource)
        {
            if (string.IsNullOrEmpty(shaderNameOrSource)) return ShaderFamily.Generic;
            string s = shaderNameOrSource;
            string lower = s.ToLowerInvariant();

            // Poiyomi markers (shader name or source). Checked before lilToon only
            // to avoid a generic "lil"-substring false positive; the markers are
            // specific enough that order barely matters.
            if (lower.Contains("poiyomi") || lower.Contains(".poiyomi")
                || s.Contains("_PoiyomiMainVersion") || s.Contains("Thry") || s.Contains("ThryEditor"))
                return ShaderFamily.Poiyomi;

            // lilToon markers: the shader display name, the hidden pass shaders, the
            // family include prefix, or its macro namespace.
            if (lower.Contains("liltoon") || s.Contains("Hidden/ltspass") || s.Contains("Hidden/lts")
                || s.Contains("Includes/lil_pipeline") || s.Contains("lil_common")
                || s.Contains("LIL_CUSTOM_VERTEX_OS") || s.Contains("LIL_PASS_")
                || lower.Contains("lts_o") || s.Contains("jp.lilxyzw.liltoon"))
                return ShaderFamily.LilToon;

            return ShaderFamily.Generic;
        }

        /// <summary>
        /// Inject AvatarGuard reconstruction into a (locked / flattened) host
        /// shader, choosing the strategy automatically.
        /// </summary>
        /// <param name="shaderName">The creator shader's display/asset name (a
        ///   detection hint; may be empty).</param>
        /// <param name="hostSource">The host ShaderLab source. For lilToon this is
        ///   the pass shader (e.g. ltspass_opaque); for everything else a flattened
        ///   standalone shader.</param>
        public static ProtectResult Protect(string shaderName, string hostSource, InjectParams p)
        {
            if (hostSource == null) return ProtectResult.Fail(ShaderFamily.Generic, "null host source");
            ShaderFamily fam = Detect((shaderName ?? "") + "\n" + hostSource);

            if (fam == ShaderFamily.LilToon && hostSource.Contains(LilToonHookInject.PipelineAnchor))
            {
                InjectResult hook = LilToonHookInject.Inject(hostSource, p);
                if (hook.Ok)
                    return new ProtectResult
                    {
                        Ok = true, Family = fam, Strategy = "liltoon-hook",
                        Source = hook.Source, PatchedPasses = hook.PatchedPasses, UsedFallback = false,
                    };
                // Hook failed (unexpected shape): fall through to surgery rather than
                // ship nothing. Record that we fell back.
            }

            InjectResult surg = ShaderInject.InjectUnscramble(hostSource, p);
            if (!surg.Ok)
                return new ProtectResult
                {
                    Ok = false, Family = fam, Strategy = "surgery",
                    Error = surg.Error, UsedFallback = fam != ShaderFamily.Generic,
                };
            return new ProtectResult
            {
                Ok = true, Family = fam, Strategy = "surgery",
                Source = surg.Source, PatchedPasses = surg.PatchedPasses,
                UsedFallback = fam == ShaderFamily.LilToon, // lilToon that couldn't use its hook
            };
        }

        /// <summary>
        /// Skinning-covariant protection (the animated-avatar path), chosen
        /// automatically per shader. lilToon uses its hook; everything else uses
        /// covariant surgery. No key texture / CRT / animator key — the per-avatar
        /// secret is the baked seed, and reconstruction rides the skinned frame, so
        /// it works on live SkinnedMeshRenderers and is view-independent (mirrors).
        /// </summary>
        public static ProtectResult ProtectCovariant(string shaderName, string hostSource, string tag, uint seed32, double amp)
            => ProtectCovariant(shaderName, hostSource, tag, seed32, amp, null);

        public static ProtectResult ProtectCovariant(string shaderName, string hostSource, string tag, uint seed32, double amp, CovariantScramble.Harden? harden, bool castsShadow = false, string vmOverride = null, string extraProperty = null)
        {
            if (hostSource == null) return ProtectResult.Fail(ShaderFamily.Generic, "null host source");
            ShaderFamily fam = Detect((shaderName ?? "") + "\n" + hostSource);

            // Key-table mode (#3) routes through surgery only — it injects a texture
            // property + decode HLSL, which the lilToon hook path doesn't carry yet.
            if (vmOverride == null && fam == ShaderFamily.LilToon && hostSource.Contains(LilToonHookInject.PipelineAnchor))
            {
                InjectResult hook = LilToonHookInject.InjectCovariant(hostSource, tag, seed32, amp, harden);
                if (hook.Ok)
                    return new ProtectResult
                    {
                        Ok = true, Family = fam, Strategy = "liltoon-hook-covariant",
                        Source = hook.Source, PatchedPasses = hook.PatchedPasses, UsedFallback = false,
                    };
            }

            InjectResult surg = ShaderInject.InjectCovariant(hostSource, tag, seed32, amp, harden, castsShadow, vmOverride, extraProperty);
            if (!surg.Ok)
                return new ProtectResult
                {
                    Ok = false, Family = fam, Strategy = "surgery-covariant",
                    Error = surg.Error, UsedFallback = fam != ShaderFamily.Generic,
                };
            return new ProtectResult
            {
                Ok = true, Family = fam, Strategy = "surgery-covariant",
                Source = surg.Source, PatchedPasses = surg.PatchedPasses,
                UsedFallback = fam == ShaderFamily.LilToon,
            };
        }
    }
}
