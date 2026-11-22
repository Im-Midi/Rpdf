using System.IO;
using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Rpdf.Core.Printing;
using Rpdf.Core.Rendering;

namespace Rpdf.App.Services;

public sealed record PrinterDiscoveryResult(IReadOnlyList<string> Printers, string DefaultPrinter);

public sealed record PrinterDuplexSupport(bool SupportsLongEdge, bool SupportsShortEdge)
{
    public bool SupportsAnyDuplex => SupportsLongEdge || SupportsShortEdge;
}

public static class PdfPrintService
{
    public static PrinterDiscoveryResult GetInstalledPrinters()
    {
        var list = new List<string>();
        string defaultName = string.Empty;
        try
        {
            using var server = new LocalPrintServer();
            try
            {
                using var def = LocalPrintServer.GetDefaultPrintQueue();
                defaultName = def?.FullName ?? string.Empty;
            }
            catch { }

            EnumeratedPrintQueueTypes[] flags =
            [
                EnumeratedPrintQueueTypes.Local,
                EnumeratedPrintQueueTypes.Connections
            ];
            foreach (PrintQueue q in server.GetPrintQueues(flags))
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(q.FullName) && !list.Contains(q.FullName, StringComparer.OrdinalIgnoreCase))
                        list.Add(q.FullName);
                }
                finally
                {
                    q.Dispose();
                }
            }
        }
        catch
        {
            // Print spooler unavailable or restricted
        }

        if (!string.IsNullOrWhiteSpace(defaultName) && !list.Contains(defaultName, StringComparer.OrdinalIgnoreCase))
            list.Insert(0, defaultName);

        if (string.IsNullOrWhiteSpace(defaultName) && list.Count > 0)
            defaultName = list[0];

        return new PrinterDiscoveryResult(list, defaultName);
    }

    public static PrinterDuplexSupport CheckDuplexCapability(string? printerName)
    {
        if (string.IsNullOrWhiteSpace(printerName))
            return new PrinterDuplexSupport(false, false);

        try
        {
            using var server = new LocalPrintServer();
            using var queue = server.GetPrintQueue(printerName);
            var caps = queue.GetPrintCapabilities();
            var duplexCaps = caps.DuplexingCapability;
            bool longEdge = duplexCaps.Contains(Duplexing.TwoSidedLongEdge);
            bool shortEdge = duplexCaps.Contains(Duplexing.TwoSidedShortEdge);
            return new PrinterDuplexSupport(longEdge, shortEdge);
        }
        catch
        {
            return new PrinterDuplexSupport(false, false);
        }
    }

    public static Task<bool> PrintInteractiveAsync(
        Window? owner,
        byte[] pdfBytes,
        string documentName,
        int currentPageIndex,
        AppSettings settings)
    {
        var win = new PrintSettingsWindow(pdfBytes, documentName, currentPageIndex, settings);
        if (owner != null && owner.IsVisible)
            win.Owner = owner;

        bool? result = win.ShowDialog();
        return Task.FromResult(result == true);
    }

    public static async Task PrintDirectAsync(byte[] pdfBytes, string documentName, string? printerName = null)
    {
        var discovery = GetInstalledPrinters();
        string targetPrinter = !string.IsNullOrWhiteSpace(printerName) ? printerName : discovery.DefaultPrinter;
        if (string.IsNullOrWhiteSpace(targetPrinter))
            throw new InvalidOperationException("未检测到可用的系统打印机。");

        using var winrtDoc = await WinRtPdfDocument.LoadAsync(pdfBytes);
        var pages = PrintLayoutEngine.ResolveTargetPages((int)winrtDoc.PageCount, 0, "All", null, PrintParityFilter.All);
        var options = new PrintJobOptions
        {
            PrinterName = targetPrinter,
            PaperCode = "A4",
            Orientation = PrintOrientationMode.Portrait,
            Duplex = PrintDuplexMode.OneSided,
            ScaleMode = PrintScaleMode.FitWithMargin,
            Copies = 1,
            RangeMode = "All"
        };
        await ExecutePrintJobAsync(pdfBytes, documentName, options, pages);
    }

    public static async Task ExecutePrintJobAsync(
        byte[] pdfBytes,
        string documentName,
        PrintJobOptions options,
        IReadOnlyList<int> targetPages)
    {
        if (targetPages.Count == 0)
            throw new InvalidOperationException("所选打印页码范围不包含任何页面。");

        var preset = PrintLayoutEngine.GetPreset(options.PaperCode);

        // Render every selected page off the UI thread at ~300 DPI for crisp typography & lines
        var renderedPages = await Task.Run(async () =>
        {
            using var winrtDoc = await WinRtPdfDocument.LoadAsync(pdfBytes);
            var items = new List<(PrintSheetPlacement Placement, byte[] PngBytes)>(targetPages.Count);

            foreach (int pageIdx in targetPages)
            {
                if (pageIdx < 0 || pageIdx >= winrtDoc.PageCount)
                    continue;

                var (wPt, hPt) = await winrtDoc.GetPageSizeAsync((uint)pageIdx);
                var placement = PrintLayoutEngine.CalculatePlacement(
                    wPt, hPt, preset, options.Orientation, options.ScaleMode);

                uint renderPxW = (uint)Math.Clamp(Math.Round(placement.ContentWidthDip * 300.0 / 96.0), 600, 3600);
                byte[] png = await winrtDoc.RenderPageToPngAsync((uint)pageIdx, targetMaxWidth: renderPxW);
                items.Add((placement, png));
            }
            return items;
        });

        if (renderedPages.Count == 0)
            throw new InvalidOperationException("没有可打印的有效 PDF 页面。");

        // Build FixedDocument and submit PrintTicket on STA thread
        var firstPlacement = renderedPages[0].Placement;
        var fixedDoc = new FixedDocument();
        fixedDoc.DocumentPaginator.PageSize = new Size(firstPlacement.SheetWidthDip, firstPlacement.SheetHeightDip);

        foreach (var (placement, pngBytes) in renderedPages)
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(pngBytes);
            bmp.EndInit();
            bmp.Freeze();

            var fixedPage = new FixedPage
            {
                Width = placement.SheetWidthDip,
                Height = placement.SheetHeightDip,
                Background = Brushes.White,
                ClipToBounds = true
            };

            var img = new Image
            {
                Source = bmp,
                Width = placement.ContentWidthDip,
                Height = placement.ContentHeightDip,
                Stretch = Stretch.Uniform
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            FixedPage.SetLeft(img, placement.ContentX);
            FixedPage.SetTop(img, placement.ContentY);

            fixedPage.Children.Add(img);
            fixedPage.Measure(new Size(placement.SheetWidthDip, placement.SheetHeightDip));
            fixedPage.Arrange(new Rect(0, 0, placement.SheetWidthDip, placement.SheetHeightDip));
            fixedPage.UpdateLayout();

            var pc = new PageContent();
            ((IAddChild)pc).AddChild(fixedPage);
            fixedDoc.Pages.Add(pc);
        }

        using var server = new LocalPrintServer();
        using var queue = string.IsNullOrWhiteSpace(options.PrinterName)
            ? LocalPrintServer.GetDefaultPrintQueue()
            : server.GetPrintQueue(options.PrinterName);

        if (queue == null)
            throw new InvalidOperationException("无法连接到指定的打印机队列。");

        var ticket = BuildValidatedTicket(queue, preset, options);
        var writer = PrintQueue.CreateXpsDocumentWriter(queue);
        queue.CurrentJobSettings.Description = string.IsNullOrWhiteSpace(documentName) ? "Rpdf 文档" : documentName;
        writer.Write(fixedDoc.DocumentPaginator, ticket);
    }

    private static PrintTicket BuildValidatedTicket(PrintQueue queue, PaperPreset preset, PrintJobOptions options)
    {
        PrintTicket baseTicket = queue.UserPrintTicket ?? queue.DefaultPrintTicket ?? new PrintTicket();
        PrintTicket desired = baseTicket.Clone();

        desired.PageMediaSize = new PageMediaSize(
            MapMediaSizeName(preset.Code),
            preset.ShortSideDip,
            preset.LongSideDip);

        desired.PageOrientation = options.Orientation == PrintOrientationMode.Landscape
            ? PageOrientation.Landscape
            : PageOrientation.Portrait;

        desired.Duplexing = options.Duplex switch
        {
            PrintDuplexMode.TwoSidedLongEdge => Duplexing.TwoSidedLongEdge,
            PrintDuplexMode.TwoSidedShortEdge => Duplexing.TwoSidedShortEdge,
            _ => Duplexing.OneSided
        };

        desired.CopyCount = Math.Clamp(options.Copies, 1, 99);

        try
        {
            desired.PageBorderless = options.ScaleMode == PrintScaleMode.FitBorderless
                ? PageBorderless.Borderless
                : PageBorderless.None;
            return queue.MergeAndValidatePrintTicket(baseTicket, desired).ValidatedPrintTicket;
        }
        catch
        {
            // Fallback without PageBorderless if virtual printer driver rejects borderless flag
            desired.PageBorderless = null;
            try
            {
                return queue.MergeAndValidatePrintTicket(baseTicket, desired).ValidatedPrintTicket;
            }
            catch
            {
                return desired;
            }
        }
    }

    private static PageMediaSizeName MapMediaSizeName(string code) => code.ToUpperInvariant() switch
    {
        "A3" => PageMediaSizeName.ISOA3,
        "A4" => PageMediaSizeName.ISOA4,
        "A5" => PageMediaSizeName.ISOA5,
        "B4" => PageMediaSizeName.JISB4,
        "B5" => PageMediaSizeName.JISB5,
        "LETTER" => PageMediaSizeName.NorthAmericaLetter,
        "LEGAL" => PageMediaSizeName.NorthAmericaLegal,
        "PRC16K" => PageMediaSizeName.PRC16K,
        _ => PageMediaSizeName.ISOA4
    };
}
