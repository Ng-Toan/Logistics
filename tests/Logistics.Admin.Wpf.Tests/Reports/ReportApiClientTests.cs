using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Reports;

namespace Logistics.Admin.Wpf.Tests.Reports;

public sealed class ReportApiClientTests
{
    private sealed class StubSession(string? token) : IAuthenticationSession
    {
        public long? AccountId => 1;
        public string? Username => "admin";
        public string? Role => "Admin";
        public string? AccessToken => token;
        public DateTimeOffset? AccessTokenExpiresAt => DateTimeOffset.UtcNow.AddMinutes(30);
        public string? RefreshToken => null;
        public DateTimeOffset? RefreshTokenExpiresAt => null;
        public bool IsAuthenticated => !string.IsNullOrWhiteSpace(token);
        public void Set(LoginResponse response) { }
        public void Update(CurrentUserResponse user) { }
        public void Clear() { }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    [Fact]
    public async Task DownloadExportToFileAsync_ReportsTwoPhaseProgressAndHandlesUnknownContentLength()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "logistics-rpt-client-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var destination = Path.Combine(tempDir, "report.csv");
        var payload = Encoding.UTF8.GetBytes("Section,Key\r\nKPI,REV\r\n");
        var reports = new List<ReportExportProgress>();

        try
        {
            var handler = new StubHandler((request, _) =>
            {
                Assert.Contains("format=CSV", request.RequestUri!.Query, StringComparison.Ordinal);
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                var content = new StreamContent(new MemoryStream(payload));
                content.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
                content.Headers.ContentLength = null; // Unknown Content-Length
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            });

            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000/") };
            var client = new ReportApiClient(http, new StubSession("jwt-token"));
            var progress = new SyncProgress(reports.Add);

            await client.DownloadExportToFileAsync(
                new ReportQuery(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31)),
                "CSV",
                destination,
                progress);

            Assert.True(File.Exists(destination));
            Assert.Equal(payload, await File.ReadAllBytesAsync(destination));
            Assert.Empty(Directory.GetFiles(tempDir, "*.part"));

            Assert.Equal("PREPARING", reports[0].Phase);
            Assert.True(reports[0].IsIndeterminate);
            Assert.Contains(reports, r => r.Phase == "DOWNLOADING" && r.IsIndeterminate && r.TotalBytes is null);
            Assert.Equal("COMPLETED", reports[^1].Phase);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DownloadExportToFileAsync_DeletesPartFileOnCancellation()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "logistics-rpt-cancel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var destination = Path.Combine(tempDir, "report.xlsx");

        try
        {
            var startedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var handler = new StubHandler((_, _) =>
            {
                var content = new StreamContent(new BlockingStream(startedTcs));
                content.Headers.ContentLength = 1024 * 1024;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            });

            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000/") };
            var client = new ReportApiClient(http, new StubSession("jwt-token"));
            using var cts = new CancellationTokenSource();

            var task = client.DownloadExportToFileAsync(
                new ReportQuery(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31)),
                "XLSX",
                destination,
                null,
                cts.Token);

            await startedTcs.Task;
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.False(File.Exists(destination));
            Assert.Empty(Directory.GetFiles(tempDir, "*.part"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class SyncProgress(Action<ReportExportProgress> onReport) : IProgress<ReportExportProgress>
    {
        public void Report(ReportExportProgress value) => onReport(value);
    }

    private sealed class BlockingStream(TaskCompletionSource started) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            return 0;
        }
    }
}
