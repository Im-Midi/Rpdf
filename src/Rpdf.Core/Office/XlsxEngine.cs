using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using Rpdf.Core.Model;

namespace Rpdf.Core.Office;

public sealed class XlsxExportOptions
{
    public bool SmartDetectNumbers { get; set; } = true;
    public bool IncludeFullTextSummarySheet { get; set; } = true;
}

public static class XlsxEngine
{
    private const string MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    private sealed class SheetModel
    {
        public string Name = "Sheet1";
        public List<List<(string Value, bool IsHeader)>> Rows { get; } = [];
    }

    public static byte[] WriteXlsxToBytes(EditableDocument doc, XlsxExportOptions? options = null)
    {
        options ??= new XlsxExportOptions();
        var sheets = BuildSheets(doc, options);
        var sharedStrings = new List<string>();
        var ssMap = new Dictionary<string, int>(StringComparer.Ordinal);

        int InternString(string s)
        {
            string clean = DocxEngine.SanitizeXmlText(s);
            if (!ssMap.TryGetValue(clean, out int idx))
            {
                idx = sharedStrings.Count;
                sharedStrings.Add(clean);
                ssMap[clean] = idx;
            }
            return idx;
        }

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var sheetXmls = new List<byte[]>(sheets.Count);
            foreach (var sheet in sheets)
            {
                sheetXmls.Add(BuildSheetXmlBytes(sheet, options.SmartDetectNumbers, InternString));
            }

            WriteEntry(zip, "[Content_Types].xml", BuildContentTypesXml(sheets.Count));
            WriteEntry(zip, "_rels/.rels", BuildRootRelsXml());
            WriteEntry(zip, "xl/_rels/workbook.xml.rels", BuildWorkbookRelsXml(sheets.Count));
            WriteEntryBytes(zip, "xl/workbook.xml", BuildWorkbookXmlBytes(sheets));
            WriteEntry(zip, "xl/styles.xml", BuildStylesXml());
            WriteEntryBytes(zip, "xl/sharedStrings.xml", BuildSharedStringsXmlBytes(sharedStrings));

            for (int i = 0; i < sheetXmls.Count; i++)
                WriteEntryBytes(zip, $"xl/worksheets/sheet{i + 1}.xml", sheetXmls[i]);
        }

