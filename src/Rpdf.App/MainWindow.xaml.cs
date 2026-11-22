using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Rpdf.App.Services;
using Rpdf.App.Themes;
using Rpdf.Core.Model;
using Rpdf.Core.Office;
using Rpdf.Core.Pdf;
using Rpdf.Core.Rendering;
using Rpdf.Core.SystemIntegration;
using Rpdf.Core.Updating;

namespace Rpdf.App;

public sealed class ThumbnailItem
{
    public int PageIndex { get; init; }
    public string PageLabel { get; init; } = string.Empty;
    public BitmapSource? Thumbnail { get; init; }
    public Brush CardBackground { get; init; } = Brushes.Transparent;
    public Brush CardBorderBrush { get; init; } = Brushes.Transparent;
    public Thickness CardBorderThickness { get; init; } = new(1);
}

public sealed class RecentFileEntry
{
    public string DisplayName { get; init; } = string.Empty;
    public string FullPath { get; init; } = string.Empty;
}

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _toastTimer;
    private readonly ObservableCollection<ThumbnailItem> _thumbnails = [];

    private WinRtPdfDocument? _winrtDoc;
    private byte[]? _currentPdfBytes;
    private byte[]? _undoPdfBytes;
    private string? _currentFilePath;
    private EditableDocument? _editableCache;

    private int _currentPageIndex;
    private int _pageCount;
    private double _zoomScale = 1.15;
    private string _zoomMode = "FitWidth";
    private bool _readDirty;
    private bool _wordDirty;
    private bool _suppressUiEvents;
    private bool _isWordMode;
    private int _renderGeneration;
    private bool _isUpdating;

    public MainWindow(AppSettings settings, string? initialFile)
    {
        InitializeComponent();
        _settings = settings;
        _zoomMode = _settings.DefaultZoomMode;
        ThumbnailsItemsControl.ItemsSource = _thumbnails;

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.8) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBanner.Visibility = Visibility.Collapsed;
        };

        SourceInitialized += (_, _) =>
        {
            MatteThemeManager.ApplyWindowChromeRounding(this, _settings.ThemeMode == "Dark");
        };
        StateChanged += (_, _) =>
        {
            RootFrame.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            BtnMaxRestore.Content = WindowState == WindowState.Maximized ? "❐" : "□";
        };
        SizeChanged += async (_, _) =>
        {
            if (!_isWordMode && _winrtDoc != null && _zoomMode is "FitWidth" or "FitPage")
                await RenderCurrentPageAsync();
        };
        Closing += MainWindow_Closing;

        LoadSettingsIntoUi();
        RefreshWelcomeRecentList();

        Loaded += async (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(initialFile) && File.Exists(initialFile))
                await OpenPdfFileAsync(initialFile);

            if (_settings.AutoCheckUpdateOnStartup)
            {
                await Task.Delay(1200);
                if (IsLoaded)
                    await RunUpdateFlowAsync(manualTrigger: false);
            }
        };
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_readDirty || _wordDirty)
        {
            var res = MessageBox.Show("当前文档有尚未保存的修改，是否仍要退出？", "Rpdf", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }
        DisposeActivePdf();
    }

    private void DisposeActivePdf()
    {
        _winrtDoc?.Dispose();
        _winrtDoc = null;
    }

    private async Task OpenPdfFileAsync(string path)
    {
        try
        {
            SetBusy(true, "正在加载 PDF 文档...");
            byte[] bytes = await File.ReadAllBytesAsync(path);

            await LoadPdfBytesAsync(bytes, path, resetUndo: true);
            _settings.AddRecentFile(path);
            RefreshWelcomeRecentList();
            ShowToast($"已打开：{Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开 PDF 文档：{ex.Message}", "Rpdf", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task LoadPdfBytesAsync(byte[] bytes, string? filePath, bool resetUndo, int targetPageIndex = 0)
    {
        var newDoc = await WinRtPdfDocument.LoadAsync(bytes);

        DisposeActivePdf();
        _winrtDoc = newDoc;
        _currentPdfBytes = bytes;
        if (resetUndo) _undoPdfBytes = null;
        _currentFilePath = filePath;
        _editableCache = null;
        _pageCount = (int)newDoc.PageCount;
        _currentPageIndex = Math.Clamp(targetPageIndex, 0, Math.Max(0, _pageCount - 1));
        _readDirty = !resetUndo;
        _wordDirty = false;

        UpdateToolbarState();
        UpdateTitlePill();
        WelcomeOverlay.Visibility = Visibility.Collapsed;

        if (_isWordMode)
        {
            await EnterWordModeAsync();
        }
        else
        {
            ReadViewHost.Visibility = Visibility.Visible;
            WordEditHost.Visibility = Visibility.Collapsed;
            WordFormatBar.Visibility = Visibility.Collapsed;
            UpdateSidebarVisibility();
            await RenderCurrentPageAsync();
            _ = LoadThumbnailsAsync();
        }
    }

    private async Task RenderCurrentPageAsync()
    {
        if (_winrtDoc == null || _pageCount == 0) return;
        int gen = Interlocked.Increment(ref _renderGeneration);

        var (wPt, hPt) = await _winrtDoc.GetPageSizeAsync((uint)_currentPageIndex);
        double viewportW = Math.Max(320, ReadScrollViewer.ViewportWidth - 88);
        double viewportH = Math.Max(360, ReadScrollViewer.ViewportHeight - 120);

        if (_zoomMode == "FitWidth")
            _zoomScale = Math.Clamp(viewportW / (wPt * 96.0 / 72.0), 0.35, 3.2);
        else if (_zoomMode == "FitPage")
            _zoomScale = Math.Clamp(Math.Min(viewportW / (wPt * 96.0 / 72.0), viewportH / (hPt * 96.0 / 72.0)), 0.3, 3.2);

        double renderMult = _zoomScale * (96.0 / 72.0) * 1.25;
        byte[] png = await _winrtDoc.RenderPageToPngAsync((uint)_currentPageIndex, zoomScale: Math.Clamp(renderMult, 0.5, 4.0));
        if (gen != _renderGeneration) return;

        var bmp = DecodeBitmap(png);
        PageRenderImage.Source = bmp;
        PageRenderImage.Width = wPt * 96.0 / 72.0 * _zoomScale;
        PageRenderImage.Height = hPt * 96.0 / 72.0 * _zoomScale;

        PageJumpBox.Text = (_currentPageIndex + 1).ToString();
        TotalPagesText.Text = $"/ {_pageCount}";
        ZoomPercentText.Text = $"{Math.Round(_zoomScale * 100)}%";

        RefreshThumbnailSelectionHighlight();
    }

    private async Task LoadThumbnailsAsync()
    {
        var docSnapshot = _winrtDoc;
        if (docSnapshot == null) return;

        _thumbnails.Clear();
        for (int i = 0; i < (int)docSnapshot.PageCount; i++)
        {
            if (_winrtDoc != docSnapshot) return;
            try
            {
                byte[] thumbPng = await docSnapshot.RenderPageToPngAsync((uint)i, targetMaxWidth: 210);
                if (_winrtDoc != docSnapshot) return;
                var bmp = DecodeBitmap(thumbPng);
                bool selected = i == _currentPageIndex;
                _thumbnails.Add(new ThumbnailItem
                {
                    PageIndex = i,
                    PageLabel = $"第 {i + 1} 页",
                    Thumbnail = bmp,
                    CardBackground = (Brush)FindResource(selected ? "BgButton" : "BgCard"),
                    CardBorderBrush = (Brush)FindResource(selected ? "AccentPrimary" : "BorderMatte"),
                    CardBorderThickness = new Thickness(selected ? 1.8 : 1)
                });
            }
            catch
            {
                // Ignore individual thumbnail failure
            }
        }
    }

    private void RefreshThumbnailSelectionHighlight()
    {
        if (_thumbnails.Count == 0) return;
        for (int i = 0; i < _thumbnails.Count; i++)
        {
            var old = _thumbnails[i];
            bool selected = old.PageIndex == _currentPageIndex;
            _thumbnails[i] = new ThumbnailItem
            {
                PageIndex = old.PageIndex,
                PageLabel = old.PageLabel,
                Thumbnail = old.Thumbnail,
                CardBackground = (Brush)FindResource(selected ? "BgButton" : "BgCard"),
                CardBorderBrush = (Brush)FindResource(selected ? "AccentPrimary" : "BorderMatte"),
                CardBorderThickness = new Thickness(selected ? 1.8 : 1)
            };
        }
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

    private EditableDocument ExtractEditableDocument()
    {
        if (_currentPdfBytes == null)
            return new EditableDocument();

        var parser = PdfDocumentParser.Parse(_currentPdfBytes);
        var doc = PdfLayoutAnalyzer.Analyze(parser, new LayoutAnalysisOptions
        {
            MergeParagraphs = _settings.MergeParagraphsOnWordConvert,
            RecognizeTables = _settings.RecognizeTablesOnConvert
        });
        if (!string.IsNullOrWhiteSpace(_currentFilePath))
            doc.Title = Path.GetFileNameWithoutExtension(_currentFilePath);
        return doc;
    }

    private async Task EnterWordModeAsync()
    {
        if (_currentPdfBytes == null) return;
        _isWordMode = true;
        RadioWordMode.IsChecked = true;
        SidebarCol.Width = new GridLength(0);
        ReadViewHost.Visibility = Visibility.Collapsed;
        WordEditHost.Visibility = Visibility.Visible;
        WordFormatBar.Visibility = Visibility.Visible;

        try
        {
            SetBusy(true, "正在以自研引擎将 PDF 转为 Word 可编辑视图...");
            var editable = await Task.Run(() =>
            {
                var doc = ExtractEditableDocument();
                // Self-check round-trip through DocxEngine as part of Word conversion pipeline
                byte[] docx = DocxEngine.WriteDocxToBytes(doc);
                var normalized = DocxEngine.ReadDocx(docx);
                normalized.Title = doc.Title;
                normalized.Author = doc.Author;
                return normalized;
            });

            _editableCache = editable;
            Color paperColor = MatteThemeManager.GetPaperColor(_settings.PaperTint);
            _suppressUiEvents = true;
            WordEditor.Document = FlowDocumentMapper.ToFlowDocument(editable, paperColor, Color.FromRgb(0x2B, 0x2A, 0x28));
            _suppressUiEvents = false;
            _wordDirty = false;
            UpdateTitlePill();
            ShowToast("已进入 Word 编辑模式，可直接修改文字、表格与图片");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"转 Word 编辑视图失败：{ex.Message}", "Rpdf", MessageBoxButton.OK, MessageBoxImage.Error);
            ExitWordMode();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void ExitWordMode()
    {
        _isWordMode = false;
        RadioReadMode.IsChecked = true;
        WordEditHost.Visibility = Visibility.Collapsed;
        WordFormatBar.Visibility = Visibility.Collapsed;
        if (_winrtDoc != null)
        {
            ReadViewHost.Visibility = Visibility.Visible;
            UpdateSidebarVisibility();
            _ = RenderCurrentPageAsync();
            _ = LoadThumbnailsAsync();
        }
    }

    private async void RadioReadMode_Click(object sender, RoutedEventArgs e)
    {
        if (!_isWordMode) return;
        if (_wordDirty)
        {
            var r = MessageBox.Show("您在 Word 编辑区中有未保存的修改。是否先保存回 PDF？\n点击「是」将修改保存回 PDF；点击「否」放弃修改返回阅读视图。",
                "Rpdf", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (r == MessageBoxResult.Cancel)
            {
                RadioWordMode.IsChecked = true;
                return;
            }
            if (r == MessageBoxResult.Yes)
            {
                await SaveCurrentDocumentAsync(forceSaveAs: false);
            }
        }
        ExitWordMode();
    }

    private async void RadioWordMode_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPdfBytes == null)
        {
            RadioReadMode.IsChecked = true;
            ShowToast("请先打开一个 PDF 文档");
            return;
        }
        if (_isWordMode) return;
        await EnterWordModeAsync();
    }

    private async void BtnOpen_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "PDF 文档 (*.pdf)|*.pdf|所有文件 (*.*)|*.*",
            Title = "选择要打开的 PDF 文件"
        };
        if (dlg.ShowDialog(this) == true)
            await OpenPdfFileAsync(dlg.FileName);
    }

    private async void BtnOpenSample_Click(object sender, RoutedEventArgs e)
    {
        string? sample = FindSamplePdfPath();
        if (sample != null)
            await OpenPdfFileAsync(sample);
        else
            ShowToast("未找到演示文档，请点击「打开本地 PDF」选择文件");
    }

    private static string? FindSamplePdfPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 6 && dir != null; i++)
        {
            string candidate = Path.Combine(dir.FullName, "samples", "Rpdf功能演示文档.pdf");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        return null;
    }

    private async void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        await SaveCurrentDocumentAsync(forceSaveAs: false);
    }

    private async void BtnSaveAs_Click(object sender, RoutedEventArgs e)
    {
        await SaveCurrentDocumentAsync(forceSaveAs: true);
    }

    private async Task SaveCurrentDocumentAsync(bool forceSaveAs)
    {
        if (_currentPdfBytes == null) return;

        if (forceSaveAs || string.IsNullOrWhiteSpace(_currentFilePath))
        {
            var dlg = new SaveFileDialog
            {
                Title = "另存为",
                FileName = string.IsNullOrWhiteSpace(_currentFilePath)
                    ? "Rpdf文档"
                    : Path.GetFileNameWithoutExtension(_currentFilePath),
                Filter = "PDF 文档 (*.pdf)|*.pdf|Word 文档 (*.docx)|*.docx|Excel 表格 (*.xlsx)|*.xlsx"
            };
            if (dlg.ShowDialog(this) != true) return;

            string ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
            if (ext == ".docx")
            {
                await ExportWordToPathAsync(dlg.FileName);
                return;
            }
            if (ext == ".xlsx")
            {
                await ExportExcelToPathAsync(dlg.FileName);
                return;
            }

            await SavePdfToPathAsync(dlg.FileName);
            return;
        }

        if (!_isWordMode && !_readDirty)
        {
            ShowToast("当前 PDF 已是最新保存状态");
            return;
        }

        await SavePdfToPathAsync(_currentFilePath);
    }

    private async Task SavePdfToPathAsync(string targetPath)
    {
        try
        {
            SetBusy(true, _isWordMode ? "正在将 Word 修改重排并生成 PDF..." : "正在保存 PDF...");
            byte[] bytesToWrite;
            if (_isWordMode)
            {
                string title = Path.GetFileNameWithoutExtension(targetPath);
                var editedDoc = FlowDocumentMapper.FromFlowDocument(WordEditor.Document, title, "Rpdf");
                bytesToWrite = await Task.Run(() => PdfWriter.WriteToBytes(editedDoc));
            }
            else
            {
                bytesToWrite = _currentPdfBytes!;
            }

            await File.WriteAllBytesAsync(targetPath, bytesToWrite);
            if (_isWordMode)
            {
                var updatedWinRtDoc = await WinRtPdfDocument.LoadAsync(bytesToWrite);
                DisposeActivePdf();
                _winrtDoc = updatedWinRtDoc;
                _currentPdfBytes = bytesToWrite;
                _undoPdfBytes = null;
                _currentFilePath = targetPath;
                _editableCache = null;
                _pageCount = (int)updatedWinRtDoc.PageCount;
                _currentPageIndex = Math.Clamp(_currentPageIndex, 0, Math.Max(0, _pageCount - 1));
                _readDirty = false;
                _wordDirty = false;
                BtnUndoDelete.Visibility = Visibility.Collapsed;
                UpdateToolbarState();
                _ = LoadThumbnailsAsync();
            }
            else
            {
                _readDirty = false;
                _wordDirty = false;
                await LoadPdfBytesAsync(bytesToWrite, targetPath, resetUndo: true, targetPageIndex: _currentPageIndex);
                _readDirty = false;
            }
            UpdateTitlePill();
            _settings.AddRecentFile(targetPath);
            RefreshWelcomeRecentList();
            ShowToast(_isWordMode ? "已将 Word 修改保存回 PDF" : $"已保存：{Path.GetFileName(targetPath)}");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"保存失败：{ex.Message}", "Rpdf", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPdfBytes == null) return;
        DeletePopup.IsOpen = true;
    }

    private async void MenuDeleteCurrentPage_Click(object sender, RoutedEventArgs e)
    {
        DeletePopup.IsOpen = false;
        await DeletePageAtAsync(_currentPageIndex);
    }

    private async void ThumbDeletePage_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button btn && btn.Tag is int idx)
            await DeletePageAtAsync(idx);
    }

    private async Task DeletePageAtAsync(int pageIndex)
    {
        if (_currentPdfBytes == null) return;
        if (_pageCount <= 1)
        {
            ShowToast("文档只有 1 页，如需删除文件请点击「将此 PDF 移入回收站」");
            return;
        }

        try
        {
            SetBusy(true, $"正在删除第 {pageIndex + 1} 页...");
            byte[] prevBytes = _currentPdfBytes;
            byte[] mutated = await Task.Run(() => PdfPageMutator.DeleteAndRotatePages(prevBytes, new HashSet<int> { pageIndex }));

            _undoPdfBytes = prevBytes;
            int nextPage = Math.Clamp(pageIndex, 0, _pageCount - 2);
            await LoadPdfBytesAsync(mutated, _currentFilePath, resetUndo: false, targetPageIndex: nextPage);
            _readDirty = true;
            UpdateTitlePill();
            BtnUndoDelete.Visibility = Visibility.Visible;
            ShowToast($"已删除第 {pageIndex + 1} 页（点击「保存」可写回磁盘，或点「撤销删页」恢复）");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"删除页面失败：{ex.Message}", "Rpdf", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void BtnUndoDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_undoPdfBytes == null) return;
        byte[] restore = _undoPdfBytes;
        _undoPdfBytes = null;
        BtnUndoDelete.Visibility = Visibility.Collapsed;
        await LoadPdfBytesAsync(restore, _currentFilePath, resetUndo: true);
        _readDirty = false;
        UpdateTitlePill();
        ShowToast("已撤销删页并恢复原页面");
    }

    private void MenuMoveFileToRecycleBin_Click(object sender, RoutedEventArgs e)
    {
        DeletePopup.IsOpen = false;
        if (string.IsNullOrWhiteSpace(_currentFilePath) || !File.Exists(_currentFilePath))
        {
            ShowToast("当前文档尚未保存到磁盘，无法移入回收站");
            return;
        }

        string fileName = Path.GetFileName(_currentFilePath);
        var confirm = MessageBox.Show($"确定将「{fileName}」删除到 Windows 回收站吗？",
            "Rpdf 删除确认", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            string victimPath = _currentFilePath;
            DisposeActivePdf();
            _currentPdfBytes = null;
            _currentFilePath = null;
            _undoPdfBytes = null;
            _readDirty = false;
            _wordDirty = false;
            _isWordMode = false;

            RecycleBinHelper.MoveToRecycleBin(victimPath);

            RadioReadMode.IsChecked = true;
            ReadViewHost.Visibility = Visibility.Collapsed;
            WordEditHost.Visibility = Visibility.Collapsed;
            WordFormatBar.Visibility = Visibility.Collapsed;
            SidebarCol.Width = new GridLength(0);
            WelcomeOverlay.Visibility = Visibility.Visible;
            UpdateToolbarState();
            UpdateTitlePill();
            ShowToast($"已将 {fileName} 移入系统回收站");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"删除文件失败：{ex.Message}", "Rpdf", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void BtnToWord_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPdfBytes == null) return;
        var dlg = new SaveFileDialog
        {
            Title = "导出为 Word 文档",
            FileName = string.IsNullOrWhiteSpace(_currentFilePath) ? "导出文档.docx" : Path.GetFileNameWithoutExtension(_currentFilePath) + ".docx",
            Filter = "Word 文档 (*.docx)|*.docx"
        };
        if (dlg.ShowDialog(this) == true)
            await ExportWordToPathAsync(dlg.FileName);
    }

    private async Task ExportWordToPathAsync(string targetPath)
    {
        try
        {
            SetBusy(true, "正在用自研引擎生成 Word (.docx)...");
            EditableDocument doc = _isWordMode
                ? FlowDocumentMapper.FromFlowDocument(WordEditor.Document, Path.GetFileNameWithoutExtension(targetPath), "Rpdf")
                : await Task.Run(ExtractEditableDocument);

            await Task.Run(() => DocxEngine.WriteDocx(doc, targetPath));
            ShowToast($"已导出 Word：{Path.GetFileName(targetPath)}");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导出 Word 失败：{ex.Message}", "Rpdf", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void BtnToExcel_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPdfBytes == null) return;
        var dlg = new SaveFileDialog
        {
            Title = "导出为 Excel 表格",
            FileName = string.IsNullOrWhiteSpace(_currentFilePath) ? "导出数据表.xlsx" : Path.GetFileNameWithoutExtension(_currentFilePath) + ".xlsx",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx"
        };
        if (dlg.ShowDialog(this) == true)
            await ExportExcelToPathAsync(dlg.FileName);
    }

    private async Task ExportExcelToPathAsync(string targetPath)
    {
        try
        {
            SetBusy(true, "正在提取表格与文本并生成 Excel (.xlsx)...");
            EditableDocument doc = _isWordMode
                ? FlowDocumentMapper.FromFlowDocument(WordEditor.Document, Path.GetFileNameWithoutExtension(targetPath), "Rpdf")
                : await Task.Run(ExtractEditableDocument);

            var opts = new XlsxExportOptions
            {
                SmartDetectNumbers = _settings.SmartDetectNumbersOnExcel,
                IncludeFullTextSummarySheet = _settings.IncludeSummarySheetOnExcel
            };
            await Task.Run(() => XlsxEngine.WriteXlsx(doc, targetPath, opts));
            ShowToast($"已导出 Excel：{Path.GetFileName(targetPath)}");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导出 Excel 失败：{ex.Message}", "Rpdf", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void BtnPrint_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPdfBytes == null) return;
        try
        {
            SetBusy(true, "正在准备高分辨率打印页面...");
            byte[] printBytes = _isWordMode
                ? await Task.Run(() => PdfWriter.WriteToBytes(FlowDocumentMapper.FromFlowDocument(WordEditor.Document, DocTitleText.Text, "Rpdf")))
                : _currentPdfBytes;

            SetBusy(false);
            string name = string.IsNullOrWhiteSpace(_currentFilePath) ? "Rpdf 文档" : Path.GetFileName(_currentFilePath);
            bool printed = await PdfPrintService.PrintInteractiveAsync(this, printBytes, name, _currentPageIndex, _settings);
            if (printed) ShowToast("已发送打印任务到打印机");
        }
        catch (Exception ex)
        {
            SetBusy(false);
            MessageBox.Show($"打印失败：{ex.Message}", "Rpdf", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // Navigation & Zoom
    private async void ThumbnailCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is int idx && idx != _currentPageIndex)
        {
            _currentPageIndex = idx;
            await RenderCurrentPageAsync();
        }
    }

    private async void BtnPrevPage_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPageIndex > 0)
        {
            _currentPageIndex--;
            await RenderCurrentPageAsync();
        }
    }

    private async void BtnNextPage_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPageIndex + 1 < _pageCount)
        {
            _currentPageIndex++;
            await RenderCurrentPageAsync();
        }
    }

    private async void PageJumpBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && int.TryParse(PageJumpBox.Text.Trim(), out int p) && p >= 1 && p <= _pageCount)
        {
            _currentPageIndex = p - 1;
            await RenderCurrentPageAsync();
        }
    }

    private async void BtnZoomIn_Click(object sender, RoutedEventArgs e)
    {
        _zoomMode = "Custom";
        _zoomScale = Math.Min(3.5, _zoomScale + 0.15);
        await RenderCurrentPageAsync();
    }

    private async void BtnZoomOut_Click(object sender, RoutedEventArgs e)
    {
        _zoomMode = "Custom";
        _zoomScale = Math.Max(0.3, _zoomScale - 0.15);
        await RenderCurrentPageAsync();
    }

    private async void BtnFitWidth_Click(object sender, RoutedEventArgs e)
    {
        _zoomMode = "FitWidth";
        await RenderCurrentPageAsync();
    }

    private async void BtnFitPage_Click(object sender, RoutedEventArgs e)
    {
        _zoomMode = "FitPage";
        await RenderCurrentPageAsync();
    }

    private async void BtnRotatePage_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPdfBytes == null) return;
        try
        {
            SetBusy(true, "正在旋转当前页面...");
            byte[] prev = _currentPdfBytes;
            var parser = PdfDocumentParser.Parse(prev);
            int curRot = _currentPageIndex < parser.Pages.Count ? parser.Pages[_currentPageIndex].Rotate : 0;
            var overrides = new Dictionary<int, int> { [_currentPageIndex] = (curRot + 90) % 360 };
            byte[] rotated = await Task.Run(() => PdfPageMutator.DeleteAndRotatePages(prev, new HashSet<int>(), overrides));
            await LoadPdfBytesAsync(rotated, _currentFilePath, resetUndo: false, targetPageIndex: _currentPageIndex);
            _readDirty = true;
            UpdateTitlePill();
            ShowToast("当前页已顺时针旋转 90°");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"旋转页面失败：{ex.Message}", "Rpdf", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void ReadScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            _zoomMode = "Custom";
            _zoomScale = Math.Clamp(_zoomScale + (e.Delta > 0 ? 0.12 : -0.12), 0.3, 3.5);
            await RenderCurrentPageAsync();
        }
    }

    private void BtnToggleSidebar_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShowThumbnailsSidebar = !_settings.ShowThumbnailsSidebar;
        _settings.Save();
        UpdateSidebarVisibility();
    }

    private void UpdateSidebarVisibility()
    {
        SidebarCol.Width = (_settings.ShowThumbnailsSidebar && !_isWordMode && _winrtDoc != null)
            ? new GridLength(188)
            : new GridLength(0);
    }

    // Word Editor Formatting Actions
    private void WordEditor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _wordDirty = true;
        UpdateTitlePill();
    }

    private void WordEditor_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || WordEditor.Selection == null) return;
        _suppressUiEvents = true;
        try
        {
            var fw = WordEditor.Selection.GetPropertyValue(TextElement.FontWeightProperty);
            BtnBold.IsChecked = fw != DependencyProperty.UnsetValue && (FontWeight)fw >= FontWeights.Bold;

            var fs = WordEditor.Selection.GetPropertyValue(TextElement.FontStyleProperty);
            BtnItalic.IsChecked = fs != DependencyProperty.UnsetValue && (FontStyle)fs == FontStyles.Italic;

            var td = WordEditor.Selection.GetPropertyValue(Inline.TextDecorationsProperty);
            BtnUnderline.IsChecked = td != DependencyProperty.UnsetValue && td is TextDecorationCollection tdc && tdc.Count > 0;
        }
        catch { }
        finally { _suppressUiEvents = false; }
    }

    private void ComboFontFamily_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || WordEditor == null || ComboFontFamily.SelectedItem is not ComboBoxItem item) return;
        string name = item.Content?.ToString() ?? "等线";
        WordEditor.Selection.ApplyPropertyValue(TextElement.FontFamilyProperty, new FontFamily(name));
        WordEditor.Focus();
    }

    private void ComboFontSize_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || WordEditor == null || ComboFontSize.SelectedItem is not ComboBoxItem item) return;
        if (double.TryParse(item.Content?.ToString(), out double pt))
        {
            WordEditor.Selection.ApplyPropertyValue(TextElement.FontSizeProperty, FlowDocumentMapper.PtToDip(pt));
            WordEditor.Focus();
        }
    }

    private void BtnBold_Click(object sender, RoutedEventArgs e)
    {
        var cur = WordEditor.Selection.GetPropertyValue(TextElement.FontWeightProperty);
        bool isBold = cur != DependencyProperty.UnsetValue && (FontWeight)cur >= FontWeights.Bold;
        WordEditor.Selection.ApplyPropertyValue(TextElement.FontWeightProperty, isBold ? FontWeights.Normal : FontWeights.Bold);
        WordEditor.Focus();
    }

    private void BtnItalic_Click(object sender, RoutedEventArgs e)
    {
        var cur = WordEditor.Selection.GetPropertyValue(TextElement.FontStyleProperty);
        bool isItalic = cur != DependencyProperty.UnsetValue && (FontStyle)cur == FontStyles.Italic;
        WordEditor.Selection.ApplyPropertyValue(TextElement.FontStyleProperty, isItalic ? FontStyles.Normal : FontStyles.Italic);
        WordEditor.Focus();
    }

    private void BtnUnderline_Click(object sender, RoutedEventArgs e)
    {
        var cur = WordEditor.Selection.GetPropertyValue(Inline.TextDecorationsProperty);
        bool hasU = cur != DependencyProperty.UnsetValue && cur is TextDecorationCollection tdc && tdc.Count > 0;
        WordEditor.Selection.ApplyPropertyValue(Inline.TextDecorationsProperty, hasU ? new TextDecorationCollection() : TextDecorations.Underline);
        WordEditor.Focus();
    }

    private void BtnColorInk_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string hex)
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            WordEditor.Selection.ApplyPropertyValue(TextElement.ForegroundProperty, new SolidColorBrush(color));
            WordEditor.Focus();
        }
    }

    private void BtnAlignLeft_Click(object sender, RoutedEventArgs e) => ApplyParagraphAlign(TextAlignment.Left);
    private void BtnAlignCenter_Click(object sender, RoutedEventArgs e) => ApplyParagraphAlign(TextAlignment.Center);
    private void BtnAlignRight_Click(object sender, RoutedEventArgs e) => ApplyParagraphAlign(TextAlignment.Right);

    private void ApplyParagraphAlign(TextAlignment align)
    {
        if (WordEditor.Selection.Start.Paragraph is Paragraph p)
            p.TextAlignment = align;
        WordEditor.Focus();
    }

    private void BtnInsertTable_Click(object sender, RoutedEventArgs e)
    {
        var tbl = new Table
        {
            CellSpacing = 0,
            Margin = new Thickness(0, 8, 0, 10),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xCC, 0xC6, 0xBC)),
            BorderThickness = new Thickness(0.8)
        };
        for (int c = 0; c < 3; c++) tbl.Columns.Add(new TableColumn { Width = new GridLength(210) });

        var rg = new TableRowGroup();
        for (int r = 0; r < 3; r++)
        {
            var row = new TableRow { Tag = r == 0 ? "HEADER" : null };
            for (int c = 0; c < 3; c++)
            {
                var cell = new TableCell(new Paragraph(new Run(r == 0 ? $"表头 {c + 1}" : "单元格")))
                {
                    Padding = new Thickness(8, 5, 8, 5),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(0xD2, 0xCC, 0xC2)),
                    BorderThickness = new Thickness(0.6),
                    Background = r == 0 ? new SolidColorBrush(Color.FromRgb(0xEA, 0xE6, 0xDF)) : Brushes.Transparent
                };
                row.Cells.Add(cell);
            }
            rg.Rows.Add(row);
        }
        tbl.RowGroups.Add(rg);

        var anchor = WordEditor.CaretPosition.Paragraph;
        if (anchor != null && WordEditor.Document.Blocks.Contains(anchor))
            WordEditor.Document.Blocks.InsertAfter(anchor, tbl);
        else
            WordEditor.Document.Blocks.Add(tbl);

        _wordDirty = true;
        UpdateTitlePill();
    }

    private Table? FindCaretTable()
    {
        DependencyObject? cur = WordEditor.CaretPosition.Parent;
        while (cur != null)
        {
            if (cur is Table t) return t;
            cur = LogicalTreeHelper.GetParent(cur);
        }
        return null;
    }

    private void BtnAddTableRow_Click(object sender, RoutedEventArgs e)
    {
        var tbl = FindCaretTable();
        if (tbl == null || tbl.RowGroups.Count == 0)
        {
            ShowToast("请先将光标置于一个表格内部");
            return;
        }
        int cols = Math.Max(1, tbl.Columns.Count);
        var row = new TableRow();
        for (int c = 0; c < cols; c++)
        {
            row.Cells.Add(new TableCell(new Paragraph(new Run(" ")))
            {
                Padding = new Thickness(8, 5, 8, 5),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xD2, 0xCC, 0xC2)),
                BorderThickness = new Thickness(0.6)
            });
        }
        tbl.RowGroups[0].Rows.Add(row);
        _wordDirty = true;
        UpdateTitlePill();
    }

    private void BtnDelTableRow_Click(object sender, RoutedEventArgs e)
    {
        var tbl = FindCaretTable();
        if (tbl == null || tbl.RowGroups.Count == 0)
        {
            ShowToast("请先将光标置于一个表格内部");
            return;
        }
        var rows = tbl.RowGroups[0].Rows;
        if (rows.Count > 1)
        {
            rows.RemoveAt(rows.Count - 1);
            _wordDirty = true;
            UpdateTitlePill();
        }
        else
        {
            ShowToast("表格至少保留 1 行");
        }
    }

    private void BtnInsertImage_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "图片文件 (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg",
            Title = "选择要插入的图片"
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            byte[] imgBytes = File.ReadAllBytes(dlg.FileName);
            var bmp = DecodeBitmap(imgBytes);
            double w = Math.Min(500, bmp.PixelWidth);
            double h = w * bmp.PixelHeight / Math.Max(1, bmp.PixelWidth);
            var img = new Image
            {
                Source = bmp,
                Width = w,
                Height = h,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var container = new BlockUIContainer(img) { Margin = new Thickness(0, 6, 0, 8) };
            var anchor = WordEditor.CaretPosition.Paragraph;
            if (anchor != null && WordEditor.Document.Blocks.Contains(anchor))
                WordEditor.Document.Blocks.InsertAfter(anchor, container);
            else
                WordEditor.Document.Blocks.Add(container);

            _wordDirty = true;
            UpdateTitlePill();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"插入图片失败：{ex.Message}", "Rpdf", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void BtnReloadWordFromPdf_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPdfBytes == null) return;
        await EnterWordModeAsync();
    }

    // Settings Panel
    private void LoadSettingsIntoUi()
    {
        _suppressUiEvents = true;
        ChkMergeParagraphs.IsChecked = _settings.MergeParagraphsOnWordConvert;
        ChkRecognizeTables.IsChecked = _settings.RecognizeTablesOnConvert;
        ChkSmartNumbers.IsChecked = _settings.SmartDetectNumbersOnExcel;
        ChkExcelSummary.IsChecked = _settings.IncludeSummarySheetOnExcel;
        ChkAutoUpdateStartup.IsChecked = _settings.AutoCheckUpdateOnStartup;
        AboutVersionText.Text = $"v{GetAppVersion()}";
        string repoSlug = GitHubSelfUpdater.NormalizeRepoSlug(_settings.GitHubUpdateRepo);
        BtnGitHubRepoLink.Content = $"github.com/{repoSlug} ↗";

        foreach (ComboBoxItem item in ComboDefaultZoom.Items)
        {
            if (item.Tag as string == _settings.DefaultZoomMode)
            {
                ComboDefaultZoom.SelectedItem = item;
                break;
            }
        }
        _suppressUiEvents = false;
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        RefreshDefaultAssocStatus();
        SettingsOverlay.Visibility = Visibility.Visible;
    }

    private void BtnCloseSettings_Click(object sender, RoutedEventArgs e) => SettingsOverlay.Visibility = Visibility.Collapsed;
    private void SettingsBackdrop_Click(object sender, MouseButtonEventArgs e) => SettingsOverlay.Visibility = Visibility.Collapsed;

    private void BtnThemeLight_Click(object sender, RoutedEventArgs e) => SwitchTheme("Light");
    private void BtnThemeDark_Click(object sender, RoutedEventArgs e) => SwitchTheme("Dark");

    private void SwitchTheme(string mode)
    {
        _settings.ThemeMode = mode;
        _settings.Save();
        MatteThemeManager.ApplyTheme(_settings.ThemeMode, _settings.PaperTint);
        MatteThemeManager.ApplyWindowChromeRounding(this, mode == "Dark");
        RefreshThumbnailSelectionHighlight();
    }

    private void BtnPaperTint_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string tint)
        {
            _settings.PaperTint = tint;
            _settings.Save();
            MatteThemeManager.ApplyTheme(_settings.ThemeMode, _settings.PaperTint);
            if (_isWordMode && WordEditor.Document != null)
                WordEditor.Document.Background = new SolidColorBrush(MatteThemeManager.GetPaperColor(tint));
            ShowToast("已更新护眼纸张底色");
        }
    }

    private void ComboDefaultZoom_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || ComboDefaultZoom.SelectedItem is not ComboBoxItem item) return;
        if (item.Tag is string mode)
        {
            _settings.DefaultZoomMode = mode;
            _settings.Save();
        }
    }

    private void SettingCheckbox_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.MergeParagraphsOnWordConvert = ChkMergeParagraphs.IsChecked == true;
        _settings.RecognizeTablesOnConvert = ChkRecognizeTables.IsChecked == true;
        _settings.SmartDetectNumbersOnExcel = ChkSmartNumbers.IsChecked == true;
        _settings.IncludeSummarySheetOnExcel = ChkExcelSummary.IsChecked == true;
        _settings.Save();
    }

    private void RefreshDefaultAssocStatus()
    {
        bool isDefault = WindowsShellRegistrar.IsRpdfRegisteredDefaultForPdf();
        DefaultAssocStatusText.Text = isDefault
            ? "状态：已将 Rpdf 设为系统默认 .pdf 打开方式。"
            : "状态：尚未在系统中接管默认 .pdf 打开方式，点击下方按钮可一键注册并打开系统关联确认。";
    }

    private void BtnSetDefaultPdf_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                WindowsShellRegistrar.RegisterFileAssociation(exePath, forceSetProgIdValue: true, alsoWriteMachineIfAdmin: false);
                WindowsShellRegistrar.TryLaunchSystemDefaultAppsPrompt();
                RefreshDefaultAssocStatus();
                ShowToast("已注册 Rpdf PDF 文件关联");
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"注册默认 PDF 打开方式失败：{ex.Message}", "Rpdf", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // About Panel & GitHub Auto-Update
    private static string GetAppVersion()
    {
        var v = Assembly.GetExecutingAssembly().GetName().Version;
        return v == null ? "1.0.0" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
    }

    private void BtnAbout_Click(object sender, RoutedEventArgs e)
    {
        SettingsOverlay.Visibility = Visibility.Collapsed;
        AboutOverlay.Visibility = Visibility.Visible;
    }

    private void BtnCloseAbout_Click(object sender, RoutedEventArgs e) => AboutOverlay.Visibility = Visibility.Collapsed;
    private void AboutBackdrop_Click(object sender, MouseButtonEventArgs e) => AboutOverlay.Visibility = Visibility.Collapsed;

    private void BtnCopyWeChat_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText("e_page");
            ShowToast("已复制作者微信号：e_page");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"复制到剪贴板失败：{ex.Message}", "Rpdf", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnOpenWebsite_Click(object sender, RoutedEventArgs e)
    {
        OpenExternalUrl("https://epage.cc");
    }

    private void BtnOpenGitHubRepo_Click(object sender, RoutedEventArgs e)
    {
        string slug = GitHubSelfUpdater.NormalizeRepoSlug(_settings.GitHubUpdateRepo);
        OpenExternalUrl($"https://github.com/{slug}");
    }

    private static void OpenExternalUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开网址 {url}：{ex.Message}", "Rpdf", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ChkAutoUpdateStartup_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.AutoCheckUpdateOnStartup = ChkAutoUpdateStartup.IsChecked == true;
        _settings.Save();
    }

    private async void BtnCheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        await RunUpdateFlowAsync(manualTrigger: true);
    }

    private async Task RunUpdateFlowAsync(bool manualTrigger)
    {
        if (_isUpdating) return;
        _isUpdating = true;

        string currentVer = GetAppVersion();
        string slug = GitHubSelfUpdater.NormalizeRepoSlug(_settings.GitHubUpdateRepo);
        string repoWebUrl = $"https://github.com/{slug}";

        try
        {
            BtnCheckUpdate.IsEnabled = false;
            AboutUpdateProgressBar.Visibility = Visibility.Collapsed;
            if (manualTrigger)
                AboutUpdateStatusText.Text = $"正在直连 GitHub ({slug}) 检测最新版本...";

            var check = await GitHubSelfUpdater.CheckLatestReleaseAsync(slug, currentVer);

            if (check.Status == UpdateCheckStatus.NetworkUnreachable)
            {
                AboutUpdateStatusText.Text = $"更新网址无法连接 ({check.CheckedUrl})";
                if (manualTrigger)
                {
                    MessageBox.Show(
                        $"更新网址无法打开（{check.CheckedUrl}）。\n\n可能由于当前网络环境（如大陆网络访问限制）无法连接 GitHub 更新服务器，请检查网络后重试，或访问官网 epage.cc 获取最新版本。",
                        "Rpdf 在线更新",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
                return;
            }

            if (check.Status == UpdateCheckStatus.UpToDate)
            {
                AboutUpdateStatusText.Text = $"当前已是最新版本 (v{currentVer})";
                if (manualTrigger)
                    ShowToast($"当前已是最新版本 (v{currentVer})");
                return;
            }

            // New version detected -> open About panel and automatically download installer
            SettingsOverlay.Visibility = Visibility.Collapsed;
            AboutOverlay.Visibility = Visibility.Visible;
            AboutUpdateProgressBar.Value = 0;
            AboutUpdateProgressBar.IsIndeterminate = check.AssetSizeBytes <= 0;
            AboutUpdateProgressBar.Visibility = Visibility.Visible;
            AboutUpdateStatusText.Text = $"发现新版本 v{check.LatestVersion}，正在自动下载安装包...";

            var progress = new Progress<(long Downloaded, long? Total)>(p =>
            {
                long total = p.Total ?? check.AssetSizeBytes;
                if (total > 0)
                {
                    AboutUpdateProgressBar.IsIndeterminate = false;
                    double pct = Math.Clamp(p.Downloaded * 100.0 / total, 0, 100);
                    AboutUpdateProgressBar.Value = pct;
                    AboutUpdateStatusText.Text = $"正在下载 v{check.LatestVersion} 安装包：{p.Downloaded / 1024.0 / 1024.0:0.00} / {total / 1024.0 / 1024.0:0.00} MB ({pct:0}%)";
                }
                else
                {
                    AboutUpdateProgressBar.IsIndeterminate = true;
                    AboutUpdateStatusText.Text = $"正在下载 v{check.LatestVersion} 安装包：{p.Downloaded / 1024.0:0} KB...";
                }
            });

            string installerPath;
            try
            {
                installerPath = await GitHubSelfUpdater.DownloadInstallerAsync(
                    check.DownloadUrl!,
                    check.LatestVersion ?? "latest",
                    progress);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
            {
                AboutUpdateProgressBar.Visibility = Visibility.Collapsed;
                AboutUpdateStatusText.Text = "更新安装包下载失败，更新网址无法连接。";
                MessageBox.Show(
                    $"更新网址无法打开或下载中断（{repoWebUrl}）。\n\n可能由于当前网络环境（如大陆网络访问限制）无法下载更新包，请稍后重试或访问官网 epage.cc。\n\n详细信息：{ex.Message}",
                    "Rpdf 在线更新",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            AboutUpdateProgressBar.Value = 100;
            AboutUpdateStatusText.Text = $"v{check.LatestVersion} 下载完成，正在启动自动升级安装...";

            if (_readDirty || _wordDirty)
            {
                var saveChoice = MessageBox.Show(
                    $"新版本 v{check.LatestVersion} 已下载就绪，即将退出当前窗口并自动升级。\n\n检测到您当前文档有未保存修改，是否先保存后再升级？",
                    "Rpdf 在线升级",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question);
                if (saveChoice == MessageBoxResult.Cancel)
                {
                    AboutUpdateStatusText.Text = $"v{check.LatestVersion} 已就绪（已暂缓安装）";
                    return;
                }
                if (saveChoice == MessageBoxResult.Yes)
                    await SaveCurrentDocumentAsync(forceSaveAs: false);
            }

            int pid = Environment.ProcessId;
            Process.Start(new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = $"/silent /wait-pid {pid} /relaunch",
                UseShellExecute = true
            });

            _readDirty = false;
            _wordDirty = false;
            Application.Current.Shutdown();
        }
        finally
        {
            _isUpdating = false;
            BtnCheckUpdate.IsEnabled = true;
        }
    }

    // Drag & Drop + Keyboard Shortcuts + Window Chrome
    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files?.Any(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) == true)
            {
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
                return;
            }
        }
        e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            string? pdf = files.FirstOrDefault(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(pdf))
                await OpenPdfFileAsync(pdf);
        }
    }

    private async void RecentFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string path && File.Exists(path))
            await OpenPdfFileAsync(path);
        else
            ShowToast("该最近文件已移动或被删除");
    }

    private void RefreshWelcomeRecentList()
    {
        var valid = _settings.RecentFiles
            .Where(File.Exists)
            .Select(p => new RecentFileEntry { DisplayName = $"{Path.GetFileName(p)}  —  {Path.GetDirectoryName(p)}", FullPath = p })
            .ToList();
        RecentFilesList.ItemsSource = valid;
        RecentHeader.Visibility = valid.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        BtnOpenSample.Visibility = FindSamplePdfPath() != null ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (e.Key == Key.O) { e.Handled = true; BtnOpen_Click(this, new RoutedEventArgs()); }
            else if (e.Key == Key.S && (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
            {
                e.Handled = true;
                await SaveCurrentDocumentAsync(forceSaveAs: true);
            }
            else if (e.Key == Key.S)
            {
                e.Handled = true;
                await SaveCurrentDocumentAsync(forceSaveAs: false);
            }
            else if (e.Key == Key.P)
            {
                e.Handled = true;
                BtnPrint_Click(this, new RoutedEventArgs());
            }
        }
        else if (!_isWordMode && _winrtDoc != null)
        {
            if (e.Key == Key.PageDown || (e.Key == Key.Right && FocusManager.GetFocusedElement(this) is not TextBox))
            {
                if (_currentPageIndex + 1 < _pageCount) { _currentPageIndex++; await RenderCurrentPageAsync(); }
            }
            else if (e.Key == Key.PageUp || (e.Key == Key.Left && FocusManager.GetFocusedElement(this) is not TextBox))
            {
                if (_currentPageIndex > 0) { _currentPageIndex--; await RenderCurrentPageAsync(); }
            }
        }
    }

    private void UpdateToolbarState()
    {
        bool hasDoc = _currentPdfBytes != null;
        BtnSave.IsEnabled = hasDoc;
        BtnSaveAs.IsEnabled = hasDoc;
        BtnDelete.IsEnabled = hasDoc;
        BtnToWord.IsEnabled = hasDoc;
        BtnToExcel.IsEnabled = hasDoc;
        BtnPrint.IsEnabled = hasDoc;
    }

    private void UpdateTitlePill()
    {
        if (_currentPdfBytes == null)
        {
            DocTitleText.Text = "未打开文档";
            return;
        }
        string name = string.IsNullOrWhiteSpace(_currentFilePath) ? "新建文档.pdf" : Path.GetFileName(_currentFilePath);
        bool dirty = _isWordMode ? _wordDirty : _readDirty;
        DocTitleText.Text = dirty ? $"{name} · 未保存" : name;
    }

    private void SetBusy(bool busy, string message = "")
    {
        BusyText.Text = message;
        BusyOverlay.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowToast(string msg)
    {
        ToastText.Text = msg;
        ToastBanner.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void BtnMin_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void BtnMax_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
