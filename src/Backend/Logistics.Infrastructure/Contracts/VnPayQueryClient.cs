using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Application.Contracts;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure.Contracts;

public sealed class VnPayQueryClient(HttpClient http, IOptions<VnPayOptions> settings, TimeProvider clock)
{
    public async Task<IReadOnlyDictionary<string, string>> QueryAsync(string reference,
        DateTimeOffset createdAt, CancellationToken ct)
    {
        var options = settings.Value;
        if (!options.IsReady) throw new ContractUnavailableException("VNPay chưa được cấu hình.");
        var request = VnPayProtocol.QueryRequest(options, reference, createdAt, clock.GetUtcNow(), options.QueryIpAddress);
        try
        {
            using var response = await http.PostAsJsonAsync(options.QueryUrl, request, ct);
            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: ct);
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                throw new ContractUnavailableException("Phản hồi QueryDR không hợp lệ; cần đối soát.");
            return json.RootElement.EnumerateObject().ToDictionary(p => p.Name,
                p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.ToString(),
                StringComparer.Ordinal);
        }
        catch (Exception e) when ((e is HttpRequestException or JsonException or TaskCanceledException)
            && !ct.IsCancellationRequested)
        {
            throw new ContractUnavailableException("Không thể xác minh giao dịch với VNPay lúc này; hãy thử lại sau.");
        }
    }
}
