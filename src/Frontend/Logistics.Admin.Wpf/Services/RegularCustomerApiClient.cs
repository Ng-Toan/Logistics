using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Logistics.Contracts.Quotations;
using Logistics.Contracts.RegularCustomers;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Services;

internal sealed class RegularCustomerApiClient(
    HttpClient httpClient,
    IAuthenticationSession session) : IRegularCustomerApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public Task<IReadOnlyList<FrameworkAgreementResponse>> GetAgreementsAsync(
        long? customerId = null,
        CancellationToken cancellationToken = default)
        => SendAsync<IReadOnlyList<FrameworkAgreementResponse>>(
            HttpMethod.Get,
            customerId.HasValue ? $"api/framework-agreements?customerId={customerId.Value}" : "api/framework-agreements",
            null,
            isWrite: false,
            cancellationToken);

    public async Task<FrameworkAgreementResponse?> GetActiveAgreementAsync(
        long customerId,
        CancellationToken cancellationToken = default)
    {
        EnsureSession();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"api/customers/{customerId}/framework-agreements/active");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);

        try
        {
            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw await BuildApiExceptionAsync(response, isWrite: false, cancellationToken);
            }

            return await response.Content.ReadFromJsonAsync<FrameworkAgreementResponse>(JsonOptions, cancellationToken);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AuthenticationApiException("Máy chủ phản hồi quá lâu khi tải hợp đồng nguyên tắc.", isTimeout: true);
        }
        catch (HttpRequestException)
        {
            throw new AuthenticationApiException("Không kết nối được API Logistics.");
        }
        catch (JsonException)
        {
            throw new AuthenticationApiException("Dữ liệu hợp đồng nguyên tắc không hợp lệ.");
        }
    }

    public Task<FrameworkAgreementResponse> CreateAgreementAsync(
        CreateFrameworkAgreementRequest request,
        CancellationToken cancellationToken = default)
        => SendAsync<FrameworkAgreementResponse>(HttpMethod.Post, "api/framework-agreements", request, isWrite: true, cancellationToken);

    public Task<FrameworkAgreementResponse> UpdateAgreementAsync(
        long id,
        UpdateFrameworkAgreementRequest request,
        CancellationToken cancellationToken = default)
        => SendAsync<FrameworkAgreementResponse>(HttpMethod.Put, $"api/framework-agreements/{id}", request, isWrite: true, cancellationToken);

    public Task<FrameworkAgreementResponse> ActivateAgreementAsync(
        long id,
        long rowVersion,
        CancellationToken cancellationToken = default)
        => SendAsync<FrameworkAgreementResponse>(
            HttpMethod.Post,
            $"api/framework-agreements/{id}/activate",
            new FrameworkAgreementActionRequest { RowVersion = rowVersion },
            isWrite: true,
            cancellationToken);

    public Task<FrameworkAgreementResponse> SuspendAgreementAsync(
        long id,
        long rowVersion,
        string reason,
        CancellationToken cancellationToken = default)
        => SendAsync<FrameworkAgreementResponse>(
            HttpMethod.Post,
            $"api/framework-agreements/{id}/suspend",
            new FrameworkAgreementReasonRequest { RowVersion = rowVersion, Reason = reason },
            isWrite: true,
            cancellationToken);

    public Task<FrameworkAgreementResponse> ResumeAgreementAsync(
        long id,
        long rowVersion,
        CancellationToken cancellationToken = default)
        => SendAsync<FrameworkAgreementResponse>(
            HttpMethod.Post,
            $"api/framework-agreements/{id}/resume",
            new FrameworkAgreementActionRequest { RowVersion = rowVersion },
            isWrite: true,
            cancellationToken);

    public Task<FrameworkAgreementResponse> TerminateAgreementAsync(
        long id,
        long rowVersion,
        string reason,
        CancellationToken cancellationToken = default)
        => SendAsync<FrameworkAgreementResponse>(
            HttpMethod.Post,
            $"api/framework-agreements/{id}/terminate",
            new FrameworkAgreementReasonRequest { RowVersion = rowVersion, Reason = reason },
            isWrite: true,
            cancellationToken);

    public Task<FrameworkAgreementResponse> MarkAgreementExpiredAsync(
        long id,
        long rowVersion,
        CancellationToken cancellationToken = default)
        => SendAsync<FrameworkAgreementResponse>(
            HttpMethod.Post,
            $"api/framework-agreements/{id}/expire",
            new FrameworkAgreementActionRequest { RowVersion = rowVersion },
            isWrite: true,
            cancellationToken);

    public Task<IReadOnlyList<SavedAddressResponse>> GetSavedAddressesAsync(
        long customerId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
        => SendAsync<IReadOnlyList<SavedAddressResponse>>(
            HttpMethod.Get,
            $"api/customers/{customerId}/saved-addresses?includeInactive={(includeInactive ? "true" : "false")}",
            null,
            isWrite: false,
            cancellationToken);

    public Task<SavedAddressResponse> CreateSavedAddressAsync(
        long customerId,
        UpsertSavedAddressRequest request,
        CancellationToken cancellationToken = default)
        => SendAsync<SavedAddressResponse>(
            HttpMethod.Post,
            $"api/customers/{customerId}/saved-addresses",
            request,
            isWrite: true,
            cancellationToken);

    public Task<SavedAddressResponse> UpdateSavedAddressAsync(
        long customerId,
        long addressId,
        UpsertSavedAddressRequest request,
        CancellationToken cancellationToken = default)
        => SendAsync<SavedAddressResponse>(
            HttpMethod.Put,
            $"api/customers/{customerId}/saved-addresses/{addressId}",
            request,
            isWrite: true,
            cancellationToken);

    public Task DeactivateSavedAddressAsync(
        long customerId,
        long addressId,
        long rowVersion,
        CancellationToken cancellationToken = default)
        => SendNoContentAsync(
            HttpMethod.Delete,
            $"api/customers/{customerId}/saved-addresses/{addressId}?rowVersion={rowVersion}",
            cancellationToken);

    public Task<RequestLocationConfirmationResponse> IssueSavedAddressLocationConfirmationAsync(
        long customerId,
        long addressId,
        Guid clientKey,
        CancellationToken cancellationToken = default)
        => SendAsync<RequestLocationConfirmationResponse>(
            HttpMethod.Post,
            $"api/customers/{customerId}/saved-addresses/{addressId}/location-confirmation",
            new SavedAddressLocationConfirmationRequest { ClientKey = clientKey },
            isWrite: true,
            cancellationToken);

    public Task<IReadOnlyList<OrderTemplateSummaryResponse>> GetTemplatesAsync(
        long customerId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
        => SendAsync<IReadOnlyList<OrderTemplateSummaryResponse>>(
            HttpMethod.Get,
            $"api/customers/{customerId}/order-templates?includeInactive={(includeInactive ? "true" : "false")}",
            null,
            isWrite: false,
            cancellationToken);

    public Task<OrderTemplateDetailResponse> GetTemplateByIdAsync(
        long customerId,
        long templateId,
        CancellationToken cancellationToken = default)
        => SendAsync<OrderTemplateDetailResponse>(
            HttpMethod.Get,
            $"api/customers/{customerId}/order-templates/{templateId}",
            null,
            isWrite: false,
            cancellationToken);

    public Task<OrderTemplateDetailResponse> CreateTemplateAsync(
        long customerId,
        UpsertOrderTemplateRequest request,
        CancellationToken cancellationToken = default)
        => SendAsync<OrderTemplateDetailResponse>(
            HttpMethod.Post,
            $"api/customers/{customerId}/order-templates",
            request,
            isWrite: true,
            cancellationToken);

    public Task<OrderTemplateDetailResponse> UpdateTemplateAsync(
        long customerId,
        long templateId,
        UpsertOrderTemplateRequest request,
        CancellationToken cancellationToken = default)
        => SendAsync<OrderTemplateDetailResponse>(
            HttpMethod.Put,
            $"api/customers/{customerId}/order-templates/{templateId}",
            request,
            isWrite: true,
            cancellationToken);

    public Task DeactivateTemplateAsync(
        long customerId,
        long templateId,
        long rowVersion,
        CancellationToken cancellationToken = default)
        => SendNoContentAsync(
            HttpMethod.Delete,
            $"api/customers/{customerId}/order-templates/{templateId}?rowVersion={rowVersion}",
            cancellationToken);

    public Task<IReadOnlyList<RoutePricingVehicle>> GetRoutePricingVehiclesAsync(
        CancellationToken cancellationToken = default)
        => SendAsync<IReadOnlyList<RoutePricingVehicle>>(
            HttpMethod.Get,
            "api/route-pricing/vehicles",
            null,
            isWrite: false,
            cancellationToken);

    private void EnsureSession()
    {
        if (string.IsNullOrWhiteSpace(session.AccessToken))
        {
            throw new AuthenticationApiException("Phiên đăng nhập không còn hợp lệ. Vui lòng đăng nhập lại.");
        }
    }

    private async Task<T> SendAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        bool isWrite,
        CancellationToken cancellationToken)
    {
        EnsureSession();
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        if (isWrite)
        {
            request.Options.Set(AuthenticatedHttpHandler.NoReplay, true);
        }

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, body.GetType(), JsonOptions);
            HttpContent CreateContent() => new StringContent(json, Encoding.UTF8, "application/json");
            request.Content = CreateContent();
            request.Options.Set(AuthenticatedHttpHandler.RefreshContent, CreateContent);
        }

        try
        {
            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw await BuildApiExceptionAsync(response, isWrite, cancellationToken);
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw new AuthenticationApiException("API trả về dữ liệu rỗng hoặc không hợp lệ.")
                {
                    OutcomeUnknown = isWrite
                };
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AuthenticationApiException(
                isWrite
                    ? "Máy chủ phản hồi quá lâu. Chưa rõ thao tác đã lưu hay chưa; hãy tải lại trước khi thử lại."
                    : "Máy chủ phản hồi quá lâu. Vui lòng thử lại.",
                isTimeout: true)
            {
                OutcomeUnknown = isWrite
            };
        }
        catch (HttpRequestException)
        {
            throw new AuthenticationApiException(
                isWrite
                    ? "Không nhận được kết quả từ máy chủ. Chưa rõ thao tác đã lưu hay chưa; hãy tải lại trước khi thử lại."
                    : "Không kết nối được API Logistics.")
            {
                OutcomeUnknown = isWrite
            };
        }
        catch (JsonException)
        {
            throw new AuthenticationApiException(
                isWrite
                    ? "Không đọc được kết quả từ máy chủ. Hãy tải lại dữ liệu trước khi thử lại."
                    : "Dữ liệu API trả về không hợp lệ.")
            {
                OutcomeUnknown = isWrite
            };
        }
    }

    private async Task SendNoContentAsync(
        HttpMethod method,
        string path,
        CancellationToken cancellationToken)
    {
        EnsureSession();
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        request.Options.Set(AuthenticatedHttpHandler.NoReplay, true);

        try
        {
            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw await BuildApiExceptionAsync(response, isWrite: true, cancellationToken);
            }
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AuthenticationApiException(
                "Máy chủ phản hồi quá lâu. Hãy tải lại danh sách để kiểm tra trạng thái trước khi thao tác tiếp.",
                isTimeout: true)
            {
                OutcomeUnknown = true
            };
        }
        catch (HttpRequestException)
        {
            throw new AuthenticationApiException(
                "Không nhận được kết quả từ máy chủ. Hãy tải lại danh sách để kiểm tra trạng thái trước khi thao tác tiếp.")
            {
                OutcomeUnknown = true
            };
        }
    }

    private static async Task<AuthenticationApiException> BuildApiExceptionAsync(
        HttpResponseMessage response,
        bool isWrite,
        CancellationToken cancellationToken)
    {
        var problem = await ApiProblemDetails.ReadAsync(response, cancellationToken);
        var fallback = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.",
            HttpStatusCode.Forbidden => "Tài khoản không có quyền thực hiện thao tác này.",
            HttpStatusCode.NotFound => "Không tìm thấy dữ liệu khách quen yêu cầu.",
            HttpStatusCode.Conflict => "Dữ liệu đã thay đổi hoặc gặp xung đột. Hãy tải lại trước khi thao tác tiếp.",
            HttpStatusCode.BadRequest => "Dữ liệu nhập không hợp lệ.",
            _ => $"Không xử lý được yêu cầu khách quen. Mã HTTP: {(int)response.StatusCode}."
        };

        var message = problem.FirstValidationError ?? problem.Detail ?? fallback;
        IReadOnlyDictionary<string, string[]>? fieldErrors = null;
        string? code = null;
        var unknown = isWrite && (int)response.StatusCode >= 500;
        try
        {
            var raw = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                using var document = JsonDocument.Parse(raw);
                if (document.RootElement.TryGetProperty("code", out var codeEl))
                {
                    code = codeEl.GetString();
                }
                if (document.RootElement.TryGetProperty("outcomeUnknown", out var unknownEl) && unknownEl.ValueKind == JsonValueKind.True)
                {
                    unknown = true;
                }
                if (document.RootElement.TryGetProperty("errors", out var errorsEl) && errorsEl.ValueKind == JsonValueKind.Object)
                {
                    fieldErrors = errorsEl.EnumerateObject().ToDictionary(
                        p => p.Name,
                        p => p.Value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToArray());
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
        }

        return new AuthenticationApiException(message, response.StatusCode)
        {
            Code = code,
            OutcomeUnknown = unknown,
            ValidationErrors = fieldErrors
        };
    }
}
