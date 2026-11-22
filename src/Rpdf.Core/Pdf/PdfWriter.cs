using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using Rpdf.Core.Model;

namespace Rpdf.Core.Pdf;

public static class PdfWriter
{
    private static readonly Lazy<TrueTypeFontData> RegularFont = new(() => TrueTypeFontData.LoadSystemFont(false));
    private static readonly Lazy<TrueTypeFontData> BoldFont = new(() => TrueTypeFontData.LoadSystemFont(true));

    private sealed class EmbeddedImageRef
    {
        public string PdfName = string.Empty;
        public byte[] RawStreamData = [];
        public string Filter = "FlateDecode";
        public string ColorSpace = "DeviceRGB";
        public int PixelWidth;
        public int PixelHeight;
        public byte[]? AlphaStreamData;
    }

    private sealed class PageStreamBuilder
    {
        public double WidthPt { get; init; } = 595.28;
        public double HeightPt { get; init; } = 841.89;
        public StringBuilder Commands { get; } = new();
        public List<EmbeddedImageRef> Images { get; } = [];
    }

    public static byte[] WriteToBytes(EditableDocument doc)
    {
        var regFont = RegularFont.Value;
        var boldFont = BoldFont.Value;

        var usedRegular = new HashSet<int> { ' ' };
        var usedBold = new HashSet<int> { ' ' };
        CollectCodepoints(doc, usedRegular, usedBold);

        byte[] regSubset = regFont.BuildSparseSubset(usedRegular, out var regGidToUni);
        byte[] boldSubset = boldFont.BuildSparseSubset(usedBold, out var boldGidToUni);

        var pageBuilders = LayoutAndDraw(doc, regFont, boldFont);
        if (pageBuilders.Count == 0)
        {
            pageBuilders.Add(new PageStreamBuilder());
        }

        // Build PDF objects
        int nextId = 1;
        int catalogId = nextId++;
        int pagesId = nextId++;

        int regFontId = BuildType0FontObjects(nextId, regFont, regSubset, regGidToUni, out var regObjs, out nextId);
        int boldFontId = BuildType0FontObjects(nextId, boldFont, boldSubset, boldGidToUni, out var boldObjs, out nextId);

        var allObjects = new SortedDictionary<int, PdfObject>();
        foreach (var kv in regObjs) allObjects[kv.Key] = kv.Value;
        foreach (var kv in boldObjs) allObjects[kv.Key] = kv.Value;

        var kidRefs = new List<PdfObject>();
        foreach (var pb in pageBuilders)
        {
            var xobjDict = new PdfDict();
            foreach (var img in pb.Images)
            {
                int? smaskId = null;
                if (img.AlphaStreamData != null)
                {
                    smaskId = nextId++;
                    var smaskDict = new PdfDict();
                    smaskDict.Set("Type", new PdfName("XObject"));
                    smaskDict.Set("Subtype", new PdfName("Image"));
                    smaskDict.Set("Width", new PdfInt(img.PixelWidth));
                    smaskDict.Set("Height", new PdfInt(img.PixelHeight));
                    smaskDict.Set("ColorSpace", new PdfName("DeviceGray"));
                    smaskDict.Set("BitsPerComponent", new PdfInt(8));
                    smaskDict.Set("Filter", new PdfName("FlateDecode"));
                    allObjects[smaskId.Value] = new PdfStream(smaskDict, img.AlphaStreamData);
                }

                int imgId = nextId++;
                var imgDict = new PdfDict();
                imgDict.Set("Type", new PdfName("XObject"));
                imgDict.Set("Subtype", new PdfName("Image"));
                imgDict.Set("Width", new PdfInt(img.PixelWidth));
                imgDict.Set("Height", new PdfInt(img.PixelHeight));
                imgDict.Set("ColorSpace", new PdfName(img.ColorSpace));
                imgDict.Set("BitsPerComponent", new PdfInt(8));
                imgDict.Set("Filter", new PdfName(img.Filter));
                if (smaskId.HasValue)
                    imgDict.Set("SMask", new PdfRef(smaskId.Value, 0));

                allObjects[imgId] = new PdfStream(imgDict, img.RawStreamData);
                xobjDict.Set(img.PdfName, new PdfRef(imgId, 0));
            }

            byte[] rawContent = Encoding.ASCII.GetBytes(pb.Commands.ToString());
            byte[] compressedContent = PdfStreamCodec.FlateEncode(rawContent);
            int contentId = nextId++;
            var contentDict = new PdfDict();
            contentDict.Set("Filter", new PdfName("FlateDecode"));
            allObjects[contentId] = new PdfStream(contentDict, compressedContent);

            var fontRes = new PdfDict();
            fontRes.Set("F1", new PdfRef(regFontId, 0));
            fontRes.Set("F2", new PdfRef(boldFontId, 0));

            var resources = new PdfDict();
            resources.Set("Font", fontRes);
            if (xobjDict.Entries.Count > 0)
                resources.Set("XObject", xobjDict);

            int pageId = nextId++;
            var pageDict = new PdfDict();
            pageDict.Set("Type", new PdfName("Page"));
            pageDict.Set("Parent", new PdfRef(pagesId, 0));
            pageDict.Set("MediaBox", new PdfArray([new PdfInt(0), new PdfInt(0), new PdfReal(pb.WidthPt), new PdfReal(pb.HeightPt)]));
            pageDict.Set("Resources", resources);
            pageDict.Set("Contents", new PdfRef(contentId, 0));

            allObjects[pageId] = pageDict;
            kidRefs.Add(new PdfRef(pageId, 0));
        }

        int infoId = nextId++;
        var infoDict = new PdfDict();
        infoDict.Set("Title", EncodeUtf16BePdfString(doc.Title));
        infoDict.Set("Author", EncodeUtf16BePdfString(doc.Author));
        infoDict.Set("Producer", EncodeUtf16BePdfString("Rpdf Pure Self-Developed Engine 1.0"));
        allObjects[infoId] = infoDict;

        var catalogDict = new PdfDict();
        catalogDict.Set("Type", new PdfName("Catalog"));
        catalogDict.Set("Pages", new PdfRef(pagesId, 0));
        allObjects[catalogId] = catalogDict;

        var pagesDict = new PdfDict();
        pagesDict.Set("Type", new PdfName("Pages"));
        pagesDict.Set("Kids", new PdfArray(kidRefs));
        pagesDict.Set("Count", new PdfInt(kidRefs.Count));
        allObjects[pagesId] = pagesDict;

        return PdfPageMutator.WritePdfContainer(allObjects, nextId, catalogId, infoId);
    }

