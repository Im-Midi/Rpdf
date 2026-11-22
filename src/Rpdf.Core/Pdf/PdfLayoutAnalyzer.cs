using System.Text;
using Rpdf.Core.Model;

namespace Rpdf.Core.Pdf;

public sealed class LayoutAnalysisOptions
{
    public bool MergeParagraphs { get; set; } = true;
    public bool RecognizeTables { get; set; } = true;
}

public static class PdfLayoutAnalyzer
{
    private sealed class VisualLine
    {
        public double Y { get; set; }
        public double MinX { get; set; }
        public double MaxX { get; set; }
        public double AvgFontSize { get; set; }
        public List<ExtractedTextSpan> Spans { get; } = [];
        public bool Consumed { get; set; }
    }

    private sealed class GridRegion
    {
        public List<double> RowYs { get; } = [];
        public List<double> ColXs { get; } = [];
        public double MinY => RowYs[0];
        public double MaxY => RowYs[^1];
        public double MinX => ColXs[0];
        public double MaxX => ColXs[^1];
    }

    public static EditableDocument Analyze(PdfDocumentParser parser, LayoutAnalysisOptions? options = null)
    {
        options ??= new LayoutAnalysisOptions();
        var doc = new EditableDocument
        {
            Title = string.IsNullOrWhiteSpace(parser.Title) ? "PDF 文档" : parser.Title,
            Author = string.IsNullOrWhiteSpace(parser.Author) ? "Rpdf" : parser.Author
        };

        var extractedPages = new List<PageExtractResult>(parser.Pages.Count);
        foreach (var page in parser.Pages)
        {
            extractedPages.Add(PdfContentExtractor.ExtractPage(parser, page));
        }

        double bodyFontSize = EstimateBodyFontSize(extractedPages);

        foreach (var pageRes in extractedPages)
        {
            var ePage = new EditablePage
            {
                PageNumber = pageRes.PageNumber,
                WidthPt = pageRes.WidthPt,
                HeightPt = pageRes.HeightPt
            };

            BuildPageBlocks(pageRes, ePage, bodyFontSize, options);
            doc.Pages.Add(ePage);
        }

        return doc;
    }

    private static double EstimateBodyFontSize(List<PageExtractResult> pages)
    {
        var counts = new Dictionary<int, int>();
        foreach (var p in pages)
        {
            foreach (var s in p.TextSpans)
            {
                int bucket = (int)Math.Round(Math.Clamp(s.FontSize, 6, 48));
                counts[bucket] = counts.GetValueOrDefault(bucket) + s.Text.Length;
            }
        }
        if (counts.Count == 0) return 11.0;
        return counts.OrderByDescending(kv => kv.Value).First().Key;
    }

    private static void BuildPageBlocks(
        PageExtractResult page,
        EditablePage target,
        double bodyFontSize,
        LayoutAnalysisOptions options)
    {
        var lines = ClusterVisualLines(page.TextSpans);
        var positionedBlocks = new List<(double Y, DocBlock Block)>();

        // 1. Add images positioned by Y
        foreach (var img in page.Images)
        {
            positionedBlocks.Add((img.Y, new ImageBlock
            {
                ImageBytes = img.ImageBytes,
                MimeType = img.MimeType,
                WidthPt = img.WidthPt,
                HeightPt = img.HeightPt,
                PixelWidth = img.PixelWidth,
                PixelHeight = img.PixelHeight,
                Alignment = DocAlignment.Center
            }));
        }

        // 2. Grid-line table detection (Mode A)
        if (options.RecognizeTables)
        {
            var grids = DetectGridRegions(page.Lines);
            foreach (var grid in grids)
            {
                var table = BuildTableFromGrid(grid, lines, page.TextSpans);
                if (table != null)
                {
                    positionedBlocks.Add((grid.MinY, table));
                }
            }

            // 3. Whitespace-column table detection (Mode B) on remaining unconsumed lines
            DetectWhitespaceTables(lines, positionedBlocks);
        }

        // 4. Reconstruct paragraphs and headings from remaining visual lines
        var freeLines = lines.Where(l => !l.Consumed).OrderBy(l => l.Y).ToList();
        BuildParagraphs(freeLines, page.WidthPt, bodyFontSize, options.MergeParagraphs, positionedBlocks);

        foreach (var item in positionedBlocks.OrderBy(b => b.Y))
        {
            target.Blocks.Add(item.Block);
        }

        if (target.Blocks.Count == 0)
        {
            target.Blocks.Add(ParagraphBlock.FromText("（本页暂无可提取的文本内容，可能为纯扫描图像页）", ParagraphRole.Normal, 10.5, colorRgb: 0x6E6A63));
        }
    }