        return ms.ToArray();
    }

    public static void WriteXlsx(EditableDocument doc, string outputPath, XlsxExportOptions? options = null)
    {
        File.WriteAllBytes(outputPath, WriteXlsxToBytes(doc, options));
    }

    private static List<SheetModel> BuildSheets(EditableDocument doc, XlsxExportOptions options)
    {
        var sheets = new List<SheetModel>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string MakeUniqueName(string raw)
        {
            var sb = new StringBuilder();
            foreach (char c in raw)
            {
                if (c is not ('\\' or '/' or '?' or '*' or '[' or ']' or ':'))
                    sb.Append(c);
            }
            string baseName = sb.ToString().Trim();
            if (string.IsNullOrEmpty(baseName)) baseName = "工作表";
            if (baseName.Length > 27) baseName = baseName[..27];

            string candidate = baseName;
            int idx = 2;
            while (!usedNames.Add(candidate))
            {
                candidate = $"{baseName}_{idx++}";
            }
            return candidate;
        }

        int tableNum = 1;
        for (int pIdx = 0; pIdx < doc.Pages.Count; pIdx++)
        {
            foreach (var blk in doc.Pages[pIdx].Blocks)
            {
                if (blk is TableBlock tbl && tbl.Rows.Count > 0)
                {
                    var sm = new SheetModel
                    {
                        Name = MakeUniqueName($"第{pIdx + 1}页_表格{tableNum++}")
                    };
                    foreach (var row in tbl.Rows)
                    {
                        var rCells = new List<(string Value, bool IsHeader)>();
                        foreach (var cell in row.Cells)
                            rCells.Add((cell.PlainText.Trim(), row.IsHeader));
                        sm.Rows.Add(rCells);
                    }
                    sheets.Add(sm);
                }
            }
        }

        if (sheets.Count == 0 || options.IncludeFullTextSummarySheet)
        {
            var summary = new SheetModel
            {
                Name = MakeUniqueName("文档内容汇总")
            };
            summary.Rows.Add([("页码", true), ("类型", true), ("内容", true)]);

            foreach (var p in doc.Pages)
            {
                foreach (var blk in p.Blocks)
                {
                    switch (blk)
                    {
                        case ParagraphBlock pb when !string.IsNullOrWhiteSpace(pb.PlainText):
                            string roleLabel = pb.Role switch
                            {
                                ParagraphRole.Heading1 => "一级标题",
                                ParagraphRole.Heading2 => "二级标题",
                                ParagraphRole.Heading3 => "三级标题",
                                _ => "正文段落"
                            };
                            summary.Rows.Add([($"第 {p.PageNumber} 页", false), (roleLabel, false), (pb.PlainText.Trim(), false)]);
                            break;
                        case TableBlock tbl:
                            foreach (var row in tbl.Rows)
                            {
                                string line = string.Join(" | ", row.Cells.Select(c => c.PlainText.Trim()));
                                summary.Rows.Add([($"第 {p.PageNumber} 页", false), ("表格行", false), (line, false)]);
                            }
                            break;
                    }
                }
            }
            sheets.Add(summary);
        }

        return sheets;
    }

    private static byte[] BuildSheetXmlBytes(SheetModel sheet, bool smartNumbers, Func<string, int> internString)
    {
        int colCount = sheet.Rows.Count == 0 ? 1 : Math.Max(1, sheet.Rows.Max(r => r.Count));
        var colWidths = new double[colCount];
        for (int c = 0; c < colCount; c++) colWidths[c] = 12.0;

        foreach (var row in sheet.Rows)
        {
            for (int c = 0; c < row.Count; c++)
            {
                double displayLen = EstimateDisplayWidth(row[c].Value) + 4.0;
                if (displayLen > colWidths[c]) colWidths[c] = Math.Min(68.0, displayLen);
            }
        }

        using var ms = new MemoryStream();
        using (var xw = XmlWriter.Create(ms, new XmlWriterSettings { OmitXmlDeclaration = false, Indent = true, Encoding = new UTF8Encoding(false) }))
        {
            xw.WriteStartDocument(standalone: true);
            xw.WriteStartElement("worksheet", MainNs);

            xw.WriteStartElement("cols", MainNs);
            for (int c = 0; c < colCount; c++)
            {
                xw.WriteStartElement("col", MainNs);
                xw.WriteAttributeString("min", (c + 1).ToString(CultureInfo.InvariantCulture));
                xw.WriteAttributeString("max", (c + 1).ToString(CultureInfo.InvariantCulture));
                xw.WriteAttributeString("width", colWidths[c].ToString("0.0", CultureInfo.InvariantCulture));
                xw.WriteAttributeString("customWidth", "1");
                xw.WriteEndElement();
            }
            xw.WriteEndElement();

            xw.WriteStartElement("sheetData", MainNs);
            for (int r = 0; r < sheet.Rows.Count; r++)
            {
                int rowNum = r + 1;
                xw.WriteStartElement("row", MainNs);
                xw.WriteAttributeString("r", rowNum.ToString(CultureInfo.InvariantCulture));

                var row = sheet.Rows[r];
                for (int c = 0; c < row.Count; c++)
                {
                    string colLetter = GetExcelColumnName(c);
                    string cellRef = colLetter + rowNum.ToString(CultureInfo.InvariantCulture);
                    var (rawVal, isHeader) = row[c];
                    string styleIdx = isHeader ? "2" : "1";

                    xw.WriteStartElement("c", MainNs);
                    xw.WriteAttributeString("r", cellRef);
                    xw.WriteAttributeString("s", styleIdx);

                    if (!isHeader && smartNumbers && TryParseNumericCell(rawVal, out double num))
                    {
                        xw.WriteElementString("v", MainNs, num.ToString("G15", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        int ssId = internString(rawVal);
                        xw.WriteAttributeString("t", "s");
                        xw.WriteElementString("v", MainNs, ssId.ToString(CultureInfo.InvariantCulture));
                    }
                    xw.WriteEndElement();
                }
                xw.WriteEndElement();
            }
            xw.WriteEndElement(); // sheetData
            xw.WriteEndElement(); // worksheet
            xw.WriteEndDocument();
        }
        return ms.ToArray();
    }

    private static bool TryParseNumericCell(string raw, out double value)
    {
        value = 0;
        string t = raw.Trim();
        if (string.IsNullOrEmpty(t) || t.Length > 24) return false;
        // Avoid stripping leading zeroes like "00123"
        if (t.Length > 1 && t[0] == '0' && t[1] != '.') return false;

        string normalized = t.Replace(",", string.Empty);
        return double.TryParse(normalized, NumberStyles.Float | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value)
               && !double.IsNaN(value) && !double.IsInfinity(value);
    }

    private static double EstimateDisplayWidth(string s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        double maxLine = 0;
        foreach (string line in s.Split('\n'))
        {
            double w = 0;
            foreach (char ch in line)
                w += ch > 0x7F ? 2.1 : 1.05;
            if (w > maxLine) maxLine = w;
        }
        return maxLine;
    }

    private static string GetExcelColumnName(int zeroBasedCol)
    {
        int n = zeroBasedCol + 1;
        var sb = new StringBuilder();
        while (n > 0)
        {
            n--;
            sb.Insert(0, (char)('A' + (n % 26)));
            n /= 26;
        }
        return sb.ToString();
    }

    private static string BuildContentTypesXml(int sheetCount)
    {
        var sb = new StringBuilder();
        sb.AppendLine("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""");
        sb.AppendLine("""<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">""");
        sb.AppendLine("""  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>""");
        sb.AppendLine("""  <Default Extension="xml" ContentType="application/xml"/>""");
        sb.AppendLine("""  <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>""");
        sb.AppendLine("""  <Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>""");
        sb.AppendLine("""  <Override PartName="/xl/sharedStrings.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sharedStrings+xml"/>""");
        for (int i = 1; i <= sheetCount; i++)
            sb.AppendLine($"""  <Override PartName="/xl/worksheets/sheet{i}.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>""");
        sb.AppendLine("</Types>");
        return sb.ToString();
    }

    private static string BuildRootRelsXml() => """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
          <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
        </Relationships>
        """;

    private static string BuildWorkbookRelsXml(int sheetCount)
    {
        var sb = new StringBuilder();
        sb.AppendLine("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""");
        sb.AppendLine("""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">""");
        for (int i = 1; i <= sheetCount; i++)
            sb.AppendLine($"""  <Relationship Id="rId{i}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet{i}.xml"/>""");
        sb.AppendLine($"""  <Relationship Id="rId{sheetCount + 1}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>""");
        sb.AppendLine($"""  <Relationship Id="rId{sheetCount + 2}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/sharedStrings" Target="sharedStrings.xml"/>""");
        sb.AppendLine("</Relationships>");
        return sb.ToString();
    }

    private static byte[] BuildWorkbookXmlBytes(List<SheetModel> sheets)
    {
        using var ms = new MemoryStream();
        using (var xw = XmlWriter.Create(ms, new XmlWriterSettings { OmitXmlDeclaration = false, Indent = true, Encoding = new UTF8Encoding(false) }))
        {
            xw.WriteStartDocument(standalone: true);
            xw.WriteStartElement("workbook", MainNs);
            xw.WriteAttributeString("xmlns", "r", null, RelNs);
            xw.WriteStartElement("sheets", MainNs);
            for (int i = 0; i < sheets.Count; i++)
            {
                xw.WriteStartElement("sheet", MainNs);
                xw.WriteAttributeString("name", sheets[i].Name);
                xw.WriteAttributeString("sheetId", (i + 1).ToString(CultureInfo.InvariantCulture));
                xw.WriteAttributeString("r", "id", RelNs, $"rId{i + 1}");
                xw.WriteEndElement();
            }
            xw.WriteEndElement();
            xw.WriteEndElement();
            xw.WriteEndDocument();
        }
        return ms.ToArray();
    }

    private static string BuildStylesXml() => """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
          <fonts count="2">
            <font><sz val="10.5"/><color rgb="FF2B2A28"/><name val="DengXian"/></font>
            <font><b/><sz val="10.5"/><color rgb="FF2B2A28"/><name val="DengXian"/></font>
          </fonts>
          <fills count="3">
            <fill><patternFill patternType="none"/></fill>
            <fill><patternFill patternType="gray125"/></fill>
            <fill><patternFill patternType="solid"><fgColor rgb="FFEAE6DF"/><bgColor indexed="64"/></patternFill></fill>
          </fills>
          <borders count="2">
            <border><left/><right/><top/><bottom/><diagonal/></border>
            <border>
              <left style="thin"><color rgb="FFD2CCC2"/></left>
              <right style="thin"><color rgb="FFD2CCC2"/></right>
              <top style="thin"><color rgb="FFD2CCC2"/></top>
              <bottom style="thin"><color rgb="FFD2CCC2"/></bottom>
              <diagonal/>
            </border>
          </borders>
          <cellStyleXfs count="1">
            <xf numFmtId="0" fontId="0" fillId="0" borderId="0"/>
          </cellStyleXfs>
          <cellXfs count="3">
            <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
            <xf numFmtId="0" fontId="0" fillId="0" borderId="1" xfId="0" applyBorder="1" applyAlignment="1">
              <alignment vertical="center" wrapText="1"/>
            </xf>
            <xf numFmtId="0" fontId="1" fillId="2" borderId="1" xfId="0" applyFont="1" applyFill="1" applyBorder="1" applyAlignment="1">
              <alignment horizontal="center" vertical="center" wrapText="1"/>
            </xf>
          </cellXfs>
        </styleSheet>
        """;

    private static byte[] BuildSharedStringsXmlBytes(List<string> strings)
    {
        using var ms = new MemoryStream();
        using (var xw = XmlWriter.Create(ms, new XmlWriterSettings { OmitXmlDeclaration = false, Indent = true, Encoding = new UTF8Encoding(false) }))
        {
            xw.WriteStartDocument(standalone: true);
            xw.WriteStartElement("sst", MainNs);
            xw.WriteAttributeString("count", strings.Count.ToString(CultureInfo.InvariantCulture));
            xw.WriteAttributeString("uniqueCount", strings.Count.ToString(CultureInfo.InvariantCulture));
            foreach (string s in strings)
            {
                xw.WriteStartElement("si", MainNs);
                xw.WriteStartElement("t", MainNs);
                xw.WriteAttributeString("xml", "space", null, "preserve");
                xw.WriteString(s);
                xw.WriteEndElement();
                xw.WriteEndElement();
            }
            xw.WriteEndElement();
            xw.WriteEndDocument();
        }
        return ms.ToArray();
    }

    private static void WriteEntry(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var sw = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        sw.Write(content);
    }

    private static void WriteEntryBytes(ZipArchive zip, string path, byte[] bytes)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var es = entry.Open();
        es.Write(bytes, 0, bytes.Length);
    }
}
