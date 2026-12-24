using System.IO;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Logistics.Admin.Wpf.Views.Reports;

public partial class ReportPreviewWindow : Window
{
    private readonly string _pdfPath;
    private readonly string _tempDirectory;
    private readonly bool _initializeWebView;
    private readonly CancellationTokenSource _initCts = new();
    private bool _isClosed;
    private bool _handlersAttached;

    public bool IsClosedState => _isClosed;

    public bool IsWebViewDisposed { get; private set; }

    public ReportPreviewWindow(
        string pdfPath,
        string tempDirectory,
        string title,
        Window? owner = null,
        bool initializeWebView = true)
    {
        InitializeComponent();
        _pdfPath = pdfPath ?? throw new ArgumentNullException(nameof(pdfPath));
        _tempDirectory = tempDirectory ?? throw new ArgumentNullException(nameof(tempDirectory));
        _initializeWebView = initializeWebView;

        Title = title;
        PreviewTitleText.Text = title;

        if (owner is not null)
        {
            Owner = owner;
        }

        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_initializeWebView || _isClosed)
        {
            return;
        }

        try
        {
            PreviewWebView.ApplyTemplate();
        }
        catch (Exception ex)
        {
            ShowFallback($"Không tạo được khung hiển thị WebView2: {ex.Message}");
            return;
        }

        try
        {
            var userDataDir = Path.Combine(_tempDirectory, "wv2-profile");
            Directory.CreateDirectory(userDataDir);

            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: userDataDir);
            if (_isClosed || _initCts.IsCancellationRequested)
            {
                return;
            }

            await PreviewWebView.EnsureCoreWebView2Async(env);
            if (_isClosed || _initCts.IsCancellationRequested || PreviewWebView.CoreWebView2 is null)
            {
                return;
            }

            PreviewWebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
            PreviewWebView.CoreWebView2.Settings.AreDevToolsEnabled = false;
            PreviewWebView.CoreWebView2.NavigationCompleted += OnNavigationCompleted;
            _handlersAttached = true;

            PreviewStatusText.Text = "Đang tải tệp PDF...";
            var pdfUri = new Uri(Path.GetFullPath(_pdfPath)).AbsoluteUri;
            PreviewWebView.CoreWebView2.Navigate(pdfUri);
        }
        catch (OperationCanceledException)
        {
            // Window closed during initialization.
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                ShowFallback($"WebView2 Runtime chưa sẵn sàng hoặc gặp lỗi: {ex.Message}");
            }
        }
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_isClosed)
        {
            return;
        }

        if (e.IsSuccess)
        {
            PreviewStatusText.Text = "Sẵn sàng xem và in.";
            PrintButton.IsEnabled = true;
        }
        else
        {
            ShowFallback($"Không thể hiển thị tài liệu PDF (mã lỗi: {e.WebErrorStatus}).");
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        Loaded -= OnLoaded;
        Closed -= OnClosed;

        try
        {
            _initCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        DetachAndDisposeWebView();
        _initCts.Dispose();
        CleanupTempDirectoryBestEffort(_tempDirectory);
    }

    private void DetachAndDisposeWebView()
    {
        try
        {
            if (_handlersAttached && PreviewWebView.CoreWebView2 is not null)
            {
                PreviewWebView.CoreWebView2.NavigationCompleted -= OnNavigationCompleted;
            }
        }
        catch
        {
            // Control may already be tearing down.
        }
        finally
        {
            _handlersAttached = false;
        }

        try
        {
            PreviewWebView.Dispose();
        }
        catch
        {
            // Best-effort teardown when WebView2 failed to initialize.
        }
        finally
        {
            IsWebViewDisposed = true;
        }
    }

    private void ShowFallback(string message)
    {
        PreviewStatusText.Text = "Không thể xem trước nội bộ — bạn vẫn có thể Lưu PDF.";
        FallbackMessageText.Text = message;
        FallbackPanel.Visibility = Visibility.Visible;
        PrintButton.IsEnabled = false;
    }

    private void Print_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || PreviewWebView.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            PreviewWebView.CoreWebView2.ShowPrintUI();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Không mở được hộp thoại in: {ex.Message}",
                "Báo cáo & Thống kê",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void SavePdf_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Lưu báo cáo PDF",
            Filter = "PDF Document (*.pdf)|*.pdf",
            DefaultExt = ".pdf",
            FileName = "logistics-report.pdf"
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        if (TrySavePdfTo(dialog.FileName, out var error))
        {
            PreviewStatusText.Text = $"Đã lưu PDF tới {dialog.FileName}";
        }
        else
        {
            MessageBox.Show(
                error ?? "Không thể lưu tệp PDF.",
                "Lỗi lưu PDF",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    internal bool TrySavePdfTo(string destinationPath, out string? errorMessage)
    {
        errorMessage = null;
        try
        {
            if (!File.Exists(_pdfPath))
            {
                errorMessage = "Tệp PDF tạm không còn tồn tại.";
                return false;
            }

            var fullPath = Path.GetFullPath(destinationPath);
            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.Copy(_pdfPath, fullPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"Không thể lưu tệp PDF: {ex.Message}";
            return false;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    internal static void CleanupTempDirectoryBestEffort(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
                return;
            }
            catch (IOException)
            {
                Thread.Sleep(50);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(50);
            }
            catch
            {
                return;
            }
        }
    }
}