    private static List<VisualLine> ClusterVisualLines(List<ExtractedTextSpan> spans)
    {
        var sorted = spans
            .Where(s => !string.IsNullOrWhiteSpace(s.Text))
            .OrderBy(s => s.Y)
            .ThenBy(s => s.X)
            .ToList();

        var lines = new List<VisualLine>();
        foreach (var span in sorted)
        {
            VisualLine? match = null;
            double tol = Math.Max(2.8, span.FontSize * 0.42);
            foreach (var line in lines)
            {
                if (Math.Abs(line.Y - span.Y) <= tol)
                {
                    match = line;
                    break;
                }
            }

            if (match == null)
            {
                match = new VisualLine { Y = span.Y };
                lines.Add(match);
            }
            match.Spans.Add(span);
        }

        foreach (var line in lines)
        {
            line.Spans.Sort((a, b) => a.X.CompareTo(b.X));
            line.MinX = line.Spans.Min(s => s.X);
            line.MaxX = line.Spans.Max(s => s.X + s.Width);
            line.AvgFontSize = line.Spans.Average(s => s.FontSize);
        }

        lines.Sort((a, b) => a.Y.CompareTo(b.Y));
        return lines;
    }

    private static List<GridRegion> DetectGridRegions(List<ExtractedLine> lines)
    {
        var hLines = lines.Where(l => l.IsHorizontal)
            .Select(l => (Y: (l.Y1 + l.Y2) * 0.5, MinX: Math.Min(l.X1, l.X2), MaxX: Math.Max(l.X1, l.X2)))
            .OrderBy(l => l.Y)
            .ToList();

        var vLines = lines.Where(l => l.IsVertical)
            .Select(l => (X: (l.X1 + l.X2) * 0.5, MinY: Math.Min(l.Y1, l.Y2), MaxY: Math.Max(l.Y1, l.Y2)))
            .OrderBy(l => l.X)
            .ToList();

        var regions = new List<GridRegion>();
        if (hLines.Count < 3 || vLines.Count < 3)
            return regions;

        var rowYs = ClusterCoords(hLines.Select(h => h.Y), 3.0);
        var colXs = ClusterCoords(vLines.Select(v => v.X), 3.0);

        if (rowYs.Count < 3 || colXs.Count < 3)
            return regions;

        // Partition rowYs into contiguous vertical table regions where horizontal lines span similar X range
        // and vertical lines exist within that Y band
        int startRow = 0;
        while (startRow < rowYs.Count - 1)
        {
            int endRow = startRow + 1;
            while (endRow < rowYs.Count)
            {
                bool connected = vLines.Any(v => v.MinY <= rowYs[endRow - 1] + 4 && v.MaxY >= rowYs[endRow] - 4);
                if (!connected) break;
                endRow++;
            }

            if (endRow - startRow >= 3)
            {
                double minY = rowYs[startRow];
                double maxY = rowYs[endRow - 1];
                var activeCols = ClusterCoords(
                    vLines.Where(v => v.MaxY >= minY + 4 && v.MinY <= maxY - 4).Select(v => v.X), 3.0);

                if (activeCols.Count >= 3)
                {
                    var reg = new GridRegion();
                    for (int r = startRow; r < endRow; r++) reg.RowYs.Add(rowYs[r]);
                    reg.ColXs.AddRange(activeCols);
                    regions.Add(reg);
                }
            }

            startRow = Math.Max(startRow + 1, endRow);
        }

        return regions;
    }

    private static List<double> ClusterCoords(IEnumerable<double> coords, double tolerance)
    {
        var result = new List<double>();
        foreach (double c in coords.OrderBy(x => x))
        {
            if (result.Count == 0 || Math.Abs(result[^1] - c) > tolerance)
                result.Add(c);
            else
                result[^1] = (result[^1] + c) * 0.5;
        }
        return result;
    }