    private static PdfString EncodeUtf16BePdfString(string text)
    {
        byte[] content = Encoding.BigEndianUnicode.GetBytes(text);
        byte[] withBom = new byte[content.Length + 2];
        withBom[0] = 0xFE;
        withBom[1] = 0xFF;
        Buffer.BlockCopy(content, 0, withBom, 2, content.Length);
        return new PdfString(withBom, isHex: true);
    }

    private static int BuildType0FontObjects(
        int startId,
        TrueTypeFontData font,
        byte[] subsetTtf,
        Dictionary<ushort, string> gidToUni,
        out Dictionary<int, PdfObject> objs,
        out int nextId)
    {
        objs = new Dictionary<int, PdfObject>();
        int type0Id = startId++;
        int cidFontId = startId++;
        int descId = startId++;
        int fontFileId = startId++;
        int toUniId = startId++;
        nextId = startId;

        byte[] compressedTtf = PdfStreamCodec.FlateEncode(subsetTtf);
        var ffDict = new PdfDict();
        ffDict.Set("Filter", new PdfName("FlateDecode"));
        ffDict.Set("Length1", new PdfInt(subsetTtf.Length));
        objs[fontFileId] = new PdfStream(ffDict, compressedTtf);

        double scale = 1000.0 / font.UnitsPerEm;
        var descDict = new PdfDict();
        descDict.Set("Type", new PdfName("FontDescriptor"));
        descDict.Set("FontName", new PdfName("RPAA+" + font.FontPostScriptName));
        descDict.Set("Flags", new PdfInt(32));
        descDict.Set("FontBBox", new PdfArray([
            new PdfInt((long)Math.Round(font.XMin * scale)),
            new PdfInt((long)Math.Round(font.YMin * scale)),
            new PdfInt((long)Math.Round(font.XMax * scale)),
            new PdfInt((long)Math.Round(font.YMax * scale))
        ]));
        descDict.Set("ItalicAngle", new PdfInt(0));
        descDict.Set("Ascent", new PdfInt((long)Math.Round(font.Ascent * scale)));
        descDict.Set("Descent", new PdfInt((long)Math.Round(font.Descent * scale)));
        descDict.Set("CapHeight", new PdfInt((long)Math.Round(font.Ascent * scale * 0.85)));
        descDict.Set("StemV", new PdfInt(80));
        descDict.Set("FontFile2", new PdfRef(fontFileId, 0));
        objs[descId] = descDict;

        // /W array
        var wArray = new PdfArray();
        foreach (ushort gid in gidToUni.Keys.OrderBy(k => k))
        {
            wArray.Items.Add(new PdfInt(gid));
            wArray.Items.Add(new PdfArray([new PdfReal(font.GetWidthIn1000Em(gid))]));
        }

        var sysInfo = new PdfDict();
        sysInfo.Set("Registry", new PdfString("Adobe"u8.ToArray()));
        sysInfo.Set("Ordering", new PdfString("Identity"u8.ToArray()));
        sysInfo.Set("Supplement", new PdfInt(0));

        var cidDict = new PdfDict();
        cidDict.Set("Type", new PdfName("Font"));
        cidDict.Set("Subtype", new PdfName("CIDFontType2"));
        cidDict.Set("BaseFont", new PdfName("RPAA+" + font.FontPostScriptName));
        cidDict.Set("CIDSystemInfo", sysInfo);
        cidDict.Set("FontDescriptor", new PdfRef(descId, 0));
        cidDict.Set("DW", new PdfInt(1000));
        cidDict.Set("W", wArray);
        cidDict.Set("CIDToGIDMap", new PdfName("Identity"));
        objs[cidFontId] = cidDict;

        byte[] cmapBytes = BuildToUnicodeStream(gidToUni);
        var toUniDict = new PdfDict();
        toUniDict.Set("Filter", new PdfName("FlateDecode"));
        objs[toUniId] = new PdfStream(toUniDict, PdfStreamCodec.FlateEncode(cmapBytes));

        var type0Dict = new PdfDict();
        type0Dict.Set("Type", new PdfName("Font"));
        type0Dict.Set("Subtype", new PdfName("Type0"));
        type0Dict.Set("BaseFont", new PdfName("RPAA+" + font.FontPostScriptName));
        type0Dict.Set("Encoding", new PdfName("Identity-H"));
        type0Dict.Set("DescendantFonts", new PdfArray([new PdfRef(cidFontId, 0)]));
        type0Dict.Set("ToUnicode", new PdfRef(toUniId, 0));
        objs[type0Id] = type0Dict;

        return type0Id;
    }

