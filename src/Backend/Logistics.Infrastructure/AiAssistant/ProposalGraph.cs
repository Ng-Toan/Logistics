using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;

namespace Logistics.Infrastructure.AiAssistant;

internal static class ProposalGraph
{
    // In-memory identities only. No attach/add/save and no synthetic confirmation times.
    public static TransportRequest Create(CreateTransportRequestDraftRequest input, IRequestLocationConfirmationService locations)
    {
        var graph = new TransportRequest { RequestedPickupAt = input.RequestedPickupAt, RequestedDeliveryAt = input.RequestedDeliveryAt };
        var keys = new Dictionary<Guid, long>();
        long number = 0;
        foreach (var s in input.Stops.OrderBy(s => s.SequenceNumber))
        {
            keys.TryAdd(s.ClientKey, ++number);
            graph.Stops.Add(new RequestStop { HandlingProvider = s.HandlingProvider, Id = number, StopType = s.StopType == "PICKUP" ? StopType.Pickup : StopType.Delivery,
                SequenceNumber = s.SequenceNumber, Address = s.Address, Latitude = s.Latitude ?? 0, Longitude = s.Longitude ?? 0,
                LocationConfirmedAt = s.Latitude is null || s.Longitude is null || string.IsNullOrEmpty(s.LocationConfirmationToken) ? null : locations.Validate(s) });
        }
        for (var i = 0; i < input.CargoLots.Count; i++)
        {
            var l = input.CargoLots[i];
            graph.CargoLots.Add(new CargoLot { Id = ++number, CargoCode = $"Lô {i + 1}", PickupStopId = keys.GetValueOrDefault(l.PickupStopKey, -1),
                DeliveryStopId = keys.GetValueOrDefault(l.DeliveryStopKey, -1), WeightKg = l.WeightKg ?? 0, Quantity = l.Quantity ?? 0 });
        }
        return graph;
    }
}