    private static TableBlock? BuildTableFromGrid(GridRegion grid, List<VisualLine> visualLines, List<ExtractedTextSpan> allSpans)
    {
        int rowCount = grid.RowYs.Count - 1;
        int colCount = grid.ColXs.Count - 1;
        if (rowCount < 1 || colCount < 2) return null;

        var table = new TableBlock();
        for (int c = 0; c < colCount; c++)
            table.ColumnWidthsPt.Add(Math.Max(24, grid.ColXs[c + 1] - grid.ColXs[c]));

        int populatedCells = 0;
        var matchedSpans = new HashSet<ExtractedTextSpan>();

        for (int r = 0; r < rowCount; r++)
        {
            double yTop = grid.RowYs[r] - 2.0;
            double yBot = grid.RowYs[r + 1] + 2.0;
            var row = new TableRowData { IsHeader = r == 0 };

            for (int c = 0; c < colCount; c++)
            {
                double xLeft = grid.ColXs[c] - 2.0;
                double xRight = grid.ColXs[c + 1] + 2.0;

                var cellSpans = allSpans
                    .Where(s =>
                    {
                        double baselineY = s.Y;
                        double midX = s.X + Math.Min(s.Width * 0.3, 8);
                        return baselineY >= yTop && baselineY <= yBot && midX >= xLeft && midX <= xRight;
                    })
                    .OrderBy(s => s.Y)
                    .ThenBy(s => s.X)
                    .ToList();

                var cell = new TableCellData();
                if (cellSpans.Count > 0)
                {
                    populatedCells++;
                    foreach (var s in cellSpans) matchedSpans.Add(s);

                    var cellLines = ClusterVisualLines(cellSpans);
                    foreach (var cl in cellLines)
                    {
                        var para = BuildParagraphFromSpans(cl.Spans, DocAlignment.Left);
                        para.SpaceAfterPt = 1;
                        cell.Paragraphs.Add(para);
                    }
                }
                else
                {
                    cell.Paragraphs.Add(ParagraphBlock.FromText(string.Empty, ParagraphRole.Normal, 10));
                }

                row.Cells.Add(cell);
            }

            table.Rows.Add(row);
        }

        if (populatedCells < 2)
            return null;

        // Mark visual lines wholly inside this grid as consumed
        foreach (var vl in visualLines)
        {
            if (vl.Spans.Count > 0 && vl.Spans.All(s => matchedSpans.Contains(s)))
                vl.Consumed = true;
        }

        return table;
    }

    private static void DetectWhitespaceTables(List<VisualLine> lines, List<(double Y, DocBlock Block)> output)
    {
        var lineCells = new List<(VisualLine Line, List<(double X, List<ExtractedTextSpan> Spans)> Cols)>();

        foreach (var line in lines)
        {
            if (line.Consumed)
            {
                FlushTableCandidate(lineCells, output);
                lineCells.Clear();
                continue;
            }

            var cols = SplitLineByLargeGaps(line);
            if (cols.Count >= 2)
            {
                lineCells.Add((line, cols));
            }
            else
            {
                FlushTableCandidate(lineCells, output);
                lineCells.Clear();
            }
        }
        FlushTableCandidate(lineCells, output);
    }

    private static List<(double X, List<ExtractedTextSpan> Spans)> SplitLineByLargeGaps(VisualLine line)
    {
        var cols = new List<(double X, List<ExtractedTextSpan> Spans)>();
        if (line.Spans.Count == 0) return cols;

        double gapThreshold = Math.Max(16.0, line.AvgFontSize * 1.6);
        var current = new List<ExtractedTextSpan> { line.Spans[0] };
        double currentRight = line.Spans[0].X + line.Spans[0].Width;

        for (int i = 1; i < line.Spans.Count; i++)
        {
            var sp = line.Spans[i];
            if (sp.X - currentRight >= gapThreshold)
            {
                cols.Add((current[0].X, current));
                current = [sp];
            }
            else
            {
                current.Add(sp);
            }
            currentRight = Math.Max(currentRight, sp.X + sp.Width);
        }
        cols.Add((current[0].X, current));
        return cols;
    }

