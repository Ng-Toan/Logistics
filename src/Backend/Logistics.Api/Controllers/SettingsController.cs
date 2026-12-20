using System.Security.Claims;
using Logistics.Application.Geospatial;
using Logistics.Application.Settings;
using Logistics.Application.Trips;
using Logistics.Contracts.Settings;
using Logistics.Infrastructure.Settings;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Logistics.Api.Controllers;

[ApiController, Route("api/settings"), Authorize(Policy = AuthorizationPolicies.AdminOnly)]
public sealed class SettingsController(SystemSettingsService settings, IConfiguration configuration,
    IOptions<CompanyHandoverOptions> depot) : ControllerBase
{
    [HttpGet, ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<SystemSettingsResponse> Read(CancellationToken ct) => settings.ReadForAdminAsync(ct);

    [HttpPut, RequestSizeLimit(1_000_000)]
    public Task<SystemSettingsResponse> Update(UpdateSystemSettingsRequest input,CancellationToken ct) =>
        settings.UpdateAsync(input,long.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub")!),ct);

    [HttpPost("preview/quotation-html"),RequestSizeLimit(1_000_000),ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
    public ContentResult PreviewQuotation(SettingsPreviewRequest input,[FromServices] SettingsPreviewService preview) =>
        Content(preview.Quotation(input.Values),"text/html; charset=utf-8");

    [HttpPost("preview/contract-pdf"),RequestSizeLimit(1_000_000),ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
    public async Task<FileContentResult> PreviewContract(SettingsPreviewRequest input,[FromServices] SettingsPreviewService preview,CancellationToken ct) =>
        File(await preview.ContractAsync(input.Values,ct),"application/pdf","contract-preview.pdf");

    [HttpGet("info")]
    public SystemInfoResponse Info()
    {
        var source = new CompanyDepotSource(depot.Value).Read();
        // Explicitly return labels/booleans only. Never serialize IConfiguration or service options.
        string Ready(params string[] keys) => keys.All(k => !string.IsNullOrWhiteSpace(configuration[k])) ? "Đã cấu hình" : "Chưa cấu hình";
        string State(bool ready) => ready ? "Đã cấu hình" : "Chưa cấu hình";
        var payment=configuration.GetSection("VnPay").Get<Logistics.Infrastructure.Contracts.VnPayOptions>();
        var ai=configuration.GetSection("AiAssistant").Get<Logistics.Application.AiAssistant.AiAssistantOptions>();
        var geo=configuration.GetSection("Geo").Get<Logistics.Infrastructure.Geospatial.GeoOptions>() ?? new();
        bool Url(string value) => Uri.TryCreate(value,UriKind.Absolute,out var uri) && uri.Scheme is "http" or "https" && string.IsNullOrEmpty(uri.UserInfo);
        return new([
            new("Kho công ty", source.Label),
            new("Địa chỉ kho", CompanyHandoverOptions.Address),
            new("Tọa độ kho", depot.Value.Verified ? $"{depot.Value.Latitude}, {depot.Value.Longitude}" : "Chưa xác thực"),
            new("Xác thực vị trí kho", depot.Value.Verified ? "Đã xác thực" : "Chưa xác thực"),
            new("Hạn thanh toán cọc", "48 giờ"), new("Khoảng đệm giữa hai chuyến", "30 phút"),
            new("Bằng chứng hợp đồng", "10 file · 5 MB/file · 10 MB tổng"),
            new("Luồng nhân viên", configuration.GetValue<bool>("StaffWorkflow:Enabled") ? "Bật" : "Tắt")
        ], [
            new("PostgreSQL", Ready("ConnectionStrings:DefaultConnection")),
            new("SMTP Email", Ready("Smtp:Host","Smtp:Username","Smtp:Password","Smtp:FromEmail")),
            new("VNPay Sandbox", State(payment?.IsReady == true)),
            new("Bản đồ & OSRM", State(Url(geo.OsrmBaseUrl)&&Url(geo.PhotonBaseUrl))),
            new("Trợ lý AI Gemini", State(ai?.Ready == true)),
            new("Mô phỏng GPS", configuration.GetValue<bool>("GpsSimulation:Enabled") ? "Bật" : "Tắt")
        ]);
    }
}

[ApiController, Route("api/settings/defaults"), Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
public sealed class SettingsDefaultsController(ISystemSettingsReader settings) : ControllerBase
{
    [HttpGet]
    public async Task<DocumentDefaults> Read(CancellationToken ct) {
        var v = await settings.ReadAsync(ct);
        return new(v.CompanyName,v.CompanyAddress,v.CompanyTaxCode,v.CompanyPhone,v.CompanyEmail,
            v.IssuerRepresentative,v.IssuerTitle,v.DefaultLegalTerms,v.DefaultQuotationValidityDays,v.AdminAutoRefreshSeconds);
    }
}
