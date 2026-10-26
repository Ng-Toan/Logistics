using Logistics.Contracts.TransportRequests;

namespace Logistics.Application.TransportRequests;

public interface ITransportRequestExcelImportService
{
    Task<TransportRequestImportResult> ImportAsync(Stream file, CancellationToken cancellationToken = default);
}

// Only fixed, public messages: no library exceptions or document contents enter HTTP errors/logs.
public sealed class ExcelImportFileException(string code, string message, bool tooLarge = false) : Exception(message)
{
    public string Code { get; } = code;
    public bool TooLarge { get; } = tooLarge;
}
