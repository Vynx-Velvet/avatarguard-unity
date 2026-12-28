using System;
using System.Globalization;

namespace AvatarGuard.Editor.Upload
{
    /// <summary>
    /// Skinning-covariant reconstruction (C# port of
    /// backend/src/lib/covariantScramble.ts — the authoritative, gate-tested
    /// reference). Beats the skinning wall WITHOUT bone matrices.
    ///
    /// The server bakes an offset p' = p0 + a*n0 + b*t0 into the shipped mesh
    /// (offset expressed in each vertex's own bind tangent frame). Because LBS
    /// applies the same per-vertex blend B to position, normal and tangent, the
    /// skinned scrambled position is P' = P_correct + a*(B n0) + b*(B t0), and
    /// (B n0),(B t0) are exactly the skinned normal/tangent the vertex stage
    /// receives. So the shader recovers P_correct = P' - a*normal - b*tangent
    /// with no bone data. (a,b) are recomputed on the GPU from the vertex id via
    /// the same hash used here, so the two sides never drift.
    ///
    /// Pure arithmetic/string, no UnityEngine dependency: parity with the TS
    /// reference is verified standalone with dotnet (byte-identical emitted HLSL
    /// and identical hash/coefficient values).
    /// </summary>
    public static class CovariantScramble
    {
        /// <summary>32-bit avalanche hash. uint multiply wraps mod 2^32 and >> on
        /// uint is logical — identical semantics to the emitted HLSL.</summary>
        public static uint AgHash32(uint x)
        {
            unchecked
            {
                x ^= x >> 16; x *= 0x7feb352du;
                x ^= x >> 15; x *= 0x846ca68bu;
                x ^= x >> 16; return x;
            }
        }

        /// <summary>Per-vertex (a,b) tangent-frame coefficients. Top-24-bit
        /// fraction so it is exact in float32 on both sides.</summary>
        public static void CoeffsFor(uint seed32, uint vid, double amp, out double a, out double b)
        {
            unchecked
            {
                uint s = vid + seed32;
                uint h0 = AgHash32(s);
                uint h1 = AgHash32(s ^ 0x9e3779b9u);
                double f0 = (h0 >> 8) / 16777216.0;
                double f1 = (h1 >> 8) / 16777216.0;
                a = (f0 * 2 - 1) * amp;
                b = (f1 * 2 - 1) * amp;
            }
        }

        /// <summary>Offset along the normal that the hardened shader adds to a vertex at
        /// phase 0, its permanent state unless an animator drives the phase. Mirrors the
        /// `act * d` term of <see cref="EmitReconstructHlsl(string,uint,double,Harden?)"/>.</summary>
        public static double PhaseOffsetFor(uint seed32, uint vid, uint phaseCount, double phaseOffset)
        {
            unchecked
            {
                uint hp = AgHash32((vid + seed32) ^ 0x85ebca6bu);
                return hp % phaseCount == 0 ? 0 : ((hp >> 8) / 16777216.0 * 2 - 1) * phaseOffset;
            }
        }

        /// <summary>Per-mesh object-space amplitude so the WORLD-space scramble is
        /// ~constant regardless of a renderer's lossy scale (mirror of
        /// covariantScramble.ts:ampForScale). amp_object * lossyScale ≈ target.</summary>
        public static double AmpForScale(double targetWorldMeters, double lossyScaleMax)
        {
            double a = System.Math.Abs(lossyScaleMax);
            if (a == 0 || double.IsNaN(a)) a = 1;
            double s = System.Math.Min(100, System.Math.Max(0.01, a));
            return targetWorldMeters / s;
        }

        /// <summary>
        /// Scramble positions IN PLACE along each vertex's own (normal, tangent)
        /// frame — the exact offset the shader's AG_Reconstruct undoes. Pure
        /// float-array form (no UnityEngine) so it is dotnet-tested; the installer
        /// wraps Unity mesh arrays. positions: xyz·count, normals: xyz·count,
        /// tangents4: xyzw·count. A vertex with neither is left intact (the shader's
        /// correction is then zero too); with only one of them, that one still
        /// carries its offset because the shader still removes it. Returns the
        /// number of vertices actually scrambled.
        /// </summary>
        public static int ScrambleInto(float[] positions, float[] normals, float[] tangents4,
            int count, uint seed32, double amp, int vidBase = 0)
        {
            int scrambled = 0;
            for (int v = 0; v < count; v++)
            {
                int p3 = v * 3, t4 = v * 4;
                float nx = normals[p3], ny = normals[p3 + 1], nz = normals[p3 + 2];
                float tx = tangents4[t4], ty = tangents4[t4 + 1], tz = tangents4[t4 + 2];
                if (nx == 0 && ny == 0 && nz == 0 && tx == 0 && ty == 0 && tz == 0) continue;
                CoeffsFor(seed32, (uint)(vidBase + v), amp, out double a, out double b);
                positions[p3] += (float)a * nx + (float)b * tx;
                positions[p3 + 1] += (float)a * ny + (float)b * ty;
                positions[p3 + 2] += (float)a * nz + (float)b * tz;
                scrambled++;
            }
            return scrambled;
        }

