using System;
using System.Collections.Generic;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace UnbarWindows
{
    // Minimal self-contained QR encoder (byte mode, error-correction
    // level M, versions 1-10) — just enough for the Telegram and
    // SOCKS5 links in the Device connection QR window so another
    // device can scan them. No external dependency. The algorithm follows the
    // QR specification (Reed-Solomon over GF(256), block interleaving,
    // mask penalty evaluation); it was verified against an
    // independent encoder (identical module matrix for the same
    // version/ECC/mask) and an independent decoder (zxing) on
    // synthetic links. The encoded text is never logged.
    public static class QrCode
    {
        private static readonly int[] EcPerBlock = { 10, 16, 26, 18, 24, 16, 18, 22, 22, 26 };
        private static readonly int[] NumBlocks = { 1, 1, 1, 2, 2, 4, 4, 4, 5, 5 };
        private static readonly int[][] AlignmentCenters =
        {
            new int[0],
            new[] { 6, 18 }, new[] { 6, 22 }, new[] { 6, 26 }, new[] { 6, 30 },
            new[] { 6, 34 }, new[] { 6, 22, 38 }, new[] { 6, 24, 42 },
            new[] { 6, 26, 46 }, new[] { 6, 28, 50 }
        };

        // Returns the module matrix [y, x], true = dark. Throws
        // ArgumentException when the text fits no supported version.
        public static bool[,] Encode(string text)
        {
            byte[] data = Encoding.UTF8.GetBytes(text ?? string.Empty);
            int version = 0;
            for (int v = 1; v <= 10; v++)
            {
                int header = 4 + (v <= 9 ? 8 : 16);
                if (header + data.Length * 8 <= DataCodewords(v) * 8)
                {
                    version = v;
                    break;
                }
            }
            if (version == 0)
                throw new ArgumentException("Text is too long for a QR code.", nameof(text));

            var bits = new List<bool>();
            AppendBits(bits, 0x4, 4);
            AppendBits(bits, data.Length, version <= 9 ? 8 : 16);
            foreach (byte b in data) AppendBits(bits, b, 8);
            int capacity = DataCodewords(version) * 8;
            AppendBits(bits, 0, Math.Min(4, capacity - bits.Count));
            AppendBits(bits, 0, (8 - bits.Count % 8) % 8);
            int pad = 0xEC;
            while (bits.Count < capacity)
            {
                AppendBits(bits, pad, 8);
                pad ^= 0xEC ^ 0x11;
            }
            var dataBytes = new byte[bits.Count / 8];
            for (int i = 0; i < dataBytes.Length; i++)
            {
                int value = 0;
                for (int j = 0; j < 8; j++)
                    value = (value << 1) | (bits[i * 8 + j] ? 1 : 0);
                dataBytes[i] = (byte)value;
            }

            // Split into blocks, add Reed-Solomon ECC, interleave.
            int numBlocks = NumBlocks[version - 1];
            int ecLength = EcPerBlock[version - 1];
            int total = TotalCodewords(version);
            int shortBlockLength = total / numBlocks;
            int longBlocks = total % numBlocks;
            byte[] divisor = ReedSolomonDivisor(ecLength);
            var blocks = new List<byte[]>();
            int offset = 0;
            for (int i = 0; i < numBlocks; i++)
            {
                int dataLength = shortBlockLength - ecLength
                    + (i >= numBlocks - longBlocks ? 1 : 0);
                var block = new byte[shortBlockLength + 1];
                Array.Copy(dataBytes, offset, block, 0, dataLength);
                offset += dataLength;
                byte[] ecc = ReedSolomonRemainder(block, dataLength, divisor);
                // Short blocks carry one pad byte at the data/ECC seam
                // which the interleave below skips.
                int eccStart = dataLength + (i < numBlocks - longBlocks ? 1 : 0);
                Array.Copy(ecc, 0, block, eccStart, ecc.Length);
                blocks.Add(block);
            }
            var codewords = new List<byte>();
            for (int i = 0; i < blocks[0].Length; i++)
            {
                for (int j = 0; j < blocks.Count; j++)
                {
                    if (i != shortBlockLength - ecLength || j >= numBlocks - longBlocks)
                        codewords.Add(blocks[j][i]);
                }
            }

            var dataBits = new List<bool>();
            foreach (byte b in codewords) AppendBits(dataBits, b, 8);
            AppendBits(dataBits, 0, 7); // remainder bits (placement stops at the edge)
            return Draw(version, dataBits);
        }

        // Renders the matrix black on white with a 4-module quiet zone
        // at an integer scale, crisp at any dialog size / theme.
        public static BitmapSource ToBitmap(bool[,] modules, int scale)
        {
            int size = modules.GetLength(0);
            int quiet = 4;
            int pixels = (size + quiet * 2) * scale;
            var buffer = new byte[pixels * pixels * 4];
            for (int i = 0; i < buffer.Length; i++) buffer[i] = 255;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    if (!modules[y, x]) continue;
                    for (int dy = 0; dy < scale; dy++)
                    {
                        int row = ((y + quiet) * scale + dy) * pixels;
                        for (int dx = 0; dx < scale; dx++)
                        {
                            int index = (row + (x + quiet) * scale + dx) * 4;
                            buffer[index] = 0;
                            buffer[index + 1] = 0;
                            buffer[index + 2] = 0;
                            buffer[index + 3] = 255;
                        }
                    }
                }
            }
            var bitmap = BitmapSource.Create(pixels, pixels, 96, 96,
                PixelFormats.Bgra32, null, buffer, pixels * 4);
            bitmap.Freeze();
            return bitmap;
        }

        private static int TotalCodewords(int version)
        {
            int result = (16 * version + 128) * version + 64;
            if (version >= 2)
            {
                int numAlign = version / 7 + 2;
                result -= (25 * numAlign - 10) * numAlign - 55;
                if (version >= 7) result -= 36;
            }
            return result / 8;
        }

        private static int DataCodewords(int version)
        {
            return TotalCodewords(version) - EcPerBlock[version - 1] * NumBlocks[version - 1];
        }

        private static void AppendBits(List<bool> bits, int value, int length)
        {
            for (int i = length - 1; i >= 0; i--)
                bits.Add(((value >> i) & 1) != 0);
        }

        private static int GfMultiply(int x, int y)
        {
            int z = 0;
            for (int i = 7; i >= 0; i--)
            {
                z = (z << 1) ^ ((z >> 7) * 0x11D);
                if (((y >> i) & 1) != 0) z ^= x;
            }
            return z;
        }

        private static byte[] ReedSolomonDivisor(int degree)
        {
            var result = new byte[degree];
            result[degree - 1] = 1;
            int root = 1;
            for (int i = 0; i < degree; i++)
            {
                for (int j = 0; j < result.Length; j++)
                {
                    result[j] = (byte)GfMultiply(result[j], root);
                    if (j + 1 < result.Length) result[j] ^= result[j + 1];
                }
                root = GfMultiply(root, 0x02);
            }
            return result;
        }

        private static byte[] ReedSolomonRemainder(byte[] data, int dataLength, byte[] divisor)
        {
            var result = new byte[divisor.Length];
            for (int i = 0; i < dataLength; i++)
            {
                int factor = data[i] ^ result[0];
                Array.Copy(result, 1, result, 0, result.Length - 1);
                result[result.Length - 1] = 0;
                for (int j = 0; j < divisor.Length; j++)
                    result[j] ^= (byte)GfMultiply(divisor[j], factor);
            }
            return result;
        }

        private static bool[,] Draw(int version, List<bool> dataBits)
        {
            int size = version * 4 + 17;
            var modules = new bool[size, size];
            var isFunction = new bool[size, size];

            Action<int, int, bool> setFunction = (x, y, dark) =>
            {
                if (x >= 0 && x < size && y >= 0 && y < size)
                {
                    modules[y, x] = dark;
                    isFunction[y, x] = true;
                }
            };

            for (int i = 0; i < size; i++)
            {
                setFunction(6, i, i % 2 == 0);
                setFunction(i, 6, i % 2 == 0);
            }
            int[][] finders =
            {
                new[] { 3, 3 }, new[] { size - 4, 3 }, new[] { 3, size - 4 }
            };
            foreach (int[] center in finders)
            {
                for (int dy = -4; dy <= 4; dy++)
                {
                    for (int dx = -4; dx <= 4; dx++)
                    {
                        int distance = Math.Max(Math.Abs(dx), Math.Abs(dy));
                        setFunction(center[0] + dx, center[1] + dy,
                            distance != 2 && distance != 4);
                    }
                }
            }
            int[] align = AlignmentCenters[version - 1];
            for (int i = 0; i < align.Length; i++)
            {
                for (int j = 0; j < align.Length; j++)
                {
                    bool corner = (i == 0 && j == 0)
                        || (i == 0 && j == align.Length - 1)
                        || (i == align.Length - 1 && j == 0);
                    if (corner) continue;
                    for (int dy = -2; dy <= 2; dy++)
                    {
                        for (int dx = -2; dx <= 2; dx++)
                        {
                            setFunction(align[j] + dx, align[i] + dy,
                                Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
                        }
                    }
                }
            }
            // Reserve format information.
            for (int i = 0; i < 6; i++) setFunction(8, i, false);
            setFunction(8, 7, false);
            setFunction(8, 8, false);
            setFunction(7, 8, false);
            for (int i = 9; i < 15; i++) setFunction(14 - i, 8, false);
            for (int i = 0; i < 8; i++) setFunction(size - 1 - i, 8, false);
            for (int i = 8; i < 15; i++) setFunction(8, size - 15 + i, false);
            setFunction(8, size - 8, true);
            // Version information (versions 7+).
            if (version >= 7)
            {
                int remainder = version;
                for (int i = 0; i < 12; i++)
                    remainder = (remainder << 1) ^ ((remainder >> 11) * 0x1F25);
                int versionBits = version << 12 | remainder;
                for (int i = 0; i < 18; i++)
                {
                    bool bit = ((versionBits >> i) & 1) != 0;
                    setFunction(size - 11 + i % 3, i / 3, bit);
                    setFunction(i / 3, size - 11 + i % 3, bit);
                }
            }

            // Data bits in the two-column zigzag from the bottom right.
            int bitIndex = 0;
            for (int right = size - 1; right >= 1; right -= 2)
            {
                if (right == 6) right = 5;
                for (int vertical = 0; vertical < size; vertical++)
                {
                    for (int j = 0; j < 2; j++)
                    {
                        int x = right - j;
                        bool upward = ((right + 1) & 2) == 0;
                        int y = upward ? size - 1 - vertical : vertical;
                        if (!isFunction[y, x] && bitIndex < dataBits.Count)
                        {
                            modules[y, x] = dataBits[bitIndex];
                            bitIndex++;
                        }
                    }
                }
            }

            // Pick the mask with the lowest penalty score.
            bool[,] best = null;
            int bestPenalty = int.MaxValue;
            for (int mask = 0; mask < 8; mask++)
            {
                var candidate = (bool[,])modules.Clone();
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        if (!isFunction[y, x] && MaskBit(mask, x, y))
                            candidate[y, x] = !candidate[y, x];
                    }
                }
                DrawFormat(candidate, size, mask);
                int penalty = Penalty(candidate, size);
                if (penalty < bestPenalty)
                {
                    bestPenalty = penalty;
                    best = candidate;
                }
            }
            return best;
        }

        private static bool MaskBit(int mask, int x, int y)
        {
            switch (mask)
            {
                case 0: return (x + y) % 2 == 0;
                case 1: return y % 2 == 0;
                case 2: return x % 3 == 0;
                case 3: return (x + y) % 3 == 0;
                case 4: return (x / 3 + y / 2) % 2 == 0;
                case 5: return x * y % 2 + x * y % 3 == 0;
                case 6: return (x * y % 2 + x * y % 3) % 2 == 0;
                default: return ((x + y) % 2 + x * y % 3) % 2 == 0;
            }
        }

        private static void DrawFormat(bool[,] modules, int size, int mask)
        {
            // ECC level M format indicator is 00, so data is just mask.
            int data = mask;
            int remainder = data;
            for (int i = 0; i < 10; i++)
                remainder = (remainder << 1) ^ ((remainder >> 9) * 0x537);
            int bits = ((data << 10) | remainder) ^ 0x5412;
            Func<int, bool> get = i => ((bits >> i) & 1) != 0;
            for (int i = 0; i < 6; i++) modules[i, 8] = get(i);
            modules[7, 8] = get(6);
            modules[8, 8] = get(7);
            modules[8, 7] = get(8);
            for (int i = 9; i < 15; i++) modules[8, 14 - i] = get(i);
            for (int i = 0; i < 8; i++) modules[8, size - 1 - i] = get(i);
            for (int i = 8; i < 15; i++) modules[size - 15 + i, 8] = get(i);
            modules[size - 8, 8] = true;
        }

        private static int Penalty(bool[,] modules, int size)
        {
            int result = 0;
            for (int y = 0; y < size; y++)
            {
                bool runColor = modules[y, 0];
                int run = 1;
                var history = new int[7];
                for (int x = 1; x < size; x++)
                {
                    if (modules[y, x] == runColor) run++;
                    else
                    {
                        result += RunPenalty(run, history);
                        runColor = modules[y, x];
                        run = 1;
                    }
                }
                result += TerminatePenalty(runColor, run, history, size);
            }
            for (int x = 0; x < size; x++)
            {
                bool runColor = modules[0, x];
                int run = 1;
                var history = new int[7];
                for (int y = 1; y < size; y++)
                {
                    if (modules[y, x] == runColor) run++;
                    else
                    {
                        result += RunPenalty(run, history);
                        runColor = modules[y, x];
                        run = 1;
                    }
                }
                result += TerminatePenalty(runColor, run, history, size);
            }
            for (int y = 0; y < size - 1; y++)
            {
                for (int x = 0; x < size - 1; x++)
                {
                    if (modules[y, x] == modules[y, x + 1]
                        && modules[y, x] == modules[y + 1, x]
                        && modules[y, x] == modules[y + 1, x + 1])
                        result += 3;
                }
            }
            int dark = 0;
            foreach (bool module in modules) if (module) dark++;
            int total = size * size;
            int k = (Math.Abs(dark * 20 - total * 10) + total - 1) / total - 1;
            result += k * 10;
            return result;
        }

        private static int RunPenalty(int run, int[] history)
        {
            Array.Copy(history, 0, history, 1, history.Length - 1);
            history[0] = run;
            return run < 5 ? 0 : 3 + (run - 5);
        }

        private static int TerminatePenalty(bool runColor, int run, int[] history, int size)
        {
            int result = 0;
            if (runColor)
            {
                result += RunPenalty(run, history);
                run = 0;
            }
            run += size;
            Array.Copy(history, 0, history, 1, history.Length - 1);
            history[0] = run;
            int n = history[1];
            bool core = n > 0 && history[2] == n && history[3] == n * 3
                && history[4] == n && history[5] == n;
            if (core && history[0] >= n * 4 && history[6] >= n) result += 40;
            if (core && history[6] >= n * 4 && history[0] >= n) result += 40;
            return result;
        }
    }
}