    private static byte[] BuildToUnicodeStream(Dictionary<ushort, string> gidToUni)
    {
        var sb = new StringBuilder();
        sb.AppendLine("/CIDInit /ProcSet findresource begin");
        sb.AppendLine("12 dict begin");
        sb.AppendLine("begincmap");
        sb.AppendLine("/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def");
        sb.AppendLine("/CMapName /Adobe-Identity-UCS def");
        sb.AppendLine("/CMapType 2 def");
        sb.AppendLine("1 begincodespacerange");
        sb.AppendLine("<0000> <FFFF>");
        sb.AppendLine("endcodespacerange");

        var entries = gidToUni.OrderBy(k => k.Key).ToList();
        for (int i = 0; i < entries.Count; i += 100)
        {
            int count = Math.Min(100, entries.Count - i);
            sb.AppendLine($"{count} beginbfchar");
            for (int j = 0; j < count; j++)
            {
                var kv = entries[i + j];
                byte[] utf16 = Encoding.BigEndianUnicode.GetBytes(kv.Value);
                sb.Append('<').Append(kv.Key.ToString("X4", CultureInfo.InvariantCulture)).Append("> <");
                sb.Append(Convert.ToHexString(utf16)).AppendLine(">");
            }
            sb.AppendLine("endbfchar");
        }

        sb.AppendLine("endcmap");
        sb.AppendLine("CMapName currentdict /CMap defineresource pop");
        sb.AppendLine("end");
        sb.AppendLine("end");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private static void CollectCodepoints(EditableDocument doc, HashSet<int> reg, HashSet<int> bold)
    {
        void CollectRuns(IEnumerable<TextRun> runs)
        {
            foreach (var r in runs)
            {
                var target = r.Bold ? bold : reg;
                foreach (var rune in r.Text.EnumerateRunes())
                    target.Add(rune.Value);
            }
        }

        foreach (var p in doc.Pages)
        {
            foreach (var blk in p.Blocks)
            {
                switch (blk)
                {
                    case ParagraphBlock pb:
                        CollectRuns(pb.Runs);
                        break;
                    case TableBlock tb:
                        foreach (var row in tb.Rows)
                        {
                            foreach (var cell in row.Cells)
                            {
                                foreach (var cp in cell.Paragraphs)
                                    CollectRuns(cp.Runs);
                            }
                        }
                        break;
                }
            }
        }
    }

    private sealed class WrappedPiece
    {
        public string Text = string.Empty;
        public TrueTypeFontData Font = null!;
        public bool Bold;
        public bool Italic;
        public bool Underline;
        public double FontSize;
        public uint ColorRgb;
        public double WidthPt;
    }

    private sealed class WrappedLine
    {
        public List<WrappedPiece> Pieces { get; } = [];
        public double TotalWidthPt => Pieces.Sum(p => p.WidthPt);
        public double MaxFontSize => Pieces.Count == 0 ? 11 : Pieces.Max(p => p.FontSize);
    }

    private static List<PageStreamBuilder> LayoutAndDraw(EditableDocument doc, TrueTypeFontData regFont, TrueTypeFontData boldFont)
    {
        var pages = new List<PageStreamBuilder>();
        const double marginX = 54.0;
        const double marginTop = 54.0;
        const double marginBottom = 52.0;

        foreach (var ePage in doc.Pages)
        {
            double pageW = ePage.WidthPt > 100 ? ePage.WidthPt : 595.28;
            double pageH = ePage.HeightPt > 100 ? ePage.HeightPt : 841.89;
            double contentW = Math.Max(100, pageW - marginX * 2);

            PageStreamBuilder curPage = NewPage();
            double cursorTopY = marginTop;
            int imgCounter = 1;

            PageStreamBuilder NewPage()
            {
                var p = new PageStreamBuilder { WidthPt = pageW, HeightPt = pageH };
                pages.Add(p);
                return p;
            }

            void EnsureSpace(double neededH)
            {
                if (cursorTopY + neededH > pageH - marginBottom && cursorTopY > marginTop + 5)
                {
                    curPage = NewPage();
                    cursorTopY = marginTop;
                }
            }

            foreach (var blk in ePage.Blocks)
            {
                switch (blk)
                {
                    case ParagraphBlock para:
                        {
                            cursorTopY += para.SpaceBeforePt;
                            var wrapped = WrapParagraph(para, contentW, regFont, boldFont);
                            foreach (var line in wrapped)
                            {
                                double lineH = line.MaxFontSize * Math.Clamp(para.LineHeightMultiplier, 1.05, 2.0);
                                EnsureSpace(lineH);

                                double startX = marginX;
                                if (para.Alignment == DocAlignment.Center)
                                    startX = marginX + Math.Max(0, (contentW - line.TotalWidthPt) * 0.5);
                                else if (para.Alignment == DocAlignment.Right)
                                    startX = marginX + Math.Max(0, contentW - line.TotalWidthPt);

                                double baselinePdfY = pageH - (cursorTopY + line.MaxFontSize * 0.85);
                                DrawWrappedLine(curPage.Commands, line, startX, baselinePdfY);
                                cursorTopY += lineH;
                            }
                            cursorTopY += para.SpaceAfterPt;
                            break;
                        }

                    case TableBlock table when table.Rows.Count > 0:
                        {
                            int colCount = table.Rows.Max(r => r.Cells.Count);
                            if (colCount <= 0) break;

                            var colWidths = ComputeColumnWidths(table, colCount, contentW);
                            cursorTopY += 4;

                            foreach (var row in table.Rows)
                            {
                                var cellLayouts = new List<List<WrappedLine>>(colCount);
                                double rowH = 22.0;

                                for (int c = 0; c < colCount; c++)
                                {
                                    double cellW = Math.Max(20, colWidths[c] - 12);
                                    var lines = new List<WrappedLine>();
                                    if (c < row.Cells.Count)
                                    {
                                        foreach (var cp in row.Cells[c].Paragraphs)
                                        {
                                            lines.AddRange(WrapParagraph(cp, cellW, regFont, boldFont));
                                        }
                                    }
                                    if (lines.Count == 0)
                                        lines.Add(new WrappedLine());
                                    cellLayouts.Add(lines);

                                    double h = 10.0 + lines.Sum(l => l.MaxFontSize * 1.25);
                                    if (h > rowH) rowH = h;
                                }

                                EnsureSpace(rowH);

                                double cellX = marginX;
                                double topPdfY = pageH - cursorTopY;
                                double botPdfY = topPdfY - rowH;

                                for (int c = 0; c < colCount; c++)
                                {
                                    double cw = colWidths[c];
                                    uint? bg = c < row.Cells.Count ? row.Cells[c].BackgroundRgb : null;
                                    if (!bg.HasValue && row.IsHeader) bg = 0xEAE6DF;

                                    if (bg.HasValue)
                                    {
                                        SetFillRgb(curPage.Commands, bg.Value);
                                        curPage.Commands.AppendLine(FormattableString.Invariant($"{cellX:0.##} {botPdfY:0.##} {cw:0.##} {rowH:0.##} re f"));
                                    }

                                    // Matte thin border
                                    curPage.Commands.AppendLine("0.6 w 0.80 0.78 0.74 RG");
                                    curPage.Commands.AppendLine(FormattableString.Invariant($"{cellX:0.##} {botPdfY:0.##} {cw:0.##} {rowH:0.##} re S"));

                                    double ty = cursorTopY + 5.0;
                                    foreach (var line in cellLayouts[c])
                                    {
                                        double lh = line.MaxFontSize * 1.25;
                                        double baseY = pageH - (ty + line.MaxFontSize * 0.85);
                                        DrawWrappedLine(curPage.Commands, line, cellX + 6.0, baseY);
                                        ty += lh;
                                    }

                                    cellX += cw;
                                }

                                cursorTopY += rowH;
                            }
                            cursorTopY += 8;
                            break;
                        }

                    case ImageBlock img when img.ImageBytes.Length > 0:
                        {
                            var embedded = PrepareImage(img, $"Im{imgCounter++}");
                            if (embedded == null) break;

                            double drawW = img.WidthPt > 4 ? img.WidthPt : Math.Min(contentW, embedded.PixelWidth * 0.75);
                            double drawH = img.HeightPt > 4 ? img.HeightPt : drawW * embedded.PixelHeight / Math.Max(1, embedded.PixelWidth);
                            if (drawW > contentW)
                            {
                                double ratio = contentW / drawW;
                                drawW *= ratio;
                                drawH *= ratio;
                            }

                            EnsureSpace(drawH + 8);
                            curPage.Images.Add(embedded);

                            double drawX = marginX;
                            if (img.Alignment == DocAlignment.Center)
                                drawX = marginX + (contentW - drawW) * 0.5;
                            else if (img.Alignment == DocAlignment.Right)
                                drawX = marginX + (contentW - drawW);

                            double botPdfY = pageH - (cursorTopY + drawH);
                            curPage.Commands.AppendLine(FormattableString.Invariant($"q {drawW:0.##} 0 0 {drawH:0.##} {drawX:0.##} {botPdfY:0.##} cm /{embedded.PdfName} Do Q"));
                            cursorTopY += drawH + 10;
                            break;
                        }
                }
            }
        }

        return pages;
    }

    private static List<double> ComputeColumnWidths(TableBlock table, int colCount, double totalWidth)
    {
        var widths = new List<double>(colCount);
        if (table.ColumnWidthsPt.Count >= colCount && table.ColumnWidthsPt.Take(colCount).Sum() > 10)
        {
            double sum = table.ColumnWidthsPt.Take(colCount).Sum();
            double scale = totalWidth / sum;
            for (int c = 0; c < colCount; c++)
                widths.Add(table.ColumnWidthsPt[c] * scale);
        }
        else
        {
            double w = totalWidth / colCount;
            for (int c = 0; c < colCount; c++) widths.Add(w);
        }
        return widths;
    }

    private static List<WrappedLine> WrapParagraph(
        ParagraphBlock para,
        double maxWidth,
        TrueTypeFontData regFont,
        TrueTypeFontData boldFont)
    {
        var lines = new List<WrappedLine>();
        var curLine = new WrappedLine();
        double curX = 0;

        foreach (var run in para.Runs)
        {
            var font = run.Bold ? boldFont : regFont;
            double fs = Math.Clamp(run.FontSizePt, 6, 72);
            string normalized = run.Text.Replace("\r\n", "\n").Replace('\r', '\n');

            var segBuf = new StringBuilder();
            double segW = 0;

            void FlushSeg()
            {
                if (segBuf.Length == 0) return;
                curLine.Pieces.Add(new WrappedPiece
                {
                    Text = segBuf.ToString(),
                    Font = font,
                    Bold = run.Bold,
                    Italic = run.Italic,
                    Underline = run.Underline,
                    FontSize = fs,
                    ColorRgb = run.ColorRgb,
                    WidthPt = segW
                });
                segBuf.Clear();
                segW = 0;
            }

            foreach (var rune in normalized.EnumerateRunes())
            {
                if (rune.Value == '\n')
                {
                    FlushSeg();
                    lines.Add(curLine);
                    curLine = new WrappedLine();
                    curX = 0;
                    continue;
                }

                ushort gid = font.MapCodepoint(rune.Value);
                double cw = font.GetWidthIn1000Em(gid) * fs / 1000.0;

                if (curX + cw > maxWidth && (curLine.Pieces.Count > 0 || segBuf.Length > 0))
                {
                    FlushSeg();
                    lines.Add(curLine);
                    curLine = new WrappedLine();
                    curX = 0;
                }

                segBuf.Append(rune.ToString());
                segW += cw;
                curX += cw;
            }

            FlushSeg();
        }

        if (curLine.Pieces.Count > 0 || lines.Count == 0)
            lines.Add(curLine);

        return lines;
    }

    private static void DrawWrappedLine(StringBuilder sb, WrappedLine line, double startX, double baselineY)
    {
        double x = startX;
        foreach (var piece in line.Pieces)
        {
            if (string.IsNullOrEmpty(piece.Text)) continue;

            sb.AppendLine("BT");
            string fontKey = piece.Bold ? "F2" : "F1";
            sb.AppendLine(FormattableString.Invariant($"/{fontKey} {piece.FontSize:0.##} Tf"));
            SetFillRgb(sb, piece.ColorRgb);

            double skew = piece.Italic ? 0.24 : 0.0;
            sb.AppendLine(FormattableString.Invariant($"1 0 {skew:0.##} 1 {x:0.##} {baselineY:0.##} Tm"));

            sb.Append('<');
            foreach (var rune in piece.Text.EnumerateRunes())
            {
                ushort gid = piece.Font.MapCodepoint(rune.Value);
                sb.Append(gid.ToString("X4", CultureInfo.InvariantCulture));
            }
            sb.AppendLine("> Tj");
            sb.AppendLine("ET");

            if (piece.Underline)
            {
                double uy = baselineY - Math.Max(1.2, piece.FontSize * 0.12);
                SetStrokeRgb(sb, piece.ColorRgb);
                sb.AppendLine(FormattableString.Invariant($"0.7 w {x:0.##} {uy:0.##} m {x + piece.WidthPt:0.##} {uy:0.##} l S"));
            }

            x += piece.WidthPt;
        }
    }

    private static void SetFillRgb(StringBuilder sb, uint rgb)
    {
        double r = ((rgb >> 16) & 0xFF) / 255.0;
        double g = ((rgb >> 8) & 0xFF) / 255.0;
        double b = (rgb & 0xFF) / 255.0;
        sb.AppendLine(FormattableString.Invariant($"{r:0.###} {g:0.###} {b:0.###} rg"));
    }

    private static void SetStrokeRgb(StringBuilder sb, uint rgb)
    {
        double r = ((rgb >> 16) & 0xFF) / 255.0;
        double g = ((rgb >> 8) & 0xFF) / 255.0;
        double b = (rgb & 0xFF) / 255.0;
        sb.AppendLine(FormattableString.Invariant($"{r:0.###} {g:0.###} {b:0.###} RG"));
    }

    private static EmbeddedImageRef? PrepareImage(ImageBlock img, string pdfName)
    {
        byte[] b = img.ImageBytes;
        if (b.Length >= 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47)
        {
            if (TryDecodePngToRgbAndAlpha(b, out int w, out int h, out byte[] rgb, out byte[]? alpha))
            {
                return new EmbeddedImageRef
                {
                    PdfName = pdfName,
                    PixelWidth = w,
                    PixelHeight = h,
                    ColorSpace = "DeviceRGB",
                    Filter = "FlateDecode",
                    RawStreamData = PdfStreamCodec.FlateEncode(rgb),
                    AlphaStreamData = alpha != null ? PdfStreamCodec.FlateEncode(alpha) : null
                };
            }
        }
        else if (b.Length >= 4 && b[0] == 0xFF && b[1] == 0xD8)
        {
            if (TryReadJpegSize(b, out int w, out int h, out int components))
            {
                return new EmbeddedImageRef
                {
                    PdfName = pdfName,
                    PixelWidth = w,
                    PixelHeight = h,
                    ColorSpace = components == 1 ? "DeviceGray" : "DeviceRGB",
                    Filter = "DCTDecode",
                    RawStreamData = b
                };
            }
        }
        return null;
    }

    private static bool TryReadJpegSize(byte[] data, out int width, out int height, out int components)
    {
        width = height = components = 0;
        int i = 2;
        while (i + 4 < data.Length)
        {
            if (data[i] != 0xFF) { i++; continue; }
            byte marker = data[i + 1];
            if (marker == 0xD8 || marker == 0xD9 || marker == 0x00) { i += 2; continue; }
            if (i + 4 > data.Length) break;
            int segLen = (data[i + 2] << 8) | data[i + 3];
            if (marker is 0xC0 or 0xC1 or 0xC2 && i + 9 < data.Length)
            {
                height = (data[i + 5] << 8) | data[i + 6];
                width = (data[i + 7] << 8) | data[i + 8];
                components = data[i + 9];
                return width > 0 && height > 0;
            }
            i += 2 + Math.Max(2, segLen);
        }
        return false;
    }

    private static bool TryDecodePngToRgbAndAlpha(byte[] png, out int width, out int height, out byte[] rgb, out byte[]? alpha)
    {
        width = height = 0;
        rgb = [];
        alpha = null;

        int pos = 8;
        byte colorType = 2;
        byte bitDepth = 8;
        byte[]? palette = null;
        using var idatMs = new MemoryStream();

        while (pos + 12 <= png.Length)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos, 4));
            string type = Encoding.ASCII.GetString(png, pos + 4, 4);
            int dataOff = pos + 8;
            if (dataOff + len > png.Length) break;

