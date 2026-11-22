using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using Rpdf.Core.Model;

namespace Rpdf.Core.Office;

public static class DocxEngine
{
    private const string WNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string RNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string WpNs = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    private const string ANs = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string PicNs = "http://schemas.openxmlformats.org/drawingml/2006/picture";

    private sealed class MediaEntry
    {
        public string RelId = string.Empty;
        public string FileName = string.Empty;
        public byte[] Bytes = [];
    }

    public static byte[] WriteDocxToBytes(EditableDocument doc)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var mediaList = new List<MediaEntry>();
            int imgCounter = 1;
            foreach (var p in doc.Pages)
            {
                foreach (var b in p.Blocks)
                {
                    if (b is ImageBlock img && img.ImageBytes.Length > 0)
                    {
                        string ext = img.MimeType.Contains("jpeg", StringComparison.OrdinalIgnoreCase) ? "jpeg" : "png";
                        mediaList.Add(new MediaEntry
                        {
                            RelId = $"rIdImg{imgCounter}",
                            FileName = $"media/image{imgCounter}.{ext}",
                            Bytes = img.ImageBytes
                        });
                        imgCounter++;
                    }
                }
            }

            WriteEntry(zip, "[Content_Types].xml", BuildContentTypesXml());
            WriteEntry(zip, "_rels/.rels", BuildRootRelsXml());
            WriteEntry(zip, "word/_rels/document.xml.rels", BuildDocumentRelsXml(mediaList));
            WriteEntry(zip, "word/styles.xml", BuildStylesXml());
            WriteEntryBytes(zip, "word/document.xml", BuildDocumentXmlBytes(doc, mediaList));

