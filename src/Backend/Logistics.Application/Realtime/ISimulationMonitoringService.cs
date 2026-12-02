using Logistics.Contracts.Realtime;
namespace Logistics.Application.Realtime;
public interface ISimulationMonitoringService
{
    Task<SimulationCapability> CapabilityAsync(long actor, CancellationToken ct);
    Task<SimulationSnapshot> SnapshotAsync(long actor, CancellationToken ct);
    Task<SimulationDetail> DetailAsync(long actor, long driver, CancellationToken ct);
    Task<(byte[] Bytes, Logistics.Contracts.Trips.ExecutionFile File)> EvidenceAsync(long actor, long driver, long trip, long file, CancellationToken ct);
}
