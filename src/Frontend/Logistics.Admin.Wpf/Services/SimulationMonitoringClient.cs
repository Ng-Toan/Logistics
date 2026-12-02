using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Logistics.Contracts.Realtime;
namespace Logistics.Admin.Wpf.Services;
public interface ISimulationMonitoringClient
{
    Task<SimulationCapability> CapabilityAsync(CancellationToken ct);
    Task<SimulationSnapshot> SnapshotAsync(CancellationToken ct);
    Task<SimulationDetail> DetailAsync(long driver, CancellationToken ct);
    Task<byte[]> EvidenceAsync(long driver, long trip, long file, CancellationToken ct);
}
public sealed class SimulationMonitoringClient(HttpClient http, IAuthenticationSession session) : ISimulationMonitoringClient
{
    private async Task<HttpResponseMessage> Send(string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/simulation-monitoring" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",session.AccessToken);
        var response=await http.SendAsync(request,ct);
        if (!response.IsSuccessStatusCode) { var status=response.StatusCode;response.Dispose();throw new AuthenticationApiException("Không tải được giám sát mô phỏng. Kiểm tra quyền, cờ tính năng hoặc thử lại.",status); }
        return response;
    }
    private async Task<T> Get<T>(string path,CancellationToken ct) { using var r=await Send(path,ct);return await r.Content.ReadFromJsonAsync<T>(ct)??throw new HttpRequestException("Thiếu dữ liệu giám sát."); }
    public Task<SimulationCapability> CapabilityAsync(CancellationToken ct)=>Get<SimulationCapability>("/capability",ct);
    public Task<SimulationSnapshot> SnapshotAsync(CancellationToken ct)=>Get<SimulationSnapshot>("",ct);
    public Task<SimulationDetail> DetailAsync(long driver,CancellationToken ct)=>Get<SimulationDetail>($"/drivers/{driver}",ct);
    public async Task<byte[]> EvidenceAsync(long driver,long trip,long file,CancellationToken ct) { using var r=await Send($"/drivers/{driver}/trips/{trip}/evidence/{file}",ct);return await r.Content.ReadAsByteArrayAsync(ct); }
}
