using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;
using Logistics.Infrastructure.AiAssistant;

namespace Logistics.Infrastructure.Trips;

internal sealed partial class TripPlanningService
{
    internal Task<PlanningResult> PreviewProposalAsync(CreateTransportRequestDraftRequest input,
        IRequestLocationConfirmationService locations, string fingerprint, CancellationToken ct)
    {
        var graph = ProposalGraph.Create(input, locations);
        return CalculateAsync(new Manifest(0, 0, input.RequestedDeliveryAt,
            graph.Stops.ToArray(), graph.CargoLots.ToArray(), null, fingerprint), input.RequestedPickupAt, ct);
    }
}