            foreach (var m in mediaList)
            {
                var entry = zip.CreateEntry("word/" + m.FileName, CompressionLevel.Optimal);
                using var es = entry.Open();
                es.Write(m.Bytes, 0, m.Bytes.Length);
            }
        }
        return ms.ToArray();
    }

    public static void WriteDocx(EditableDocument doc, string outputPath)
    {
        byte[] bytes = WriteDocxToBytes(doc);
        File.WriteAllBytes(outputPath, bytes);
    }

    public static EditableDocument ReadDocx(byte[] docxBytes)
    {
        using var ms = new MemoryStream(docxBytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

        var relTargets = new Dictionary<string, string>(StringComparer.Ordinal);
        var relsEntry = zip.GetEntry("word/_rels/document.xml.rels");
        if (relsEntry != null)
        {
            using var rs = relsEntry.Open();
            var relDoc = new XmlDocument();
            relDoc.Load(rs);
            foreach (XmlNode node in relDoc.GetElementsByTagName("Relationship"))
            {
                string? id = node.Attributes?["Id"]?.Value;
                string? target = node.Attributes?["Target"]?.Value;
                if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(target))
                    relTargets[id] = target.TrimStart('/');
            }
        }

        var docEntry = zip.GetEntry("word/document.xml")
            ?? throw new InvalidDataException("无效的 .docx 文件：缺少 word/document.xml。");

        var xmlDoc = new XmlDocument();
        using (var ds = docEntry.Open())
            xmlDoc.Load(ds);

        var nsm = new XmlNamespaceManager(xmlDoc.NameTable);
        nsm.AddNamespace("w", WNs);
        nsm.AddNamespace("r", RNs);
        nsm.AddNamespace("a", ANs);
        nsm.AddNamespace("wp", WpNs);

        var result = new EditableDocument { Title = "Word 文档" };
        var currentPage = new EditablePage { PageNumber = 1 };
        result.Pages.Add(currentPage);

        var body = xmlDoc.SelectSingleNode("//w:body", nsm);
        if (body == null) return result;

        foreach (XmlNode child in body.ChildNodes)
        {
            if (child.LocalName == "p")
            {
                bool hasPageBreak = child.SelectSingleNode(".//w:br[@w:type='page']", nsm) != null;
                if (hasPageBreak && currentPage.Blocks.Count > 0)
                {
                    currentPage = new EditablePage { PageNumber = result.Pages.Count + 1 };
                    result.Pages.Add(currentPage);
                }

                // Check embedded image
                var blipNode = child.SelectSingleNode(".//a:blip", nsm);
                if (blipNode != null)
                {
                    string? rid = blipNode.Attributes?["embed", RNs]?.Value;
                    if (!string.IsNullOrEmpty(rid) && relTargets.TryGetValue(rid, out string? relPath))
                    {
                        string entryPath = relPath.StartsWith("word/", StringComparison.OrdinalIgnoreCase)
                            ? relPath
                            : "word/" + relPath;
                        var imgEntry = zip.GetEntry(entryPath);
                        if (imgEntry != null)
                        {
                            using var imgStream = imgEntry.Open();
                            using var copyMs = new MemoryStream();
                            imgStream.CopyTo(copyMs);

                            double wPt = 260, hPt = 180;
                            var extent = child.SelectSingleNode(".//wp:extent", nsm);
                            if (extent != null)
                            {
                                if (long.TryParse(extent.Attributes?["cx"]?.Value, out long cx)) wPt = cx / 12700.0;
                                if (long.TryParse(extent.Attributes?["cy"]?.Value, out long cy)) hPt = cy / 12700.0;
                            }

                            currentPage.Blocks.Add(new ImageBlock
                            {
                                ImageBytes = copyMs.ToArray(),
                                MimeType = entryPath.EndsWith("png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg",
                                WidthPt = wPt,
                                HeightPt = hPt,
                                Alignment = DocAlignment.Center
                            });
                            continue;
                        }
                    }
                }

                var para = ParseParagraphNode(child, nsm);
                if (para != null)
                    currentPage.Blocks.Add(para);
            }
            else if (child.LocalName == "tbl")
            {
                var table = ParseTableNode(child, nsm);
                if (table != null)
                    currentPage.Blocks.Add(table);
            }
        }

        if (result.Pages.Count > 1 && result.Pages[^1].Blocks.Count == 0)
            result.Pages.RemoveAt(result.Pages.Count - 1);

        return result;
    }

    private static ParagraphBlock? ParseParagraphNode(XmlNode pNode, XmlNamespaceManager nsm)
    {
        var p = new ParagraphBlock();
        string? pStyle = pNode.SelectSingleNode("w:pPr/w:pStyle", nsm)?.Attributes?["val", WNs]?.Value;
        p.Role = pStyle switch
        {
            "Heading1" or "1" => ParagraphRole.Heading1,
            "Heading2" or "2" => ParagraphRole.Heading2,
            "Heading3" or "3" => ParagraphRole.Heading3,
            _ => ParagraphRole.Normal
        };

        string? jc = pNode.SelectSingleNode("w:pPr/w:jc", nsm)?.Attributes?["val", WNs]?.Value;
        p.Alignment = jc switch
        {
            "center" => DocAlignment.Center,
            "right" => DocAlignment.Right,
            "both" => DocAlignment.Justify,
            _ => DocAlignment.Left
        };

        var runs = pNode.SelectNodes("w:r", nsm);
        if (runs != null)
        {
            foreach (XmlNode rNode in runs)
            {
                var sb = new StringBuilder();
                foreach (XmlNode rChild in rNode.ChildNodes)
                {
                    if (rChild.LocalName == "t") sb.Append(rChild.InnerText);
                    else if (rChild.LocalName == "tab") sb.Append('\t');
                    else if (rChild.LocalName == "br" && rChild.Attributes?["type", WNs]?.Value != "page") sb.Append('\n');
                }
                string text = sb.ToString();
                if (string.IsNullOrEmpty(text)) continue;

                var rPr = rNode.SelectSingleNode("w:rPr", nsm);
                bool bold = rPr?.SelectSingleNode("w:b", nsm) != null;
                bool italic = rPr?.SelectSingleNode("w:i", nsm) != null;
                bool underline = rPr?.SelectSingleNode("w:u", nsm)?.Attributes?["val", WNs]?.Value is not ("none" or null);

                double fontSize = p.Role switch
                {
                    ParagraphRole.Heading1 => 18,
                    ParagraphRole.Heading2 => 14,
                    ParagraphRole.Heading3 => 12,
                    _ => 11
                };
                string? szStr = rPr?.SelectSingleNode("w:sz", nsm)?.Attributes?["val", WNs]?.Value;
                if (double.TryParse(szStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double halfPts) && halfPts > 0)
                    fontSize = halfPts / 2.0;

                uint colorRgb = 0x2B2A28;
                string? colorHex = rPr?.SelectSingleNode("w:color", nsm)?.Attributes?["val", WNs]?.Value;
                if (!string.IsNullOrEmpty(colorHex) && uint.TryParse(colorHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
                    colorRgb = rgb;

                string fontName = rPr?.SelectSingleNode("w:rFonts", nsm)?.Attributes?["eastAsia", WNs]?.Value ?? "等线";

                p.Runs.Add(new TextRun
                {
                    Text = text,
                    FontName = fontName,
                    FontSizePt = fontSize,
                    Bold = bold,
                    Italic = italic,
                    Underline = underline,
                    ColorRgb = colorRgb
                });
            }
        }

        return p.Runs.Count > 0 ? p : null;
    }

    private static TableBlock? ParseTableNode(XmlNode tblNode, XmlNamespaceManager nsm)
    {
        var table = new TableBlock();
        var gridCols = tblNode.SelectNodes("w:tblGrid/w:gridCol", nsm);
        if (gridCols != null)
        {
            foreach (XmlNode gc in gridCols)
            {
                if (double.TryParse(gc.Attributes?["w", WNs]?.Value, out double twips))
                    table.ColumnWidthsPt.Add(twips / 20.0);
            }
        }

        var trNodes = tblNode.SelectNodes("w:tr", nsm);
        if (trNodes == null || trNodes.Count == 0) return null;

        int rowIdx = 0;
        foreach (XmlNode tr in trNodes)
        {
            var row = new TableRowData { IsHeader = rowIdx == 0 };
            var tcNodes = tr.SelectNodes("w:tc", nsm);
            if (tcNodes != null)
            {
                foreach (XmlNode tc in tcNodes)
                {
                    var cell = new TableCellData();
                    string? fillHex = tc.SelectSingleNode("w:tcPr/w:shd", nsm)?.Attributes?["fill", WNs]?.Value;
                    if (!string.IsNullOrEmpty(fillHex) && fillHex != "auto" &&
                        uint.TryParse(fillHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint bg))
                    {
                        cell.BackgroundRgb = bg;
                    }

                    var pNodes = tc.SelectNodes("w:p", nsm);
                    if (pNodes != null)
                    {
                        foreach (XmlNode pn in pNodes)
                        {
                            var cp = ParseParagraphNode(pn, nsm);
                            if (cp != null) cell.Paragraphs.Add(cp);
                        }
                    }
                    if (cell.Paragraphs.Count == 0)
                        cell.Paragraphs.Add(ParagraphBlock.FromText(string.Empty, ParagraphRole.Normal, 10));

                    row.Cells.Add(cell);
                }
            }
            table.Rows.Add(row);
            rowIdx++;
        }

        return table.Rows.Count > 0 ? table : null;
    }

    private static string BuildContentTypesXml() => """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
          <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
          <Default Extension="xml" ContentType="application/xml"/>
          <Default Extension="png" ContentType="image/png"/>
          <Default Extension="jpeg" ContentType="image/jpeg"/>
          <Default Extension="jpg" ContentType="image/jpeg"/>
          <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
          <Override PartName="/word/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml"/>
        </Types>
        """;

    private static string BuildRootRelsXml() => """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
          <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
        </Relationships>
        """;

    private static string BuildDocumentRelsXml(List<MediaEntry> mediaList)
    {
        var sb = new StringBuilder();
        sb.AppendLine("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""");
        sb.AppendLine("""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">""");
        sb.AppendLine("""  <Relationship Id="rIdStyles" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>""");
        foreach (var m in mediaList)
        {
            sb.AppendLine($"""  <Relationship Id="{m.RelId}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/image" Target="{m.FileName}"/>""");
        }
        sb.AppendLine("</Relationships>");
        return sb.ToString();
    }

    private static string BuildStylesXml() => """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <w:styles xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
          <w:docDefaults>
            <w:rPrDefault>
              <w:rPr>
                <w:rFonts w:ascii="DengXian" w:eastAsia="等线" w:hAnsi="DengXian"/>
                <w:sz w:val="22"/>
                <w:szCs w:val="22"/>
                <w:color w:val="2B2A28"/>
              </w:rPr>
            </w:rPrDefault>
          </w:docDefaults>
          <w:style w:type="paragraph" w:default="1" w:styleId="Normal">
            <w:name w:val="Normal"/>
          </w:style>
          <w:style w:type="paragraph" w:styleId="Heading1">
            <w:name w:val="heading 1"/>
            <w:basedOn w:val="Normal"/>
            <w:rPr><w:b/><w:sz w:val="36"/></w:rPr>
          </w:style>
          <w:style w:type="paragraph" w:styleId="Heading2">
            <w:name w:val="heading 2"/>
            <w:basedOn w:val="Normal"/>
            <w:rPr><w:b/><w:sz w:val="28"/></w:rPr>
          </w:style>
          <w:style w:type="paragraph" w:styleId="Heading3">
            <w:name w:val="heading 3"/>
            <w:basedOn w:val="Normal"/>
            <w:rPr><w:b/><w:sz w:val="24"/></w:rPr>
          </w:style>
        </w:styles>
        """;

    private static byte[] BuildDocumentXmlBytes(EditableDocument doc, List<MediaEntry> mediaList)
    {
        using var ms = new MemoryStream();
        using (var xw = XmlWriter.Create(ms, new XmlWriterSettings { OmitXmlDeclaration = false, Indent = true, Encoding = new UTF8Encoding(false) }))
        {
            xw.WriteStartDocument(standalone: true);
            xw.WriteStartElement("w", "document", WNs);
            xw.WriteAttributeString("xmlns", "r", null, RNs);
            xw.WriteAttributeString("xmlns", "wp", null, WpNs);
            xw.WriteAttributeString("xmlns", "a", null, ANs);
            xw.WriteAttributeString("xmlns", "pic", null, PicNs);
            xw.WriteStartElement("w", "body", WNs);

            int mediaIdx = 0;
            for (int pIdx = 0; pIdx < doc.Pages.Count; pIdx++)
            {
                if (pIdx > 0)
                {
                    xw.WriteStartElement("w", "p", WNs);
                    xw.WriteStartElement("w", "r", WNs);
                    xw.WriteStartElement("w", "br", WNs);
                    xw.WriteAttributeString("w", "type", WNs, "page");
                    xw.WriteEndElement();
                    xw.WriteEndElement();
                    xw.WriteEndElement();
                }

                foreach (var blk in doc.Pages[pIdx].Blocks)
                {
                    switch (blk)
                    {
                        case ParagraphBlock para:
                            WriteParagraphXml(xw, para);
                            break;
                        case TableBlock tbl:
                            WriteTableXml(xw, tbl);
                            break;
                        case ImageBlock img when img.ImageBytes.Length > 0 && mediaIdx < mediaList.Count:
                            WriteImageXml(xw, img, mediaList[mediaIdx++], mediaIdx);
                            break;
                    }
                }
            }

            double pgW = doc.Pages.Count > 0 ? doc.Pages[0].WidthPt : 595.28;
            double pgH = doc.Pages.Count > 0 ? doc.Pages[0].HeightPt : 841.89;
            xw.WriteStartElement("w", "sectPr", WNs);
            xw.WriteStartElement("w", "pgSz", WNs);
            xw.WriteAttributeString("w", "w", WNs, ((int)Math.Round(pgW * 20)).ToString(CultureInfo.InvariantCulture));
            xw.WriteAttributeString("w", "h", WNs, ((int)Math.Round(pgH * 20)).ToString(CultureInfo.InvariantCulture));
            xw.WriteEndElement();
            xw.WriteStartElement("w", "pgMar", WNs);
            xw.WriteAttributeString("w", "top", WNs, "1134");
            xw.WriteAttributeString("w", "right", WNs, "1080");
            xw.WriteAttributeString("w", "bottom", WNs, "1134");
            xw.WriteAttributeString("w", "left", WNs, "1080");
            xw.WriteEndElement();
            xw.WriteEndElement();

            xw.WriteEndElement(); // w:body
            xw.WriteEndElement(); // w:document
            xw.WriteEndDocument();
        }
        return ms.ToArray();
    }

    private static void WriteParagraphXml(XmlWriter xw, ParagraphBlock para)
    {
        xw.WriteStartElement("w", "p", WNs);
        xw.WriteStartElement("w", "pPr", WNs);

        if (para.Role != ParagraphRole.Normal)
        {
            xw.WriteStartElement("w", "pStyle", WNs);
            xw.WriteAttributeString("w", "val", WNs, para.Role.ToString());
            xw.WriteEndElement();
        }

        string jc = para.Alignment switch
        {
            DocAlignment.Center => "center",
            DocAlignment.Right => "right",
            DocAlignment.Justify => "both",
            _ => "left"
        };
        xw.WriteStartElement("w", "jc", WNs);
        xw.WriteAttributeString("w", "val", WNs, jc);
        xw.WriteEndElement();

        xw.WriteStartElement("w", "spacing", WNs);
        xw.WriteAttributeString("w", "before", WNs, ((int)Math.Round(para.SpaceBeforePt * 20)).ToString(CultureInfo.InvariantCulture));
        xw.WriteAttributeString("w", "after", WNs, ((int)Math.Round(para.SpaceAfterPt * 20)).ToString(CultureInfo.InvariantCulture));
        xw.WriteEndElement();

        xw.WriteEndElement(); // pPr

        foreach (var run in para.Runs)
        {
            xw.WriteStartElement("w", "r", WNs);
            xw.WriteStartElement("w", "rPr", WNs);
            xw.WriteStartElement("w", "rFonts", WNs);
            xw.WriteAttributeString("w", "ascii", WNs, "DengXian");
            xw.WriteAttributeString("w", "eastAsia", WNs, string.IsNullOrWhiteSpace(run.FontName) ? "等线" : run.FontName);
            xw.WriteAttributeString("w", "hAnsi", WNs, "DengXian");
            xw.WriteEndElement();
            if (run.Bold) xw.WriteElementString("w", "b", WNs, null);
            if (run.Italic) xw.WriteElementString("w", "i", WNs, null);
            if (run.Underline)
            {
                xw.WriteStartElement("w", "u", WNs);
                xw.WriteAttributeString("w", "val", WNs, "single");
                xw.WriteEndElement();
            }
            xw.WriteStartElement("w", "color", WNs);
            xw.WriteAttributeString("w", "val", WNs, (run.ColorRgb & 0xFFFFFF).ToString("X6", CultureInfo.InvariantCulture));
            xw.WriteEndElement();

            string halfPts = Math.Max(12, (int)Math.Round(run.FontSizePt * 2)).ToString(CultureInfo.InvariantCulture);
            xw.WriteStartElement("w", "sz", WNs);
            xw.WriteAttributeString("w", "val", WNs, halfPts);
            xw.WriteEndElement();
            xw.WriteStartElement("w", "szCs", WNs);
            xw.WriteAttributeString("w", "val", WNs, halfPts);
            xw.WriteEndElement();
            xw.WriteEndElement(); // rPr

            string safeText = SanitizeXmlText(run.Text);
            xw.WriteStartElement("w", "t", WNs);
            xw.WriteAttributeString("xml", "space", null, "preserve");
            xw.WriteString(safeText);
            xw.WriteEndElement();
            xw.WriteEndElement(); // r
        }

        xw.WriteEndElement(); // p
    }

    private static void WriteTableXml(XmlWriter xw, TableBlock tbl)
    {
        if (tbl.Rows.Count == 0) return;
        int colCount = tbl.Rows.Max(r => r.Cells.Count);
        if (colCount <= 0) return;

        xw.WriteStartElement("w", "tbl", WNs);
        xw.WriteStartElement("w", "tblPr", WNs);
        xw.WriteStartElement("w", "tblW", WNs);
        xw.WriteAttributeString("w", "w", WNs, "9700");
        xw.WriteAttributeString("w", "type", WNs, "dxa");
        xw.WriteEndElement();

        xw.WriteStartElement("w", "tblBorders", WNs);
        foreach (string side in new[] { "top", "left", "bottom", "right", "insideH", "insideV" })
        {
            xw.WriteStartElement("w", side, WNs);
            xw.WriteAttributeString("w", "val", WNs, "single");
            xw.WriteAttributeString("w", "sz", WNs, "4");
            xw.WriteAttributeString("w", "space", WNs, "0");
            xw.WriteAttributeString("w", "color", WNs, "CFCAC0");
            xw.WriteEndElement();
        }
        xw.WriteEndElement();
        xw.WriteEndElement(); // tblPr

        xw.WriteStartElement("w", "tblGrid", WNs);
        double totalW = tbl.ColumnWidthsPt.Count >= colCount ? tbl.ColumnWidthsPt.Take(colCount).Sum() : 0;
        for (int c = 0; c < colCount; c++)
        {
            int twips = totalW > 10
                ? (int)Math.Round(tbl.ColumnWidthsPt[c] / totalW * 9700)
                : 9700 / colCount;
            xw.WriteStartElement("w", "gridCol", WNs);
            xw.WriteAttributeString("w", "w", WNs, Math.Max(400, twips).ToString(CultureInfo.InvariantCulture));
            xw.WriteEndElement();
        }
        xw.WriteEndElement();

        foreach (var row in tbl.Rows)
        {
            xw.WriteStartElement("w", "tr", WNs);
            for (int c = 0; c < colCount; c++)
            {
                xw.WriteStartElement("w", "tc", WNs);
                var cell = c < row.Cells.Count ? row.Cells[c] : new TableCellData();
                uint? bg = cell.BackgroundRgb ?? (row.IsHeader ? 0xEAE6DFu : null);
                if (bg.HasValue)
                {
                    xw.WriteStartElement("w", "tcPr", WNs);
                    xw.WriteStartElement("w", "shd", WNs);
                    xw.WriteAttributeString("w", "val", WNs, "clear");
                    xw.WriteAttributeString("w", "color", WNs, "auto");
                    xw.WriteAttributeString("w", "fill", WNs, (bg.Value & 0xFFFFFF).ToString("X6", CultureInfo.InvariantCulture));
                    xw.WriteEndElement();
                    xw.WriteEndElement();
                }

                if (cell.Paragraphs.Count == 0)
                {
                    xw.WriteElementString("w", "p", WNs, null);
                }
                else
                {
                    foreach (var cp in cell.Paragraphs)
                        WriteParagraphXml(xw, cp);
                }
                xw.WriteEndElement(); // tc
            }
            xw.WriteEndElement(); // tr
        }

        xw.WriteEndElement(); // tbl
    }

    private static void WriteImageXml(XmlWriter xw, ImageBlock img, MediaEntry media, int docPrId)
    {
        long cx = (long)Math.Round((img.WidthPt > 4 ? img.WidthPt : 240) * 12700);
        long cy = (long)Math.Round((img.HeightPt > 4 ? img.HeightPt : 160) * 12700);

        xw.WriteStartElement("w", "p", WNs);
        xw.WriteStartElement("w", "pPr", WNs);
        xw.WriteStartElement("w", "jc", WNs);
        xw.WriteAttributeString("w", "val", WNs, "center");
        xw.WriteEndElement();
        xw.WriteEndElement();

        xw.WriteStartElement("w", "r", WNs);
        xw.WriteStartElement("w", "drawing", WNs);
        xw.WriteStartElement("wp", "inline", WpNs);
        xw.WriteStartElement("wp", "extent", WpNs);
        xw.WriteAttributeString("cx", cx.ToString(CultureInfo.InvariantCulture));
        xw.WriteAttributeString("cy", cy.ToString(CultureInfo.InvariantCulture));
        xw.WriteEndElement();
        xw.WriteStartElement("wp", "docPr", WpNs);
        xw.WriteAttributeString("id", docPrId.ToString(CultureInfo.InvariantCulture));
        xw.WriteAttributeString("name", $"Picture {docPrId}");
        xw.WriteEndElement();

        xw.WriteStartElement("a", "graphic", ANs);
        xw.WriteStartElement("a", "graphicData", ANs);
        xw.WriteAttributeString("uri", "http://schemas.openxmlformats.org/drawingml/2006/picture");
        xw.WriteStartElement("pic", "pic", PicNs);
        xw.WriteStartElement("pic", "nvPicPr", PicNs);
        xw.WriteStartElement("pic", "cNvPr", PicNs);
        xw.WriteAttributeString("id", "0");
        xw.WriteAttributeString("name", media.FileName);
        xw.WriteEndElement();
        xw.WriteElementString("pic", "cNvPicPr", PicNs, null);
        xw.WriteEndElement();

        xw.WriteStartElement("pic", "blipFill", PicNs);
        xw.WriteStartElement("a", "blip", ANs);
        xw.WriteAttributeString("r", "embed", RNs, media.RelId);
        xw.WriteEndElement();
        xw.WriteStartElement("a", "stretch", ANs);
        xw.WriteElementString("a", "fillRect", ANs, null);
        xw.WriteEndElement();
        xw.WriteEndElement();

        xw.WriteStartElement("pic", "spPr", PicNs);
        xw.WriteStartElement("a", "xfrm", ANs);
        xw.WriteStartElement("a", "off", ANs);
        xw.WriteAttributeString("x", "0");
        xw.WriteAttributeString("y", "0");
        xw.WriteEndElement();
        xw.WriteStartElement("a", "ext", ANs);
        xw.WriteAttributeString("cx", cx.ToString(CultureInfo.InvariantCulture));
        xw.WriteAttributeString("cy", cy.ToString(CultureInfo.InvariantCulture));
        xw.WriteEndElement();
        xw.WriteEndElement();
        xw.WriteStartElement("a", "prstGeom", ANs);
        xw.WriteAttributeString("prst", "rect");
        xw.WriteElementString("a", "avLst", ANs, null);
        xw.WriteEndElement();
        xw.WriteEndElement();

        xw.WriteEndElement(); // pic
        xw.WriteEndElement(); // graphicData
        xw.WriteEndElement(); // graphic
        xw.WriteEndElement(); // wp:inline
        xw.WriteEndElement(); // drawing
        xw.WriteEndElement(); // r
        xw.WriteEndElement(); // p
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

    public static string SanitizeXmlText(string? input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        var sb = new StringBuilder(input.Length);
        foreach (char c in input)
        {
            if (c == '\t' || c == '\n' || c == '\r' || (c >= 0x20 && c <= 0xD7FF) || (c >= 0xE000 && c <= 0xFFFD))
                sb.Append(c);
        }
        return sb.ToString();
    }
}
