namespace Rpdf.Core.Model;

public enum ParagraphRole
{
    Normal = 0,
    Heading1 = 1,
    Heading2 = 2,
    Heading3 = 3
}

public enum DocAlignment
{
    Left = 0,
    Center = 1,
    Right = 2,
    Justify = 3
}

public sealed class EditableDocument
{
    public string Title { get; set; } = "未命名文档";
    public string Author { get; set; } = "Rpdf";
    public string? SourcePath { get; set; }
    public List<EditablePage> Pages { get; } = [];

    public IEnumerable<TableBlock> GetAllTables()
    {
        foreach (var page in Pages)
        {
            foreach (var block in page.Blocks)
            {
                if (block is TableBlock table)
                    yield return table;
            }
        }
    }
}

public sealed class EditablePage
{
    public int PageNumber { get; set; } = 1;
    public double WidthPt { get; set; } = 595.28;
    public double HeightPt { get; set; } = 841.89;
    public List<DocBlock> Blocks { get; } = [];
}

public abstract class DocBlock
{
}

public sealed class ParagraphBlock : DocBlock
{
    public ParagraphRole Role { get; set; } = ParagraphRole.Normal;
    public DocAlignment Alignment { get; set; } = DocAlignment.Left;
    public double SpaceBeforePt { get; set; } = 0;
    public double SpaceAfterPt { get; set; } = 6;
    public double LineHeightMultiplier { get; set; } = 1.25;
    public List<TextRun> Runs { get; } = [];

    public string PlainText => string.Concat(Runs.Select(r => r.Text));

    public static ParagraphBlock FromText(
        string text,
        ParagraphRole role = ParagraphRole.Normal,
        double fontSizePt = 11,
        bool bold = false,
        DocAlignment alignment = DocAlignment.Left,
        uint colorRgb = 0x2B2A28,
        string fontName = "等线")
    {
        var p = new ParagraphBlock
        {
            Role = role,
            Alignment = alignment,
            SpaceBeforePt = role == ParagraphRole.Heading1 ? 8 : role == ParagraphRole.Heading2 ? 6 : 0,
            SpaceAfterPt = role == ParagraphRole.Heading1 ? 8 : 5
        };
        p.Runs.Add(new TextRun
        {
            Text = text,
            FontName = fontName,
            FontSizePt = fontSizePt,
            Bold = bold,
            ColorRgb = colorRgb
        });
        return p;
    }
}

public sealed class TextRun
{
    public string Text { get; set; } = string.Empty;
    public string FontName { get; set; } = "等线";
    public double FontSizePt { get; set; } = 11;
    public bool Bold { get; set; }
    public bool Italic { get; set; }
    public bool Underline { get; set; }
    public uint ColorRgb { get; set; } = 0x2B2A28;
}

public sealed class TableBlock : DocBlock
{
    public List<double> ColumnWidthsPt { get; } = [];
    public List<TableRowData> Rows { get; } = [];
}

public sealed class TableRowData
{
    public bool IsHeader { get; set; }
    public List<TableCellData> Cells { get; } = [];
}

public sealed class TableCellData
{
    public int ColSpan { get; set; } = 1;
    public int RowSpan { get; set; } = 1;
    public uint? BackgroundRgb { get; set; }
    public List<ParagraphBlock> Paragraphs { get; } = [];

    public string PlainText => string.Join("\n", Paragraphs.Select(p => p.PlainText));
}

public sealed class ImageBlock : DocBlock
{
    public byte[] ImageBytes { get; set; } = [];
    public string MimeType { get; set; } = "image/png";
    public double WidthPt { get; set; }
    public double HeightPt { get; set; }
    public int PixelWidth { get; set; }
    public int PixelHeight { get; set; }
    public DocAlignment Alignment { get; set; } = DocAlignment.Center;
}
