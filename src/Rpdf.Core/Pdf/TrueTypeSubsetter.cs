using System.Buffers.Binary;
using System.Text;

namespace Rpdf.Core.Pdf;

public sealed class TrueTypeFontData
{
    private readonly byte[] _raw;
    private readonly Dictionary<string, (uint Offset, uint Length)> _tables = new(StringComparer.Ordinal);

    public string FontPostScriptName { get; }
    public ushort UnitsPerEm { get; }
    public short IndexToLocFormat { get; }
    public short XMin { get; }
    public short YMin { get; }
    public short XMax { get; }
    public short YMax { get; }
    public short Ascent { get; }
    public short Descent { get; }
    public ushort NumberOfHMetrics { get; }
    public ushort NumGlyphs { get; }
    public Dictionary<int, ushort> UnicodeToGid { get; } = new();
    public ushort[] AdvanceWidths { get; }
    private readonly uint[] _locaOffsets;

    private TrueTypeFontData(byte[] raw, string postScriptName)
    {
        _raw = raw;
        FontPostScriptName = postScriptName;

        ushort numTables = ReadU16(raw, 4);
        for (int i = 0; i < numTables; i++)
        {
            int entry = 12 + i * 16;
            string tag = Encoding.ASCII.GetString(raw, entry, 4);
            uint off = ReadU32(raw, entry + 8);
            uint len = ReadU32(raw, entry + 12);
            _tables[tag] = (off, len);
        }

        var head = GetTableSpan("head");
        UnitsPerEm = ReadU16(head, 18);
        XMin = ReadI16(head, 36);
        YMin = ReadI16(head, 38);
        XMax = ReadI16(head, 40);
        YMax = ReadI16(head, 42);
        IndexToLocFormat = ReadI16(head, 50);

        var hhea = GetTableSpan("hhea");
        Ascent = ReadI16(hhea, 4);
        Descent = ReadI16(hhea, 6);
        NumberOfHMetrics = ReadU16(hhea, 34);

        var maxp = GetTableSpan("maxp");
        NumGlyphs = ReadU16(maxp, 4);

        // hmtx
        var hmtx = GetTableSpan("hmtx");
        AdvanceWidths = new ushort[NumGlyphs];
        ushort lastAdv = 0;
        for (int g = 0; g < NumGlyphs; g++)
        {
            if (g < NumberOfHMetrics && g * 4 + 2 <= hmtx.Length)
                lastAdv = ReadU16(hmtx, g * 4);
            AdvanceWidths[g] = lastAdv;
        }

        // loca
        var loca = GetTableSpan("loca");
        _locaOffsets = new uint[NumGlyphs + 1];
        if (IndexToLocFormat == 0)
        {
            for (int i = 0; i <= NumGlyphs && i * 2 + 2 <= loca.Length; i++)
                _locaOffsets[i] = (uint)ReadU16(loca, i * 2) * 2;
        }
        else
        {
            for (int i = 0; i <= NumGlyphs && i * 4 + 4 <= loca.Length; i++)
                _locaOffsets[i] = ReadU32(loca, i * 4);
        }

        ParseCmap();
    }

    public static TrueTypeFontData LoadSystemFont(bool bold)
    {
        string fontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        string[] candidates = bold
            ? ["Dengb.ttf", "simhei.ttf", "Deng.ttf", "arialbd.ttf", "segoeui.ttf"]
            : ["Deng.ttf", "simhei.ttf", "simkai.ttf", "arial.ttf", "segoeui.ttf"];

        foreach (string file in candidates)
        {
            string path = Path.Combine(fontsDir, file);
            if (File.Exists(path))
            {
                byte[] data = File.ReadAllBytes(path);
                if (data.Length >= 12 && ReadU32(data, 0) == 0x00010000)
                {
                    string psName = bold ? "RpdfDengXian-Bold" : "RpdfDengXian-Regular";
                    return new TrueTypeFontData(data, psName);
                }
            }
        }

        throw new FileNotFoundException("未在本机 Windows Fonts 目录找到可用的 TrueType 中文字体文件 (Deng.ttf / simhei.ttf)。");
    }

    public ushort MapCodepoint(int codepoint)
    {
        if (UnicodeToGid.TryGetValue(codepoint, out ushort gid))
            return gid;
        if (UnicodeToGid.TryGetValue(' ', out ushort spaceGid))
            return spaceGid;
        return 0;
    }

    public double GetWidthIn1000Em(ushort gid)
    {
        ushort raw = gid < AdvanceWidths.Length ? AdvanceWidths[gid] : AdvanceWidths[0];
        return Math.Round(raw * 1000.0 / UnitsPerEm, 1);
    }

