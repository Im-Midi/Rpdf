using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Xml;
using Rpdf.Core.Model;
using Rpdf.Core.Office;
using Rpdf.Core.Pdf;
using Rpdf.Core.Printing;
using Rpdf.Core.Rendering;
using Rpdf.Core.SystemIntegration;
using Rpdf.Core.Updating;

namespace Rpdf.Tests;

internal static class Program
{
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        string rootDir = FindRepoRoot();
        Console.WriteLine($"[Rpdf.Tests] 仓库根目录: {rootDir}");

        try
        {
            string iconPath = Path.Combine(rootDir, "src", "Rpdf.App", "Assets", "rpdf.ico");
            IconGenerator.GenerateMatteIcon(iconPath);
            Console.WriteLine($"[Asset] 已生成哑光质感图标: {iconPath}");

            string samplePath = Path.Combine(rootDir, "samples", "Rpdf功能演示文档.pdf");
            Directory.CreateDirectory(Path.GetDirectoryName(samplePath)!);
            var demoDoc = BuildDemoDocument();
            byte[] demoPdfBytes = PdfWriter.WriteToBytes(demoDoc);
            File.WriteAllBytes(samplePath, demoPdfBytes);
            Console.WriteLine($"[Sample] 已生成 3 页中文演示文档: {samplePath} ({demoPdfBytes.Length:N0} 字节)");

            RunTest("1. PDF 1.7 中文字体子集生成与回读解析", () => TestPdfRoundTrip(demoPdfBytes));
            RunTest("2. PDF 1.5+ ObjStm 与 XRef 压缩流 (PNG Predictor) 解析", TestPdf15CompressedStreams);
            RunTest("3. WinRT 原生 Windows.Data.Pdf 光栅化渲染", () => TestWinRtRendering(demoPdfBytes));
            RunTest("4. 无损删除指定页面并重构 PDF", () => TestDeletePageMutation(demoPdfBytes));
            RunTest("5. PDF -> Word(.docx) -> 修改 -> 回写 PDF 全闭环", () => TestWordEditLoop(demoPdfBytes));
            RunTest("6. PDF -> Excel(.xlsx) 多工作表与数值样式合规性", () => TestExcelExport(demoPdfBytes));
            RunTest("7. 安全移入系统回收站 API 验证", TestRecycleBin);
            RunTest("8. 打印纸张自适应 (A4/A3/横竖版) 与页码解析验证", TestPrintAdaptiveLayout);
            RunTest("9. GitHub 在线迭代升级解析、MZ 校验下载与断网识别验证", TestGitHubUpdater);

            Console.WriteLine();
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("全部 9 项核心端到端测试均已通过 (ALL PASS)!");
            Console.ResetColor();
            return 0;
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"测试失败: {ex}");
            Console.ResetColor();
            return 1;
        }
    }

    private static void RunTest(string name, Action action)
    {
        Console.Write($"[TEST] {name} ... ");
        action();
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("PASS");
        Console.ResetColor();
    }

    private static void TestPdfRoundTrip(byte[] pdfBytes)
    {
        var parser = PdfDocumentParser.Parse(pdfBytes);
        Assert(parser.Pages.Count == 3, $"期望 3 页，实际 {parser.Pages.Count}");

        var extracted = PdfLayoutAnalyzer.Analyze(parser);
        Assert(extracted.Pages.Count == 3, $"解析后期望 3 页，实际 {extracted.Pages.Count}");

        string page1Text = string.Join("\n", extracted.Pages[0].Blocks.OfType<ParagraphBlock>().Select(p => p.PlainText));
        Assert(page1Text.Contains("Rpdf 全自研文档引擎演示报告"), "第 1 页未提取到预期中文标题");

        var tables = extracted.GetAllTables().ToList();
        Assert(tables.Count >= 1, "未从演示文档中识别出表格");
        Assert(tables[0].Rows.Count >= 4, $"表格行数异常: {tables[0].Rows.Count}");
        string header0 = tables[0].Rows[0].Cells[0].PlainText;
        Assert(header0.Contains("项目名称"), $"表格表头识别不匹配: {header0}");
    }

    private static void TestPdf15CompressedStreams()
    {
        // Construct a minimal PDF 1.5 with ObjStm and XRef stream using FlateDecode + Predictor 12
        var objsInStm = new StringBuilder();
        string obj1 = "<< /Type /Catalog /Pages 2 0 R >>";
        string obj2 = "<< /Type /Pages /Kids [3 0 R] /Count 1 >>";
        string obj3 = "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> >> >> /Contents 4 0 R >>";

        int off1 = 0;
        int off2 = obj1.Length + 1;
        int off3 = off2 + obj2.Length + 1;
        string header = $"1 {off1} 2 {off2} 3 {off3} ";
        string stmBody = header + obj1 + " " + obj2 + " " + obj3;
        byte[] stmCompressed = PdfStreamCodec.FlateEncode(Encoding.ASCII.GetBytes(stmBody));

        byte[] contentRaw = Encoding.ASCII.GetBytes("BT /F1 14 Tf 72 750 Td (PDF15 ObjStm Test OK) Tj ET");
        byte[] contentComp = PdfStreamCodec.FlateEncode(contentRaw);

        using var ms = new MemoryStream();
        void Ascii(string s) => ms.Write(Encoding.ASCII.GetBytes(s));
        Ascii("%PDF-1.5\n");

        long offObj4 = ms.Position;
        Ascii($"4 0 obj\n<< /Length {contentComp.Length} /Filter /FlateDecode >>\nstream\n");
        ms.Write(contentComp);
        Ascii("\nendstream\nendobj\n");

        long offObj5 = ms.Position;
        Ascii($"5 0 obj\n<< /Type /ObjStm /N 3 /First {header.Length} /Filter /FlateDecode /Length {stmCompressed.Length} >>\nstream\n");
        ms.Write(stmCompressed);
        Ascii("\nendstream\nendobj\n");

        // Build XRef entries for 0..6 with W=[1,4,2] + PNG Up predictor (Predictor=12, Columns=7)
        long offXref = ms.Position;
        var rawEntries = new List<byte[]>();
        byte[] MakeEntry(byte type, uint f1, ushort f2)
        {
            var e = new byte[7];
            e[0] = type;
            BinaryPrimitives.WriteUInt32BigEndian(e.AsSpan(1, 4), f1);
            BinaryPrimitives.WriteUInt16BigEndian(e.AsSpan(5, 2), f2);
            return e;
        }
        rawEntries.Add(MakeEntry(0, 0, 65535));
        rawEntries.Add(MakeEntry(2, 5, 0)); // obj 1 in ObjStm 5 idx 0
        rawEntries.Add(MakeEntry(2, 5, 1)); // obj 2 in ObjStm 5 idx 1
        rawEntries.Add(MakeEntry(2, 5, 2)); // obj 3 in ObjStm 5 idx 2
        rawEntries.Add(MakeEntry(1, (uint)offObj4, 0));
        rawEntries.Add(MakeEntry(1, (uint)offObj5, 0));
        rawEntries.Add(MakeEntry(1, (uint)offXref, 0));

        // Encode with PNG Predictor 12 (Up = 2)
        using var predMs = new MemoryStream();
        var prev = new byte[7];
        foreach (var row in rawEntries)
        {
            predMs.WriteByte(2);
            for (int i = 0; i < 7; i++)
                predMs.WriteByte(unchecked((byte)(row[i] - prev[i])));
            prev = row;
        }
        byte[] xrefComp = PdfStreamCodec.FlateEncode(predMs.ToArray());

        Ascii($"6 0 obj\n<< /Type /XRef /Size 7 /W [1 4 2] /Root 1 0 R /Filter /FlateDecode /DecodeParms << /Predictor 12 /Columns 7 >> /Length {xrefComp.Length} >>\nstream\n");
        ms.Write(xrefComp);
        Ascii($"\nendstream\nendobj\nstartxref\n{offXref}\n%%EOF\n");

        var parsed = PdfDocumentParser.Parse(ms.ToArray());
        Assert(parsed.Pages.Count == 1, $"ObjStm 解析页数错误: {parsed.Pages.Count}");
        var pageRes = PdfContentExtractor.ExtractPage(parsed, parsed.Pages[0]);
        string text = string.Concat(pageRes.TextSpans.Select(s => s.Text));
        Assert(text.Contains("PDF15 ObjStm Test OK"), $"未能从 ObjStm 提取正文: {text}");
    }

    private static void TestWinRtRendering(byte[] pdfBytes)
    {
        using var doc = WinRtPdfDocument.LoadSync(pdfBytes);
        Assert(doc.PageCount == 3, $"WinRT 页数期望 3，实际 {doc.PageCount}");

        byte[] png = doc.RenderPageToPngSync(0, zoomScale: 1.5);
        Assert(png.Length > 2000, $"PNG 字节数过小: {png.Length}");
        Assert(png[0] == 0x89 && png[1] == 0x50 && png[2] == 0x4E && png[3] == 0x47, "输出不是合法 PNG 文件头");

        int w = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4));
        int h = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4));
        Assert(w > 600 && h > 800, $"渲染分辨率过低: {w}x{h}");

        // Verify page actually rendered visible dark text/content (not blank white)
        bool hasNonWhite = CheckPngHasVisibleInk(png);
        Assert(hasNonWhite, "WinRT 渲染页面为空白（未检测到任何深色像素）");
    }

    private static void TestDeletePageMutation(byte[] pdfBytes)
    {
        var toDelete = new HashSet<int> { 1 }; // Delete 2nd page (index 1)
        byte[] mutated = PdfPageMutator.DeleteAndRotatePages(pdfBytes, toDelete);

        var parsed = PdfDocumentParser.Parse(mutated);
        Assert(parsed.Pages.Count == 2, $"删页后期望 2 页，实际 {parsed.Pages.Count}");

        var extracted = PdfLayoutAnalyzer.Analyze(parsed);
        string p2Text = string.Join("\n", extracted.Pages[1].Blocks.OfType<ParagraphBlock>().Select(p => p.PlainText));
        Assert(p2Text.Contains("第三页") || p2Text.Contains("图像与总结"), $"第 3 页应前移为第 2 页，实际内容: {p2Text}");

        using var winrt = WinRtPdfDocument.LoadSync(mutated);
        Assert(winrt.PageCount == 2, "WinRT 加载删页后文档页数不正确");
        byte[] p2Png = winrt.RenderPageToPngSync(1, 1.0);
        Assert(p2Png.Length > 1000 && CheckPngHasVisibleInk(p2Png), "删页后第 2 页渲染为空白");
    }

    private static void TestWordEditLoop(byte[] pdfBytes)
    {
        var parser = PdfDocumentParser.Parse(pdfBytes);
        var editable = PdfLayoutAnalyzer.Analyze(parser);
        byte[] docxBytes = DocxEngine.WriteDocxToBytes(editable);
        Assert(docxBytes.Length > 2000, "生成的 .docx 体积异常");

        // Validate every XML inside .docx parses strictly
        using (var ms = new MemoryStream(docxBytes))
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
        {
            Assert(zip.GetEntry("word/document.xml") != null, "缺少 word/document.xml");
            Assert(zip.GetEntry("word/styles.xml") != null, "缺少 word/styles.xml");
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ||
                    entry.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
                {
                    using var es = entry.Open();
                    var xd = new XmlDocument();
                    xd.Load(es);
                }
            }
        }

        // Read back .docx, edit text, save back to PDF
        var reopened = DocxEngine.ReadDocx(docxBytes);
        Assert(reopened.Pages.Count >= 3, $"回读 docx 页数错误: {reopened.Pages.Count}");
        const string markerSentence = "这是在 Word 编辑模式下新增并保存回 PDF 的校验段落 2026。";
        reopened.Pages[0].Blocks.Insert(1, ParagraphBlock.FromText(markerSentence, ParagraphRole.Normal, 11.5, bold: true, colorRgb: 0xB5674A));

        byte[] resavedPdf = PdfWriter.WriteToBytes(reopened);
        var reParsed = PdfDocumentParser.Parse(resavedPdf);
        var reExtracted = PdfLayoutAnalyzer.Analyze(reParsed);
        string allText = string.Join("\n", reExtracted.Pages.SelectMany(p => p.Blocks.OfType<ParagraphBlock>()).Select(p => p.PlainText));
        Assert(allText.Contains("Word 编辑模式下新增并保存回 PDF"), "回写 PDF 后未能提取到新增的中文内容");

        using var winrt = WinRtPdfDocument.LoadSync(resavedPdf);
        byte[] png = winrt.RenderPageToPngSync(0, 1.2);
        Assert(CheckPngHasVisibleInk(png), "回写 PDF 渲染为空白");
    }

    private static void TestExcelExport(byte[] pdfBytes)
    {
        var parser = PdfDocumentParser.Parse(pdfBytes);
        var editable = PdfLayoutAnalyzer.Analyze(parser);
        byte[] xlsxBytes = XlsxEngine.WriteXlsxToBytes(editable, new XlsxExportOptions
        {
            SmartDetectNumbers = true,
            IncludeFullTextSummarySheet = true
        });

        using var ms = new MemoryStream(xlsxBytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

        var stylesEntry = zip.GetEntry("xl/styles.xml");
        Assert(stylesEntry != null, "缺少 xl/styles.xml");
        var stylesDoc = new XmlDocument();
        using (var s = stylesEntry!.Open()) stylesDoc.Load(s);
        var fills = stylesDoc.GetElementsByTagName("patternFill");
        Assert(fills.Count >= 2, "styles.xml 填充定义缺失");
        Assert(fills[0]?.Attributes?["patternType"]?.Value == "none", "styles.xml 第 0 个填充必须是 none");
        Assert(fills[1]?.Attributes?["patternType"]?.Value == "gray125", "styles.xml 第 1 个填充必须是 gray125");

        var sheet1 = zip.GetEntry("xl/worksheets/sheet1.xml");
        Assert(sheet1 != null, "缺少 sheet1.xml");
        var sheetDoc = new XmlDocument();
        using (var s = sheet1!.Open()) sheetDoc.Load(s);
        var rows = sheetDoc.GetElementsByTagName("row");
        Assert(rows.Count >= 4, "sheet1 行数不足");

        int prevRow = 0;
        bool foundNumericCell = false;
        foreach (XmlNode r in rows)
        {
            int rn = int.Parse(r.Attributes!["r"]!.Value);
            Assert(rn > prevRow, "Excel 行号未严格递增");
            prevRow = rn;

            foreach (XmlNode c in r.ChildNodes)
            {
                if (c.Attributes?["t"] == null && c.InnerText.Contains('.'))
                    foundNumericCell = true;
            }
        }
        Assert(foundNumericCell, "未检测到智能识别后的数值型 Excel 单元格");
    }

    private static void TestRecycleBin()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"rpdf_recycle_test_{Guid.NewGuid():N}.tmp");
        File.WriteAllText(tmp, "Rpdf recycle bin test");
        Assert(File.Exists(tmp), "临时文件创建失败");
        RecycleBinHelper.MoveToRecycleBin(tmp);
        Assert(!File.Exists(tmp), "文件未能移入回收站");
    }

    private static void TestPrintAdaptiveLayout()
    {
        // A4 source page (595.28 x 841.89 pt) -> A3 Portrait FitWithMargin
        var a3 = PrintLayoutEngine.GetPreset("A3");
        var pA3 = PrintLayoutEngine.CalculatePlacement(595.28, 841.89, a3, PrintOrientationMode.Portrait, PrintScaleMode.FitWithMargin);
        Assert(Math.Abs(pA3.SheetWidthMm - 297.0) < 0.01 && Math.Abs(pA3.SheetHeightMm - 420.0) < 0.01, "A3 竖版纸张尺寸错误");
        Assert(pA3.ScaleRatio > 1.30 && pA3.ScaleRatio < 1.42, $"A4->A3 自适应缩放系数异常: {pA3.ScaleRatio:0.###}");

        // A4 source page -> A4 Landscape FitWithMargin (sheet width > height, page scales down and centers horizontally)
        var a4 = PrintLayoutEngine.GetPreset("A4");
        var pLand = PrintLayoutEngine.CalculatePlacement(595.28, 841.89, a4, PrintOrientationMode.Landscape, PrintScaleMode.FitWithMargin);
        Assert(pLand.SheetWidthMm > pLand.SheetHeightMm && Math.Abs(pLand.SheetWidthMm - 297.0) < 0.01, "A4 横版尺寸未翻转");
        Assert(pLand.ContentWidthDip < pLand.SheetWidthDip && pLand.ContentX > 150.0, $"横版居中偏置异常: ContentX={pLand.ContentX}");
        Assert(pLand.ContentHeightDip <= pLand.SheetHeightDip - pLand.MarginDip * 2 + 0.5, "横版内容超出上下边距");

        // Borderless fills height tightly
        var pBorderless = PrintLayoutEngine.CalculatePlacement(595.28, 841.89, a3, PrintOrientationMode.Portrait, PrintScaleMode.FitBorderless);
        Assert(pBorderless.MarginDip == 0 && pBorderless.ScaleRatio > pA3.ScaleRatio, "无边距模式未比留边模式放大更多");

        // Page range + odd/even parity filtering
        var oddPages = PrintLayoutEngine.ResolveTargetPages(6, 2, "Custom", "1-4, 6", PrintParityFilter.OddOnly);
        Assert(oddPages.SequenceEqual([0, 2]), $"自定义奇偶页筛选错误: {string.Join(",", oddPages)}");
        var curOnly = PrintLayoutEngine.ResolveTargetPages(6, 2, "Current", null, PrintParityFilter.All);
        Assert(curOnly.SequenceEqual([2]), "当前页范围解析错误");
    }

    private sealed class MockUpdaterHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private static void TestGitHubUpdater()
    {
        // 1. Newer release v1.2.0 available + MZ binary download
        byte[] fakeExe = new byte[2048];
        fakeExe[0] = (byte)'M';
        fakeExe[1] = (byte)'Z';
        string releaseJson = """
            {
              "tag_name": "v1.2.0",
              "body": "新增打印纸张自适应与性能提升",
              "assets": [
                {
                  "name": "RpdfSetup.exe",
                  "size": 2048,
                  "browser_download_url": "https://github.com/Im-Midi/Rpdf/releases/download/v1.2.0/RpdfSetup.exe"
                }
              ]
            }
            """;

        using var updateHandler = new MockUpdaterHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.EndsWith("/releases/latest", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(releaseJson, Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(fakeExe)
            };
        });

        var resNew = GitHubSelfUpdater.CheckLatestReleaseAsync("https://github.com/Im-Midi/Rpdf", "1.0.0", updateHandler).GetAwaiter().GetResult();
        Assert(resNew.Status == UpdateCheckStatus.UpdateAvailable, $"期望检测到 UpdateAvailable，实际 {resNew.Status}");
        Assert(resNew.LatestVersion == "1.2.0", $"版本号解析错误: {resNew.LatestVersion}");

        string dlPath = GitHubSelfUpdater.DownloadInstallerAsync(resNew.DownloadUrl!, resNew.LatestVersion!, customHandler: updateHandler).GetAwaiter().GetResult();
        Assert(File.Exists(dlPath) && new FileInfo(dlPath).Length == 2048, "模拟安装包未成功落盘");
        File.Delete(dlPath);

        // 2. Same version -> UpToDate
        string sameJson = """{ "tag_name": "v1.0.0", "assets": [{ "name": "RpdfSetup.exe", "size": 2048, "browser_download_url": "https://example.com/RpdfSetup.exe" }] }""";
        using var sameHandler = new MockUpdaterHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sameJson, Encoding.UTF8, "application/json")
        });
        var resSame = GitHubSelfUpdater.CheckLatestReleaseAsync("Im-Midi/Rpdf", "1.0.0", sameHandler).GetAwaiter().GetResult();
        Assert(resSame.Status == UpdateCheckStatus.UpToDate, $"同版本应返回 UpToDate，实际 {resSame.Status}");

        // 3. Network failure (e.g. GFW / timeout) -> NetworkUnreachable without throwing
        using var failHandler = new MockUpdaterHandler(_ => throw new HttpRequestException("Connection timed out"));
        var resFail = GitHubSelfUpdater.CheckLatestReleaseAsync("Im-Midi/Rpdf", "1.0.0", failHandler).GetAwaiter().GetResult();
        Assert(resFail.Status == UpdateCheckStatus.NetworkUnreachable, $"断网应返回 NetworkUnreachable，实际 {resFail.Status}");
    }

    private static bool CheckPngHasVisibleInk(byte[] png)
    {
        // Decode IDAT scanlines or inspect zlib payload quickly using our own PNG helper logic
        int pos = 8;
        int w = 0, h = 0;
        byte colorType = 2;
        using var idat = new MemoryStream();
        while (pos + 12 <= png.Length)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos, 4));
            string type = Encoding.ASCII.GetString(png, pos + 4, 4);
            if (type == "IHDR")
            {
                w = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos + 8, 4));
                h = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos + 12, 4));
                colorType = png[pos + 17];
            }
            else if (type == "IDAT")
            {
                idat.Write(png, pos + 8, len);
            }
            else if (type == "IEND") break;
            pos += 12 + len;
        }
        if (w <= 0 || h <= 0 || idat.Length == 0) return false;

        using var src = new MemoryStream(idat.ToArray());
        using var zs = new ZLibStream(src, CompressionMode.Decompress);
        using var dst = new MemoryStream();
        zs.CopyTo(dst);
        byte[] raw = dst.ToArray();
        int bpp = colorType == 6 ? 4 : colorType == 2 ? 3 : 1;
        int stride = w * bpp + 1;
        int darkCount = 0;
        for (int y = 0; y < h; y += 3)
        {
            int rowOff = y * stride + 1;
            if (rowOff + w * bpp > raw.Length) break;
            // Sample bytes directly (even filtered bytes deviate strongly from 0/255 where text exists)
            for (int x = 0; x < w * bpp; x += bpp)
            {
                byte v = raw[rowOff + x];
                if (v != 255 && v != 0) darkCount++;
            }
        }
        return darkCount > 50;
    }

    private static EditableDocument BuildDemoDocument()
    {
        var doc = new EditableDocument
        {
            Title = "Rpdf 全自研文档引擎演示报告",
            Author = "Rpdf"
        };

        // Page 1: Title + Intro + Financial Table
        var p1 = new EditablePage { PageNumber = 1 };
        p1.Blocks.Add(ParagraphBlock.FromText("Rpdf 全自研文档引擎演示报告", ParagraphRole.Heading1, 20, bold: true, alignment: DocAlignment.Center, colorRgb: 0x2B2A28));
        p1.Blocks.Add(ParagraphBlock.FromText("零第三方依赖 · 哑光肤感阅读与 Word 双向编辑闭环测试样本", ParagraphRole.Normal, 10.5, alignment: DocAlignment.Center, colorRgb: 0x6E6A63));
        p1.Blocks.Add(ParagraphBlock.FromText("一、核心能力与自研引擎说明", ParagraphRole.Heading2, 14, bold: true, colorRgb: 0x3D4A52));
        p1.Blocks.Add(ParagraphBlock.FromText(
            "本演示文档由 Rpdf 纯自研 PDF 1.7 生成器直接输出，内嵌动态子集化的中文字体（等线常规与等线粗体）。您可以直接在软件中阅读、点击顶部「Word 修改」进入流式编辑修改文字并保存回 PDF，也可以将其导出为标准 .docx Word 文档或 .xlsx Excel 数据表。",
            ParagraphRole.Normal, 11));

        p1.Blocks.Add(ParagraphBlock.FromText("二、季度运营数据明细表（支持一键转 Excel）", ParagraphRole.Heading2, 14, bold: true, colorRgb: 0x3D4A52));

        var tbl = new TableBlock();
        tbl.ColumnWidthsPt.AddRange([140, 95, 95, 155]);
        tbl.Rows.Add(MakeRow(true, "项目名称", "第一季度", "第二季度", "同比变化说明"));
        tbl.Rows.Add(MakeRow(false, "研发专利储备", "12800.50", "16420.80", "自研 PDF 与排版核心算法"));
        tbl.Rows.Add(MakeRow(false, "文档转换吞吐", "3450.00", "5120.25", "支持多页表格智能识别"));
        tbl.Rows.Add(MakeRow(false, "系统资源占用", "24.5", "19.8", "内存开销持续优化下降"));
        p1.Blocks.Add(tbl);
        doc.Pages.Add(p1);

        // Page 2: Second page (used to test Delete Page functionality)
        var p2 = new EditablePage { PageNumber = 2 };
        p2.Blocks.Add(ParagraphBlock.FromText("第二页：可删页功能验证页", ParagraphRole.Heading1, 18, bold: true, colorRgb: 0x3D4A52));
        p2.Blocks.Add(ParagraphBlock.FromText(
            "这一页专门用于测试「删除指定页面」功能。当您在左侧缩略图栏或顶部菜单中选择删除当前页并保存后，其余页面（包括第 1 页和第 3 页）的字体、排版与内嵌图像均会被无损保留。",
            ParagraphRole.Normal, 11));
        doc.Pages.Add(p2);

        // Page 3: Embedded graphic + summary
        var p3 = new EditablePage { PageNumber = 3 };
        p3.Blocks.Add(ParagraphBlock.FromText("第三页：内嵌图像与总结", ParagraphRole.Heading1, 18, bold: true, colorRgb: 0x3D4A52));
        p3.Blocks.Add(ParagraphBlock.FromText(
            "下方是一张由程序自动绘制的哑光陶瓷色卡示意图像，用于验证 PDF 内嵌位图向 Word 文档的提取与回写能力。",
            ParagraphRole.Normal, 11));
        p3.Blocks.Add(new ImageBlock
        {
            ImageBytes = GenerateSampleChartPng(360, 140),
            MimeType = "image/png",
            PixelWidth = 360,
            PixelHeight = 140,
            WidthPt = 300,
            HeightPt = 116,
            Alignment = DocAlignment.Center
        });
        p3.Blocks.Add(ParagraphBlock.FromText("感谢使用 Rpdf 极简哑光 PDF 工具。", ParagraphRole.Normal, 11, bold: true, alignment: DocAlignment.Right, colorRgb: 0xB5674A));
        doc.Pages.Add(p3);

        return doc;
    }

    private static TableRowData MakeRow(bool isHeader, params string[] cols)
    {
        var row = new TableRowData { IsHeader = isHeader };
        foreach (string c in cols)
        {
            var cell = new TableCellData();
            cell.Paragraphs.Add(ParagraphBlock.FromText(c, ParagraphRole.Normal, 10.5, bold: isHeader));
            row.Cells.Add(cell);
        }
        return row;
    }

    private static byte[] GenerateSampleChartPng(int width, int height)
    {
        byte[] rgb = new byte[width * height * 3];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int idx = (y * width + x) * 3;
                // Warm matte cream backdrop #F3F1EC
                byte r = 243, g = 241, b = 236;

                // Three matte soft-touch bars
                if (x >= 45 && x < 115 && y >= 42 && y < 116) { r = 61; g = 74; b = 82; }     // #3D4A52
                else if (x >= 145 && x < 215 && y >= 26 && y < 116) { r = 181; g = 103; b = 74; } // #B5674A
                else if (x >= 245 && x < 315 && y >= 56 && y < 116) { r = 110; g = 106; b = 99; } // #6E6A63
                else if (y == 116 && x >= 28 && x < 332) { r = 200; g = 195; b = 186; }

                rgb[idx] = r;
                rgb[idx + 1] = g;
                rgb[idx + 2] = b;
            }
        }
        return PdfContentExtractor.EncodeRawToPng(width, height, 3, rgb);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Rpdf.Core", "Rpdf.Core.csproj")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return @"d:\Midi\Rpdf";
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException($"断言失败: {msg}");
    }
}

