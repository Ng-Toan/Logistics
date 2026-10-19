using Logistics.Contracts.TransportRequests;

namespace Logistics.Application.TransportRequests;

public static class TransportRequestResponseCorrelation
{
    public static TransportRequestDetailResponse Apply(TransportRequestDetailResponse result,
        IReadOnlyDictionary<long, Guid> stopKeys, IReadOnlyDictionary<long, Guid> lotKeys) => result with
    {
        Stops = result.Stops.Select(s => s with { ClientKey = stopKeys[s.Id] }).ToArray(),
        CargoLots = result.CargoLots.Select(l => l with { ClientKey = lotKeys[l.Id] }).ToArray()
    };
}
