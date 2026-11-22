using System.Globalization;
using System.Text;

namespace Rpdf.Core.Pdf;

public static class PdfPageMutator
{
    public static byte[] DeleteAndRotatePages(
        byte[] sourcePdf,
        IReadOnlySet<int> zeroBasedPagesToDelete,
        IReadOnlyDictionary<int, int>? rotationOverrides = null)
    {
        var parser = PdfDocumentParser.Parse(sourcePdf);
        if (parser.Pages.Count == 0)
            throw new InvalidOperationException("PDF 文档不包含有效页面。");

        var keptPages = new List<PdfPageNode>();
        for (int i = 0; i < parser.Pages.Count; i++)
        {
            if (!zeroBasedPagesToDelete.Contains(i))
                keptPages.Add(parser.Pages[i]);
        }

        if (keptPages.Count == 0)
            throw new InvalidOperationException("不能删除全部页面，文档至少需要保留 1 页。");

        var nextObjId = 3; // 1 = Catalog, 2 = Root Pages
        var refMap = new Dictionary<int, int>(); // oldObjNum -> newObjNum
        var serializedQueue = new List<(int NewId, PdfObject Obj)>();

        int MapRef(PdfRef oldRef)
        {
            if (refMap.TryGetValue(oldRef.ObjNum, out int mapped))
                return mapped;

            int newId = nextObjId++;
            refMap[oldRef.ObjNum] = newId;

            var resolved = parser.GetIndirectObject(oldRef.ObjNum) ?? PdfNull.Instance;
            var cloned = CloneAndRemap(resolved, MapRef, skipPageParent: false);
            serializedQueue.Add((newId, cloned));
            return newId;
        }

        var kidRefs = new List<PdfObject>();
        foreach (var page in keptPages)
        {
            int pageObjId = nextObjId++;
            if (page.PageRef.ObjNum > 0)
                refMap[page.PageRef.ObjNum] = pageObjId;

            var pageDict = new PdfDict();
            foreach (var kv in page.Dict.Entries)
            {
                if (kv.Key is "Parent" or "B" or "Annots")
                {
                    if (kv.Key == "Parent") continue;
                }
                pageDict.Set(kv.Key, CloneAndRemap(kv.Value, MapRef, skipPageParent: true));
            }

            pageDict.Set("Type", new PdfName("Page"));
            pageDict.Set("Parent", new PdfRef(2, 0));
            pageDict.Set("MediaBox", BoxToArray(page.MediaBox));
            if (page.Dict.ContainsKey("CropBox") || !BoxesEqual(page.MediaBox, page.CropBox))
                pageDict.Set("CropBox", BoxToArray(page.CropBox));
            pageDict.Set("Resources", CloneAndRemap(page.Resources, MapRef, skipPageParent: true));

            int rot = page.Rotate;
            if (rotationOverrides != null && rotationOverrides.TryGetValue(page.PageNumber - 1, out int overrideRot))
                rot = ((overrideRot % 360) + 360) % 360;
            if (rot != 0)
                pageDict.Set("Rotate", new PdfInt(rot));
            else
                pageDict.Entries.Remove("Rotate");

            serializedQueue.Add((pageObjId, pageDict));
            kidRefs.Add(new PdfRef(pageObjId, 0));
        }

        var catalogDict = new PdfDict();
        catalogDict.Set("Type", new PdfName("Catalog"));
        catalogDict.Set("Pages", new PdfRef(2, 0));

        var pagesDict = new PdfDict();
        pagesDict.Set("Type", new PdfName("Pages"));
        pagesDict.Set("Kids", new PdfArray(kidRefs));
        pagesDict.Set("Count", new PdfInt(kidRefs.Count));

        int? infoNewId = null;
        if (parser.Resolve(parser.Trailer.Get("Info")) is PdfDict infoDict)
        {
            infoNewId = nextObjId++;
            serializedQueue.Add((infoNewId.Value, CloneAndRemap(infoDict, MapRef, skipPageParent: true)));
        }

        var allObjects = new SortedDictionary<int, PdfObject>
        {
            [1] = catalogDict,
            [2] = pagesDict
        };
        foreach (var (newId, obj) in serializedQueue)
            allObjects[newId] = obj;

        return WritePdfContainer(allObjects, nextObjId, catalogId: 1, infoId: infoNewId);
    }

    private static PdfObject CloneAndRemap(PdfObject obj, Func<PdfRef, int> mapRef, bool skipPageParent)
    {
        switch (obj)
        {
            case PdfRef r:
                return new PdfRef(mapRef(r), 0);
            case PdfArray arr:
                return new PdfArray(arr.Items.Select(item => CloneAndRemap(item, mapRef, skipPageParent)).ToList());
            case PdfDict dict:
                var nd = new PdfDict();
                foreach (var kv in dict.Entries)
                {
                    if (skipPageParent && kv.Key == "Parent") continue;
                    nd.Set(kv.Key, CloneAndRemap(kv.Value, mapRef, skipPageParent));
                }
                return nd;
            case PdfStream stm:
                var sDict = (PdfDict)CloneAndRemap(stm.Dict, mapRef, skipPageParent);
                sDict.Set("Length", new PdfInt(stm.RawData.Length));
                return new PdfStream(sDict, stm.RawData);
            default:
                return obj;
        }
    }

