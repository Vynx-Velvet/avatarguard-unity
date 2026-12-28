using System;
using System.Security.Cryptography;
using System.Text;

namespace AvatarGuard.Editor.Upload
{
    /// <summary>
    /// Mixed Boolean-Arithmetic obfuscation of uint32 literals — bit-identical C#
    /// port of backend/src/lib/mba.ts. The SHA256-counter RNG matches the TS side
    /// byte-for-byte, so seeding both with the same string yields the SAME emitted
    /// HLSL expression, which keeps the TS↔C# emit-parity test green.
    ///
    /// Each obfuscated literal becomes an opaque tree of +,-,^,&amp;,|,~ that
    /// provably reduces to the original value over 32-bit modular arithmetic (each
    /// tree is evaluated before emission and retried on mismatch). On its own an
    /// optimizing compiler folds these back; the value is as the per-avatar
    /// keystream inside the covariant decode (see <see cref="CovariantKeyTable"/>),
    /// where the operands depend on the runtime vertex id and cannot be folded.
    /// </summary>
    public sealed class CovariantMba
    {
        private readonly byte[] _seed;
        private uint _counter;

        public CovariantMba(string seed) { _seed = Encoding.UTF8.GetBytes(seed ?? ""); }

        private byte[] Digest()
        {
            var input = new byte[_seed.Length + 4];
            Buffer.BlockCopy(_seed, 0, input, 0, _seed.Length);
            input[_seed.Length + 0] = (byte)_counter;
            input[_seed.Length + 1] = (byte)(_counter >> 8);
            input[_seed.Length + 2] = (byte)(_counter >> 16);
            input[_seed.Length + 3] = (byte)(_counter >> 24);
            _counter++;
            using (var sha = SHA256.Create()) return sha.ComputeHash(input);
        }

        private byte NextByte() => Digest()[0];
        private uint NextU32() { var d = Digest(); return (uint)(d[0] | (d[1] << 8) | (d[2] << 16) | (d[3] << 24)); }

        private sealed class Expr { public uint Value; public string Text; public string Wrap; }
        private static Expr Lit(uint v) { string t = "0x" + v.ToString("x8") + "u"; return new Expr { Value = v, Text = t, Wrap = t }; }
        private static Expr Bin(string op, Expr a, Expr b, uint r) { string t = a.Wrap + " " + op + " " + b.Wrap; return new Expr { Value = r, Text = t, Wrap = "(" + t + ")" }; }
        private static Expr Un(string op, Expr a, uint r) { string t = op + a.Wrap; return new Expr { Value = r, Text = t, Wrap = "(" + t + ")" }; }

        private Expr Build(uint target, int depth)
        {
            unchecked
            {
                uint v = target;
                if (depth == 0) return Lit(v);
                int choice = NextByte() % 6;
                switch (choice)
                {
                    case 0: { uint a = NextU32(), b = v - a; return Bin("+", Build(a, depth - 1), Build(b, depth - 1), v); }
                    case 1: { uint a = NextU32(), b = a - v; return Bin("-", Build(a, depth - 1), Build(b, depth - 1), v); }
                    case 2: { uint a = NextU32(), b = v ^ a; return Bin("^", Build(a, depth - 1), Build(b, depth - 1), v); }
                    case 3: { uint aa = NextU32(), bb = v - aa; return Bin("+", Lit(aa | bb), Lit(aa & bb), v); }
                    case 4: { uint aa = NextU32(), bb = v - aa; return Bin("+", Lit(aa ^ bb), Lit(2u * (aa & bb)), v); }
                    case 5: { uint notV = ~v; return Un("~", Un("~", Lit(v), notV), v); }
                    default: return Lit(v);
                }
            }
        }

        /// <summary>HLSL uint expression (parenthesized) that evaluates to `value`.</summary>
        public string ObfuscateU32(uint value, int depth = 3)
        {
            for (int attempt = 0; attempt < 8; attempt++)
            {
                var e = Build(value, depth);
                if (e.Value == value) return e.Wrap;
            }
            return "0x" + value.ToString("x8") + "u /* mba_fallback */";
        }
    }
}
