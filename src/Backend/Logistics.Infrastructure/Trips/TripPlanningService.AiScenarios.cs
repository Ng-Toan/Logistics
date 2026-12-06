using System.Security.Cryptography;
using System.Text.Json;
using Logistics.Application.TransportRequests;
using Logistics.Application.Trips;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;
using Logistics.Infrastructure.AiAssistant;

namespace Logistics.Infrastructure.Trips;

internal sealed partial class TripPlanningService
{
    internal async Task<AiTimePlan> PreviewAiRequestAsync(long requestId, AiPlanPreviewInput input, CancellationToken ct)
    {
        var manifest = await LoadAsync(requestId, null, ct);
        return await PreviewAiScenarioAsync(manifest, manifest.OriginalStartAt, "Request", manifest.RequestVersion, input, ct);
    }

    internal Task<AiTimePlan> PreviewAiProposalAsync(CreateTransportRequestDraftRequest payload,
        IRequestLocationConfirmationService locations, string fingerprint, long version, AiPlanPreviewInput input,
        IReadOnlyList<PlanningIssue> validationIssues, CancellationToken ct)
    {
        var graph = ProposalGraph.Create(payload, locations);
        var manifest = new Manifest(0, version, payload.RequestedDeliveryAt,
            graph.Stops.ToArray(), graph.CargoLots.ToArray(), null, fingerprint);
        return PreviewAiScenarioAsync(manifest, payload.RequestedPickupAt, "Proposal", version, input, ct, fingerprint, validationIssues);
    }

    private async Task<AiTimePlan> PreviewAiScenarioAsync(Manifest manifest, DateTimeOffset? originalStart,
        string sourceType, long version, AiPlanPreviewInput input, CancellationToken ct, string? proposalFingerprint = null,
        IReadOnlyList<PlanningIssue>? validationIssues = null)
    {
        var source = HashScenario(new { manifest.Basis, OriginalStart = originalStart?.ToUniversalTime(), proposalFingerprint });
        var scenario = HashScenario(new { Source = source, StartOverride = input.StartAt?.ToUniversalTime(),
            DesiredOverride = input.DesiredDeliveryAt?.ToUniversalTime(), TripTimeCalculator.PolicyVersion });
        var baseline = validationIssues is { Count: > 0 }
            ? TripTimeCalculator.Incomplete(source, manifest.Desired, validationIssues)
            : (await CalculateAsync(manifest, originalStart, ct)) with { Basis = source };
        var desired = input.DesiredDeliveryAt ?? manifest.Desired;
        var plan = !input.HasOverrides ? baseline with { Basis = scenario } : baseline.Outcome != "Calculated"
            ? TripTimeCalculator.Incomplete(scenario, desired, baseline.Issues)
            : TripTimeCalculator.Calculate(scenario, baseline.Stops.Select(s => (s.StopId, s.Kind, (decimal?)s.WeightKg)).ToArray(),
                baseline.Legs, input.StartAt ?? originalStart, desired, baseline.RouteSource!);
        // Both plans share one validated manifest/route result. All timing arithmetic remains in the shared calculator.
        return new(Guid.NewGuid(), input.HasOverrides ? "Trial" : "Original", sourceType, version,
            proposalFingerprint ?? source, originalStart, manifest.Desired, input, baseline, plan,
            plan.CompletionAt is { } finish && baseline.CompletionAt is { } originalFinish ? (finish - originalFinish).TotalSeconds : null,
            plan.CompletionAt is { } completion && manifest.Desired is { } originalDesired ? (completion - originalDesired).TotalSeconds : null,
            clock.GetUtcNow(), ["Chưa kiểm xe/tài xế/ca/lịch; chưa đặt lịch.", "Giờ thử chưa được khách đồng ý; chưa sửa hồ sơ."]);
    }
    private static string HashScenario<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}
