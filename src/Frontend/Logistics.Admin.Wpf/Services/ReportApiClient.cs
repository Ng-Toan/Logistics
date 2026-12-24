using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Contracts.Reports;

namespace Logistics.Admin.Wpf.Services;

public interface IReportApiClient
{
    Task<ReportSnapshot> GetSummaryAsync(
        ReportQuery query,
        CancellationToken cancellationToken = default);

    Task DownloadExportToFileAsync(
        ReportQuery query,
        string format,
        string destinationPath,
        IProgress<ReportExportProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

public sealed class ReportApiClient(
    HttpClient httpClient,
    IAuthenticationSession session) : IReportApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const int BufferSize = 32 * 1024;

    public async Task<ReportSnapshot> GetSummaryAsync(
        ReportQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var token = RequireAccessToken();
        var path = BuildQueryPath("api/reports/summary", query, format: null);

        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        try
        {
            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw await CreateApiExceptionAsync(response, "Không tải được báo cáo thống kê.", cancellationToken);
            }

            return await response.Content.ReadFromJsonAsync<ReportSnapshot>(JsonOptions, cancellationToken)
                ?? throw new AuthenticationApiException("Dữ liệu báo cáo trả về không hợp lệ.", response.StatusCode);
        }
        catch (HttpRequestException)
        {
            throw new AuthenticationApiException("Không thể kết nối API để tải báo cáo.");
        }
        catch (JsonException)
        {
            throw new AuthenticationApiException("Dữ liệu báo cáo trả về không hợp lệ.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AuthenticationApiException("Máy chủ phản hồi quá chậm. Vui lòng thử lại.", isTimeout: true);
        }
    }

    public async Task DownloadExportToFileAsync(
        ReportQuery query,
        string format,
        string destinationPath,
        IProgress<ReportExportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentException.ThrowIfNullOrWhiteSpace(format);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        var token = RequireAccessToken();
        var path = BuildQueryPath("api/reports/export", query, format);

        progress?.Report(new ReportExportProgress(
            Phase: "PREPARING",
            IsIndeterminate: true,
            BytesReceived: 0,
            TotalBytes: null,
            Message: "Đang chuẩn bị báo cáo trên máy chủ..."));

        var fullDestination = Path.GetFullPath(destinationPath);
        var directory = Path.GetDirectoryName(fullDestination);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var partPath = $"{fullDestination}.{Guid.NewGuid():N}.part";
        var moved = false;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                throw await CreateApiExceptionAsync(response, "Không xuất được báo cáo.", cancellationToken);
            }

            var totalBytes = response.Content.Headers.ContentLength;
            progress?.Report(new ReportExportProgress(
                Phase: "DOWNLOADING",
                IsIndeterminate: totalBytes is not > 0,
                BytesReceived: 0,
                TotalBytes: totalBytes,
                Message: totalBytes is > 0
                    ? "Đang tải tệp báo cáo (0%)..."
                    : "Đang tải tệp báo cáo..."));

            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var target = new FileStream(
                partPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: BufferSize,
                useAsync: true))
            {
                var buffer = new byte[BufferSize];
                long totalRead = 0;

                while (true)
                {
                    var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                    if (read == 0)
                    {
                        break;
                    }

                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    totalRead += read;

                    var message = totalBytes is > 0
                        ? $"Đang tải tệp báo cáo ({Math.Clamp(100.0 * totalRead / totalBytes.Value, 0.0, 100.0):0}%)..."
                        : $"Đang tải tệp báo cáo ({totalRead / 1024.0:0.#} KB)...";

                    progress?.Report(new ReportExportProgress(
                        Phase: "DOWNLOADING",
                        IsIndeterminate: totalBytes is not > 0,
                        BytesReceived: totalRead,
                        TotalBytes: totalBytes,
                        Message: message));
                }

                await target.FlushAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(partPath, fullDestination, overwrite: true);
            moved = true;

            progress?.Report(new ReportExportProgress(
                Phase: "COMPLETED",
                IsIndeterminate: false,
                BytesReceived: new FileInfo(fullDestination).Length,
                TotalBytes: new FileInfo(fullDestination).Length,
                Message: "Đã hoàn tất tải tệp báo cáo."));
        }
        catch (HttpRequestException)
        {
            throw new AuthenticationApiException("Không thể kết nối API để xuất báo cáo.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AuthenticationApiException("Máy chủ phản hồi quá chậm khi xuất báo cáo.", isTimeout: true);
        }
        finally
        {
            if (!moved)
            {
                TryDeleteFile(partPath);
            }
        }
    }

    internal static string BuildQueryPath(string route, ReportQuery query, string? format)
    {
        var parts = new List<string>
        {
            $"fromDate={query.FromDate:yyyy-MM-dd}",
            $"toDate={query.ToDate:yyyy-MM-dd}",
            $"groupBy={Uri.EscapeDataString(query.GroupBy)}",
            $"orderChannel={Uri.EscapeDataString(query.OrderChannel)}"
        };

        if (query.OperationsDriverId is long driverId)
        {
            parts.Add($"operationsDriverId={driverId}");
        }

        if (!string.IsNullOrWhiteSpace(format))
        {
            parts.Add($"format={Uri.EscapeDataString(format.Trim().ToUpperInvariant())}");
        }

        return $"{route}?{string.Join("&", parts)}";
    }

    private string RequireAccessToken()
    {
        var token = session.AccessToken;
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new AuthenticationApiException(
                "Vui lòng đăng nhập lại để sử dụng Báo cáo thống kê.",
                HttpStatusCode.Unauthorized);
        }

        return token;
    }

    private static async Task<AuthenticationApiException> CreateApiExceptionAsync(
        HttpResponseMessage response,
        string fallbackMessage,
        CancellationToken cancellationToken)
    {
        var message = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.",
            HttpStatusCode.Forbidden => "Tài khoản không có quyền truy cập Báo cáo thống kê.",
            _ => fallbackMessage
        };

        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("detail", out var detail)
                    && !string.IsNullOrWhiteSpace(detail.GetString()))
                {
                    message = detail.GetString()!;
                }
            }
        }
        catch (JsonException)
        {
            // Keep default localized error message when body is not RFC 7807 JSON.
        }

        return new AuthenticationApiException(message, response.StatusCode);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of incomplete temporary downloads.
        }
    }
}
