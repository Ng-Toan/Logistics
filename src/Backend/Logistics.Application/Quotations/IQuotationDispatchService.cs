using Logistics.Contracts.Quotations;

namespace Logistics.Application.Quotations;

public interface IQuotationDispatchService
{
    Task<QuotationDispatchResponse> DispatchAsync(long actor, long id, string key, QuotationDispatchRequest input, bool resend, CancellationToken ct);
    Task<QuotationDeliveryResponse> DeliveryAsync(long id, CancellationToken ct);
}
public interface IQuotationCommandRunner
{
    Task<T> RunAsync<T>(long actor, string method, string path, string? key, object input,
        Func<long, Task<T>> execute, CancellationToken ct);
}

public sealed class QuotationDeliveryUnavailableException(string message) : Exception(message);
public sealed class QuotationReplayExpiredException() : Exception("Kết quả replay đã hết hạn; command cũ không được thực thi lại. Hãy kiểm tra bản ghi hiện tại.");

public interface IQuotationPayloadProtector
{
    void EnsureReady();
    string Protect(string payload);
    string Unprotect(string payload);
}