internal static class IconGenerator
{
    public static void GenerateMatteIcon(string outputPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        int[] sizes = [16, 24, 32, 48, 64, 256];
        var pngImages = sizes.Select(RenderPngIcon).ToList();

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        // ICO Header
        bw.Write((ushort)0); // reserved
        bw.Write((ushort)1); // type = 1 (icon)
        bw.Write((ushort)sizes.Length);

        int offset = 6 + sizes.Length * 16;
        for (int i = 0; i < sizes.Length; i++)
        {
            int sz = sizes[i];
            byte[] png = pngImages[i];
            bw.Write((byte)(sz >= 256 ? 0 : sz));
            bw.Write((byte)(sz >= 256 ? 0 : sz));
            bw.Write((byte)0); // palette
            bw.Write((byte)0); // reserved
            bw.Write((ushort)1); // color planes
            bw.Write((ushort)32); // bpp
            bw.Write((uint)png.Length);
            bw.Write((uint)offset);
            offset += png.Length;
        }

        foreach (var png in pngImages)
            bw.Write(png);

        File.WriteAllBytes(outputPath, ms.ToArray());
    }

    private static byte[] RenderPngIcon(int size)
    {
        byte[] rgba = new byte[size * size * 4];
        double half = size * 0.5;
        double pad = size * 0.08;
        double cornerR = size * 0.22;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                double px = x + 0.5;
                double py = y + 0.5;

                // Outer rounded squircle (#3D4A52 matte slate)
                double dOuter = SdfRoundedBox(px - half, py - half, half - pad, half - pad, cornerR);
                double alphaOuter = Math.Clamp(0.5 - dOuter, 0.0, 1.0);

                // Subtle matte top gradient
                double tY = py / size;
                double r = 68 - tY * 12;
                double g = 81 - tY * 12;
                double b = 89 - tY * 11;

                // Inner warm ceramic page silhouette (#F3F1EC)
                double pageDx = px - (half + size * 0.01);
                double pageDy = py - half;
                double pageHalfW = size * 0.23;
                double pageHalfH = size * 0.28;
                double dPage = SdfRoundedBox(pageDx, pageDy, pageHalfW, pageHalfH, size * 0.05);
                double alphaPage = Math.Clamp(0.5 - dPage, 0.0, 1.0);
                if (alphaPage > 0)
                {
                    r = Lerp(r, 243, alphaPage);
                    g = Lerp(g, 241, alphaPage);
                    b = Lerp(b, 236, alphaPage);
                }

                // Terracotta accent stripe (#B5674A)
                double barDx = px - (half - size * 0.05);
                double barDy = py - (half - size * 0.11);
                double dBar = SdfRoundedBox(barDx, barDy, size * 0.12, size * 0.032, size * 0.016);
                double alphaBar = Math.Clamp(0.5 - dBar, 0.0, 1.0) * alphaPage;
                if (alphaBar > 0)
                {
                    r = Lerp(r, 181, alphaBar);
                    g = Lerp(g, 103, alphaBar);
                    b = Lerp(b, 74, alphaBar);
                }

                // Two soft slate text lines (#6E6A63)
                double l1 = SdfRoundedBox(px - half, py - (half + size * 0.01), size * 0.15, size * 0.022, size * 0.01);
                double l2 = SdfRoundedBox(px - (half - size * 0.03), py - (half + size * 0.10), size * 0.12, size * 0.022, size * 0.01);
                double alphaLines = Math.Max(Math.Clamp(0.5 - l1, 0.0, 1.0), Math.Clamp(0.5 - l2, 0.0, 1.0)) * alphaPage * 0.75;
                if (alphaLines > 0)
                {
                    r = Lerp(r, 95, alphaLines);
                    g = Lerp(g, 92, alphaLines);
                    b = Lerp(b, 86, alphaLines);
                }

                int idx = (y * size + x) * 4;
                rgba[idx] = (byte)Math.Clamp(Math.Round(r), 0, 255);
                rgba[idx + 1] = (byte)Math.Clamp(Math.Round(g), 0, 255);
                rgba[idx + 2] = (byte)Math.Clamp(Math.Round(b), 0, 255);
                rgba[idx + 3] = (byte)Math.Clamp(Math.Round(alphaOuter * 255), 0, 255);
            }
        }

        return PdfContentExtractor.EncodeRawToPng(size, size, 4, rgba);
    }

    private static double SdfRoundedBox(double px, double py, double bx, double by, double r)
    {
        double qx = Math.Abs(px) - (bx - r);
        double qy = Math.Abs(py) - (by - r);
        double outDist = Math.Sqrt(Math.Max(qx, 0) * Math.Max(qx, 0) + Math.Max(qy, 0) * Math.Max(qy, 0));
        double inDist = Math.Min(Math.Max(qx, qy), 0);
        return outDist + inDist - r;
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;
}
