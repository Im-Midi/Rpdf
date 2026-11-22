using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Rpdf.App.Services;
using Rpdf.App.Themes;
using Rpdf.Core.Printing;
using Rpdf.Core.Rendering;

namespace Rpdf.App;

public partial class PrintSettingsWindow : Window
{
    private readonly byte[] _pdfBytes;
    private readonly string _documentName;
    private readonly int _currentDocPageIndex;
    private readonly AppSettings _settings;

    private WinRtPdfDocument? _winrtDoc;
    private int _totalPdfPages;
    private readonly Dictionary<int, (double WidthPt, double HeightPt)> _pageSizes = new();
    private readonly Dictionary<int, BitmapImage> _previewBitmapCache = new();

    private string _paperCode = "A4";
    private PrintOrientationMode _orientation = PrintOrientationMode.Portrait;
    private PrintDuplexMode _duplex = PrintDuplexMode.OneSided;
    private PrintScaleMode _scaleMode = PrintScaleMode.FitWithMargin;
    private string _rangeMode = "All";
    private PrintParityFilter _parity = PrintParityFilter.All;
    private int _copies = 1;

    private List<int> _resolvedPages = [];
    private int _previewSlotIndex;
    private bool _suppressEvents = true;
    private int _previewGeneration;

    public PrintSettingsWindow(byte[] pdfBytes, string documentName, int currentDocPageIndex, AppSettings settings)
    {
        InitializeComponent();
        _pdfBytes = pdfBytes;
        _documentName = string.IsNullOrWhiteSpace(documentName) ? "Rpdf 文档" : documentName;
        _currentDocPageIndex = Math.Max(0, currentDocPageIndex);
        _settings = settings;

        HeaderDocNameText.Text = _documentName;

        SourceInitialized += (_, _) =>
        {
            MatteThemeManager.ApplyWindowChromeRounding(this, _settings.ThemeMode == "Dark");
        };
        Closed += (_, _) =>
        {
            _winrtDoc?.Dispose();
            _winrtDoc = null;
        };
        Loaded += PrintSettingsWindow_Loaded;
    }

    private async void PrintSettingsWindow_Loaded(object sender, RoutedEventArgs e)
    {
        LoadPrinters();
        RestoreSavedDefaults();
        _suppressEvents = false;

        try
        {
            _winrtDoc = await WinRtPdfDocument.LoadAsync(_pdfBytes);
            _totalPdfPages = (int)_winrtDoc.PageCount;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"初始化打印预览失败：{ex.Message}", "Rpdf 打印", MessageBoxButton.OK, MessageBoxImage.Error);
            Close();
            return;
        }