            if (type == "IHDR" && len >= 13)
            {
                width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(dataOff, 4));
                height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(dataOff + 4, 4));
                bitDepth = png[dataOff + 8];
                colorType = png[dataOff + 9];
            }
            else if (type == "PLTE")
            {
                palette = new byte[len];
                Buffer.BlockCopy(png, dataOff, palette, 0, len);
            }
            else if (type == "IDAT")
            {
                idatMs.Write(png, dataOff, len);
            }
            else if (type == "IEND")
            {
                break;
            }

            pos = dataOff + len + 4;
        }

        if (width <= 0 || height <= 0 || bitDepth != 8 || idatMs.Length == 0)
            return false;

        int srcChannels = colorType switch
        {
            0 => 1,
            2 => 3,
            3 => 1,
            4 => 2,
            6 => 4,
            _ => 0
        };
        if (srcChannels == 0) return false;

        byte[] raw;
        using (var src = new MemoryStream(idatMs.ToArray()))
        using (var zs = new ZLibStream(src, CompressionMode.Decompress))
        using (var dst = new MemoryStream())
        {
            zs.CopyTo(dst);
            raw = dst.ToArray();
        }

        int rowBytes = width * srcChannels;
        int stride = rowBytes + 1;
        if (raw.Length < stride * height) return false;

        byte[] unfilt = new byte[width * height * srcChannels];
        byte[] prev = new byte[rowBytes];

        for (int y = 0; y < height; y++)
        {
            byte ft = raw[y * stride];
            int srcOff = y * stride + 1;
            int dstOff = y * rowBytes;
            for (int i = 0; i < rowBytes; i++)
            {
                byte r = raw[srcOff + i];
                byte left = i >= srcChannels ? unfilt[dstOff + i - srcChannels] : (byte)0;
                byte up = prev[i];
                byte ul = i >= srcChannels ? prev[i - srcChannels] : (byte)0;

                byte v = ft switch
                {
                    0 => r,
                    1 => (byte)(r + left),
                    2 => (byte)(r + up),
                    3 => (byte)(r + ((left + up) >> 1)),
                    4 => (byte)(r + Paeth(left, up, ul)),
                    _ => r
                };
                unfilt[dstOff + i] = v;
            }
            Buffer.BlockCopy(unfilt, dstOff, prev, 0, rowBytes);
        }

        rgb = new byte[width * height * 3];
        if (colorType is 4 or 6) alpha = new byte[width * height];

        for (int p = 0; p < width * height; p++)
        {
            switch (colorType)
            {
                case 0:
                    rgb[p * 3] = rgb[p * 3 + 1] = rgb[p * 3 + 2] = unfilt[p];
                    break;
                case 2:
                    rgb[p * 3] = unfilt[p * 3];
                    rgb[p * 3 + 1] = unfilt[p * 3 + 1];
                    rgb[p * 3 + 2] = unfilt[p * 3 + 2];
                    break;
                case 3 when palette != null:
                    int idx = unfilt[p] * 3;
                    if (idx + 2 < palette.Length)
                    {
                        rgb[p * 3] = palette[idx];
                        rgb[p * 3 + 1] = palette[idx + 1];
                        rgb[p * 3 + 2] = palette[idx + 2];
                    }
                    break;
                case 4:
                    rgb[p * 3] = rgb[p * 3 + 1] = rgb[p * 3 + 2] = unfilt[p * 2];
                    alpha![p] = unfilt[p * 2 + 1];
                    break;
                case 6:
                    rgb[p * 3] = unfilt[p * 4];
                    rgb[p * 3 + 1] = unfilt[p * 4 + 1];
                    rgb[p * 3 + 2] = unfilt[p * 4 + 2];
                    alpha![p] = unfilt[p * 4 + 3];
                    break;
            }
        }

        return true;
    }

    private static byte Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return (byte)a;
        if (pb <= pc) return (byte)b;
        return (byte)c;
    }
}
