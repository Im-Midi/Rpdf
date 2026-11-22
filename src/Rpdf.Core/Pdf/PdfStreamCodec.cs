using System.IO.Compression;

namespace Rpdf.Core.Pdf;

public static class PdfStreamCodec
{
    public static byte[] FlateEncode(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(data, 0, data.Length);
        }
        return ms.ToArray();
    }

    public static byte[] Decode(byte[] rawData, PdfDict? streamDict, Func<PdfObject?, PdfObject?> resolve)
    {
        if (rawData.Length == 0 || streamDict == null)
            return rawData;

        var filterObj = resolve(streamDict.Get("Filter"));
        if (filterObj == null)
            return rawData;

        var filters = new List<string>();
        if (filterObj is PdfName fn)
            filters.Add(fn.Value);
        else if (filterObj is PdfArray fa)
        {
            foreach (var item in fa.Items)
            {
                if (resolve(item) is PdfName n)
                    filters.Add(n.Value);
            }
        }

        var decodeParmsObj = resolve(streamDict.Get("DecodeParms"));
        var parmsList = new List<PdfDict?>();
        if (decodeParmsObj is PdfDict d)
            parmsList.Add(d);
        else if (decodeParmsObj is PdfArray pa)
        {
            foreach (var item in pa.Items)
                parmsList.Add(resolve(item) as PdfDict);
        }

        byte[] current = rawData;
        for (int i = 0; i < filters.Count; i++)
        {
            string filter = filters[i];
            PdfDict? parms = i < parmsList.Count ? parmsList[i] : null;
            current = DecodeSingle(current, filter, parms, resolve);
        }
        return current;
    }

    private static byte[] DecodeSingle(byte[] input, string filter, PdfDict? parms, Func<PdfObject?, PdfObject?> resolve)
    {
        byte[] decoded = filter switch
        {
            "FlateDecode" or "Fl" => FlateDecode(input),
            "ASCIIHexDecode" or "AHx" => AsciiHexDecode(input),
            "ASCII85Decode" or "A85" => Ascii85Decode(input),
            "LZWDecode" or "LZW" => LzwDecode(input, parms, resolve),
            "RunLengthDecode" or "RL" => RunLengthDecode(input),
            _ => input
        };

        if (parms != null && (filter is "FlateDecode" or "Fl" or "LZWDecode" or "LZW"))
        {
            int predictor = (resolve(parms.Get("Predictor")) as PdfInt)?.AsInt(1) ?? 1;
            if (predictor > 1)
            {
                int colors = (resolve(parms.Get("Colors")) as PdfInt)?.AsInt(1) ?? 1;
                int bpc = (resolve(parms.Get("BitsPerComponent")) as PdfInt)?.AsInt(8) ?? 8;
                int columns = (resolve(parms.Get("Columns")) as PdfInt)?.AsInt(1) ?? 1;
                decoded = ApplyPredictor(decoded, predictor, colors, bpc, columns);
            }
        }

        return decoded;
    }

    public static byte[] FlateDecode(byte[] input)
    {
        if (input.Length == 0)
            return input;

        try
        {
            using var src = new MemoryStream(input);
            using var zlib = new ZLibStream(src, CompressionMode.Decompress);
            using var dst = new MemoryStream();
            zlib.CopyTo(dst);
            return dst.ToArray();
        }
        catch
        {
            // Some PDF generators emit raw deflate stream or extra leading bytes.
            try
            {
                using var src = new MemoryStream(input);
                using var deflate = new DeflateStream(src, CompressionMode.Decompress);
                using var dst = new MemoryStream();
                deflate.CopyTo(dst);
                return dst.ToArray();
            }
            catch
            {
                if (input.Length > 2)
                {
                    try
                    {
                        using var src = new MemoryStream(input, 2, input.Length - 2);
                        using var deflate = new DeflateStream(src, CompressionMode.Decompress);
                        using var dst = new MemoryStream();
                        deflate.CopyTo(dst);
                        return dst.ToArray();
                    }
                    catch
                    {
                        return input;
                    }
                }
                return input;
            }
        }
    }

    private static byte[] ApplyPredictor(byte[] data, int predictor, int colors, int bpc, int columns)
    {
        if (predictor == 2)
        {
            if (bpc != 8)
                return data;
            int rowBytes = (columns * colors * bpc + 7) / 8;
            if (rowBytes <= 0) return data;
            var outBuf = (byte[])data.Clone();
            for (int row = 0; row + rowBytes <= outBuf.Length; row += rowBytes)
            {
                for (int col = colors; col < rowBytes; col++)
                {
                    outBuf[row + col] = (byte)(outBuf[row + col] + outBuf[row + col - colors]);
                }
            }
            return outBuf;
        }

        if (predictor >= 10 && predictor <= 15)
        {
            int bpp = Math.Max(1, (colors * bpc + 7) / 8);
            int rowBytes = (columns * colors * bpc + 7) / 8;
            int stride = rowBytes + 1;
            if (stride <= 1) return data;
            int rowCount = data.Length / stride;
            var output = new byte[rowCount * rowBytes];
            var prevRow = new byte[rowBytes];

            for (int r = 0; r < rowCount; r++)
            {
                int srcOff = r * stride;
                byte filterType = data[srcOff];
                int dstOff = r * rowBytes;

                for (int i = 0; i < rowBytes; i++)
                {
                    byte raw = data[srcOff + 1 + i];
                    byte left = i >= bpp ? output[dstOff + i - bpp] : (byte)0;
                    byte up = prevRow[i];
                    byte upLeft = i >= bpp ? prevRow[i - bpp] : (byte)0;

                    byte val = filterType switch
                    {
                        0 => raw,
                        1 => (byte)(raw + left),
                        2 => (byte)(raw + up),
                        3 => (byte)(raw + ((left + up) >> 1)),
                        4 => (byte)(raw + PaethPredictor(left, up, upLeft)),
                        _ => raw
                    };
                    output[dstOff + i] = val;
                }

                Buffer.BlockCopy(output, dstOff, prevRow, 0, rowBytes);
            }
            return output;
        }

        return data;
    }

    private static byte PaethPredictor(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return (byte)a;
        if (pb <= pc) return (byte)b;
        return (byte)c;
    }

    private static byte[] AsciiHexDecode(byte[] input)
    {
        using var ms = new MemoryStream();
        int hi = -1;
        foreach (byte b in input)
        {
            if (b == '>') break;
            int n = HexVal(b);
            if (n < 0) continue;
            if (hi < 0)
                hi = n;
            else
            {
                ms.WriteByte((byte)((hi << 4) | n));
                hi = -1;
            }
        }
        if (hi >= 0)
            ms.WriteByte((byte)(hi << 4));
        return ms.ToArray();
    }

    private static int HexVal(byte b)
    {
        if (b >= '0' && b <= '9') return b - '0';
        if (b >= 'a' && b <= 'f') return b - 'a' + 10;
        if (b >= 'A' && b <= 'F') return b - 'A' + 10;
        return -1;
    }

    private static byte[] Ascii85Decode(byte[] input)
    {
        using var ms = new MemoryStream();
        Span<uint> tuple = stackalloc uint[5];
        int count = 0;

        for (int i = 0; i < input.Length; i++)
        {
            byte c = input[i];
            if (c == '~' && i + 1 < input.Length && input[i + 1] == '>')
                break;
            if (c <= ' ')
                continue;
            if (c == 'z' && count == 0)
            {
                ms.WriteByte(0);
                ms.WriteByte(0);
                ms.WriteByte(0);
                ms.WriteByte(0);
                continue;
            }
            if (c < '!' || c > 'u')
                continue;

            tuple[count++] = (uint)(c - '!');
            if (count == 5)
            {
                uint val = (((tuple[0] * 85 + tuple[1]) * 85 + tuple[2]) * 85 + tuple[3]) * 85 + tuple[4];
                ms.WriteByte((byte)(val >> 24));
                ms.WriteByte((byte)(val >> 16));
                ms.WriteByte((byte)(val >> 8));
                ms.WriteByte((byte)val);
                count = 0;
            }
        }

        if (count > 1)
        {
            for (int j = count; j < 5; j++)
                tuple[j] = 84;
            uint val = (((tuple[0] * 85 + tuple[1]) * 85 + tuple[2]) * 85 + tuple[3]) * 85 + tuple[4];
            for (int j = 0; j < count - 1; j++)
                ms.WriteByte((byte)(val >> (24 - j * 8)));
        }

        return ms.ToArray();
    }

    private static byte[] LzwDecode(byte[] input, PdfDict? parms, Func<PdfObject?, PdfObject?> resolve)
    {
        int earlyChange = (resolve(parms?.Get("EarlyChange")) as PdfInt)?.AsInt(1) ?? 1;
        using var ms = new MemoryStream();
        var table = new List<byte[]>(4096);

        void ResetTable()
        {
            table.Clear();
            for (int i = 0; i < 256; i++)
                table.Add([(byte)i]);
            table.Add([]); // 256 Clear
            table.Add([]); // 257 EOD
        }

        ResetTable();
        int bitPos = 0;
        int codeLen = 9;
        int prevCode = -1;

        int ReadBits(int bits)
        {
            if (bitPos + bits > input.Length * 8) return -1;
            int val = 0;
            for (int i = 0; i < bits; i++)
            {
                int byteIdx = (bitPos + i) >> 3;
                int bitIdx = 7 - ((bitPos + i) & 7);
                val = (val << 1) | ((input[byteIdx] >> bitIdx) & 1);
            }
            bitPos += bits;
            return val;
        }

        while (true)
        {
            int code = ReadBits(codeLen);
            if (code < 0 || code == 257)
                break;

            if (code == 256)
            {
                ResetTable();
                codeLen = 9;
                prevCode = -1;
                continue;
            }

            byte[] entry;
            if (code < table.Count)
            {
                entry = table[code];
            }
            else if (code == table.Count && prevCode >= 0)
            {
                var prev = table[prevCode];
                entry = new byte[prev.Length + 1];
                Buffer.BlockCopy(prev, 0, entry, 0, prev.Length);
                entry[^1] = prev[0];
            }
            else
            {
                break;
            }

            ms.Write(entry, 0, entry.Length);

            if (prevCode >= 0 && table.Count < 4096)
            {
                var prev = table[prevCode];
                var next = new byte[prev.Length + 1];
                Buffer.BlockCopy(prev, 0, next, 0, prev.Length);
                next[^1] = entry[0];
                table.Add(next);

                int nextLimit = (1 << codeLen) - earlyChange;
                if (table.Count >= nextLimit && codeLen < 12)
                    codeLen++;
            }

            prevCode = code;
        }

        return ms.ToArray();
    }

    private static byte[] RunLengthDecode(byte[] input)
    {
        using var ms = new MemoryStream();
        int i = 0;
        while (i < input.Length)
        {
            int b = input[i++];
            if (b == 128) break;
            if (b < 128)
            {
                int count = Math.Min(b + 1, input.Length - i);
                ms.Write(input, i, count);
                i += count;
            }
            else
            {
                if (i >= input.Length) break;
                byte val = input[i++];
                int count = 257 - b;
                for (int k = 0; k < count; k++)
                    ms.WriteByte(val);
            }
        }
        return ms.ToArray();
    }
}
