namespace Rpdf.Core.Printing;

public enum PrintOrientationMode
{
    Portrait = 0,
    Landscape = 1
}

public enum PrintDuplexMode
{
    OneSided = 0,
    TwoSidedLongEdge = 1,
    TwoSidedShortEdge = 2
}

public enum PrintScaleMode
{
    FitWithMargin = 0,
    FitBorderless = 1,
    ActualSize = 2
}

public enum PrintParityFilter
{
    All = 0,
    OddOnly = 1,
    EvenOnly = 2
}

public sealed record PaperPreset(
    string Code,
    string DisplayName,
    double ShortSideMm,
    double LongSideMm)
{
    public double ShortSideDip => PrintLayoutEngine.MmToDip(ShortSideMm);
    public double LongSideDip => PrintLayoutEngine.MmToDip(LongSideMm);
}

public sealed class PrintJobOptions
{
    public string PrinterName { get; set; } = string.Empty;
    public string PaperCode { get; set; } = "A4";
    public PrintOrientationMode Orientation { get; set; } = PrintOrientationMode.Portrait;
    public PrintDuplexMode Duplex { get; set; } = PrintDuplexMode.OneSided;
    public PrintScaleMode ScaleMode { get; set; } = PrintScaleMode.FitWithMargin;
    public int Copies { get; set; } = 1;
    public string RangeMode { get; set; } = "All"; // All | Current | Custom
    public string CustomRangeText { get; set; } = string.Empty;
    public PrintParityFilter ParityFilter { get; set; } = PrintParityFilter.All;
}

public sealed record PrintSheetPlacement(
    double SheetWidthMm,
    double SheetHeightMm,
    double SheetWidthDip,
    double SheetHeightDip,
    double MarginDip,
    double ContentX,
    double ContentY,
    double ContentWidthDip,
    double ContentHeightDip,
    double ScaleRatio);

public static class PrintLayoutEngine
{
    public static IReadOnlyList<PaperPreset> StandardPresets { get; } =
    [
        new("A4", "A4", 210.0, 297.0),
        new("A3", "A3", 297.0, 420.0),
        new("A5", "A5", 148.0, 210.0),
        new("B5", "B5", 182.0, 257.0),
        new("B4", "B4", 257.0, 364.0),
        new("Letter", "Letter", 215.9, 279.4),
        new("Legal", "Legal", 215.9, 355.6),
        new("PRC16K", "16开", 184.0, 260.0)
    ];

    public static PaperPreset GetPreset(string? code)
    {
        if (!string.IsNullOrWhiteSpace(code))
        {
            foreach (var p in StandardPresets)
            {
                if (string.Equals(p.Code, code, StringComparison.OrdinalIgnoreCase))
                    return p;
            }
        }
        return StandardPresets[0];
    }

    public static double MmToDip(double mm) => mm * 96.0 / 25.4;
    public static double PtToDip(double pt) => pt * 96.0 / 72.0;

    public static PrintSheetPlacement CalculatePlacement(
        double srcWidthPt,
        double srcHeightPt,
        PaperPreset preset,
        PrintOrientationMode orientation,
        PrintScaleMode scaleMode,
        double marginMm = 8.0)
    {
        double safeSrcW = Math.Max(1.0, srcWidthPt);
        double safeSrcH = Math.Max(1.0, srcHeightPt);
        double srcDipW = PtToDip(safeSrcW);
        double srcDipH = PtToDip(safeSrcH);

        bool landscape = orientation == PrintOrientationMode.Landscape;
        double sheetWmm = landscape ? preset.LongSideMm : preset.ShortSideMm;
        double sheetHmm = landscape ? preset.ShortSideMm : preset.LongSideMm;
        double sheetWDip = MmToDip(sheetWmm);
        double sheetHDip = MmToDip(sheetHmm);

        double marginDip = scaleMode == PrintScaleMode.FitWithMargin ? MmToDip(Math.Max(0, marginMm)) : 0.0;
        double availW = Math.Max(16.0, sheetWDip - marginDip * 2.0);
        double availH = Math.Max(16.0, sheetHDip - marginDip * 2.0);

        double scaleRatio = scaleMode switch
        {
            PrintScaleMode.ActualSize => 1.0,
            _ => Math.Min(availW / srcDipW, availH / srcDipH)
        };

        double contentW = srcDipW * scaleRatio;
        double contentH = srcDipH * scaleRatio;
        double contentX = (sheetWDip - contentW) * 0.5;
        double contentY = (sheetHDip - contentH) * 0.5;

        return new PrintSheetPlacement(
            sheetWmm,
            sheetHmm,
            sheetWDip,
            sheetHDip,
            marginDip,
            contentX,
            contentY,
            contentW,
            contentH,
            scaleRatio);
    }

    public static List<int> ResolveTargetPages(
        int totalPages,
        int currentZeroBasedPage,
        string? rangeMode,
        string? customRangeText,
        PrintParityFilter parity)
    {
        if (totalPages <= 0)
            return [];

        var pages = new List<int>();
        if (string.Equals(rangeMode, "Current", StringComparison.OrdinalIgnoreCase))
        {
            pages.Add(Math.Clamp(currentZeroBasedPage, 0, totalPages - 1));
        }
        else if (string.Equals(rangeMode, "Custom", StringComparison.OrdinalIgnoreCase))
        {
            var seen = new HashSet<int>();
            string raw = customRangeText ?? string.Empty;
            string[] tokens = raw.Split([',', '，', ';', '；', ' '], StringSplitOptions.RemoveEmptyEntries);
            foreach (string tok in tokens)
            {
                string t = tok.Trim();
                int dash = t.IndexOf('-');
                if (dash > 0)
                {
                    if (int.TryParse(t[..dash].Trim(), out int start) &&
                        int.TryParse(t[(dash + 1)..].Trim(), out int end))
                    {
                        if (start > end) (start, end) = (end, start);
                        start = Math.Clamp(start, 1, totalPages);
                        end = Math.Clamp(end, 1, totalPages);
                        for (int p = start; p <= end; p++)
                        {
                            if (seen.Add(p - 1)) pages.Add(p - 1);
                        }
                    }
                }
                else if (int.TryParse(t, out int single))
                {
                    if (single >= 1 && single <= totalPages && seen.Add(single - 1))
                        pages.Add(single - 1);
                }
            }
            pages.Sort();
        }
        else
        {
            for (int i = 0; i < totalPages; i++)
                pages.Add(i);
        }

        if (parity == PrintParityFilter.OddOnly)
            pages.RemoveAll(idx => ((idx + 1) % 2) == 0);
        else if (parity == PrintParityFilter.EvenOnly)
            pages.RemoveAll(idx => ((idx + 1) % 2) != 0);

        return pages;
    }
}
