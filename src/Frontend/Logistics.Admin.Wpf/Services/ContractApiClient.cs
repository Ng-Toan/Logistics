using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Logistics.Contracts.Contracts;
namespace Logistics.Admin.Wpf.Services;

internal sealed class ContractApiClient(HttpClient http,IAuthenticationSession session) : IContractApiClient
{
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    private HttpRequestMessage Request(HttpMethod method,string path,HttpContent? content=null,string? key=null)
    {
        if(string.IsNullOrEmpty(session.AccessToken))throw new AuthenticationApiException("Cần đăng nhập lại.");
        var request=new HttpRequestMessage(method,path){Content=content};request.Headers.Authorization=new("Bearer",session.AccessToken);
        if(key is not null){request.Headers.Add("Idempotency-Key",key);request.Options.Set(AuthenticatedHttpHandler.NoReplay,true);}return request;
    }
    private async Task<T> Send<T>(HttpRequestMessage request)
    {
        using(request)using(var response=await http.SendAsync(request))
        {
            if(!response.IsSuccessStatusCode)
            {
                var problem=await ApiProblemDetails.ReadAsync(response,default);
                Dictionary<string,string[]>? errors=null;
                try{using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());if(json.RootElement.TryGetProperty("errors",out var fields))errors=fields.Deserialize<Dictionary<string,string[]>>(Json);}catch(JsonException){}
                throw new AuthenticationApiException(problem.FirstValidationError??problem.Detail??"Không xử lý được hợp đồng.",response.StatusCode){ValidationErrors=errors};
            }
            return await response.Content.ReadFromJsonAsync<T>(Json)??throw new AuthenticationApiException("Kết quả rỗng; cần kiểm tra lại trước khi thử lưu.");
        }
    }
    public Task<ContractPage> ListAsync(string? search, int page, string? status = null) =>
        Send<ContractPage>(Request(HttpMethod.Get,
            $"api/contracts?search={Uri.EscapeDataString(search ?? "")}&page={page}&status={Uri.EscapeDataString(status ?? "")}"));
    public Task<ContractDetail> ReadAsync(long id)=>Send<ContractDetail>(Request(HttpMethod.Get,$"api/contracts/{id}"));
    public Task<ContractEvidenceLimits> LimitsAsync()=>Send<ContractEvidenceLimits>(Request(HttpMethod.Get,"api/contracts/limits"));
    public Task<ContractDetail> WriteAsync(long? id,string action,object input,string key)=>Send<ContractDetail>(Request(HttpMethod.Post,id.HasValue?$"api/contracts/{id}/{action}":"api/contracts",new StringContent(JsonSerializer.Serialize(input,input.GetType(),Json),Encoding.UTF8,"application/json"),key));
    public Task<ContractDetail> UploadAsync(long id,long version,string name,string mime,byte[] bytes,string key)
    {
        var form=new MultipartFormDataContent();form.Add(new StringContent(version.ToString(System.Globalization.CultureInfo.InvariantCulture)),"rowVersion");
        var file=new ByteArrayContent(bytes);file.Headers.ContentType=MediaTypeHeaderValue.Parse(mime);form.Add(file,"file",name);
        return Send<ContractDetail>(Request(HttpMethod.Post,$"api/contracts/{id}/evidence",form,key));
    }
    public async Task<byte[]> DownloadAsync(long id,long fileId)
    {
        using var request=Request(HttpMethod.Get,$"api/contracts/{id}/files/{fileId}");using var response=await http.SendAsync(request);
        if(!response.IsSuccessStatusCode){var problem=await ApiProblemDetails.ReadAsync(response,default);throw new AuthenticationApiException(problem.Detail??"Không tải được file.",response.StatusCode);}
        return await response.Content.ReadAsByteArrayAsync();
    }
    public Task<string> DepositAsync(long id)=>DepositStateAsync(id,false);
    public Task<string> CheckDepositAsync(long id)=>DepositStateAsync(id,true);
    private async Task<string> DepositStateAsync(long id,bool check)
    {
        var data=await Send<JsonElement>(Request(check?HttpMethod.Post:HttpMethod.Get,
            check?$"api/contracts/{id}/deposit/check":$"api/contracts/{id}/deposit"));
        if(data.GetProperty("contractId").GetInt64()!=id)throw new AuthenticationApiException("Trạng thái cọc không thuộc hợp đồng này.");
        var state=data.GetProperty("state").GetString()??"Chưa xác định";
        var paid=data.TryGetProperty("paidAt",out var paidAt)&&paidAt.ValueKind==JsonValueKind.String&&paidAt.TryGetDateTimeOffset(out var time)?time.ToOffset(TimeSpan.FromHours(7)).ToString("dd/MM/yyyy HH:mm"):"chưa có";
        var warning=data.TryGetProperty("requiresVerification",out var needs)&&needs.ValueKind==JsonValueKind.True?" · Cần tiếp tục đối soát.":"";
        return $"{state} · Thời điểm thanh toán thành công: {paid} (giờ Việt Nam){warning}";
    }
}
