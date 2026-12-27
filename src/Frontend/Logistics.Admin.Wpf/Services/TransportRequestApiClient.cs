using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Services;

internal sealed class TransportRequestApiClient(
    HttpClient httpClient,
    IAuthenticationSession session)
    : ITransportRequestApiClient
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    public async Task<TransportRequestImportResult> ImportExcelAsync(string filePath, CancellationToken cancellationToken = default)
    {
        const int maximum = 5 * 1024 * 1024;
        byte[] bytes;
        try
        {
            await using var file = new System.IO.FileStream(filePath, System.IO.FileMode.Open,
                System.IO.FileAccess.Read, System.IO.FileShare.Read, 81920, useAsync: true);
            if (file.Length is 0 or > maximum)
                throw new AuthenticationApiException("Chọn file Excel có dữ liệu, tối đa 5 MiB.");
            using var buffer = new System.IO.MemoryStream();
            var block = new byte[81920];
            int read;
            while ((read = await file.ReadAsync(block, cancellationToken)) != 0)
            {
                if (buffer.Length + read > maximum) throw new AuthenticationApiException("File Excel tối đa 5 MiB.");
                buffer.Write(block, 0, read);
            }
            bytes = buffer.ToArray();
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
        { throw new AuthenticationApiException("Không mở được file Excel. Kiểm tra quyền truy cập và chọn lại file."); }

        // Snapshot at most 5 MiB once. Every auth retry gets a fresh body/stream with the same bytes.
        HttpContent CreateMultipart()
        {
            var content = new MultipartFormDataContent();
            var part = new ByteArrayContent(bytes);
            part.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
            content.Add(part, "file", System.IO.Path.GetFileName(filePath));
            return content;
        }
        return await SendAsync<TransportRequestImportResult>(HttpMethod.Post, "api/transport-requests/import/excel",
            null, cancellationToken, contentFactory: CreateMultipart, importRead: true);
    }

    public Task<TransportRequestDetailResponse> ApproveAsync(long id, ApproveTransportRequestRequest input, CancellationToken ct=default)
        => SendAsync<TransportRequestDetailResponse>(HttpMethod.Post,$"api/transport-requests/{id}/approve",input,ct,true);
    public Task<TransportRequestDetailResponse> RejectAsync(long id, RejectTransportRequestRequest input, CancellationToken ct=default)
        => SendAsync<TransportRequestDetailResponse>(HttpMethod.Post,$"api/transport-requests/{id}/reject",input,ct,true);
    public Task<TransportRequestSoftDeleteResponse> DeleteDraftAsync(long id, long rowVersion, CancellationToken ct=default)
        => SendAsync<TransportRequestSoftDeleteResponse>(HttpMethod.Delete,$"api/transport-requests/{id}?rowVersion={rowVersion}",null,ct,true);

    public Task<TransportRequestPageResponse> GetPageAsync(TransportRequestListQuery query,
        CancellationToken cancellationToken = default) => SendAsync<TransportRequestPageResponse>(HttpMethod.Get,
        $"api/transport-requests?page={query.Page}&pageSize={query.PageSize}&search={Uri.EscapeDataString(query.Search ?? "")}" +
        (string.IsNullOrWhiteSpace(query.Status) ? "" : $"&status={Uri.EscapeDataString(query.Status)}") +
        (query.CustomerId.HasValue ? $"&customerId={query.CustomerId}" : "")+
        (query.Scope is {} scope?$"&scope={Uri.EscapeDataString(scope)}":""), null, cancellationToken);

    public Task<TransportRequestDetailResponse> SubmitAsync(long id, SubmitTransportRequestRequest request,
        CancellationToken cancellationToken = default) => SendAsync<TransportRequestDetailResponse>(HttpMethod.Post,
        $"api/transport-requests/{id}/submit", request, cancellationToken);

    public Task<RequestLocationConfirmationResponse> ConfirmLocationAsync(ConfirmRequestLocationRequest request,
        CancellationToken cancellationToken = default) => SendAsync<RequestLocationConfirmationResponse>(HttpMethod.Post,
        "api/transport-requests/location-confirmations", request, cancellationToken);

    public async Task<IReadOnlyList<TransportRequestSummaryResponse>> GetListAsync(
        CancellationToken cancellationToken = default)
    {
        return (await GetPageAsync(new(), cancellationToken)).Items;
    }

    public Task<TransportRequestDetailResponse> GetByIdAsync(
        long id,
        CancellationToken cancellationToken = default)
    {
        return SendAsync<TransportRequestDetailResponse>(
            HttpMethod.Get,
            $"api/transport-requests/{id}",
            null,
            cancellationToken);
    }

    public Task<TransportRequestDetailResponse> CreateDraftAsync(
        CreateTransportRequestDraftRequest request,
        CancellationToken cancellationToken = default)
    {
        return SendAsync<TransportRequestDetailResponse>(
            HttpMethod.Post,
            "api/transport-requests",
            request,
            cancellationToken);
    }

    public Task<TransportRequestDetailResponse> UpdateDraftAsync(
        long id,
        UpdateTransportRequestDraftRequest request,
        CancellationToken cancellationToken = default)
    {
        return SendAsync<TransportRequestDetailResponse>(
            HttpMethod.Put,
            $"api/transport-requests/{id}",
            request,
            cancellationToken);
    }

    public Task<FastTrackPricingPreviewResponse> GetFastTrackPricingPreviewAsync(
        long requestId,
        long? vehicleTypeId = null,
        CancellationToken cancellationToken = default)
    {
        var path = vehicleTypeId.HasValue
            ? $"api/transport-requests/{requestId}/fast-track-pricing-preview?vehicleTypeId={vehicleTypeId.Value}"
            : $"api/transport-requests/{requestId}/fast-track-pricing-preview";
        return SendAsync<FastTrackPricingPreviewResponse>(
            HttpMethod.Get,
            path,
            null,
            cancellationToken);
    }

    public Task<TransportRequestDetailResponse> CreateFromTemplateAsync(
        CreateTransportRequestFromTemplateRequest request,
        CancellationToken cancellationToken = default)
    {
        var commandId = request.CommandId ?? Guid.NewGuid();
        var payload = request.CommandId.HasValue
            ? request
            : new CreateTransportRequestFromTemplateRequest
            {
                CustomerId = request.CustomerId,
                TemplateId = request.TemplateId,
                RequestedPickupAt = request.RequestedPickupAt,
                RequestedDeliveryAt = request.RequestedDeliveryAt,
                UseFrameworkAgreement = request.UseFrameworkAgreement,
                Note = request.Note,
                CommandId = commandId
            };
        return SendAsync<TransportRequestDetailResponse>(
            HttpMethod.Post,
            "api/transport-requests/from-template",
            payload,
            cancellationToken,
            reviewWrite: true,
            idempotencyKey: commandId.ToString("N"));
    }

    public Task<TransportRequestDetailResponse> CloneAsync(
        long sourceRequestId,
        CloneTransportRequestRequest request,
        CancellationToken cancellationToken = default)
    {
        var commandId = request.CommandId ?? Guid.NewGuid();
        var payload = request.CommandId.HasValue
            ? request
            : new CloneTransportRequestRequest
            {
                RequestedPickupAt = request.RequestedPickupAt,
                RequestedDeliveryAt = request.RequestedDeliveryAt,
                UseFrameworkAgreement = request.UseFrameworkAgreement,
                Note = request.Note,
                CommandId = commandId
            };
        return SendAsync<TransportRequestDetailResponse>(
            HttpMethod.Post,
            $"api/transport-requests/{sourceRequestId}/clone",
            payload,
            cancellationToken,
            reviewWrite: true,
            idempotencyKey: commandId.ToString("N"));
    }

    private async Task<T> SendAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken, bool reviewWrite = false, Func<HttpContent>? contentFactory = null, bool importRead = false, string? idempotencyKey = null)
    {
        var accessToken = session.AccessToken;

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new AuthenticationApiException(
                "Phiên đăng nhập không còn hợp lệ. Vui lòng đăng nhập lại.");
        }

        using var request = new HttpRequestMessage(method, path);
        var isWrite = (reviewWrite || method != HttpMethod.Get) && !importRead;
        if (isWrite) request.Options.Set(AuthenticatedHttpHandler.NoReplay, true);
        if (!string.IsNullOrWhiteSpace(idempotencyKey)) request.Headers.Add("Idempotency-Key", idempotencyKey);

        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);

        if (contentFactory is not null)
        {
            request.Content = contentFactory();
            request.Options.Set(AuthenticatedHttpHandler.RefreshContent, contentFactory);
        }

        if (body is not null)
        {
            // Chụp dữ liệu một lần để lần refresh không gửi body khác.
            var json = JsonSerializer.Serialize(
                body,
                body.GetType(),
                JsonOptions);

            HttpContent CreateContent() => new StringContent(
                json,
                Encoding.UTF8,
                "application/json");

            request.Content = CreateContent();

            request.Options.Set(
                AuthenticatedHttpHandler.RefreshContent,
                CreateContent);
        }

        try
        {
            using var response = await httpClient.SendAsync(
                request,
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var problem = await ApiProblemDetails.ReadAsync(
                    response,
                    cancellationToken);

                var fallback = response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized =>
                        "Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.",

                    HttpStatusCode.Forbidden =>
                        "Tài khoản không có quyền quản lý yêu cầu vận chuyển.",

                    HttpStatusCode.NotFound =>
                        "Không tìm thấy yêu cầu vận chuyển.",

                    HttpStatusCode.Conflict =>
                        "Dữ liệu đã thay đổi hoặc gặp xung đột. " +
                        "Vui lòng tải lại trước khi lưu.",

                    HttpStatusCode.BadRequest =>
                        "Dữ liệu yêu cầu không hợp lệ.",

                    HttpStatusCode.ServiceUnavailable =>
                        reviewWrite ? "Máy chủ chưa thể xử lý thao tác. Vui lòng thử lại sau." : "Chưa kiểm tra được vùng phục vụ.",

                    _ => "Không xử lý được yêu cầu vận chuyển. " +
                         $"Mã HTTP: {(int)response.StatusCode}."
                };

                var message =
                    problem.FirstValidationError
                    ?? problem.Detail
                    ?? fallback;

                IReadOnlyDictionary<string, string[]>? fieldErrors = null;
                string? code = null;
                bool unknown = isWrite && (int)response.StatusCode >= 500;
                IReadOnlyList<TransportRequestReviewWarning> warnings=[];
                try
                {
                    using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                    if(document.RootElement.TryGetProperty("code",out var codeValue)) code=codeValue.GetString();
                    if(document.RootElement.TryGetProperty("outcomeUnknown",out var unknownValue)) unknown=unknownValue.ValueKind==JsonValueKind.True;
                    if(document.RootElement.TryGetProperty("warnings",out var warningsValue)) warnings=warningsValue.Deserialize<TransportRequestReviewWarning[]>(JsonOptions) ?? [];
                    if (document.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
                        fieldErrors = errors.EnumerateObject().ToDictionary(p => p.Name,
                            p => p.Value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToArray());
                }
                catch (Exception e) when (e is JsonException or InvalidOperationException) { }
                throw new AuthenticationApiException(
                    message,
                    response.StatusCode) { ValidationErrors = fieldErrors, Code=code,OutcomeUnknown=unknown,Warnings=warnings };
            }

            if (importRead)
            {
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("source", out var source)
                    || source.ValueKind != JsonValueKind.String || source.GetString() != "Excel"
                    || !root.TryGetProperty("canPopulateForm", out var populate) || populate.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                    || !root.TryGetProperty("rawValues", out var raw) || raw.ValueKind != JsonValueKind.Object
                    || new[] { "stops", "cargoLots", "issues" }.Any(name => !root.TryGetProperty(name, out var rows)
                        || rows.ValueKind != JsonValueKind.Array || rows.EnumerateArray().Any(row => row.ValueKind != JsonValueKind.Object)))
                    throw new AuthenticationApiException("Kết quả Excel thiếu dữ liệu bắt buộc. Vui lòng thử lại.");
                return root.Deserialize<T>(JsonOptions) ?? throw new AuthenticationApiException("Kết quả Excel rỗng.");
            }
            return await response.Content.ReadFromJsonAsync<T>(
                JsonOptions,
                cancellationToken)
                ?? throw new AuthenticationApiException(
                    "API trả về dữ liệu rỗng hoặc không hợp lệ.") { OutcomeUnknown=isWrite };
        }
        catch (AuthenticationRefreshException) when (importRead)
        {
            throw new AuthenticationApiException("Chưa thể gia hạn phiên đăng nhập để đọc Excel. Kiểm tra kết nối hoặc đăng nhập lại.");
        }
        catch (TaskCanceledException)
            when (!cancellationToken.IsCancellationRequested)
        {
            throw new AuthenticationApiException(
                importRead ? "Đọc Excel quá thời gian chờ. Bạn có thể chọn file và thử lại."
                    : "Máy chủ phản hồi quá lâu. Nếu vừa lưu, hãy kiểm tra lại danh sách hoặc chi tiết trước khi gửi lại.") { OutcomeUnknown=isWrite };
        }
        catch (HttpRequestException)
        {
            throw new AuthenticationApiException(
                importRead ? "Không kết nối được API để đọc Excel. Kiểm tra kết nối và thử lại."
                    : "Không nhận được kết quả từ API Logistics. Nếu vừa lưu, hãy kiểm tra lại dữ liệu trước khi gửi lại.") { OutcomeUnknown=isWrite };
        }
        catch (JsonException)
        {
            throw new AuthenticationApiException(
                importRead ? "Kết quả đọc Excel từ API không hợp lệ. Vui lòng thử lại."
                    : "Không đọc được dữ liệu API trả về. Nếu vừa lưu, hãy kiểm tra lại dữ liệu trước khi gửi lại.") { OutcomeUnknown=isWrite };
        }
    }
}
