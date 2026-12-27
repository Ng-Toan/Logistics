using System.Text.Json;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Logistics.Contracts.Customers;

namespace Logistics.Admin.Wpf.Services;

internal sealed class CustomerApiClient(
    HttpClient httpClient,
    IAuthenticationSession session) : ICustomerApiClient
{
    public async Task<IReadOnlyList<Logistics.Contracts.Staff.CustomerLookupItem>> LookupAsync(string? search, CancellationToken token = default)
    {
        var url = $"api/customers/lookup?search={Uri.EscapeDataString(search?.Trim() ?? "")}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        using var response = await httpClient.SendAsync(request, token);
        if (!response.IsSuccessStatusCode)
        {
            var problem = await ApiProblemDetails.ReadAsync(response, token);
            throw new InvalidOperationException(problem.Detail ?? "Không tra cứu được khách hàng.");
        }
        return await response.Content.ReadFromJsonAsync<Logistics.Contracts.Staff.CustomerLookupItem[]>(cancellationToken: token)
            ?? throw new InvalidOperationException("API trả về dữ liệu khách hàng không hợp lệ.");
    }

    public async Task<CreateCustomerResponse> CreateAsync(
    CreateCustomerRequest customerRequest,
    CancellationToken cancellationToken = default)
    {
        var accessToken = session.AccessToken;

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new InvalidOperationException(
                "Bạn cần đăng nhập Admin trước khi tạo Customer.");
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "api/customers");

        request.Options.Set(AuthenticatedHttpHandler.NoReplay, true);

        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);

        request.Content = JsonContent.Create(customerRequest);

        using var response = await httpClient.SendAsync(
            request,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var message = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized =>
                    "Phiên đăng nhập đã hết hạn hoặc không hợp lệ. "
                    + "Vui lòng đăng nhập lại.",

                HttpStatusCode.Forbidden =>
                    "Tài khoản không có quyền tạo Customer.",

                HttpStatusCode.Conflict =>
                    "Thông tin Customer bị trùng. "
                    + "Hãy kiểm tra email và mã số thuế.",

                HttpStatusCode.BadRequest =>
                    "Thông tin Customer không hợp lệ.",

                _ => $"Không tạo được Customer. "
                    + $"Mã lỗi HTTP: {(int)response.StatusCode}."
            };

            var content = await response.Content.ReadAsStringAsync(
                cancellationToken);

            try
            {
                using var document = JsonDocument.Parse(content);
                var root = document.RootElement;

                if (root.TryGetProperty("detail", out var detail)
                    && detail.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(detail.GetString()))
                {
                    message = detail.GetString()!;
                }
                else if (root.TryGetProperty("errors", out var errors)
                         && errors.ValueKind == JsonValueKind.Object)
                {
                    var messages = new List<string>();

                    foreach (var property in errors.EnumerateObject())
                    {
                        if (property.Value.ValueKind != JsonValueKind.Array)
                        {
                            continue;
                        }

                        foreach (var error in property.Value.EnumerateArray())
                        {
                            if (error.ValueKind == JsonValueKind.String
                                && !string.IsNullOrWhiteSpace(error.GetString()))
                            {
                                messages.Add(error.GetString()!);
                            }
                        }
                    }

                    if (messages.Count > 0)
                    {
                        message = string.Join(
                            Environment.NewLine,
                            messages);
                    }
                }
            }
            catch (JsonException)
            {
                // Giữ thông báo theo mã HTTP nếu API không trả JSON.
            }

            var createError = new InvalidOperationException(message);
            if ((int)response.StatusCode >= 500)
            {
                createError.Data["OutcomeUnknown"] = true;
            }
            throw createError;
        }

        return await response.Content
            .ReadFromJsonAsync<CreateCustomerResponse>(
                cancellationToken: cancellationToken)
            ?? throw MarkOutcomeUnknown(new InvalidOperationException(
                "API trả về kết quả tạo Customer không hợp lệ."));
    }

    public async Task<CustomerResponse> UpdateAsync(
    long id,
    UpdateCustomerRequest customerRequest,
    CancellationToken cancellationToken = default)
    {
        var accessToken = session.AccessToken;

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new InvalidOperationException(
                "Bạn cần đăng nhập Admin trước khi cập nhật Customer.");
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Put,
            $"api/customers/{id}");

        request.Options.Set(AuthenticatedHttpHandler.NoReplay, true);

        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);

        request.Content = JsonContent.Create(customerRequest);

        using var response = await httpClient.SendAsync(
            request,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var message = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized =>
                    "Phiên đăng nhập không hợp lệ. Vui lòng đăng nhập lại.",

                HttpStatusCode.Forbidden =>
                    "Tài khoản không có quyền cập nhật Customer.",

                HttpStatusCode.NotFound =>
                    "Không tìm thấy Customer.",

                HttpStatusCode.Conflict =>
                    "Dữ liệu đã thay đổi hoặc thông tin bị trùng. "
                    + "Hãy làm mới danh sách và kiểm tra lại.",

                HttpStatusCode.BadRequest =>
                    "Thông tin Customer không hợp lệ.",

                _ => $"Không cập nhật được Customer. "
                    + $"Mã lỗi HTTP: {(int)response.StatusCode}."
            };

            var content = await response.Content.ReadAsStringAsync(
                cancellationToken);

            try
            {
                using var document = JsonDocument.Parse(content);
                var root = document.RootElement;

                if (root.TryGetProperty("detail", out var detail)
                    && detail.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(detail.GetString()))
                {
                    message = detail.GetString()!;
                }
                else if (root.TryGetProperty("errors", out var errors)
                         && errors.ValueKind == JsonValueKind.Object)
                {
                    var messages = new List<string>();

                    foreach (var property in errors.EnumerateObject())
                    {
                        if (property.Value.ValueKind != JsonValueKind.Array)
                        {
                            continue;
                        }

                        foreach (var error in property.Value.EnumerateArray())
                        {
                            if (error.ValueKind == JsonValueKind.String
                                && !string.IsNullOrWhiteSpace(error.GetString()))
                            {
                                messages.Add(error.GetString()!);
                            }
                        }
                    }

                    if (messages.Count > 0)
                    {
                        message = string.Join(
                            Environment.NewLine,
                            messages);
                    }
                }
            }
            catch (JsonException)
            {
                // Giữ thông báo theo mã HTTP.
            }

            var updateError = new InvalidOperationException(message);
            if ((int)response.StatusCode >= 500)
            {
                updateError.Data["OutcomeUnknown"] = true;
            }
            throw updateError;
        }

        return await response.Content
            .ReadFromJsonAsync<CustomerResponse>(
                cancellationToken: cancellationToken)
            ?? throw MarkOutcomeUnknown(new InvalidOperationException(
                "API trả về kết quả cập nhật không hợp lệ."));
    }
    public async Task SendVerificationEmailAsync(
    long id,
    CancellationToken cancellationToken = default)
    {
        var accessToken = session.AccessToken;

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new InvalidOperationException(
                "Bạn cần đăng nhập Admin trước khi gửi email xác minh.");
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"api/customers/{id}/verification-email");

        request.Options.Set(AuthenticatedHttpHandler.NoReplay, true);

        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await httpClient.SendAsync(
            request,
            cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var message = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized =>
                "Phiên đăng nhập không hợp lệ. Vui lòng đăng nhập lại.",

            HttpStatusCode.Forbidden =>
                "Tài khoản không có quyền gửi email xác minh.",

            HttpStatusCode.NotFound =>
                "Không tìm thấy Customer.",

            HttpStatusCode.BadRequest =>
                "Customer không đủ điều kiện gửi email xác minh.",

            _ => "Không gửi được email xác minh. "
                + "Hãy kiểm tra backend và cấu hình SMTP."
        };

        var content = await response.Content.ReadAsStringAsync(
            cancellationToken);

        try
        {
            using var document = JsonDocument.Parse(content);

            if (document.RootElement.TryGetProperty("detail", out var detail)
                && detail.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(detail.GetString()))
            {
                message = detail.GetString()!;
            }
        }
        catch (JsonException)
        {
            // Giữ thông báo theo mã HTTP.
        }

        var sendEmailError = new InvalidOperationException(message);
        if ((int)response.StatusCode >= 500)
        {
            sendEmailError.Data["OutcomeUnknown"] = true;
        }
        throw sendEmailError;
    }

    public async Task DeactivateAsync(
    long id,
    long rowVersion,
    CancellationToken cancellationToken = default)
    {
        var accessToken = session.AccessToken;

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new InvalidOperationException(
                "Bạn cần đăng nhập Admin trước khi ngừng sử dụng Customer.");
        }

        var path = FormattableString.Invariant(
            $"api/customers/{id}?rowVersion={rowVersion}");

        using var request = new HttpRequestMessage(
            HttpMethod.Delete,
            path);

        request.Options.Set(AuthenticatedHttpHandler.NoReplay, true);

        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await httpClient.SendAsync(
            request,
            cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var message = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized =>
                "Phiên đăng nhập không hợp lệ. Vui lòng đăng nhập lại.",

            HttpStatusCode.Forbidden =>
                "Tài khoản không có quyền ngừng sử dụng Customer.",

            HttpStatusCode.NotFound =>
                "Không tìm thấy Customer.",

            HttpStatusCode.Conflict =>
                "Hồ sơ đã thay đổi. Hãy làm mới danh sách "
                + "trước khi ngừng sử dụng.",

            HttpStatusCode.BadRequest =>
                "Dữ liệu ngừng sử dụng Customer không hợp lệ.",

            _ => $"Không ngừng sử dụng được Customer. "
                + $"Mã lỗi HTTP: {(int)response.StatusCode}."
        };

        var content = await response.Content.ReadAsStringAsync(
            cancellationToken);

        try
        {
            using var document = JsonDocument.Parse(content);

            if (document.RootElement.TryGetProperty("detail", out var detail)
                && detail.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(detail.GetString()))
            {
                message = detail.GetString()!;
            }
        }
        catch (JsonException)
        {
            // Giữ thông báo theo mã HTTP.
        }

        var deactivateError = new InvalidOperationException(message);
        if ((int)response.StatusCode >= 500)
        {
            deactivateError.Data["OutcomeUnknown"] = true;
        }
        throw deactivateError;
    }

    private static InvalidOperationException MarkOutcomeUnknown(InvalidOperationException error)
    {
        error.Data["OutcomeUnknown"] = true;
        return error;
    }

    public async Task<IReadOnlyList<CustomerResponse>> GetListAsync(
        CancellationToken cancellationToken = default)
    {
        var accessToken = session.AccessToken;

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new InvalidOperationException(
                "Bạn cần đăng nhập Admin trước khi xem Customer.");
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "api/customers");

        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await httpClient.SendAsync(
            request,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new InvalidOperationException(
                "Phiên đăng nhập đã hết hạn hoặc không hợp lệ. "
                + "Vui lòng đăng nhập lại.");
        }

        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new InvalidOperationException(
                "Tài khoản không có quyền xem danh sách Customer.");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Không tải được danh sách Customer. "
                + $"Mã lỗi HTTP: {(int)response.StatusCode}.");
        }

        var customers = await response.Content
            .ReadFromJsonAsync<List<CustomerResponse>>(
                cancellationToken: cancellationToken);

        return customers
            ?? throw new InvalidOperationException(
                "API trả về dữ liệu Customer không hợp lệ.");
    }
}