        UpdateTargetPagesAndSummary();
        await RefreshPreviewBitmapAndLayoutAsync();
    }

    private void LoadPrinters()
    {
        var discovery = PdfPrintService.GetInstalledPrinters();
        ComboPrinters.ItemsSource = discovery.Printers;
        if (!string.IsNullOrWhiteSpace(discovery.DefaultPrinter))
            ComboPrinters.SelectedItem = discovery.DefaultPrinter;
        else if (discovery.Printers.Count > 0)
            ComboPrinters.SelectedIndex = 0;

        UpdateDuplexCapabilityHint();
    }

    private void RestoreSavedDefaults()
    {
        _paperCode = _settings.DefaultPrintPaper;
        _orientation = Enum.TryParse<PrintOrientationMode>(_settings.DefaultPrintOrientation, out var o) ? o : PrintOrientationMode.Portrait;
        _duplex = Enum.TryParse<PrintDuplexMode>(_settings.DefaultPrintDuplex, out var d) ? d : PrintDuplexMode.OneSided;
        _scaleMode = Enum.TryParse<PrintScaleMode>(_settings.DefaultPrintScaleMode, out var s) ? s : PrintScaleMode.FitWithMargin;

        SelectPaperRadio(_paperCode);
        OrientPortrait.IsChecked = _orientation == PrintOrientationMode.Portrait;
        OrientLandscape.IsChecked = _orientation == PrintOrientationMode.Landscape;

        DuplexOne.IsChecked = _duplex == PrintDuplexMode.OneSided;
        DuplexLong.IsChecked = _duplex == PrintDuplexMode.TwoSidedLongEdge;
        DuplexShort.IsChecked = _duplex == PrintDuplexMode.TwoSidedShortEdge;

        ScaleFitMargin.IsChecked = _scaleMode == PrintScaleMode.FitWithMargin;
        ScaleBorderless.IsChecked = _scaleMode == PrintScaleMode.FitBorderless;
        ScaleActual.IsChecked = _scaleMode == PrintScaleMode.ActualSize;

        RangeAll.IsChecked = true;
    }

    private void SelectPaperRadio(string code)
    {
        RadioButton[] radios = [PaperA4, PaperA3, PaperA5, PaperB5, PaperB4, PaperLetter, PaperLegal, Paper16K];
        foreach (var r in radios)
        {
            if (string.Equals(r.Tag as string, code, StringComparison.OrdinalIgnoreCase))
            {
                r.IsChecked = true;
                return;
            }
        }
        PaperA4.IsChecked = true;
        _paperCode = "A4";
    }

    private void UpdateDuplexCapabilityHint()
    {
        string? printer = ComboPrinters.SelectedItem as string;
        if (string.IsNullOrWhiteSpace(printer))
        {
            DuplexHintText.Text = "未检测到可用打印机，请联系系统管理员或添加打印机。";
            return;
        }

        var cap = PdfPrintService.CheckDuplexCapability(printer);
        if (cap.SupportsAnyDuplex)
        {
            DuplexHintText.Text = "当前打印机硬件支持双面自动翻页，已同步至驱动打印票据。";
        }
        else if (_duplex != PrintDuplexMode.OneSided)
        {
            DuplexHintText.Text = "提示：该打印机驱动未声明自动双面能力，将尝试向驱动传递双面请求或由驱动接管。";
        }
        else
        {
            DuplexHintText.Text = "提示：当前所选打印机默认支持单面打印（如 Microsoft Print to PDF）。";
        }
    }

    private void UpdateTargetPagesAndSummary()
    {
        _resolvedPages = PrintLayoutEngine.ResolveTargetPages(
            _totalPdfPages, _currentDocPageIndex, _rangeMode, TxtCustomRange.Text, _parity);

        if (_previewSlotIndex >= _resolvedPages.Count)
            _previewSlotIndex = Math.Max(0, _resolvedPages.Count - 1);

        int count = _resolvedPages.Count;
        string orientLabel = _orientation == PrintOrientationMode.Landscape ? "横版" : "竖版";
        string duplexLabel = _duplex switch
        {
            PrintDuplexMode.TwoSidedLongEdge => "双面长边",
            PrintDuplexMode.TwoSidedShortEdge => "双面短边",
            _ => "单面"
        };
        var preset = PrintLayoutEngine.GetPreset(_paperCode);
        PrintSummaryText.Text = $"共 {count} 页 · {_copies} 份 · {preset.DisplayName} {orientLabel} · {duplexLabel}";

        BtnPrintSubmit.IsEnabled = count > 0 && ComboPrinters.SelectedItem != null;
        BtnPrevPreview.IsEnabled = _previewSlotIndex > 0;
        BtnNextPreview.IsEnabled = _previewSlotIndex + 1 < count;
        PreviewPageText.Text = count > 0
            ? $"预览第 {_previewSlotIndex + 1} / {count} 页（原第 {_resolvedPages[_previewSlotIndex] + 1} 页）"
            : "当前筛选条件下无匹配页面";
    }

    private async Task RefreshPreviewBitmapAndLayoutAsync()
    {
        if (_winrtDoc == null || _resolvedPages.Count == 0)
        {
            PreviewContentImage.Source = null;
            UpdateAdaptiveSheetGeometry(595.28, 841.89);
            return;
        }

        int pageIndex = _resolvedPages[_previewSlotIndex];
        int gen = Interlocked.Increment(ref _previewGeneration);

        if (!_pageSizes.TryGetValue(pageIndex, out var sz))
        {
            sz = await _winrtDoc.GetPageSizeAsync((uint)pageIndex);
            _pageSizes[pageIndex] = sz;
        }

        if (!_previewBitmapCache.TryGetValue(pageIndex, out var bmp))
        {
            byte[] png = await _winrtDoc.RenderPageToPngAsync((uint)pageIndex, targetMaxWidth: 1100);
            if (gen != _previewGeneration) return;
            bmp = DecodeBitmap(png);
            _previewBitmapCache[pageIndex] = bmp;
        }

        if (gen != _previewGeneration) return;
        PreviewContentImage.Source = bmp;
        UpdateAdaptiveSheetGeometry(sz.WidthPt, sz.HeightPt);
    }

    private void UpdateAdaptiveSheetGeometry(double srcWPt, double srcHPt)
    {
        var preset = PrintLayoutEngine.GetPreset(_paperCode);
        var placement = PrintLayoutEngine.CalculatePlacement(srcWPt, srcHPt, preset, _orientation, _scaleMode);

        PaperDimLabel.Text = $"{placement.SheetWidthMm:0.#} × {placement.SheetHeightMm:0.#} mm";
        string orientLabel = _orientation == PrintOrientationMode.Landscape ? "横版" : "竖版";
        PreviewMetaText.Text = $"{preset.DisplayName} {orientLabel} · {placement.SheetWidthMm:0.#} × {placement.SheetHeightMm:0.#} mm · 页面自适应 {Math.Round(placement.ScaleRatio * 100)}%";

        double availW = Math.Max(200, PreviewViewportGrid.ActualWidth - 28);
        double availH = Math.Max(220, PreviewViewportGrid.ActualHeight - 24);
        double sheetScale = Math.Min(availW / placement.SheetWidthDip, availH / placement.SheetHeightDip);
        if (double.IsNaN(sheetScale) || sheetScale <= 0) sheetScale = 0.45;

        double sheetW = placement.SheetWidthDip * sheetScale;
        double sheetH = placement.SheetHeightDip * sheetScale;

        PreviewSheetBorder.Width = sheetW;
        PreviewSheetBorder.Height = sheetH;

        if (_scaleMode == PrintScaleMode.FitWithMargin && placement.MarginDip > 0)
        {
            double m = placement.MarginDip * sheetScale;
            PreviewMarginGuide.Visibility = Visibility.Visible;
            Canvas.SetLeft(PreviewMarginGuide, m);
            Canvas.SetTop(PreviewMarginGuide, m);
            PreviewMarginGuide.Width = Math.Max(0, sheetW - m * 2);
            PreviewMarginGuide.Height = Math.Max(0, sheetH - m * 2);
        }
        else
        {
            PreviewMarginGuide.Visibility = Visibility.Collapsed;
        }

        Canvas.SetLeft(PreviewContentImage, placement.ContentX * sheetScale);
        Canvas.SetTop(PreviewContentImage, placement.ContentY * sheetScale);
        PreviewContentImage.Width = placement.ContentWidthDip * sheetScale;
        PreviewContentImage.Height = placement.ContentHeightDip * sheetScale;
    }

    private void RelayoutActivePageGeometry()
    {
        if (_resolvedPages.Count == 0)
        {
            UpdateAdaptiveSheetGeometry(595.28, 841.89);
            return;
        }
        int pageIndex = _resolvedPages[_previewSlotIndex];
        var sz = _pageSizes.TryGetValue(pageIndex, out var cached) ? cached : (595.28, 841.89);
        UpdateAdaptiveSheetGeometry(sz.Item1, sz.Item2);
    }

    private static BitmapImage DecodeBitmap(byte[] pngBytes)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = new MemoryStream(pngBytes);
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    // Event Handlers
    private void ComboPrinters_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        UpdateDuplexCapabilityHint();
        UpdateTargetPagesAndSummary();
    }

    private void BtnRefreshPrinters_Click(object sender, RoutedEventArgs e)
    {
        _suppressEvents = true;
        LoadPrinters();
        _suppressEvents = false;
        UpdateTargetPagesAndSummary();
    }

    private void PaperRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || sender is not RadioButton rb || rb.Tag is not string code) return;
        _paperCode = code;
        UpdateTargetPagesAndSummary();
        RelayoutActivePageGeometry();
    }

    private void ScaleRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || sender is not RadioButton rb || rb.Tag is not string tag) return;
        if (Enum.TryParse<PrintScaleMode>(tag, out var sm))
        {
            _scaleMode = sm;
            UpdateTargetPagesAndSummary();
            RelayoutActivePageGeometry();
        }
    }

    private void OrientationRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || sender is not RadioButton rb || rb.Tag is not string tag) return;
        if (Enum.TryParse<PrintOrientationMode>(tag, out var om))
        {
            _orientation = om;
            UpdateTargetPagesAndSummary();
            RelayoutActivePageGeometry();
        }
    }

    private void DuplexRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || sender is not RadioButton rb || rb.Tag is not string tag) return;
        if (Enum.TryParse<PrintDuplexMode>(tag, out var dm))
        {
            _duplex = dm;
            UpdateDuplexCapabilityHint();
            UpdateTargetPagesAndSummary();
        }
    }

    private async void RangeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || sender is not RadioButton rb || rb.Tag is not string tag) return;
        _rangeMode = tag;
        TxtCustomRange.Visibility = tag == "Custom" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "Custom" && string.IsNullOrWhiteSpace(TxtCustomRange.Text))
            TxtCustomRange.Text = _totalPdfPages > 1 ? $"1-{_totalPdfPages}" : "1";

        UpdateTargetPagesAndSummary();
        await RefreshPreviewBitmapAndLayoutAsync();
    }

    private async void TxtCustomRange_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents || _rangeMode != "Custom") return;
        UpdateTargetPagesAndSummary();
        await RefreshPreviewBitmapAndLayoutAsync();
    }

    private async void ComboParity_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || ComboParity.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        if (Enum.TryParse<PrintParityFilter>(tag, out var pf))
        {
            _parity = pf;
            UpdateTargetPagesAndSummary();
            await RefreshPreviewBitmapAndLayoutAsync();
        }
    }

    private void BtnCopiesMinus_Click(object sender, RoutedEventArgs e)
    {
        if (_copies > 1)
        {
            _copies--;
            CopiesText.Text = _copies.ToString();
            UpdateTargetPagesAndSummary();
        }
    }

    private void BtnCopiesPlus_Click(object sender, RoutedEventArgs e)
    {
        if (_copies < 99)
        {
            _copies++;
            CopiesText.Text = _copies.ToString();
            UpdateTargetPagesAndSummary();
        }
    }

    private async void BtnPrevPreview_Click(object sender, RoutedEventArgs e)
    {
        if (_previewSlotIndex > 0)
        {
            _previewSlotIndex--;
            UpdateTargetPagesAndSummary();
            await RefreshPreviewBitmapAndLayoutAsync();
        }
    }

    private async void BtnNextPreview_Click(object sender, RoutedEventArgs e)
    {
        if (_previewSlotIndex + 1 < _resolvedPages.Count)
        {
            _previewSlotIndex++;
            UpdateTargetPagesAndSummary();
            await RefreshPreviewBitmapAndLayoutAsync();
        }
    }

    private void PreviewViewportGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_suppressEvents)
            RelayoutActivePageGeometry();
    }

    private async void BtnPrintSubmit_Click(object sender, RoutedEventArgs e)
    {
        if (_resolvedPages.Count == 0)
            return;

        string printer = ComboPrinters.SelectedItem as string ?? string.Empty;
        var options = new PrintJobOptions
        {
            PrinterName = printer,
            PaperCode = _paperCode,
            Orientation = _orientation,
            Duplex = _duplex,
            ScaleMode = _scaleMode,
            Copies = _copies,
            RangeMode = _rangeMode,
            CustomRangeText = TxtCustomRange.Text,
            ParityFilter = _parity
        };

        BtnPrintSubmit.IsEnabled = false;
        BtnCancel.IsEnabled = false;
        BtnPrintSubmit.Content = "正在提交打印...";

        try
        {
            _settings.DefaultPrintPaper = _paperCode;
            _settings.DefaultPrintOrientation = _orientation.ToString();
            _settings.DefaultPrintDuplex = _duplex.ToString();
            _settings.DefaultPrintScaleMode = _scaleMode.ToString();
            _settings.Save();

            await PdfPrintService.ExecutePrintJobAsync(_pdfBytes, _documentName, options, _resolvedPages);
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"发送打印任务失败：{ex.Message}", "Rpdf 打印", MessageBoxButton.OK, MessageBoxImage.Error);
            BtnPrintSubmit.Content = "立即打印";
            BtnPrintSubmit.IsEnabled = true;
            BtnCancel.IsEnabled = true;
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