    private static PdfArray BoxToArray(double[] box) =>
        new([new PdfReal(box[0]), new PdfReal(box[1]), new PdfReal(box[2]), new PdfReal(box[3])]);

    private static bool BoxesEqual(double[] a, double[] b) =>
        Math.Abs(a[0] - b[0]) < 0.01 && Math.Abs(a[1] - b[1]) < 0.01 &&
        Math.Abs(a[2] - b[2]) < 0.01 && Math.Abs(a[3] - b[3]) < 0.01;

    public static byte[] WritePdfContainer(
        SortedDictionary<int, PdfObject> objects,
        int sizeCount,
        int catalogId,
        int? infoId)
    {
        using var ms = new MemoryStream();
        void WriteAscii(string s)
        {
            var b = Encoding.ASCII.GetBytes(s);
            ms.Write(b, 0, b.Length);
        }

        ms.Write("%PDF-1.7\n%\xE2\xE3\xCF\xD3\n"u8);

        var offsets = new Dictionary<int, long>();
        foreach (var kv in objects)
        {
            offsets[kv.Key] = ms.Position;
            WriteAscii($"{kv.Key} 0 obj\n");
            WritePdfObject(ms, kv.Value);
            WriteAscii("\nendobj\n");
        }

        long xrefOffset = ms.Position;
        WriteAscii($"xref\n0 {sizeCount}\n");
        WriteAscii("0000000000 65535 f \n");
        for (int id = 1; id < sizeCount; id++)
        {
            long off = offsets.GetValueOrDefault(id, 0);
            WriteAscii(off > 0
                ? $"{off:D10} 00000 n \n"
                : "0000000000 65535 f \n");
        }

        WriteAscii("trailer\n<<\n");
        WriteAscii($"  /Size {sizeCount}\n");
        WriteAscii($"  /Root {catalogId} 0 R\n");
        if (infoId.HasValue)
            WriteAscii($"  /Info {infoId.Value} 0 R\n");
        WriteAscii(">>\nstartxref\n");
        WriteAscii($"{xrefOffset}\n%%EOF\n");
        return ms.ToArray();
    }

    public static void WritePdfObject(Stream s, PdfObject obj)
    {
        void Ascii(string str)
        {
            var b = Encoding.ASCII.GetBytes(str);
            s.Write(b, 0, b.Length);
        }

        switch (obj)
        {
            case PdfNull:
                Ascii("null");
                break;
            case PdfBool b:
                Ascii(b.Value ? "true" : "false");
                break;
            case PdfInt i:
                Ascii(i.Value.ToString(CultureInfo.InvariantCulture));
                break;
            case PdfReal r:
                Ascii(r.Value.ToString("0.####", CultureInfo.InvariantCulture));
                break;
            case PdfName n:
                WriteName(s, n.Value);
                break;
            case PdfRef rf:
                Ascii($"{rf.ObjNum} {rf.GenNum} R");
                break;
            case PdfString ps:
                if (ps.IsHex)
                {
                    Ascii("<");
                    Ascii(Convert.ToHexString(ps.RawBytes));
                    Ascii(">");
                }
                else
                {
                    s.WriteByte((byte)'(');
                    foreach (byte b in ps.RawBytes)
                    {
                        if (b is (byte)'(' or (byte)')' or (byte)'\\')
                        {
                            s.WriteByte((byte)'\\');
                            s.WriteByte(b);
                        }
                        else if (b == '\r') { Ascii("\\r"); }
                        else if (b == '\n') { Ascii("\\n"); }
                        else s.WriteByte(b);
                    }
                    s.WriteByte((byte)')');
                }
                break;
            case PdfArray arr:
                Ascii("[");
                for (int i = 0; i < arr.Items.Count; i++)
                {
                    if (i > 0) Ascii(" ");
                    WritePdfObject(s, arr.Items[i]);
                }
                Ascii("]");
                break;
            case PdfDict dict:
                Ascii("<< ");
                foreach (var kv in dict.Entries)
                {
                    WriteName(s, kv.Key);
                    Ascii(" ");
                    WritePdfObject(s, kv.Value);
                    Ascii(" ");
                }
                Ascii(">>");
                break;
            case PdfStream stm:
                stm.Dict.Set("Length", new PdfInt(stm.RawData.Length));
                WritePdfObject(s, stm.Dict);
                Ascii("\nstream\n");
                s.Write(stm.RawData, 0, stm.RawData.Length);
                Ascii("\nendstream");
                break;
        }
    }

    private static void WriteName(Stream s, string name)
    {
        s.WriteByte((byte)'/');
        byte[] utf8 = Encoding.UTF8.GetBytes(name);
        foreach (byte b in utf8)
        {
            if (b <= 0x20 || b >= 0x7F || PdfLexer.IsDelimiter(b) || b == (byte)'#')
            {
                var hex = Encoding.ASCII.GetBytes($"#{b:X2}");
                s.Write(hex, 0, hex.Length);
            }
            else
            {
                s.WriteByte(b);
            }
        }
    }
}
