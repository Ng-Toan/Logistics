using System.IO;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Views.Reports;

namespace Logistics.Admin.Wpf.Tests.Reports;

public sealed class ReportPreviewWindowTests
{
    [Fact]
    public void Close_DisposesWebViewAndDeletesTempDirectory() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "LogisticsReportPreview", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var pdfPath = Path.Combine(tempDir, "report.pdf");
        await File.WriteAllBytesAsync(pdfPath, "%PDF-1.4\n%%EOF\n"u8.ToArray());

        var window = new ReportPreviewWindow(pdfPath, tempDir, "Test Preview", initializeWebView: false);
        window.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        window.Close();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        Assert.True(window.IsClosedState);
        Assert.True(window.IsWebViewDisposed);
        Assert.False(Directory.Exists(tempDir));
    });

    [Fact]
    public void TrySavePdfTo_CopiesSuccessfullyAndReportsErrorsCleanly() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "LogisticsReportPreview", Guid.NewGuid().ToString("N"));
        var targetDir = Path.Combine(Path.GetTempPath(), "LogisticsReportSaveTest", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var pdfPath = Path.Combine(tempDir, "report.pdf");
        var expected = "%PDF-1.4\ncontent\n%%EOF\n"u8.ToArray();
        await File.WriteAllBytesAsync(pdfPath, expected);

        var window = new ReportPreviewWindow(pdfPath, tempDir, "Save Test", initializeWebView: false);
        try
        {
            var destination = Path.Combine(targetDir, "saved.pdf");
            var ok = window.TrySavePdfTo(destination, out var error);
            Assert.True(ok);
            Assert.Null(error);
            Assert.Equal(expected, await File.ReadAllBytesAsync(destination));

            // Passing a directory path or invalid path must return false with an error message.
            var badOk = window.TrySavePdfTo(targetDir, out var badError);
            Assert.False(badOk);
            Assert.False(string.IsNullOrWhiteSpace(badError));
        }
        finally
        {
            window.Close();
            if (Directory.Exists(targetDir))
            {
                Directory.Delete(targetDir, recursive: true);
            }
        }
    });
}
