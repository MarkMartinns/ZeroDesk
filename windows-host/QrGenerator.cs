using System;
using System.Drawing;
using System.Text;

namespace ZeroDeskHost
{
    /// <summary>
    /// Minimal pure-C# ISO/IEC 18004 QR Code generator (Byte mode, ECC Level L, Versions 1..10).
    /// Zero external dependencies — generates crisp QR bitmaps for instant Android pairing!
    /// </summary>
    public static class QrGenerator
    {
        // Version 1..10 capacities for ECC Level L (total codewords, ecc codewords per block, num blocks)
        // For Versions 1..10 Level L:
        // V1: 26 total, 19 data, 7 ecc (1 block)
        // V2: 44 total, 34 data, 10 ecc (1 block)
        // V3: 70 total, 55 data, 15 ecc (1 block)
        // V4: 100 total, 80 data, 20 ecc (1 block)
        // V5: 134 total, 108 data, 26 ecc (1 block)
        // V6: 172 total, 136 data, 36 ecc (2 blocks of 68 data + 18 ecc)
        // V7: 196 total, 156 data, 40 ecc (2 blocks of 78 data + 20 ecc)
        // V8: 242 total, 194 data, 48 ecc (2 blocks of 97 data + 24 ecc)
        // V9: 292 total, 232 data, 60 ecc (2 blocks of 116 data + 30 ecc)
        // V10: 346 total, 274 data, 72 ecc (2x68+2x69 data, 18 ecc each -> 4 blocks)
        private static readonly int[] DataCapL = { 0, 19, 34, 55, 80, 108, 136, 156, 194, 232 };
        private static readonly int[] EccPerBlockL = { 0, 7, 10, 15, 20, 26, 18, 20, 24, 30 };
        private static readonly int[] NumBlocksL = { 0, 1, 1, 1, 1, 1, 2, 2, 2, 2 };

        private static readonly int[][] AlignCoords = {
            new int[0],
            new int[0],
            new int[] { 6, 18 },
            new int[] { 6, 22 },
            new int[] { 6, 26 },
            new int[] { 6, 30 },
            new int[] { 6, 34 },
            new int[] { 6, 22, 38 },
            new int[] { 6, 24, 42 },
            new int[] { 6, 26, 46 }
        };

        // Precomputed 15-bit BCH format strings for ECC Level L (01) and masks 0..7 (already XORed with 0x5412)
        private static readonly int[] FormatBitsL = {
            0x77C4, 0x72F3, 0x7DAA, 0x789D, 0x662F, 0x6318, 0x6C41, 0x6976
        };

        // Precomputed 18-bit version info for V7..V9
        private static readonly int[] VersionBits = {
            0, 0, 0, 0, 0, 0, 0, 0x07C94, 0x085BC, 0x09A99
        };

