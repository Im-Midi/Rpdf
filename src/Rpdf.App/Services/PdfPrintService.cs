using System.IO;
using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Rpdf.Core.Rendering;

namespace Rpdf.App.Services;

public static class PdfPrintService
{
    public static async Task<bool> PrintInteractiveAsync(byte[] pdfBytes, string documentName)
    {
        var dialog = new PrintDialog();
        if (dialog.ShowDialog() != true)
            return false;

        var fixedDoc = await BuildFixedDocumentAsync(pdfBytes);
        dialog.PrintDocument(fixedDoc.DocumentPaginator, string.IsNullOrWhiteSpace(documentName) ? "Rpdf 文档" : documentName);
        return true;
    }

    public static async Task PrintDirectAsync(byte[] pdfBytes, string documentName, string? printerName = null)
    {
        var dialog = new PrintDialog();
        if (!string.IsNullOrWhiteSpace(printerName))
        {
            using var server = new LocalPrintServer();
            dialog.PrintQueue = server.GetPrintQueue(printerName);
        }

        var fixedDoc = await BuildFixedDocumentAsync(pdfBytes);
        dialog.PrintDocument(fixedDoc.DocumentPaginator, string.IsNullOrWhiteSpace(documentName) ? "Rpdf 文档" : documentName);
    }

    private static async Task<FixedDocument> BuildFixedDocumentAsync(byte[] pdfBytes)
    {
        using var winrtDoc = await WinRtPdfDocument.LoadAsync(pdfBytes);
        var fixedDoc = new FixedDocument();

        for (uint i = 0; i < winrtDoc.PageCount; i++)
        {
            var (wPt, hPt) = await winrtDoc.GetPageSizeAsync(i);
            byte[] pngBytes = await winrtDoc.RenderPageToPngAsync(i, zoomScale: 2.5);

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(pngBytes);
            bmp.EndInit();
            bmp.Freeze();

            double wDip = wPt * 96.0 / 72.0;
            double hDip = hPt * 96.0 / 72.0;

            var fixedPage = new FixedPage
            {
                Width = wDip,
                Height = hDip,
                Background = Brushes.White
            };

            var img = new Image
            {
                Source = bmp,
                Width = wDip,
                Height = hDip,
                Stretch = Stretch.Uniform
            };
            FixedPage.SetLeft(img, 0);
            FixedPage.SetTop(img, 0);
            fixedPage.Children.Add(img);
            fixedPage.Measure(new Size(wDip, hDip));
            fixedPage.Arrange(new Rect(0, 0, wDip, hDip));
            fixedPage.UpdateLayout();

            var pc = new PageContent();
            ((IAddChild)pc).AddChild(fixedPage);
            fixedDoc.Pages.Add(pc);
        }

        return fixedDoc;
    }
}
