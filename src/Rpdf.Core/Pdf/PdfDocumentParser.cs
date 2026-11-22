using System.Globalization;
using System.Text;

namespace Rpdf.Core.Pdf;

public sealed class PdfPageNode
{
    public int PageNumber { get; init; }
    public PdfRef PageRef { get; init; } = new(0, 0);
    public PdfDict Dict { get; init; } = new();
    public double[] MediaBox { get; init; } = [0, 0, 595.28, 841.89];
    public double[] CropBox { get; init; } = [0, 0, 595.28, 841.89];
    public int Rotate { get; init; }
    public PdfDict Resources { get; init; } = new();
}

public sealed class PdfDocumentParser
{
    private readonly byte[] _data;
    private readonly Dictionary<int, long> _objectOffsets = new();
    private readonly Dictionary<int, (int ObjStmNum, int IndexInStm)> _compressedObjects = new();
    private readonly Dictionary<int, PdfObject> _objectCache = new();
    private readonly Dictionary<int, Dictionary<int, int>> _objStmIndexCache = new();
    private readonly Dictionary<int, (byte[] Bytes, int First)> _objStmDataCache = new();

    public PdfDict Trailer { get; private set; } = new();
    public List<PdfPageNode> Pages { get; } = [];
    public string Title { get; private set; } = string.Empty;
    public string Author { get; private set; } = string.Empty;
    public byte[] RawBytes => _data;

    public PdfDocumentParser(byte[] data)
    {
        _data = data;
    }

    public static PdfDocumentParser Parse(byte[] data)
    {
        var doc = new PdfDocumentParser(data);
        doc.Load();
        return doc;
    }

    private void Load()
    {
        long startXrefOffset = FindStartXref();
        bool loadedXref = false;

        if (startXrefOffset >= 0 && startXrefOffset < _data.Length)
        {
            try
            {
                loadedXref = LoadXrefChain(startXrefOffset);
            }
            catch
            {
                loadedXref = false;
            }
        }

        if (!loadedXref || Trailer.Get("Root") == null)
        {
            LinearScanObjects();
        }

        ResolveInfo();
        BuildPageTree();
    }

    private long FindStartXref()
    {
        int scanStart = Math.Max(0, _data.Length - 8192);
        string tail = Encoding.ASCII.GetString(_data, scanStart, _data.Length - scanStart);
        int idx = tail.LastIndexOf("startxref", StringComparison.Ordinal);
        if (idx < 0)
        {
            tail = Encoding.ASCII.GetString(_data);
            idx = tail.LastIndexOf("startxref", StringComparison.Ordinal);
            if (idx < 0) return -1;
            scanStart = 0;
        }

        var lexer = new PdfLexer(_data, scanStart + idx + 9);
        lexer.SkipWhitespaceAndComments();
        string numStr = lexer.ReadWordToken();
        return long.TryParse(numStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long off) ? off : -1;
    }

    private bool LoadXrefChain(long offset)
    {
        var visited = new HashSet<long>();
        PdfDict? firstTrailer = null;
        long current = offset;

        while (current >= 0 && current < _data.Length && visited.Add(current))
        {
            var lexer = new PdfLexer(_data, (int)current);
            lexer.SkipWhitespaceAndComments();
            int pos = lexer.Position;

            if (MatchAsciiAt(pos, "xref"))
            {
                lexer.Position = pos + 4;
                ParseClassicXrefTable(lexer);
                lexer.SkipWhitespaceAndComments();
                string kw = lexer.ReadWordToken();
                if (kw == "trailer")
                {
                    if (lexer.ReadObject() is PdfDict tr)
                    {
                        firstTrailer ??= tr;
                        long? xrefStm = tr.GetLong("XRefStm");
                        if (xrefStm.HasValue && xrefStm.Value > 0 && xrefStm.Value < _data.Length)
                        {
                            LoadXrefStreamOnly(xrefStm.Value);
                        }
                        current = tr.GetLong("Prev") ?? -1;
                        continue;
                    }
                }
                break;
            }
            else
            {
                // PDF 1.5+ Cross-Reference Stream
                var (objNum, _, obj) = ReadIndirectObjectAt(pos);
                if (obj is PdfStream xstm && xstm.Dict.GetName("Type") == "XRef")
                {
                    firstTrailer ??= xstm.Dict;
                    ParseXrefStream(xstm);
                    current = xstm.Dict.GetLong("Prev") ?? -1;
                    continue;
                }
                break;
            }
        }

        if (firstTrailer != null)
        {
            Trailer = firstTrailer;
            return true;
        }
        return false;
    }