    public byte[] BuildSparseSubset(IEnumerable<int> usedCodepoints, out Dictionary<ushort, string> gidToUnicode)
    {
        gidToUnicode = new Dictionary<ushort, string>();
        var usedGids = new HashSet<ushort> { 0 };
        var queue = new Queue<ushort>();

        foreach (int cp in usedCodepoints)
        {
            ushort gid = MapCodepoint(cp);
            if (usedGids.Add(gid))
                queue.Enqueue(gid);
            if (!gidToUnicode.ContainsKey(gid))
                gidToUnicode[gid] = char.ConvertFromUtf32(cp);
        }

        var glyf = GetTableSpan("glyf");
        // Recursively resolve composite glyphs
        while (queue.Count > 0)
        {
            ushort g = queue.Dequeue();
            if (g >= NumGlyphs) continue;
            uint start = _locaOffsets[g];
            uint end = _locaOffsets[g + 1];
            if (end <= start || start + 10 > (uint)glyf.Length) continue;

            short numContours = ReadI16(glyf, (int)start);
            if (numContours >= 0) continue;

            int pos = (int)start + 10;
            while (pos + 4 <= (int)end)
            {
                ushort flags = ReadU16(glyf, pos);
                ushort compGid = ReadU16(glyf, pos + 2);
                pos += 4;

                if (usedGids.Add(compGid))
                    queue.Enqueue(compGid);

                pos += (flags & 0x0001) != 0 ? 4 : 2; // ARG_1_AND_2_ARE_WORDS
                if ((flags & 0x0008) != 0) pos += 2; // WE_HAVE_A_SCALE
                else if ((flags & 0x0040) != 0) pos += 4; // WE_HAVE_AN_X_AND_Y_SCALE
                else if ((flags & 0x0080) != 0) pos += 8; // WE_HAVE_A_TWO_BY_TWO

                if ((flags & 0x0020) == 0) break; // MORE_COMPONENTS
            }
        }

        // Build subset glyf & loca (long format 1)
        var newLoca = new byte[(NumGlyphs + 1) * 4];
        using var glyfMs = new MemoryStream();
        for (int g = 0; g < NumGlyphs; g++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(newLoca.AsSpan(g * 4, 4), (uint)glyfMs.Position);
            if (usedGids.Contains((ushort)g))
            {
                uint start = _locaOffsets[g];
                uint end = _locaOffsets[g + 1];
                if (end > start && end <= (uint)glyf.Length)
                {
                    int len = (int)(end - start);
                    glyfMs.Write(glyf.Slice((int)start, len));
                    while ((glyfMs.Position & 3) != 0)
                        glyfMs.WriteByte(0);
                }
            }
        }
        BinaryPrimitives.WriteUInt32BigEndian(newLoca.AsSpan(NumGlyphs * 4, 4), (uint)glyfMs.Position);
        byte[] newGlyf = glyfMs.ToArray();

        // Clone head with indexToLocFormat = 1 and checkSumAdjustment = 0 initially
        byte[] newHead = GetTableSpan("head").ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(newHead.AsSpan(8, 4), 0);
        BinaryPrimitives.WriteInt16BigEndian(newHead.AsSpan(50, 2), 1);

        // Minimal format 3.0 post table (32 bytes)
        byte[] newPost = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(newPost.AsSpan(0, 4), 0x00030000);

        var outTables = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["head"] = newHead,
            ["hhea"] = GetTableSpan("hhea").ToArray(),
            ["maxp"] = GetTableSpan("maxp").ToArray(),
            ["hmtx"] = GetTableSpan("hmtx").ToArray(),
            ["loca"] = newLoca,
            ["glyf"] = newGlyf,
            ["post"] = newPost
        };
        if (_tables.ContainsKey("OS/2")) outTables["OS/2"] = GetTableSpan("OS/2").ToArray();
        if (_tables.ContainsKey("cvt ")) outTables["cvt "] = GetTableSpan("cvt ").ToArray();
        if (_tables.ContainsKey("fpgm")) outTables["fpgm"] = GetTableSpan("fpgm").ToArray();
        if (_tables.ContainsKey("prep")) outTables["prep"] = GetTableSpan("prep").ToArray();