    private static void FlushTableCandidate(
        List<(VisualLine Line, List<(double X, List<ExtractedTextSpan> Spans)> Cols)> candidates,
        List<(double Y, DocBlock Block)> output)
    {
        if (candidates.Count < 2) return;

        int maxCols = candidates.Max(c => c.Cols.Count);
        if (maxCols < 2 || maxCols > 12) return;

        // Verify column count consistency across rows
        int consistentRows = candidates.Count(c => c.Cols.Count == maxCols);
        if (consistentRows < candidates.Count * 0.7) return;

        // Compute canonical column X anchors
        var anchors = new List<double>();
        foreach (var row in candidates.Where(c => c.Cols.Count == maxCols))
        {
            if (anchors.Count == 0)
            {
                anchors.AddRange(row.Cols.Select(c => c.X));
            }
            else
            {
                for (int k = 0; k < maxCols; k++)
                    anchors[k] = Math.Min(anchors[k], row.Cols[k].X);
            }
        }

        var table = new TableBlock();
        for (int c = 0; c < maxCols; c++)
        {
            double w = c + 1 < maxCols ? Math.Max(48, anchors[c + 1] - anchors[c]) : 100;
            table.ColumnWidthsPt.Add(w);
        }

        for (int r = 0; r < candidates.Count; r++)
        {
            var rowData = new TableRowData { IsHeader = r == 0 };
            var (line, cols) = candidates[r];
            line.Consumed = true;

            for (int c = 0; c < maxCols; c++)
            {
                var cell = new TableCellData();
                if (c < cols.Count)
                {
                    var p = BuildParagraphFromSpans(cols[c].Spans, DocAlignment.Left);
                    p.SpaceAfterPt = 1;
                    cell.Paragraphs.Add(p);
                }
                else
                {
                    cell.Paragraphs.Add(ParagraphBlock.FromText(string.Empty, ParagraphRole.Normal, 10));
                }
                rowData.Cells.Add(cell);
            }
            table.Rows.Add(rowData);
        }

        output.Add((candidates[0].Line.Y, table));
    }

    private static void BuildParagraphs(
        List<VisualLine> lines,
        double pageWidthPt,
        double bodySize,
        bool mergeParagraphs,
        List<(double Y, DocBlock Block)> output)
    {
        ParagraphBlock? currentPara = null;
        VisualLine? prevLine = null;
        double currentParaY = 0;

        void FlushCurrent()
        {
            if (currentPara != null)
            {
                output.Add((currentParaY, currentPara));
                currentPara = null;
            }
        }

        foreach (var line in lines)
        {
            bool allBold = line.Spans.All(s => s.IsBold);
            double fontSize = line.AvgFontSize;
            string lineText = MergeLineText(line.Spans);

            ParagraphRole role = ParagraphRole.Normal;
            if (fontSize >= bodySize * 1.45 || fontSize >= 17.5)
                role = ParagraphRole.Heading1;
            else if (fontSize >= bodySize * 1.2 || (fontSize >= 13.0 && allBold))
                role = ParagraphRole.Heading2;
            else if (allBold && lineText.Length <= 42 && fontSize >= bodySize * 0.95)
                role = ParagraphRole.Heading3;

            DocAlignment align = DetectAlignment(line, pageWidthPt);

            bool shouldMerge = mergeParagraphs &&
                               currentPara != null &&
                               prevLine != null &&
                               role == ParagraphRole.Normal &&
                               currentPara.Role == ParagraphRole.Normal &&
                               align == DocAlignment.Left &&
                               currentPara.Alignment == DocAlignment.Left &&
                               Math.Abs(fontSize - prevLine.AvgFontSize) <= 1.2 &&
                               (line.Y - prevLine.Y) <= fontSize * 1.75 &&
                               Math.Abs(line.MinX - prevLine.MinX) <= 18.0 &&
                               !EndsWithHardBreak(MergeLineText(prevLine.Spans));

            if (shouldMerge && currentPara != null)
            {
                AppendSpansToParagraph(currentPara, line.Spans, addSpaceIfNeeded: true);
                prevLine = line;
            }
            else
            {
                FlushCurrent();
                currentPara = BuildParagraphFromSpans(line.Spans, align, role);
                currentParaY = line.Y;
                prevLine = line;
                if (role != ParagraphRole.Normal)
                {
                    FlushCurrent();
                    prevLine = null;
                }
            }
        }

        FlushCurrent();
    }