    private void LoadXrefStreamOnly(long offset)
    {
        var (_, _, obj) = ReadIndirectObjectAt((int)offset);
        if (obj is PdfStream xstm && xstm.Dict.GetName("Type") == "XRef")
            ParseXrefStream(xstm);
    }

    private void ParseClassicXrefTable(PdfLexer lexer)
    {
        while (lexer.Position < lexer.Length)
        {
            lexer.SkipWhitespaceAndComments();
            int saved = lexer.Position;
            string firstTok = lexer.ReadWordToken();
            if (firstTok == "trailer" || string.IsNullOrEmpty(firstTok))
            {
                lexer.Position = saved;
                break;
            }
            if (!int.TryParse(firstTok, NumberStyles.Integer, CultureInfo.InvariantCulture, out int startObj))
            {
                lexer.Position = saved;
                break;
            }
            lexer.SkipWhitespaceAndComments();
            string countTok = lexer.ReadWordToken();
            if (!int.TryParse(countTok, NumberStyles.Integer, CultureInfo.InvariantCulture, out int count))
                break;

            for (int i = 0; i < count; i++)
            {
                lexer.SkipWhitespaceAndComments();
                string offStr = lexer.ReadWordToken();
                lexer.SkipWhitespaceAndComments();
                _ = lexer.ReadWordToken(); // gen
                lexer.SkipWhitespaceAndComments();
                string typeStr = lexer.ReadWordToken();

                if (typeStr == "n" && long.TryParse(offStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long off))
                {
                    int objId = startObj + i;
                    _objectOffsets.TryAdd(objId, off);
                }
            }
        }
    }

    private void ParseXrefStream(PdfStream xstm)
    {
        byte[] decoded = DecodeStream(xstm);
        if (xstm.Dict.Get("W") is not PdfArray wArr || wArr.Count < 3)
            return;

        int w0 = wArr[0].AsInt();
        int w1 = wArr[1].AsInt();
        int w2 = wArr[2].AsInt();
        int entryLen = w0 + w1 + w2;
        if (entryLen <= 0) return;

        int size = xstm.Dict.GetInt("Size") ?? 0;
        var pairs = new List<(int Start, int Count)>();
        if (xstm.Dict.Get("Index") is PdfArray idxArr && idxArr.Count >= 2)
        {
            for (int i = 0; i + 1 < idxArr.Count; i += 2)
                pairs.Add((idxArr[i].AsInt(), idxArr[i + 1].AsInt()));
        }
        else
        {
            pairs.Add((0, size));
        }

        int pos = 0;
        foreach (var (start, count) in pairs)
        {
            for (int i = 0; i < count && pos + entryLen <= decoded.Length; i++)
            {
                long f0 = w0 == 0 ? 1 : ReadBigEndianInt(decoded, pos, w0);
                long f1 = ReadBigEndianInt(decoded, pos + w0, w1);
                long f2 = ReadBigEndianInt(decoded, pos + w0 + w1, w2);
                pos += entryLen;

                int objId = start + i;
                if (f0 == 1)
                {
                    _objectOffsets.TryAdd(objId, f1);
                }
                else if (f0 == 2)
                {
                    _compressedObjects.TryAdd(objId, ((int)f1, (int)f2));
                }
            }
        }
    }

    private static long ReadBigEndianInt(byte[] buf, int offset, int len)
    {
        long val = 0;
        for (int i = 0; i < len; i++)
            val = (val << 8) | buf[offset + i];
        return val;
    }

