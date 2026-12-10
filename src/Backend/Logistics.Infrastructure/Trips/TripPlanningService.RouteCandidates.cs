using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Application.Trips;
using Logistics.Contracts.Geospatial;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Trips;

internal sealed partial class TripPlanningService
{
    public async Task<RequestRouteSuggestion> SuggestRequestRouteAsync(long requestId, CancellationToken ct)
    {
        var manifest = await LoadAsync(requestId, null, ct);
        if (manifest.Stops.Any(stop => stop.LocationConfirmedAt is null))
            throw new BadRequestException("Cần tọa độ đã xác nhận tại mọi điểm.");
        var service = routeSuggestions ?? throw new BadRequestException("Chưa cấu hình dịch vụ đề xuất tuyến chung.");
        var request = CreateRouteRequest(manifest);
        return new(manifest.Stops.ToDictionary(stop => RequestPointKey(stop.Id), stop => stop.Id), await service.SuggestAsync(request, ct));
    }

    private static RouteSuggestionRequest CreateRouteRequest(Manifest manifest, Guid[]? keys = null, RouteOriginDto? origin = null) => new()
    {
        UseCompanyDepot = origin is null, Origin = origin,
        Stops = manifest.Stops.Select((stop, index) => new SuggestionStopDto(keys?[index] ?? RequestPointKey(stop.Id),
            stop.StopType.ToString(), new() { Latitude = (double)stop.Latitude, Longitude = (double)stop.Longitude })).ToList()
    };

    // Uses the same route service and the existing chain evaluator. A driver candidate is
    // never declared eligible from the default-depot comparison alone.
    internal async Task<(DriverPlanningResult Evaluation, PlanningResult? Plan)> PreviewDriverRouteAsync(
        Manifest manifest, PlanningResult plan, DriverPlanningResult initial, RouteSuggestionService suggestion, CancellationToken ct, int attempt = 0)
    {
        var connection = initial.Connections.FirstOrDefault(c => c.Direction is "Previous" or "ShiftStart");
        if (connection?.Legs is not { Count: > 0 } legs ||
            initial.Conditions?.Any(c => c.Outcome == "InsufficientData" && c.Code is not ("ConnectionTime" or "Shift")) == true)
            return (initial, null);
        var last = legs[^1];
        var context = new RouteOriginDto(connection.Mode == "Direct" ? "PreviousTrip" : "CompanyDepot",
            connection.Mode == "Direct" ? "Điểm kết thúc chuyến trước có căn cứ" : "Kho công ty · Chùa Vạn Đức",
            new() { Latitude = (double)last.FromLatitude, Longitude = (double)last.FromLongitude },
            connection.Mode == "Direct" ? $"{connection.TimeBasis}; chain {initial.ChainBasis}" : connection.CoordinateSource,
            true, last.DepartureAt, connection.TimeBasis);
        try
        {
            var request = CreateRouteRequest(manifest, origin: context);
            var comparison = await suggestion.SuggestObservedAsync(request, kind =>
                { if (kind == "Route") connectionProviderCalls++; else candidateMatrixCalls++; }, ct);
            var lookup = manifest.Stops.ToDictionary(s => RequestPointKey(s.Id));
            var working = manifest with { Stops = comparison.ProposedOrder.Select(key => lookup[key]).ToArray() };
            var candidate = await CalculateAsync(working, plan.StartAt, ct, ServiceRoute(comparison.ProposedRoute, context));
            candidate = PlanningOriginCalculator.Attach(candidate, context, comparison.ProposedOriginLeg, "SelectedDriverOriginAndServiceStops");
            var trip = new Trip { RequestId = working.RequestId, ExecutionStartAt = candidate.StartAt?.ToUniversalTime(),
                ExecutionCompletionAt = candidate.CompletionAt?.ToUniversalTime(), OccupiedUntil = candidate.OccupiedUntil?.ToUniversalTime(),
                PlanningBasis = working.Basis, PlanningSnapshot = JsonSerializer.Serialize(candidate), PlanningPolicyVersion = candidate.PolicyVersion };
            var driver = await db.Drivers.AsNoTracking().SingleAsync(d => d.Id == initial.DriverId, ct);
            var evaluation = await EvaluateAsync(trip, driver, working, ct, requireDispatch: false);
            // Re-evaluation can change the policy-selected origin when the first pickup moves.
            // Such a candidate cannot claim optimization from its now-obsolete origin.
            var checkedConnection = evaluation.Connections.FirstOrDefault(c => c.Direction is "Previous" or "ShiftStart");
            if (checkedConnection?.Mode != connection.Mode)
            {
                if (attempt == 0 && checkedConnection?.Legs is { Count: > 0 })
                    return await PreviewDriverRouteAsync(working, candidate, evaluation, suggestion, ct, attempt + 1);
                return (evaluation with { Outcome = "InsufficientData", Issues = evaluation.Issues.Append(
                    new PlanningIssue("OriginChanged", "Ngữ cảnh nối chuyến thay đổi khi đổi thứ tự; cần đánh giá lại, chưa kết luận phương án theo tài xế.")).ToArray() }, null);
            }
            candidate = candidate with { Basis = HashScenario(new { Source = working.Basis, Origin = context,
                evaluation.ChainBasis, candidate.StartAt, candidate.DesiredDeliveryAt,
                Order = candidate.Stops.Select(stop => stop.StopId), candidate.PolicyVersion }) };
            return (evaluation, candidate);
        }
        catch (Exception error) when (error is GeoProviderException or BadRequestException)
        {
            return (initial with { Outcome = "InsufficientData", Issues = initial.Issues.Append(
                new PlanningIssue("DriverRoute", "Chưa so sánh được tuyến theo ngữ cảnh xuất phát tài xế.")).ToArray() }, null);
        }
    }
}
