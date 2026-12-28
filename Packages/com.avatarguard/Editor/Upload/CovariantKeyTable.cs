using System.Globalization;

namespace AvatarGuard.Editor.Upload
{
    /// <summary>
    /// #3 — key-table covariant decode (the "days to reverse, no amortization" tier).
    ///
    /// Instead of the shipped shader computing the per-vertex offset from a READABLE
    /// formula `(a,b) = f(vid, seed)` (which a reverser scripts in an afternoon), the
    /// per-vertex hash values are baked into an ENCRYPTED key texture and the shader
    /// decrypts them with a per-avatar, MBA-obfuscated keystream:
    ///
    ///   texel[vid] = ( h0(vid) ^ ks0(vid) , h1(vid) ^ ks1(vid) )          (baked)
    ///   ks_i(vid)  = agHash( vid ^ seed_i )     seed_i obfuscated per avatar (MBA)
    ///
    /// The shader loads the texel, XORs the keystream back out, and derives (a,b) — so
    /// the mesh scramble and reconstruction are BIT-IDENTICAL to the plain path (proven
    /// below: <see cref="Decode"/> == <see cref="CovariantScramble.CoeffsFor"/>), but the
    /// offsets no longer live in a readable expression. To reverse it offline a thief
    /// must dump the key texture AND reverse the keystream (whose operands depend on the
    /// runtime vid, so the MBA can't be constant-folded) AND XOR-decrypt — per avatar,
    /// because the key texture, the keystream seeds and the obfuscation are all keyed to
    /// the avatar seed. Cracking one avatar gives no help for the next.
    ///
    /// Pure arithmetic + a string emitter, no UnityEngine, so the encode/decode is
    /// dotnet-proven offline. The Unity-side texture creation + material binding (which
    /// changes the shader) lives in the installer and is the one step that still needs a
    /// GPU compile/render check.
    /// </summary>
    public static class CovariantKeyTable
    {
        /// <summary>Per-avatar keystream seeds (two, for the h0 and h1 channels).</summary>
        public static void KeystreamSeeds(uint seed32, out uint sa, out uint sb)
        {
            sa = CovariantScramble.AgHash32(seed32 ^ 0x5bd1e995u);
            sb = CovariantScramble.AgHash32(seed32 ^ 0x1b873593u);
        }

        /// <summary>Bake the encrypted per-vertex table: data[vid*2 + {0,1}] =
        /// h{0,1}(vid) XOR keystream. Two uint channels per vertex (→ RG32_UInt).</summary>
        public static uint[] Encode(uint seed32, int count)
        {
            KeystreamSeeds(seed32, out uint sa, out uint sb);
            var data = new uint[count * 2];
            unchecked
            {
                for (uint vid = 0; vid < count; vid++)
                {
                    uint s = vid + seed32;
                    uint h0 = CovariantScramble.AgHash32(s);
                    uint h1 = CovariantScramble.AgHash32(s ^ 0x9e3779b9u);
                    data[vid * 2] = h0 ^ CovariantScramble.AgHash32(vid ^ sa);
                    data[vid * 2 + 1] = h1 ^ CovariantScramble.AgHash32(vid ^ sb);
                }
            }
            return data;
        }

        /// <summary>CPU model of the GPU decode — recover (a,b) from the encrypted table
        /// exactly as the shader does. Used to PROVE, offline, that the key-table path
        /// reconstructs identically to the plain formula.</summary>
        public static void Decode(uint[] data, uint seed32, uint vid, double amp, out double a, out double b)
        {
            KeystreamSeeds(seed32, out uint sa, out uint sb);
            unchecked
            {
                uint h0 = data[vid * 2] ^ CovariantScramble.AgHash32(vid ^ sa);
                uint h1 = data[vid * 2 + 1] ^ CovariantScramble.AgHash32(vid ^ sb);
                a = ((h0 >> 8) / 16777216.0 * 2 - 1) * amp;
                b = ((h1 >> 8) / 16777216.0 * 2 - 1) * amp;
            }
        }

        /// <summary>Texture width for a vertex count (square-ish, power-of-two width).</summary>
        public static int WidthFor(int count)
        {
            int w = 64;
            while ((long)w * w < count) w <<= 1;
            return w;
        }

        /// <summary>
        /// Emit the self-contained decode HLSL the injector drops into each vertex
        /// program: samples the bound key texture at the vertex id, XORs out the
        /// MBA-obfuscated keystream, and reconstructs. `mba` (seeded per avatar) hides
        /// the keystream seeds; pass null for a readable-seed variant used only in tests.
        /// </summary>
        public static string EmitDecodeHlsl(string tag, uint seed32, double amp, int width, CovariantMba mba)
        {
            KeystreamSeeds(seed32, out uint sa, out uint sb);
            string ampLit = amp == System.Math.Floor(amp)
                ? amp.ToString("0.0", CultureInfo.InvariantCulture)
                : amp.ToString("R", CultureInfo.InvariantCulture);
            string saLit = mba != null ? mba.ObfuscateU32(sa) : "0x" + sa.ToString("x8") + "u";
            string sbLit = mba != null ? mba.ObfuscateU32(sb) : "0x" + sb.ToString("x8") + "u";
            string w = ((uint)width).ToString(CultureInfo.InvariantCulture) + "u";
            return
                "\n" +
                "            uint AG_" + tag + "_hash(uint x) {\n" +
                "                x ^= x >> 16u; x *= 0x7feb352du;\n" +
                "                x ^= x >> 15u; x *= 0x846ca68bu;\n" +
                "                x ^= x >> 16u; return x;\n" +
                "            }\n" +
                "            Texture2D AG_" + tag + "_Key;\n" +
                "            float3 AG_" + tag + "_Reconstruct(float3 p, float3 nrm, float3 tan, uint vid) {\n" +
                // RG32F texel holds the raw encrypted bits; asuint reinterprets them (a .Load
                // point-fetch preserves the bit pattern — no filtering, no NaN flush).
                "                uint2 e = asuint(AG_" + tag + "_Key.Load(int3(int(vid % " + w + "), int(vid / " + w + "), 0)).xy);\n" +
                "                uint h0 = e.x ^ AG_" + tag + "_hash(vid ^ " + saLit + ");\n" +
                "                uint h1 = e.y ^ AG_" + tag + "_hash(vid ^ " + sbLit + ");\n" +
                "                float a = (((float)(h0 >> 8u)) * (1.0 / 16777216.0) * 2.0 - 1.0) * " + ampLit + ";\n" +
                "                float b = (((float)(h1 >> 8u)) * (1.0 / 16777216.0) * 2.0 - 1.0) * " + ampLit + ";\n" +
                "                return p - a * nrm - b * tan;\n" +
                "            }";
        }
    }
}