    private void LinearScanObjects()
    {
        // Scans for "N G obj" and "trailer"
        var lexer = new PdfLexer(_data, 0);
        while (lexer.Position < _data.Length)
        {
            int lineStart = lexer.Position;
            string line = ReadLineAscii(lexer);
            if (line.EndsWith(" obj", StringComparison.Ordinal) || line.Contains(" obj "))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3 && parts[2] == "obj" &&
                    int.TryParse(parts[0], out int objNum) &&
                    int.TryParse(parts[1], out _))
                {
                    _objectOffsets.TryAdd(objNum, lineStart);
                }
            }
            else if (line.StartsWith("trailer", StringComparison.Ordinal))
            {
                var trLexer = new PdfLexer(_data, lineStart + 7);
                if (trLexer.ReadObject() is PdfDict d && d.ContainsKey("Root"))
                    Trailer = d;
            }
        }

        if (Trailer.Get("Root") == null)
        {
            // Synthesize trailer pointing to Catalog if found
            foreach (var objNum in _objectOffsets.Keys)
            {
                if (GetIndirectObject(objNum) is PdfDict d && d.GetName("Type") == "Catalog")
                {
                    Trailer.Set("Root", new PdfRef(objNum, 0));
                    break;
                }
            }
        }
    }

    private string ReadLineAscii(PdfLexer lexer)
    {
        int start = lexer.Position;
        while (lexer.Position < _data.Length && _data[lexer.Position] != '\n' && _data[lexer.Position] != '\r')
            lexer.Position++;
        string s = Encoding.ASCII.GetString(_data, start, lexer.Position - start);
        if (lexer.Position < _data.Length && _data[lexer.Position] == '\r') lexer.Position++;
        if (lexer.Position < _data.Length && _data[lexer.Position] == '\n') lexer.Position++;
        return s;
    }

    public PdfObject? Resolve(PdfObject? obj)
    {
        int guard = 0;
        while (obj is PdfRef r && guard++ < 32)
        {
            obj = GetIndirectObject(r.ObjNum);
        }
        return obj;
    }

    public PdfObject? GetIndirectObject(int objNum)
    {
        if (_objectCache.TryGetValue(objNum, out var cached))
            return cached;

        if (_objectOffsets.TryGetValue(objNum, out long offset))
        {
            var (_, _, parsed) = ReadIndirectObjectAt((int)offset);
            if (parsed != null)
                _objectCache[objNum] = parsed;
            return parsed;
        }

        if (_compressedObjects.TryGetValue(objNum, out var comp))
        {
            var parsed = ReadCompressedObject(comp.ObjStmNum, objNum, comp.IndexInStm);
            if (parsed != null)
                _objectCache[objNum] = parsed;
            return parsed;
        }

        return null;
    }

    private PdfObject? ReadCompressedObject(int objStmNum, int targetObjNum, int indexInStm)
    {
        if (!_objStmDataCache.TryGetValue(objStmNum, out var stmInfo))
        {
            if (GetIndirectObject(objStmNum) is not PdfStream stm)
                return null;
            int first = (Resolve(stm.Dict.Get("First")) as PdfInt)?.AsInt() ?? 0;
            int n = (Resolve(stm.Dict.Get("N")) as PdfInt)?.AsInt() ?? 0;
            byte[] decoded = DecodeStream(stm);
            stmInfo = (decoded, first);
            _objStmDataCache[objStmNum] = stmInfo;

            var hdrLexer = new PdfLexer(decoded, 0);
            var offsets = new Dictionary<int, int>();
            for (int i = 0; i < n; i++)
            {
                var numObj = hdrLexer.ReadObject(contentStreamMode: true) as PdfInt;
                var offObj = hdrLexer.ReadObject(contentStreamMode: true) as PdfInt;
                if (numObj != null && offObj != null)
                    offsets[(int)numObj.Value] = first + (int)offObj.Value;
            }
            _objStmIndexCache[objStmNum] = offsets;
        }

        if (_objStmIndexCache.TryGetValue(objStmNum, out var map) && map.TryGetValue(targetObjNum, out int objOff))
        {
            var objLexer = new PdfLexer(stmInfo.Bytes, objOff);
            return objLexer.ReadObject();
        }

        return null;
    }

    private (int ObjNum, int GenNum, PdfObject? Obj) ReadIndirectObjectAt(int offset)
    {
        if (offset < 0 || offset >= _data.Length)
            return (-1, 0, null);

        var lexer = new PdfLexer(_data, offset);
        lexer.SkipWhitespaceAndComments();
        string nStr = lexer.ReadWordToken();
        lexer.SkipWhitespaceAndComments();
        string gStr = lexer.ReadWordToken();
        lexer.SkipWhitespaceAndComments();
        string objKw = lexer.ReadWordToken();

        if (!int.TryParse(nStr, out int objNum) || !int.TryParse(gStr, out int genNum) || objKw != "obj")
            return (-1, 0, null);

        var obj = lexer.ReadObject(lenRef => (GetIndirectObject(lenRef.ObjNum) as PdfInt)?.AsInt());
        return (objNum, genNum, obj);
    }

    public byte[] DecodeStream(PdfStream stream) =>
        PdfStreamCodec.Decode(stream.RawData, stream.Dict, Resolve);

    private void ResolveInfo()
    {
        if (Resolve(Trailer.Get("Info")) is PdfDict info)
        {
            if (Resolve(info.Get("Title")) is PdfString ts)
                Title = ts.DecodeTextString();
            if (Resolve(info.Get("Author")) is PdfString aus)
                Author = aus.DecodeTextString();
        }
    }

    private void BuildPageTree()
    {
        if (Resolve(Trailer.Get("Root")) is not PdfDict catalog)
            return;
        if (Resolve(catalog.Get("Pages")) is not PdfDict rootPages)
            return;

        double[] defaultBox = [0, 0, 595.28, 841.89];
        var visited = new HashSet<int>();
        TraversePageTree(rootPages, null, defaultBox, null, 0, new PdfDict(), visited);
    }

    private void TraversePageTree(
        PdfDict node,
        PdfRef? nodeRef,
        double[] inheritedMediaBox,
        double[]? inheritedCropBox,
        int inheritedRotate,
        PdfDict inheritedResources,
        HashSet<int> visited)
    {
        if (nodeRef != null && !visited.Add(nodeRef.ObjNum))
            return;

        double[] mediaBox = ReadBox(Resolve(node.Get("MediaBox")) as PdfArray) ?? inheritedMediaBox;
        double[]? cropBox = ReadBox(Resolve(node.Get("CropBox")) as PdfArray) ?? inheritedCropBox;
        int rotate = (Resolve(node.Get("Rotate")) as PdfInt)?.AsInt() ?? inheritedRotate;

        PdfDict mergedResources = MergeResources(inheritedResources, Resolve(node.Get("Resources")) as PdfDict);

        string? type = node.GetName("Type");
        if (type == "Page" || (type != "Pages" && node.Get("Kids") == null && node.Get("Contents") != null))
        {
            Pages.Add(new PdfPageNode
            {
                PageNumber = Pages.Count + 1,
                PageRef = nodeRef ?? new PdfRef(0, 0),
                Dict = node,
                MediaBox = mediaBox,
                CropBox = cropBox ?? mediaBox,
                Rotate = ((rotate % 360) + 360) % 360,
                Resources = mergedResources
            });
            return;
        }

        if (Resolve(node.Get("Kids")) is PdfArray kids)
        {
            foreach (var k in kids.Items)
            {
                PdfRef? kidRef = k as PdfRef;
                if (Resolve(k) is PdfDict kidDict)
                {
                    TraversePageTree(kidDict, kidRef, mediaBox, cropBox, rotate, mergedResources, visited);
                }
            }
        }
    }

    private static double[]? ReadBox(PdfArray? arr)
    {
        if (arr == null || arr.Count < 4) return null;
        return [arr[0].AsDouble(), arr[1].AsDouble(), arr[2].AsDouble(), arr[3].AsDouble()];
    }

    private PdfDict MergeResources(PdfDict parent, PdfDict? child)
    {
        if (child == null) return parent;
        var res = new PdfDict();
        foreach (var kv in parent.Entries)
            res.Set(kv.Key, kv.Value);
        foreach (var kv in child.Entries)
        {
            if (Resolve(kv.Value) is PdfDict childSub && Resolve(res.Get(kv.Key)) is PdfDict parentSub)
            {
                var merged = new PdfDict();
                foreach (var pkv in parentSub.Entries) merged.Set(pkv.Key, pkv.Value);
                foreach (var ckv in childSub.Entries) merged.Set(ckv.Key, ckv.Value);
                res.Set(kv.Key, merged);
            }
            else
            {
                res.Set(kv.Key, kv.Value);
            }
        }
        return res;
    }

    private bool MatchAsciiAt(int pos, string kw)
    {
        if (pos + kw.Length > _data.Length) return false;
        for (int i = 0; i < kw.Length; i++)
        {
            if (_data[pos + i] != (byte)kw[i]) return false;
        }
        return true;
    }
}