    private static DocAlignment DetectAlignment(VisualLine line, double pageWidthPt)
    {
        double leftMargin = line.MinX;
        double rightMargin = pageWidthPt - line.MaxX;
        double lineWidth = line.MaxX - line.MinX;

        if (lineWidth < pageWidthPt * 0.72)
        {
            if (Math.Abs(leftMargin - rightMargin) <= 22 && leftMargin > 65)
                return DocAlignment.Center;
            if (rightMargin >= 35 && rightMargin <= 95 && leftMargin > pageWidthPt * 0.45)
                return DocAlignment.Right;
        }
        return DocAlignment.Left;
    }

    private static bool EndsWithHardBreak(string s)
    {
        string t = s.TrimEnd();
        if (t.Length == 0) return true;
        char last = t[^1];
        return last is '。' or '！' or '？' or '.' or '!' or '?' or '：' or ':';
    }

    private static ParagraphBlock BuildParagraphFromSpans(
        List<ExtractedTextSpan> spans,
        DocAlignment alignment,
        ParagraphRole role = ParagraphRole.Normal)
    {
        var p = new ParagraphBlock
        {
            Role = role,
            Alignment = alignment,
            SpaceBeforePt = role == ParagraphRole.Heading1 ? 8 : role == ParagraphRole.Heading2 ? 6 : 0,
            SpaceAfterPt = role == ParagraphRole.Heading1 ? 8 : 5
        };
        AppendSpansToParagraph(p, spans, addSpaceIfNeeded: false);
        return p;
    }

    private static void AppendSpansToParagraph(ParagraphBlock para, List<ExtractedTextSpan> spans, bool addSpaceIfNeeded)
    {
        if (spans.Count == 0) return;

        if (addSpaceIfNeeded && para.Runs.Count > 0)
        {
            string prev = para.Runs[^1].Text;
            string next = spans[0].Text;
            if (prev.Length > 0 && next.Length > 0 && IsAsciiWordChar(prev[^1]) && IsAsciiWordChar(next[0]))
            {
                para.Runs[^1].Text += " ";
            }
        }

        double prevRight = spans[0].X;
        for (int i = 0; i < spans.Count; i++)
        {
            var s = spans[i];
            string text = s.Text;
            if (i > 0)
            {
                double gap = s.X - prevRight;
                if (gap > Math.Max(1.8, s.FontSize * 0.18))
                {
                    string prevTxt = para.Runs.Count > 0 ? para.Runs[^1].Text : string.Empty;
                    if (prevTxt.Length > 0 && !char.IsWhiteSpace(prevTxt[^1]) &&
                        text.Length > 0 && !char.IsWhiteSpace(text[0]) &&
                        (IsAsciiWordChar(prevTxt[^1]) || IsAsciiWordChar(text[0]) || gap > s.FontSize * 0.5))
                    {
                        text = " " + text;
                    }
                }
            }
            prevRight = Math.Max(prevRight, s.X + s.Width);

            if (para.Runs.Count > 0)
            {
                var last = para.Runs[^1];
                if (last.Bold == s.IsBold &&
                    last.Italic == s.IsItalic &&
                    Math.Abs(last.FontSizePt - s.FontSize) < 0.6 &&
                    last.ColorRgb == s.ColorRgb &&
                    last.FontName == s.FontName)
                {
                    last.Text += text;
                    continue;
                }
            }

            para.Runs.Add(new TextRun
            {
                Text = text,
                FontName = s.FontName,
                FontSizePt = Math.Round(s.FontSize, 1),
                Bold = s.IsBold,
                Italic = s.IsItalic,
                ColorRgb = s.ColorRgb
            });
        }
    }

    private static string MergeLineText(List<ExtractedTextSpan> spans)
    {
        var sb = new StringBuilder();
        double prevRight = spans.Count > 0 ? spans[0].X : 0;
        for (int i = 0; i < spans.Count; i++)
        {
            if (i > 0 && spans[i].X - prevRight > spans[i].FontSize * 0.2)
                sb.Append(' ');
            sb.Append(spans[i].Text);
            prevRight = spans[i].X + spans[i].Width;
        }
        return sb.ToString();
    }

    private static bool IsAsciiWordChar(char c) =>
        (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
}
