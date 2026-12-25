using Logistics.Contracts.Trips;

namespace Logistics.Application.Trips;

public interface ITripExecutionService
{
    Task<IReadOnlyList<ExecutionProgress>> ListAsync(long actor, CancellationToken ct);
    Task<DriverTripHistoryPage> HistoryAsync(long actor, DriverTripHistoryQuery query, CancellationToken ct);
    Task<ExecutionProgress> ReadAsync(long actor, long trip, CancellationToken ct);
    Task<GpsJourney> ReadGpsJourneyAsync(long actor, long trip, CancellationToken ct);
    Task<ExecutionProgress> CommandAsync(long actor, long trip, string action, long? stop, object input, CancellationToken ct);
    Task<ExecutionFile> UploadAsync(long actor, long trip, long? stop, string name, string mime, byte[] bytes, CancellationToken ct);
    Task<(byte[] Bytes, ExecutionFile File)> DownloadAsync(long actor, long trip, long file, CancellationToken ct);
}

public sealed class GpsSimulationOptions
{
    public bool Enabled { get; set; }
}

public sealed class CompanyHandoverOptions
{
    public const string Address = "502 Đ. Tô Ngọc Vân, Tam Bình, Hồ Chí Minh, Việt Nam.";
    public decimal? Latitude { get; set; }
    public decimal? Longitude { get; set; }
    public string? VerificationSource { get; set; }
    public bool Verified => Latitude is >= -90 and <= 90 && Longitude is >= -180 and <= 180
        && !(Latitude == 0 && Longitude == 0) && !string.IsNullOrWhiteSpace(VerificationSource);
}
