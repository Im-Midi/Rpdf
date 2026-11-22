using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Rpdf.Core.Model;

namespace Rpdf.App.Services;

public static class FlowDocumentMapper
{
    private const string PageBreakTag = "RPDF_PAGE_BREAK";

    private sealed class ImageTagData
    {
        public byte[] Bytes = [];
        public string MimeType = "image/png";
        public double WidthPt;
        public double HeightPt;
    }

    public static FlowDocument ToFlowDocument(EditableDocument doc, Color paperBg, Color defaultInk)
    {
        var flow = new FlowDocument
        {
            PageWidth = 793.7,
            ColumnWidth = 657.7,
            PagePadding = new Thickness(68, 56, 68, 56),
            Background = new SolidColorBrush(paperBg),
            Foreground = new SolidColorBrush(defaultInk),
            FontFamily = new FontFamily("DengXian, Microsoft YaHei UI, Segoe UI"),
            FontSize = PtToDip(11)
        };

        for (int pIdx = 0; pIdx < doc.Pages.Count; pIdx++)
        {
            if (pIdx > 0)
            {
                var sep = new Paragraph(new Run($"──────  第 {pIdx + 1} 页  ──────"))
                {
                    Tag = PageBreakTag,
                    TextAlignment = TextAlignment.Center,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x94, 0x8A)),
                    FontSize = PtToDip(9.5),
                    Margin = new Thickness(0, 14, 0, 14)
                };
                flow.Blocks.Add(sep);
            }

