using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Contracts.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Services;

public interface ISystemSettingsApiClient
{
    Task<SystemSettingsResponse> ReadAsync(CancellationToken ct = default);
    Task<SystemSettingsResponse> UpdateAsync(UpdateSystemSettingsRequest input, CancellationToken ct = default);
    Task<SystemInfoResponse> InfoAsync(CancellationToken ct = default);
    Task<DocumentDefaults> DefaultsAsync(CancellationToken ct = default);
    Task<SettingsPreviewFile> PreviewAsync(SystemSettingsData values,bool contract,CancellationToken ct = default) => throw new NotSupportedException();
}
public sealed record SettingsPreviewFile(byte[] Bytes,string Extension);
public sealed class SystemSettingsApiException(string message, IReadOnlyDictionary<string,string[]>? errors = null,HttpStatusCode? statusCode=null) : Exception(message)
{
    public IReadOnlyDictionary<string,string[]> Errors { get; } = errors ?? new Dictionary<string,string[]>();
    public HttpStatusCode? StatusCode { get; } = statusCode;
}

public sealed class SystemSettingsApiClient(HttpClient http, IAuthenticationSession session) : ISystemSettingsApiClient
{
    public static ISystemSettingsApiClient? Current => System.Windows.Application.Current is App ? App.Services.GetService<ISystemSettingsApiClient>() : null;
    public Task<SystemSettingsResponse> ReadAsync(CancellationToken ct = default) => Send<SystemSettingsResponse>(HttpMethod.Get,"api/settings",null,ct);
    public Task<SystemSettingsResponse> UpdateAsync(UpdateSystemSettingsRequest input,CancellationToken ct = default) => Send<SystemSettingsResponse>(HttpMethod.Put,"api/settings",input,ct);
    public Task<SystemInfoResponse> InfoAsync(CancellationToken ct = default) => Send<SystemInfoResponse>(HttpMethod.Get,"api/settings/info",null,ct);
    public Task<DocumentDefaults> DefaultsAsync(CancellationToken ct = default) => Send<DocumentDefaults>(HttpMethod.Get,"api/settings/defaults",null,ct);
    public async Task<SettingsPreviewFile> PreviewAsync(SystemSettingsData values,bool contract,CancellationToken ct=default) {
        using var request=new HttpRequestMessage(HttpMethod.Post,"api/settings/preview/"+(contract?"contract-pdf":"quotation-html"));
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",session.AccessToken);
        request.Content=JsonContent.Create(new SettingsPreviewRequest(values));
        try {
            using var response=await http.SendAsync(request,ct);
            if(!response.IsSuccessStatusCode) {
                Dictionary<string,string[]>? errors=null;
                if(response.StatusCode==HttpStatusCode.BadRequest) {
                    try {using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                        if(json.RootElement.TryGetProperty("errors",out var fields))errors=fields.Deserialize<Dictionary<string,string[]>>();}
                    catch(JsonException) { }
                }
                throw new SystemSettingsApiException(response.StatusCode switch {
                    HttpStatusCode.BadRequest=>"Kiểm tra dữ liệu trước khi xem mẫu.",
                    HttpStatusCode.Unauthorized=>"Phiên đăng nhập hết hạn. Vui lòng đăng nhập lại.",
                    HttpStatusCode.Forbidden=>"Tài khoản không có quyền xem trước mẫu.",
                    _=>"Không tạo được bản xem trước. Vui lòng thử lại."
                },errors,response.StatusCode);
            }
            if(response.Content.Headers.ContentType?.MediaType!=(contract?"application/pdf":"text/html") || response.Content.Headers.ContentLength>10_000_000)
                throw new SystemSettingsApiException("Tài liệu xem trước trả về không hợp lệ.");
            var bytes=await response.Content.ReadAsByteArrayAsync(ct);
            if(bytes.Length is 0 or >10_000_000)throw new SystemSettingsApiException("Tài liệu xem trước vượt quá giới hạn.");
            return new(bytes,contract?".pdf":".html");
        }catch(HttpRequestException) {throw new SystemSettingsApiException("Không thể kết nối API để xem trước mẫu.");}
        catch(OperationCanceledException) when(!ct.IsCancellationRequested) {throw new SystemSettingsApiException("Tạo mẫu quá lâu. Vui lòng thử lại.");}
    }
    private async Task<T> Send<T>(HttpMethod method,string url,object? input,CancellationToken ct) {
        using var request = new HttpRequestMessage(method,url);
        if (method != HttpMethod.Get)
        {
            request.Options.Set(AuthenticatedHttpHandler.NoReplay, true);
        }
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",session.AccessToken);
        if(input is not null) request.Content = JsonContent.Create(input);
        try {
            using var response = await http.SendAsync(request,ct);
            if(!response.IsSuccessStatusCode) {
                Dictionary<string,string[]>? errors = null;
                if(response.StatusCode == HttpStatusCode.BadRequest) {
                    try { using var json=await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct),cancellationToken:ct);
                        if(json.RootElement.TryGetProperty("errors",out var fields)) errors=fields.Deserialize<Dictionary<string,string[]>>(); }
                    catch(JsonException) { }
                }
                throw new SystemSettingsApiException(response.StatusCode switch {
                    HttpStatusCode.Conflict=>"Cấu hình đã thay đổi. Tải lại để kiểm tra trước khi lưu.",
                    HttpStatusCode.Unauthorized=>"Phiên đăng nhập hết hạn. Vui lòng đăng nhập lại.",
                    HttpStatusCode.Forbidden=>"Tài khoản không có quyền truy cập cấu hình này.",
                    HttpStatusCode.BadRequest=>"Vui lòng kiểm tra các trường được đánh dấu.",
                    _=>"Không thể đọc/lưu cấu hình. Kiểm tra API và migration LOG-42 trước khi thử lại."
                },errors,response.StatusCode);
            }
            return await response.Content.ReadFromJsonAsync<T>(ct) ?? throw new SystemSettingsApiException("Dữ liệu cấu hình trả về không hợp lệ.");
        } catch(HttpRequestException) { throw new SystemSettingsApiException("Không thể kết nối API cấu hình."); }
        catch(JsonException) { throw new SystemSettingsApiException("Dữ liệu cấu hình trả về không hợp lệ."); }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested) {throw new SystemSettingsApiException("API phản hồi quá chậm. Tải lại cấu hình để kiểm tra kết quả trước khi lưu tiếp.");}
    }
}
