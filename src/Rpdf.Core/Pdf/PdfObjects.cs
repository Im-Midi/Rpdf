using System.Globalization;
using System.Text;

namespace Rpdf.Core.Pdf;

public abstract class PdfObject
{
    public virtual double AsDouble(double fallback = 0) => fallback;
    public virtual long AsLong(long fallback = 0) => fallback;
    public virtual int AsInt(int fallback = 0) => (int)AsLong(fallback);
}

public sealed class PdfNull : PdfObject
{
    public static readonly PdfNull Instance = new();
    private PdfNull() { }
    public override string ToString() => "null";
}

public sealed class PdfBool : PdfObject
{
    public bool Value { get; }
    public PdfBool(bool value) => Value = value;
    public override string ToString() => Value ? "true" : "false";
}

public sealed class PdfInt : PdfObject
{
    public long Value { get; }
    public PdfInt(long value) => Value = value;
    public override long AsLong(long fallback = 0) => Value;
    public override double AsDouble(double fallback = 0) => Value;
    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);
}

public sealed class PdfReal : PdfObject
{
    public double Value { get; }
    public PdfReal(double value) => Value = value;
    public override long AsLong(long fallback = 0) => (long)Math.Round(Value);
    public override double AsDouble(double fallback = 0) => Value;
    public override string ToString() => Value.ToString("0.####", CultureInfo.InvariantCulture);
}

public sealed class PdfName : PdfObject
{
    public string Value { get; }
    public PdfName(string value) => Value = value;
    public override string ToString() => "/" + Value;
}

public sealed class PdfString : PdfObject
{
    public byte[] RawBytes { get; }
    public bool IsHex { get; }

    public PdfString(byte[] rawBytes, bool isHex = false)
    {
        RawBytes = rawBytes;
        IsHex = isHex;
    }

    public string DecodeTextString()
    {
        if (RawBytes.Length >= 2 && RawBytes[0] == 0xFE && RawBytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(RawBytes, 2, RawBytes.Length - 2);
        if (RawBytes.Length >= 3 && RawBytes[0] == 0xEF && RawBytes[1] == 0xBB && RawBytes[2] == 0xBF)
            return Encoding.UTF8.GetString(RawBytes, 3, RawBytes.Length - 3);
        return PdfDocEncoding.Decode(RawBytes);
    }

    public string ToLatin1() => Encoding.Latin1.GetString(RawBytes);
}

public sealed class PdfArray : PdfObject
{
    public List<PdfObject> Items { get; }
    public PdfArray() => Items = [];
    public PdfArray(List<PdfObject> items) => Items = items;
    public int Count => Items.Count;
    public PdfObject this[int index] => Items[index];
}

public sealed class PdfDict : PdfObject
{
    public Dictionary<string, PdfObject> Entries { get; }

    public PdfDict() => Entries = new Dictionary<string, PdfObject>(StringComparer.Ordinal);
    public PdfDict(Dictionary<string, PdfObject> entries) => Entries = entries;

    public bool ContainsKey(string key) => Entries.ContainsKey(key);

    public PdfObject? Get(string key) => Entries.TryGetValue(key, out var v) ? v : null;

    public void Set(string key, PdfObject value) => Entries[key] = value;

    public string? GetName(string key) => Get(key) is PdfName n ? n.Value : null;

    public int? GetInt(string key) => Get(key) switch
    {
        PdfInt i => (int)i.Value,
        PdfReal r => (int)r.Value,
        _ => null
    };

    public long? GetLong(string key) => Get(key) switch
    {
        PdfInt i => i.Value,
        PdfReal r => (long)r.Value,
        _ => null
    };

    public double? GetDouble(string key) => Get(key) switch
    {
        PdfReal r => r.Value,
        PdfInt i => i.Value,
        _ => null
    };
}

public sealed class PdfStream : PdfObject
{
    public PdfDict Dict { get; }
    public byte[] RawData { get; }

    public PdfStream(PdfDict dict, byte[] rawData)
    {
        Dict = dict;
        RawData = rawData;
    }
}

public sealed class PdfRef : PdfObject, IEquatable<PdfRef>
{
    public int ObjNum { get; }
    public int GenNum { get; }

    public PdfRef(int objNum, int genNum = 0)
    {
        ObjNum = objNum;
        GenNum = genNum;
    }

    public bool Equals(PdfRef? other) => other is not null && ObjNum == other.ObjNum && GenNum == other.GenNum;
    public override bool Equals(object? obj) => obj is PdfRef r && Equals(r);
    public override int GetHashCode() => HashCode.Combine(ObjNum, GenNum);
    public override string ToString() => $"{ObjNum} {GenNum} R";
}

public sealed class PdfOperator : PdfObject
{
    public string Name { get; }
    public PdfOperator(string name) => Name = name;
    public override string ToString() => Name;
}

public static class PdfDocEncoding
{
    private static readonly char[] Table = BuildTable();

    private static char[] BuildTable()
    {
        var map = new char[256];
        for (int i = 0; i < 256; i++) map[i] = (char)i;
        map[0x18] = '\u02D8';
        map[0x19] = '\u02C7';
        map[0x1A] = '\u02C6';
        map[0x1B] = '\u02D9';
        map[0x1C] = '\u02DD';
        map[0x1D] = '\u02DB';
        map[0x1E] = '\u02DA';
        map[0x1F] = '\u02DC';
        map[0x80] = '\u2022';
        map[0x81] = '\u2020';
        map[0x82] = '\u2021';
        map[0x83] = '\u2026';
        map[0x84] = '\u2014';
        map[0x85] = '\u2013';
        map[0x86] = '\u0192';
        map[0x87] = '\u2044';
        map[0x88] = '\u2039';
        map[0x89] = '\u203A';
        map[0x8A] = '\u2212';
        map[0x8B] = '\u2030';
        map[0x8C] = '\u201E';
        map[0x8D] = '\u201C';
        map[0x8E] = '\u201D';
        map[0x8F] = '\u2018';
        map[0x90] = '\u2019';
        map[0x91] = '\u201A';
        map[0x92] = '\u2122';
        map[0x93] = '\uFB01';
        map[0x94] = '\uFB02';
        map[0x95] = '\u0141';
        map[0x96] = '\u0152';
        map[0x97] = '\u0160';
        map[0x98] = '\u0178';
        map[0x99] = '\u017D';
        map[0x9A] = '\u0131';
        map[0x9B] = '\u0142';
        map[0x9C] = '\u0153';
        map[0x9D] = '\u0161';
        map[0x9E] = '\u017E';
        map[0xA0] = '\u20AC';
        return map;
    }

    public static string Decode(byte[] bytes)
    {
        var sb = new StringBuilder(bytes.Length);
        foreach (byte b in bytes)
            sb.Append(Table[b]);
        return sb.ToString();
    }
}