            foreach (var blk in doc.Pages[pIdx].Blocks)
            {
                switch (blk)
                {
                    case ParagraphBlock pb:
                        flow.Blocks.Add(CreateWpfParagraph(pb));
                        break;
                    case TableBlock tb:
                        flow.Blocks.Add(CreateWpfTable(tb));
                        break;
                    case ImageBlock ib when ib.ImageBytes.Length > 0:
                        var container = CreateWpfImageContainer(ib);
                        if (container != null) flow.Blocks.Add(container);
                        break;
                }
            }
        }

        if (flow.Blocks.Count == 0)
            flow.Blocks.Add(new Paragraph(new Run(string.Empty)));

        return flow;
    }

    public static EditableDocument FromFlowDocument(FlowDocument flow, string title, string author)
    {
        var doc = new EditableDocument
        {
            Title = string.IsNullOrWhiteSpace(title) ? "Rpdf 文档" : title,
            Author = string.IsNullOrWhiteSpace(author) ? "Rpdf" : author
        };

        var curPage = new EditablePage { PageNumber = 1 };
        doc.Pages.Add(curPage);

        foreach (Block block in flow.Blocks)
        {
            if (block is Paragraph wp)
            {
                if (wp.Tag as string == PageBreakTag)
                {
                    curPage = new EditablePage { PageNumber = doc.Pages.Count + 1 };
                    doc.Pages.Add(curPage);
                    continue;
                }

                // Check inline images inside paragraph
                var inlineImages = ExtractInlineImages(wp);
                var pb = ExtractParagraph(wp);
                if (pb.Runs.Count > 0 || inlineImages.Count == 0)
                {
                    if (pb.Runs.Count > 0)
                        curPage.Blocks.Add(pb);
                }
                foreach (var img in inlineImages)
                    curPage.Blocks.Add(img);
            }
            else if (block is Table wt)
            {
                var tbl = ExtractTable(wt);
                if (tbl.Rows.Count > 0)
                    curPage.Blocks.Add(tbl);
            }
            else if (block is BlockUIContainer buc && buc.Child is Image imgCtrl)
            {
                var imgBlk = ExtractImageControl(imgCtrl);
                if (imgBlk != null) curPage.Blocks.Add(imgBlk);
            }
        }

        if (doc.Pages.Count > 1 && doc.Pages[^1].Blocks.Count == 0)
            doc.Pages.RemoveAt(doc.Pages.Count - 1);

        if (doc.Pages[0].Blocks.Count == 0)
            doc.Pages[0].Blocks.Add(ParagraphBlock.FromText(string.Empty));

        return doc;
    }

    private static Paragraph CreateWpfParagraph(ParagraphBlock pb)
    {
        var wp = new Paragraph
        {
            Tag = pb.Role,
            TextAlignment = pb.Alignment switch
            {
                DocAlignment.Center => TextAlignment.Center,
                DocAlignment.Right => TextAlignment.Right,
                DocAlignment.Justify => TextAlignment.Justify,
                _ => TextAlignment.Left
            },
            Margin = new Thickness(0, PtToDip(pb.SpaceBeforePt), 0, PtToDip(pb.SpaceAfterPt)),
            LineHeight = PtToDip((pb.Runs.FirstOrDefault()?.FontSizePt ?? 11) * pb.LineHeightMultiplier)
        };

        if (pb.Runs.Count == 0)
        {
            wp.Inlines.Add(new Run(string.Empty));
        }
        else
        {
            foreach (var r in pb.Runs)
            {
                var wRun = new Run(r.Text)
                {
                    FontFamily = new FontFamily(string.IsNullOrWhiteSpace(r.FontName) ? "DengXian" : r.FontName),
                    FontSize = PtToDip(Math.Clamp(r.FontSizePt, 6, 72)),
                    FontWeight = r.Bold ? FontWeights.Bold : FontWeights.Normal,
                    FontStyle = r.Italic ? FontStyles.Italic : FontStyles.Normal,
                    Foreground = new SolidColorBrush(ColorFromRgb(r.ColorRgb))
                };
                if (r.Underline) wRun.TextDecorations = TextDecorations.Underline;
                wp.Inlines.Add(wRun);
            }
        }

        return wp;
    }

    private static Table CreateWpfTable(TableBlock tb)
    {
        var wt = new Table
        {
            CellSpacing = 0,
            Margin = new Thickness(0, 8, 0, 12),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xCC, 0xC6, 0xBC)),
            BorderThickness = new Thickness(0.8)
        };

        int colCount = tb.Rows.Count == 0 ? 1 : Math.Max(1, tb.Rows.Max(r => r.Cells.Count));
        double totalW = tb.ColumnWidthsPt.Count >= colCount ? tb.ColumnWidthsPt.Take(colCount).Sum() : 0;
        for (int c = 0; c < colCount; c++)
        {
            double dipW = totalW > 10 ? PtToDip(tb.ColumnWidthsPt[c] / totalW * 485) : 646.0 / colCount;
            wt.Columns.Add(new TableColumn { Width = new GridLength(Math.Max(48, dipW)) });
        }

        var rg = new TableRowGroup();
        foreach (var row in tb.Rows)
        {
            var wr = new TableRow { Tag = row.IsHeader ? "HEADER" : null };
            for (int c = 0; c < colCount; c++)
            {
                var cell = c < row.Cells.Count ? row.Cells[c] : new TableCellData();
                uint? bg = cell.BackgroundRgb ?? (row.IsHeader ? 0xEAE6DFu : null);
                var wc = new TableCell
                {
                    Padding = new Thickness(8, 5, 8, 5),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(0xD2, 0xCC, 0xC2)),
                    BorderThickness = new Thickness(0.6),
                    Background = bg.HasValue ? new SolidColorBrush(ColorFromRgb(bg.Value)) : Brushes.Transparent
                };

                if (cell.Paragraphs.Count == 0)
                {
                    wc.Blocks.Add(new Paragraph(new Run(string.Empty)));
                }
                else
                {
                    foreach (var cp in cell.Paragraphs)
                        wc.Blocks.Add(CreateWpfParagraph(cp));
                }

                wr.Cells.Add(wc);
            }
            rg.Rows.Add(wr);
        }

        wt.RowGroups.Add(rg);
        return wt;
    }

    private static BlockUIContainer? CreateWpfImageContainer(ImageBlock ib)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(ib.ImageBytes);
            bmp.EndInit();
            bmp.Freeze();

            double wDip = ib.WidthPt > 4 ? PtToDip(ib.WidthPt) : Math.Min(560, bmp.PixelWidth);
            double hDip = ib.HeightPt > 4 ? PtToDip(ib.HeightPt) : wDip * bmp.PixelHeight / Math.Max(1, bmp.PixelWidth);

            var img = new Image
            {
                Source = bmp,
                Width = wDip,
                Height = hDip,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = ib.Alignment switch
                {
                    DocAlignment.Left => HorizontalAlignment.Left,
                    DocAlignment.Right => HorizontalAlignment.Right,
                    _ => HorizontalAlignment.Center
                },
                Tag = new ImageTagData
                {
                    Bytes = ib.ImageBytes,
                    MimeType = ib.MimeType,
                    WidthPt = ib.WidthPt > 4 ? ib.WidthPt : DipToPt(wDip),
                    HeightPt = ib.HeightPt > 4 ? ib.HeightPt : DipToPt(hDip)
                }
            };

            return new BlockUIContainer(img)
            {
                Margin = new Thickness(0, 6, 0, 8)
            };
        }
        catch
        {
            return null;
        }
    }

    private static ParagraphBlock ExtractParagraph(Paragraph wp)
    {
        var role = wp.Tag is ParagraphRole pr ? pr : ParagraphRole.Normal;
        var align = wp.TextAlignment switch
        {
            TextAlignment.Center => DocAlignment.Center,
            TextAlignment.Right => DocAlignment.Right,
            TextAlignment.Justify => DocAlignment.Justify,
            _ => DocAlignment.Left
        };

        var pb = new ParagraphBlock
        {
            Role = role,
            Alignment = align,
            SpaceBeforePt = Math.Max(0, DipToPt(wp.Margin.Top)),
            SpaceAfterPt = Math.Max(2, DipToPt(wp.Margin.Bottom))
        };

        CollectInlineRuns(wp.Inlines, pb.Runs);
        return pb;
    }

    private static void CollectInlineRuns(InlineCollection inlines, List<TextRun> dest)
    {
        foreach (Inline inl in inlines)
        {
            switch (inl)
            {
                case Run r when !string.IsNullOrEmpty(r.Text):
                    dest.Add(new TextRun
                    {
                        Text = r.Text,
                        FontName = r.FontFamily?.Source?.Split(',')[0].Trim() ?? "等线",
                        FontSizePt = Math.Round(DipToPt(r.FontSize), 1),
                        Bold = r.FontWeight >= FontWeights.SemiBold,
                        Italic = r.FontStyle == FontStyles.Italic,
                        Underline = r.TextDecorations?.Contains(TextDecorations.Underline[0]) == true,
                        ColorRgb = BrushToRgb(r.Foreground)
                    });
                    break;
                case LineBreak:
                    dest.Add(new TextRun { Text = "\n", FontSizePt = 11 });
                    break;
                case Span sp:
                    CollectInlineRuns(sp.Inlines, dest);
                    break;
            }
        }
    }

    private static List<ImageBlock> ExtractInlineImages(Paragraph wp)
    {
        var list = new List<ImageBlock>();
        foreach (Inline inl in wp.Inlines)
        {
            if (inl is InlineUIContainer iuc && iuc.Child is Image imgCtrl)
            {
                var ib = ExtractImageControl(imgCtrl);
                if (ib != null) list.Add(ib);
            }
        }
        return list;
    }

    private static ImageBlock? ExtractImageControl(Image imgCtrl)
    {
        if (imgCtrl.Tag is ImageTagData tag && tag.Bytes.Length > 0)
        {
            return new ImageBlock
            {
                ImageBytes = tag.Bytes,
                MimeType = tag.MimeType,
                WidthPt = !double.IsNaN(imgCtrl.Width) && imgCtrl.Width > 4 ? DipToPt(imgCtrl.Width) : tag.WidthPt,
                HeightPt = !double.IsNaN(imgCtrl.Height) && imgCtrl.Height > 4 ? DipToPt(imgCtrl.Height) : tag.HeightPt,
                Alignment = DocAlignment.Center
            };
        }

        if (imgCtrl.Source is BitmapSource bs)
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bs));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            double wPt = !double.IsNaN(imgCtrl.Width) && imgCtrl.Width > 4 ? DipToPt(imgCtrl.Width) : Math.Min(420, bs.PixelWidth * 0.75);
            double hPt = !double.IsNaN(imgCtrl.Height) && imgCtrl.Height > 4 ? DipToPt(imgCtrl.Height) : wPt * bs.PixelHeight / Math.Max(1, bs.PixelWidth);
            return new ImageBlock
            {
                ImageBytes = ms.ToArray(),
                MimeType = "image/png",
                WidthPt = wPt,
                HeightPt = hPt,
                PixelWidth = bs.PixelWidth,
                PixelHeight = bs.PixelHeight,
                Alignment = DocAlignment.Center
            };
        }

        return null;
    }

    private static TableBlock ExtractTable(Table wt)
    {
        var tbl = new TableBlock();
        foreach (var col in wt.Columns)
            tbl.ColumnWidthsPt.Add(col.Width.IsAbsolute ? DipToPt(col.Width.Value) : 100);

        int rowIdx = 0;
        foreach (var rg in wt.RowGroups)
        {
            foreach (var wr in rg.Rows)
            {
                var row = new TableRowData { IsHeader = rowIdx == 0 || wr.Tag as string == "HEADER" };
                foreach (var wc in wr.Cells)
                {
                    var cell = new TableCellData();
                    if (wc.Background is SolidColorBrush scb && scb.Color.A > 0)
                        cell.BackgroundRgb = ((uint)scb.Color.R << 16) | ((uint)scb.Color.G << 8) | scb.Color.B;

                    foreach (var b in wc.Blocks)
                    {
                        if (b is Paragraph cp)
                            cell.Paragraphs.Add(ExtractParagraph(cp));
                    }
                    if (cell.Paragraphs.Count == 0)
                        cell.Paragraphs.Add(ParagraphBlock.FromText(string.Empty));
                    row.Cells.Add(cell);
                }
                tbl.Rows.Add(row);
                rowIdx++;
            }
        }
        return tbl;
    }

    public static double PtToDip(double pt) => pt * 96.0 / 72.0;
    public static double DipToPt(double dip) => dip * 72.0 / 96.0;

    private static Color ColorFromRgb(uint rgb) =>
        Color.FromRgb((byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));

    private static uint BrushToRgb(Brush? brush)
    {
        if (brush is SolidColorBrush scb)
            return ((uint)scb.Color.R << 16) | ((uint)scb.Color.G << 8) | scb.Color.B;
        return 0x2B2A28;
    }
}