        return AssembleSfnt(outTables);
    }

    private static byte[] AssembleSfnt(SortedDictionary<string, byte[]> tables)
    {
        ushort numTables = (ushort)tables.Count;
        ushort entrySelector = 0;
        ushort searchRange = 1;
        while (searchRange * 2 <= numTables)
        {
            searchRange *= 2;
            entrySelector++;
        }
        searchRange *= 16;
        ushort rangeShift = (ushort)(numTables * 16 - searchRange);

        int headerSize = 12 + numTables * 16;
        int totalSize = headerSize;
        foreach (var tbl in tables.Values)
            totalSize += (tbl.Length + 3) & ~3;

        byte[] sfnt = new byte[totalSize];
        BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(4, 2), numTables);
        BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(6, 2), searchRange);
        BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(8, 2), entrySelector);
        BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(10, 2), rangeShift);

        int dirPos = 12;
        int dataPos = headerSize;
        int headOffset = -1;

        foreach (var kv in tables)
        {
            byte[] data = kv.Value;
            Encoding.ASCII.GetBytes(kv.Key, sfnt.AsSpan(dirPos, 4));
            uint csum = CalcTableChecksum(data);
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(dirPos + 4, 4), csum);
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(dirPos + 8, 4), (uint)dataPos);
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(dirPos + 12, 4), (uint)data.Length);

            Buffer.BlockCopy(data, 0, sfnt, dataPos, data.Length);
            if (kv.Key == "head") headOffset = dataPos;

            dirPos += 16;
            dataPos += (data.Length + 3) & ~3;
        }

        if (headOffset >= 0)
        {
            uint wholeSum = CalcTableChecksum(sfnt);
            uint adj = unchecked(0xB1B0AFBAu - wholeSum);
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(headOffset + 8, 4), adj);
        }

        return sfnt;
    }

    private static uint CalcTableChecksum(byte[] data)
    {
        uint sum = 0;
        int i = 0;
        while (i + 4 <= data.Length)
        {
            sum = unchecked(sum + BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(i, 4)));
            i += 4;
        }
        if (i < data.Length)
        {
            Span<byte> tail = stackalloc byte[4];
            data.AsSpan(i).CopyTo(tail);
            sum = unchecked(sum + BinaryPrimitives.ReadUInt32BigEndian(tail));
        }
        return sum;
    }

    private void ParseCmap()
    {
        var cmap = GetTableSpan("cmap");
        if (cmap.Length < 4) return;

        ushort numSubtables = ReadU16(cmap, 2);
        int fmt12Offset = -1;
        int fmt4Offset = -1;

        for (int i = 0; i < numSubtables; i++)
        {
            int rec = 4 + i * 8;
            if (rec + 8 > cmap.Length) break;
            ushort platform = ReadU16(cmap, rec);
            ushort encoding = ReadU16(cmap, rec + 2);
            int subOffset = (int)ReadU32(cmap, rec + 4);
            if (subOffset + 2 > cmap.Length) continue;

            ushort format = ReadU16(cmap, subOffset);
            if (platform == 3 && encoding == 10 && format == 12)
                fmt12Offset = subOffset;
            else if (((platform == 3 && encoding == 1) || platform == 0) && format == 4 && fmt4Offset < 0)
                fmt4Offset = subOffset;
        }

        if (fmt4Offset >= 0)
            ParseCmapFormat4(cmap, fmt4Offset);
        if (fmt12Offset >= 0)
            ParseCmapFormat12(cmap, fmt12Offset);
    }

    private void ParseCmapFormat4(ReadOnlySpan<byte> cmap, int off)
    {
        ushort segCountX2 = ReadU16(cmap, off + 6);
        int segCount = segCountX2 / 2;
        int endCodeOff = off + 14;
        int startCodeOff = endCodeOff + segCountX2 + 2;
        int idDeltaOff = startCodeOff + segCountX2;
        int idRangeOffsetOff = idDeltaOff + segCountX2;

        for (int s = 0; s < segCount; s++)
        {
            ushort endCode = ReadU16(cmap, endCodeOff + s * 2);
            ushort startCode = ReadU16(cmap, startCodeOff + s * 2);
            short idDelta = ReadI16(cmap, idDeltaOff + s * 2);
            int rangeOffPos = idRangeOffsetOff + s * 2;
            ushort idRangeOffset = ReadU16(cmap, rangeOffPos);

            if (startCode == 0xFFFF && endCode == 0xFFFF) break;

            for (int c = startCode; c <= endCode; c++)
            {
                ushort gid;
                if (idRangeOffset == 0)
                {
                    gid = unchecked((ushort)(c + idDelta));
                }
                else
                {
                    int addr = rangeOffPos + idRangeOffset + 2 * (c - startCode);
                    if (addr + 2 > cmap.Length) continue;
                    gid = ReadU16(cmap, addr);
                    if (gid != 0)
                        gid = unchecked((ushort)(gid + idDelta));
                }

                if (gid != 0)
                    UnicodeToGid[c] = gid;
            }
        }
    }

    private void ParseCmapFormat12(ReadOnlySpan<byte> cmap, int off)
    {
        uint numGroups = ReadU32(cmap, off + 12);
        int pos = off + 16;
        for (uint g = 0; g < numGroups && pos + 12 <= cmap.Length; g++)
        {
            uint startChar = ReadU32(cmap, pos);
            uint endChar = ReadU32(cmap, pos + 4);
            uint startGid = ReadU32(cmap, pos + 8);
            pos += 12;

            for (uint c = startChar; c <= endChar && c <= 0x10FFFF; c++)
            {
                uint gid = startGid + (c - startChar);
                if (gid > 0 && gid < NumGlyphs)
                    UnicodeToGid[(int)c] = (ushort)gid;
            }
        }
    }

    private ReadOnlySpan<byte> GetTableSpan(string tag)
    {
        if (!_tables.TryGetValue(tag, out var info))
            return ReadOnlySpan<byte>.Empty;
        return _raw.AsSpan((int)info.Offset, (int)info.Length);
    }

    private static ushort ReadU16(ReadOnlySpan<byte> b, int off) => BinaryPrimitives.ReadUInt16BigEndian(b.Slice(off, 2));
    private static short ReadI16(ReadOnlySpan<byte> b, int off) => BinaryPrimitives.ReadInt16BigEndian(b.Slice(off, 2));
    private static uint ReadU32(ReadOnlySpan<byte> b, int off) => BinaryPrimitives.ReadUInt32BigEndian(b.Slice(off, 4));
}
