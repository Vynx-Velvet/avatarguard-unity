using System;
using System.Security.Cryptography;

namespace AvatarGuard.Editor.Upload
{
    /// <summary>
    /// Client-side embed of the UV watermark, the TRACEABILITY backstop. Nothing can
    /// stop a GPU capture (RenderDoc) from reading the shape the shader rebuilds, so the
    /// mesh itself carries a signature the server can find in a rip.
    ///
    /// Only UVs are marked here. A capture is posed and re-exported, which wipes out
    /// anything hidden in vertex positions, while UVs have to survive or the texture
    /// stops fitting. Marking them also moves nothing in the world.
    ///
    /// Mirrors the UV half of backend/src/lib/watermark.ts (qimEmbed, sha256Stream,
    /// selectUvCells, uvCell); see there for what the mark survives. The server only
    /// detects, with the same per-avatar salt it handed out, so both sides must pick
    /// the same texture cells and snap to the same lattice.
    ///
    /// Pure arithmetic + System.Security.Cryptography, no UnityEngine, so it is
    /// unit-testable standalone.
    /// </summary>
    public static class CovariantWatermark
    {
        // Lattice step. The nudge is at most half of it: 5e-5 of the texture, ~0.2 texel at 4096.
        public const double UV_Q = 0.0001;
        const int UV_CELLS = 256;                // texture cells per UV unit
        const int UV_SIDE = UV_CELLS / 2 + 1;    // cells per axis once folded around 0.5
        const int UV_MARKED_BELOW = 51;          // of 256: ~20% of cells are marked

        /// <summary>Snap value onto the QIM lattice for `bit` (cosets +/- Q/4).
        /// Math.Floor(x + 0.5) reproduces JS Math.round (half toward +inf), which
        /// is what watermark.ts uses — plain Math.Round is banker's rounding and
        /// would drift.</summary>
        public static double QimEmbed(double value, int bit, double q)
        {
            double d = bit == 1 ? q / 4 : -q / 4;
            return Math.Floor((value - d) / q + 0.5) * q + d;
        }

        /// <summary>Counter-mode SHA256 stream, identical to watermark.ts
        /// sha256Stream: digest = SHA256(seed || counterLE_u32), read as a
        /// little-endian u32 stream, counter++ each 32-byte refill.</summary>
        public sealed class Sha256Stream
        {
            readonly byte[] _seed;
            uint _counter;
            byte[] _buf = Array.Empty<byte>();
            int _off;

            public Sha256Stream(byte[] seed) { _seed = seed; }

            void Refill()
            {
                var input = new byte[_seed.Length + 4];
                Buffer.BlockCopy(_seed, 0, input, 0, _seed.Length);
                input[_seed.Length + 0] = (byte)(_counter);
                input[_seed.Length + 1] = (byte)(_counter >> 8);
                input[_seed.Length + 2] = (byte)(_counter >> 16);
                input[_seed.Length + 3] = (byte)(_counter >> 24);
                _counter++;
                using (var sha = SHA256.Create()) _buf = sha.ComputeHash(input);
                _off = 0;
            }

            public uint NextU32()
            {
                if (_off + 4 > _buf.Length) Refill();
                uint v = (uint)(_buf[_off] | (_buf[_off + 1] << 8) | (_buf[_off + 2] << 16) | (_buf[_off + 3] << 24));
                _off += 4;
                return v;
            }
        }

        /// <summary>Expand bytes to an LSB-first bit array (mirrors bitsOf()).</summary>
        public static byte[] BitsOf(byte[] buf)
        {
            var bits = new byte[buf.Length * 8];
            for (int i = 0; i < buf.Length; i++)
                for (int b = 0; b < 8; b++) bits[i * 8 + b] = (byte)((buf[i] >> b) & 1);
            return bits;
        }

        /// <summary>
        /// Mark UV0 (xy pairs) in place, on the ~20% of texture cells the salt selects.
        /// `payloadBits` is LSB-first (use BitsOf on the 16-byte server payload tag).
        /// Returns how many UVs were marked.
        /// </summary>
        public static int ApplyWatermark(float[] uv, byte[] payloadBits, byte[] salt)
        {
            if (uv == null || payloadBits == null || payloadBits.Length == 0) return 0;
            var cells = SelectUvCells(salt);
            int marked = 0;
            for (int i = 0; i + 1 < uv.Length; i += 2)
            {
                int cell = FoldToCell(uv[i + 1]) * UV_SIDE + FoldToCell(uv[i]);
                if (cell < 0 || cell >= cells.Length || !cells[cell]) continue; // out of range = NaN UV
                for (int axis = 0; axis < 2; axis++)
                    uv[i + axis] = (float)QimEmbed(uv[i + axis], payloadBits[(cell * 2 + axis) % payloadBits.Length], UV_Q);
                marked++;
            }
            return marked;
        }

        /// <summary>Position lattice step the installer still passes in. Unused: see below.</summary>
        public const double POS_Q = 0.00016;

        /// <summary>The installer's call shape. Positions are left alone: a posed capture
        /// destroys a mark there, so it only ever moved vertices for nothing.</summary>
        public static void ApplyWatermark(float[] positions, float[] uv, int vertexCount, byte[] payloadBits, byte[] salt, double positionStep)
            => ApplyWatermark(uv, payloadBits, salt);

        static bool[] SelectUvCells(byte[] salt)
        {
            var seed = new byte[salt.Length + 2];
            Buffer.BlockCopy(salt, 0, seed, 0, salt.Length);
            seed[salt.Length] = (byte)'u'; seed[salt.Length + 1] = (byte)'v';
            var rng = new Sha256Stream(seed);
            var cells = new bool[UV_SIDE * UV_SIDE];
            uint r = 0;
            for (int i = 0; i < cells.Length; i++)
            {
                if (i % 4 == 0) r = rng.NextU32();
                cells[i] = (r & 255) < UV_MARKED_BELOW;
                r >>= 8;
            }
            return cells;
        }

        static int FoldToCell(double x)
        {
            double f = x - Math.Floor(x);
            return (int)(Math.Min(f, 1 - f) * UV_CELLS);
        }
    }
}