        public static Bitmap RenderBitmap(string text, int pixelsPerModule = 5, int quietZone = 3)
        {
            bool[,] matrix = Encode(text);
            int n = matrix.GetLength(0);
            int size = (n + quietZone * 2) * pixelsPerModule;
            var bmp = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.White);
                using (var br = new SolidBrush(Color.FromArgb(18, 20, 28)))
                {
                    for (int y = 0; y < n; y++)
                    {
                        for (int x = 0; x < n; x++)
                        {
                            if (matrix[y, x])
                            {
                                g.FillRectangle(br, (x + quietZone) * pixelsPerModule, (y + quietZone) * pixelsPerModule, pixelsPerModule, pixelsPerModule);
                            }
                        }
                    }
                }
            }
            return bmp;
        }

        public static bool[,] Encode(string text)
        {
            byte[] payload = Encoding.UTF8.GetBytes(text);
            int ver = 1;
            while (ver <= 9 && (payload.Length + 3) > DataCapL[ver]) ver++;
            if (ver > 9) throw new ArgumentException("QR payload too long");

            int dataCap = DataCapL[ver];
            int eccLen = EccPerBlockL[ver];
            int blocks = NumBlocksL[ver];

            // 1. Encode bit stream: Mode 0100 (Byte), 8-bit length, payload, terminator, pad bytes
            byte[] dataCw = new byte[dataCap];
            int bitPos = 0;
            Action<int, int> appendBits = (val, count) =>
            {
                for (int i = count - 1; i >= 0; i--)
                {
                    if (((val >> i) & 1) != 0)
                        dataCw[bitPos >> 3] |= (byte)(1 << (7 - (bitPos & 7)));
                    bitPos++;
                }
            };

            appendBits(0x4, 4); // Byte mode
            appendBits(payload.Length, 8);
            for (int i = 0; i < payload.Length; i++) appendBits(payload[i], 8);
            int termBits = Math.Min(4, dataCap * 8 - bitPos);
            appendBits(0, termBits);
            while ((bitPos & 7) != 0) bitPos++;
            int byteIdx = bitPos >> 3;
            byte pad = 0xEC;
            while (byteIdx < dataCap)
            {
                dataCw[byteIdx++] = pad;
                pad = (pad == 0xEC) ? (byte)0x11 : (byte)0xEC;
            }

            // 2. Reed-Solomon ECC per block and interleave
            int cwPerBlock = dataCap / blocks;
            byte[][] dataBlocks = new byte[blocks][];
            byte[][] eccBlocks = new byte[blocks][];
            byte[] genPoly = RsGeneratorPoly(eccLen);

            for (int b = 0; b < blocks; b++)
            {
                dataBlocks[b] = new byte[cwPerBlock];
                Buffer.BlockCopy(dataCw, b * cwPerBlock, dataBlocks[b], 0, cwPerBlock);
                eccBlocks[b] = RsComputeRemainder(dataBlocks[b], genPoly);
            }

            byte[] finalCw = new byte[dataCap + eccLen * blocks];
            int fi = 0;
            for (int i = 0; i < cwPerBlock; i++)
                for (int b = 0; b < blocks; b++) finalCw[fi++] = dataBlocks[b][i];
            for (int i = 0; i < eccLen; i++)
                for (int b = 0; b < blocks; b++) finalCw[fi++] = eccBlocks[b][i];

            // 3. Build matrix & function patterns
            int size = ver * 4 + 17;
            bool[,] modules = new bool[size, size];
            bool[,] isFunc = new bool[size, size];

            DrawFinder(modules, isFunc, 0, 0);
            DrawFinder(modules, isFunc, size - 7, 0);
            DrawFinder(modules, isFunc, 0, size - 7);

            // Timing patterns
            for (int i = 8; i < size - 8; i++)
            {
                SetFunc(modules, isFunc, i, 6, (i & 1) == 0);
                SetFunc(modules, isFunc, 6, i, (i & 1) == 0);
            }

            // Alignment patterns
            int[] ac = AlignCoords[ver];
            for (int i = 0; i < ac.Length; i++)
            {
                for (int j = 0; j < ac.Length; j++)
                {
                    if ((i == 0 && j == 0) || (i == 0 && j == ac.Length - 1) || (i == ac.Length - 1 && j == 0)) continue;
                    DrawAlignment(modules, isFunc, ac[i], ac[j]);
                }
            }

            // Dark module & reserve format info areas
            SetFunc(modules, isFunc, 8, size - 8, true);
            ReserveFormat(isFunc, size);
            if (ver >= 7) DrawVersionInfo(modules, isFunc, size, VersionBits[ver]);

            // 4. Place data bits in upward/downward zigzag
            int totalBits = finalCw.Length * 8;
            int bi = 0;
            bool upward = true;
            for (int right = size - 1; right >= 1; right -= 2)
            {
                if (right == 6) right = 5;
                for (int vert = 0; vert < size; vert++)
                {
                    int y = upward ? (size - 1 - vert) : vert;
                    for (int j = 0; j < 2; j++)
                    {
                        int x = right - j;
                        if (!isFunc[y, x])
                        {
                            bool bit = false;
                            if (bi < totalBits)
                            {
                                bit = ((finalCw[bi >> 3] >> (7 - (bi & 7))) & 1) != 0;
                                bi++;
                            }
                            modules[y, x] = bit;
                        }
                    }
                }
                upward = !upward;
            }

            // 5. Pick best mask (0..7)
            int bestMask = 0;
            int bestPenalty = int.MaxValue;
            bool[,] bestMat = null;

            for (int m = 0; m < 8; m++)
            {
                bool[,] cand = (bool[,])modules.Clone();
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        if (!isFunc[y, x] && MaskCondition(m, y, x))
                            cand[y, x] = !cand[y, x];
                    }
                }
                DrawFormatBits(cand, size, FormatBitsL[m]);
                int pen = ComputePenalty(cand, size);
                if (pen < bestPenalty)
                {
                    bestPenalty = pen;
                    bestMask = m;
                    bestMat = cand;
                }
            }

            return bestMat;
        }

        private static void SetFunc(bool[,] m, bool[,] f, int x, int y, bool dark)
        {
            int n = m.GetLength(0);
            if (x >= 0 && y >= 0 && x < n && y < n)
            {
                m[y, x] = dark;
                f[y, x] = true;
            }
        }

        private static void DrawFinder(bool[,] m, bool[,] f, int ox, int oy)
        {
            for (int dy = -1; dy <= 7; dy++)
            {
                for (int dx = -1; dx <= 7; dx++)
                {
                    int dist = Math.Max(Math.Abs(dx - 3), Math.Abs(dy - 3));
                    bool dark = (dist == 0 || dist == 1 || dist == 3);
                    if (dx < 0 || dy < 0 || dx > 6 || dy > 6) dark = false;
                    SetFunc(m, f, ox + dx, oy + dy, dark);
                }
            }
        }

        private static void DrawAlignment(bool[,] m, bool[,] f, int cx, int cy)
        {
            for (int dy = -2; dy <= 2; dy++)
                for (int dx = -2; dx <= 2; dx++)
                    SetFunc(m, f, cx + dx, cy + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
        }

        private static void ReserveFormat(bool[,] f, int n)
        {
            for (int i = 0; i <= 8; i++)
            {
                if (i != 6) { f[8, i] = true; f[i, 8] = true; }
            }
            for (int i = 0; i < 8; i++) f[8, n - 1 - i] = true;
            for (int i = 0; i < 7; i++) f[n - 1 - i, 8] = true;
        }

        private static void DrawFormatBits(bool[,] m, int n, int bits)
        {
            // Bit 14 is MSB (first placed)
            int[] x1 = { 0, 1, 2, 3, 4, 5, 7, 8, 8, 8, 8, 8, 8, 8, 8 };
            int[] y1 = { 8, 8, 8, 8, 8, 8, 8, 8, 7, 5, 4, 3, 2, 1, 0 };
            for (int i = 0; i < 15; i++)
            {
                bool dark = ((bits >> (14 - i)) & 1) != 0;
                m[y1[i], x1[i]] = dark;
                if (i < 7) m[n - 1 - i, 8] = dark;
                else m[8, n - 15 + i] = dark;
            }
        }

        private static void DrawVersionInfo(bool[,] m, bool[,] f, int n, int bits)
        {
            for (int i = 0; i < 18; i++)
            {
                bool dark = ((bits >> i) & 1) != 0;
                int a = n - 11 + (i % 3);
                int b = i / 3;
                SetFunc(m, f, a, b, dark);
                SetFunc(m, f, b, a, dark);
            }
        }

        private static bool MaskCondition(int mask, int r, int c)
        {
            switch (mask)
            {
                case 0: return ((r + c) & 1) == 0;
                case 1: return (r & 1) == 0;
                case 2: return (c % 3) == 0;
                case 3: return ((r + c) % 3) == 0;
                case 4: return (((r / 2) + (c / 3)) & 1) == 0;
                case 5: return ((r * c) % 2 + (r * c) % 3) == 0;
                case 6: return (((r * c) % 2 + (r * c) % 3) & 1) == 0;
                default: return (((r + c) % 2 + (r * c) % 3) & 1) == 0;
            }
        }

        private static int ComputePenalty(bool[,] m, int n)
        {
            int pen = 0;
            for (int y = 0; y < n; y++)
            {
                int run = 1;
                for (int x = 1; x < n; x++)
                {
                    if (m[y, x] == m[y, x - 1]) run++;
                    else { if (run >= 5) pen += run - 2; run = 1; }
                }
                if (run >= 5) pen += run - 2;
            }
            for (int x = 0; x < n; x++)
            {
                int run = 1;
                for (int y = 1; y < n; y++)
                {
                    if (m[y, x] == m[y - 1, x]) run++;
                    else { if (run >= 5) pen += run - 2; run = 1; }
                }
                if (run >= 5) pen += run - 2;
            }
            for (int y = 0; y < n - 1; y++)
                for (int x = 0; x < n - 1; x++)
                    if (m[y, x] == m[y, x + 1] && m[y, x] == m[y + 1, x] && m[y, x] == m[y + 1, x + 1]) pen += 3;
            return pen;
        }

        private static byte GfMul(byte x, byte y)
        {
            int z = 0;
            for (int i = 7; i >= 0; i--)
            {
                z = (z << 1) ^ ((z >> 7) * 0x11D);
                z ^= ((y >> i) & 1) * x;
            }
            return (byte)z;
        }

        private static byte[] RsGeneratorPoly(int degree)
        {
            byte[] res = new byte[degree];
            res[degree - 1] = 1;
            byte root = 1;
            for (int i = 0; i < degree; i++)
            {
                for (int j = 0; j < degree; j++)
                {
                    res[j] = GfMul(res[j], root);
                    if (j + 1 < degree) res[j] ^= res[j + 1];
                }
                root = GfMul(root, 0x02);
            }
            return res;
        }

        private static byte[] RsComputeRemainder(byte[] data, byte[] gen)
        {
            byte[] rem = new byte[gen.Length];
            for (int i = 0; i < data.Length; i++)
            {
                byte factor = (byte)(data[i] ^ rem[0]);
                Buffer.BlockCopy(rem, 1, rem, 0, rem.Length - 1);
                rem[rem.Length - 1] = 0;
                for (int j = 0; j < gen.Length; j++)
                    rem[j] ^= GfMul(gen[j], factor);
            }
            return rem;
        }
    }
}