        /// <summary>Emit the self-contained reconstruction HLSL. MUST stay
        /// byte-identical to covariantScramble.ts:emitReconstructHlsl.</summary>
        /// <summary>RenderDoc-hardening options (byte-identical to the TS
        /// CovariantHarden). Omit (pass null) for the stable baseline emit.</summary>
        public struct Harden
        {
            public uint SeedMask;     // seed32 ^ seedKeyVal (baked); XORed with the material key
            public string SeedKeyProp; // material property holding seedKeyVal as a float
            public uint PhaseCount;   // number of phases (>=2)
            public double PhaseOffset; // per-mesh object-space max perturbation (amplitude-scaled)
            public string PhaseProp;  // material property for the active phase (static 0 if no animator)
        }

        public static string EmitReconstructHlsl(string tag, uint seed32, double amp)
            => EmitReconstructHlsl(tag, seed32, amp, null);

        public static string EmitReconstructHlsl(string tag, uint seed32, double amp, Harden? harden)
        {
            string s = seed32.ToString(CultureInfo.InvariantCulture) + "u";
            string ampLit = amp == Math.Floor(amp)
                ? amp.ToString("0.0", CultureInfo.InvariantCulture)
                : amp.ToString("R", CultureInfo.InvariantCulture);
            string head =
                "\n" +
                "            uint AG_" + tag + "_hash(uint x) {\n" +
                "                x ^= x >> 16u; x *= 0x7feb352du;\n" +
                "                x ^= x >> 15u; x *= 0x846ca68bu;\n" +
                "                x ^= x >> 16u; return x;\n" +
                "            }";
            if (harden == null)
            {
                return head +
                    "\n" +
                    "            float3 AG_" + tag + "_Reconstruct(float3 p, float3 nrm, float3 tan, uint vid) {\n" +
                    "                uint s = vid + " + s + ";\n" +
                    "                uint h0 = AG_" + tag + "_hash(s);\n" +
                    "                uint h1 = AG_" + tag + "_hash(s ^ 0x9e3779b9u);\n" +
                    "                float a = (((float)(h0 >> 8u)) * (1.0 / 16777216.0) * 2.0 - 1.0) * " + ampLit + ";\n" +
                    "                float b = (((float)(h1 >> 8u)) * (1.0 / 16777216.0) * 2.0 - 1.0) * " + ampLit + ";\n" +
                    "                return p - a * nrm - b * tan;\n" +
                    "            }";
            }
            var h = harden.Value;
            string maskLit = h.SeedMask.ToString(CultureInfo.InvariantCulture) + "u";
            string cntLit = h.PhaseCount.ToString(CultureInfo.InvariantCulture) + "u";
            string offLit = h.PhaseOffset == Math.Floor(h.PhaseOffset)
                ? h.PhaseOffset.ToString("0.0", CultureInfo.InvariantCulture)
                : h.PhaseOffset.ToString("R", CultureInfo.InvariantCulture);
            bool split = !string.IsNullOrEmpty(h.SeedKeyProp);
            string seedExpr = split ? "(" + maskLit + " ^ (uint)(" + h.SeedKeyProp + " + 0.5))" : s;
            string kDecl = split ? "            float " + h.SeedKeyProp + ";\n" : "";
            return head +
                "\n" +
                kDecl +
                "            float " + h.PhaseProp + ";\n" +
                "            float3 AG_" + tag + "_Reconstruct(float3 p, float3 nrm, float3 tan, uint vid) {\n" +
                "                uint s = vid + " + seedExpr + ";\n" +
                "                uint h0 = AG_" + tag + "_hash(s);\n" +
                "                uint h1 = AG_" + tag + "_hash(s ^ 0x9e3779b9u);\n" +
                "                float a = (((float)(h0 >> 8u)) * (1.0 / 16777216.0) * 2.0 - 1.0) * " + ampLit + ";\n" +
                "                float b = (((float)(h1 >> 8u)) * (1.0 / 16777216.0) * 2.0 - 1.0) * " + ampLit + ";\n" +
                "                float3 recon = p - a * nrm - b * tan;\n" +
                "                uint hp = AG_" + tag + "_hash(s ^ 0x85ebca6bu);\n" +
                "                float act = (hp % " + cntLit + " == (uint)(" + h.PhaseProp + " + 0.5)) ? 0.0 : 1.0;\n" +
                "                float d = (((float)(hp >> 8u)) * (1.0 / 16777216.0) * 2.0 - 1.0) * " + offLit + ";\n" +
                "                return recon + act * d * nrm;\n" +
                "            }";
        }
    }
}
