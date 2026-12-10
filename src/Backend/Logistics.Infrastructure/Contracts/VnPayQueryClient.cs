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
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in json.RootElement.EnumerateObject())
            {
                if (!property.Name.StartsWith("vnp_", StringComparison.Ordinal))
                    continue;
                var value = property.Value.ValueKind switch
                {
                    JsonValueKind.String => property.Value.GetString()!,
                    JsonValueKind.Number => property.Value.GetRawText(),
                    JsonValueKind.Null => "",
                    _ => throw new ContractUnavailableException("Phản hồi QueryDR không hợp lệ; cần đối soát.")
                };
                if (!fields.TryAdd(property.Name, value))
                    throw new ContractUnavailableException("Phản hồi QueryDR không hợp lệ; cần đối soát.");
            }
            if (!fields.TryGetValue("vnp_ResponseCode", out var code) || code.Length != 2 || !code.All(char.IsAsciiDigit))
                throw new ContractUnavailableException("Phản hồi QueryDR không có mã hợp lệ; cần đối soát.");
            if (code != "00")
                throw new ContractUnavailableException($"QueryDR chưa xác minh được giao dịch (mã phản hồi {code}); cần đối soát.");
            return fields;
        }
        catch (Exception e) when ((e is HttpRequestException or JsonException or TaskCanceledException)
            && !ct.IsCancellationRequested)
        {
            throw new ContractUnavailableException("Không thể xác minh giao dịch với VNPay lúc này; hãy thử lại sau.");
        }
    }
}
