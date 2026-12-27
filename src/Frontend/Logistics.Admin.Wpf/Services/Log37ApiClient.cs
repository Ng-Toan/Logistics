using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Logistics.Contracts.Payroll;
using Logistics.Contracts.Quotations;

namespace Logistics.Admin.Wpf.Services;

internal sealed class Log37ApiClient(HttpClient http, IAuthenticationSession session)
{
    public Task<IReadOnlyList<HandlingTariffResponse>> HandlingTariffsAsync() => Send<IReadOnlyList<HandlingTariffResponse>>(HttpMethod.Get, "api/route-pricing/handling-tariffs");
    public Task<HandlingTariffResponse> AddHandlingTariffAsync(HandlingTariffInput input) => Send<HandlingTariffResponse>(HttpMethod.Post, "api/route-pricing/handling-tariffs", input);
    public Task<IReadOnlyList<RoutePricingVehicle>> VehiclesAsync() =>
        Send<IReadOnlyList<RoutePricingVehicle>>(HttpMethod.Get, "api/route-pricing/vehicles");
    public Task<IReadOnlyList<RouteTariffResponse>> TariffsAsync() =>
        Send<IReadOnlyList<RouteTariffResponse>>(HttpMethod.Get, "api/route-pricing/tariffs");
    public Task<RouteTariffResponse> AddTariffAsync(RouteTariffInput input) =>
        Send<RouteTariffResponse>(HttpMethod.Post, "api/route-pricing/tariffs", input);
    public Task<IReadOnlyList<DriverPayrollRow>> PayrollAsync(DateOnly month) =>
        Send<IReadOnlyList<DriverPayrollRow>>(HttpMethod.Get, $"api/driver-payroll?month={month:yyyy-MM-dd}");
    public Task<DriverPayrollDetail> DetailAsync(long driver, DateOnly month) =>
        Send<DriverPayrollDetail>(HttpMethod.Get, $"api/driver-payroll/{driver}?month={month:yyyy-MM-dd}");
    public Task<DriverPayrollDetail> PayrollCommandAsync(long driver, DateOnly month, string action, object input) =>
        Send<DriverPayrollDetail>(action is "draft" or "attendance" ? HttpMethod.Put : HttpMethod.Post,
            $"api/driver-payroll/{driver}/{action}?month={month:yyyy-MM-dd}", input);

    private async Task<T> Send<T>(HttpMethod method, string uri, object? input = null)
    {
        if (string.IsNullOrWhiteSpace(session.AccessToken))
        {
            throw new AuthenticationApiException("Phiên đăng nhập hết hạn. Vui lòng đăng nhập lại.");
        }

        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        if (input is not null)
        {
            request.Content = JsonContent.Create(input, input.GetType());
        }

        return await ApiWriteTransport.SendJsonAsync<T>(
            http,
            request,
            jsonOptions: null,
            readFallback: "Không tải được dữ liệu bảng lương hoặc biểu giá. Vui lòng thử lại.",
            writeFallback: "Không xử lý được yêu cầu.",
            uncertainMessage: "Chưa xác định được kết quả lưu. Hãy bấm Tải lại để kiểm tra chi tiết trước khi thực hiện tiếp.");
    }
}
