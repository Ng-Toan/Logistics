using System.Security.Cryptography;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Application.TransportRequests;
using Logistics.Application.Trips;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.Geospatial;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;
using Logistics.Infrastructure.AiAssistant;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Trips;

internal sealed partial class TripPlanningService
{
    internal async Task<AiTimePlan> PreviewAiRequestAsync(long requestId, AiPlanPreviewInput input,
        IServiceAreaValidator area, RouteSuggestionService suggestion, CancellationToken ct, AiTimePlan? reference = null)
    {
        var manifest = await LoadAsync(requestId, null, ct);
        return await PreviewAiScenarioAsync(manifest, manifest.OriginalStartAt, "Request", input, area, suggestion, ct, reference: reference);
    }

    internal Task<AiTimePlan> PreviewAiProposalAsync(CreateTransportRequestDraftRequest payload,
        IRequestLocationConfirmationService locations, string fingerprint, long version, AiPlanPreviewInput input,
        IReadOnlyList<PlanningIssue> validationIssues, IServiceAreaValidator area, RouteSuggestionService suggestion, CancellationToken ct,
        AiTimePlan? reference = null)
    {
        var graph = ProposalGraph.Create(payload, locations);
        var manifest = new Manifest(0, version, payload.RequestedDeliveryAt,
            graph.Stops.ToArray(), graph.CargoLots.ToArray(), null, fingerprint);
        var keys = payload.Stops.OrderBy(stop => stop.SequenceNumber).Select(stop => stop.ClientKey).ToArray();
        return PreviewAiScenarioAsync(manifest, payload.RequestedPickupAt, "Proposal", input, area, suggestion, ct,
            fingerprint, validationIssues, keys, reference);
    }

    private async Task<AiTimePlan> PreviewAiScenarioAsync(Manifest manifest, DateTimeOffset? originalStart,
        string sourceType, AiPlanPreviewInput input, IServiceAreaValidator area, RouteSuggestionService suggestion, CancellationToken ct,
        string? proposalFingerprint = null, IReadOnlyList<PlanningIssue>? validationIssues = null, Guid[]? clientKeys = null, AiTimePlan? reference = null)
    {
        var defaultOrigin = suggestion.CompanyDepot;
        var source = HashScenario(new { manifest.Basis, OriginalStart = originalStart?.ToUniversalTime(), proposalFingerprint, Origin = defaultOrigin });
        var points = manifest.Stops.Select((stop, index) =>
        {
            ct.ThrowIfCancellationRequested();
            var confirmed = stop.LocationConfirmedAt.HasValue && stop.Latitude is >= -90 and <= 90 && stop.Longitude is >= -180 and <= 180;
            ServiceAreaResult? areaResult = confirmed ? area.Validate(new((double)stop.Latitude, (double)stop.Longitude)) : null;
            return new AiPlanPoint(stop.Id, clientKeys?[index], stop.StopType.ToString(), stop.Address, confirmed,
                areaResult?.IsInServiceArea, areaResult?.BoundaryVersion, areaResult?.Warning);
        }).ToArray();
        if (reference is not null)
        {
            manifest = ResolveReferencedManifest(manifest, source, sourceType, proposalFingerprint, reference, points, validationIssues);
            if (!input.SuggestOrder)
                return await PreviewReferencedAiScenarioAsync(manifest, input, reference, points, ct);
        }

        var routeCalls = 0;
        var matrixCalls = 0;
        var connectionsBefore = connectionProviderCalls;
        var matricesBefore = candidateMatrixCalls;
        var desired = input.DesiredDeliveryAt ?? reference?.Plan.DesiredDeliveryAt ?? manifest.Desired;
        var start = input.StartAt ?? reference?.Plan.StartAt ?? originalStart;
        var working = manifest;
        AiPlanRoute? route = null;
        RouteSuggestionResponse? comparison = null;
        string? routeNote = null;
        if (input.SuggestOrder)
        {
            if (reference is { Plan.Outcome: not "Calculated" })
                routeNote = "Phương án tham chiếu chưa có tuyến và mốc thực hiện đã xác minh; chưa đủ căn cứ tối ưu từ phương án này.";
            else if (points.Length < 2 || points.Any(point => !point.LocationConfirmed))
                routeNote = "Cần ít nhất hai điểm và tọa độ đã xác nhận của mọi điểm để đề xuất thứ tự.";
            else
            {
                // Stable identity for each occurrence. The proposal key is already a UUID;
                // persisted IDs have a stable one-to-one encoding within the request.
                var pointKeys = points.ToDictionary(point => point.StopId, point => point.ClientKey ?? RequestPointKey(point.StopId));
                var keys = manifest.Stops.Select(stop => pointKeys[stop.Id]).ToArray();
                var routeRequest = CreateRouteRequest(manifest, keys);
                try
                {
                    comparison = await suggestion.SuggestObservedAsync(routeRequest, kind =>
                    {
                        if (kind == "Route") routeCalls++; else matrixCalls++;
                    }, ct);
                    var ids = keys.Select((key, index) => (key, stop: manifest.Stops[index])).ToDictionary(item => item.key, item => item.stop);
                    working = manifest with { Stops = comparison.ProposedOrder.Select(key => ids[key]).ToArray() };
                    route = new(manifest.Stops.Select(stop => stop.Id).ToArray(), working.Stops.Select(stop => stop.Id).ToArray(),
                        comparison.OriginalRoute.DistanceMeters, comparison.ProposedRoute.DistanceMeters,
                        comparison.OriginalRoute.DurationSeconds, comparison.ProposedRoute.DurationSeconds, comparison.IsImproved, comparison.Method,
                        comparison.DistanceDeltaMeters, comparison.DurationDeltaSeconds);
                    routeNote = comparison.IsImproved ? "Tìm thấy thứ tự điểm tốt hơn theo tiêu chí của bộ đề xuất tuyến."
                        : "Chưa tìm được tuyến tốt hơn. Giữ thứ tự hiện hành.";
                }
                catch (BadRequestException error) { routeNote = error.Message; }
                catch (GeoProviderException error) { routeNote = "Chưa đủ căn cứ so sánh tuyến. " + error.Message; }
            }
        }

        var scenario = HashScenario(new { Source = source, Reference = reference?.Id, StartOverride = start?.ToUniversalTime(),
            DesiredOverride = desired?.ToUniversalTime(), input.AreaOnly, Order = working.Stops.Select(stop => stop.Id),
            TripTimeCalculator.PolicyVersion });
        var baseline = reference is not null && comparison is null ? reference.Plan : input.AreaOnly
            ? TripTimeCalculator.Incomplete(source, manifest.Desired, [])
            : validationIssues is { Count: > 0 }
                ? TripTimeCalculator.Incomplete(source, manifest.Desired, validationIssues)
                : (await CalculateAsync(manifest with { Desired = reference?.Plan.DesiredDeliveryAt ?? manifest.Desired }, reference?.Plan.StartAt ?? originalStart,
                    ct, ServiceRoute(comparison?.OriginalRoute, comparison?.Origin), () => routeCalls++)) with { Basis = source };
        var plan = comparison is not null && baseline.Outcome == "Calculated"
            ? (await CalculateAsync(working with { Desired = desired }, start, ct, ServiceRoute(comparison!.ProposedRoute, comparison.Origin))) with { Basis = scenario }
            : !input.HasOverrides ? baseline with { Basis = scenario }
            : baseline.Outcome != "Calculated" ? TripTimeCalculator.Incomplete(scenario, desired, baseline.Issues)
            : TripTimeCalculator.Calculate(scenario, baseline.Stops.Select(stop => (stop.StopId, stop.Kind, (decimal?)stop.WeightKg)).ToArray(),
                baseline.Legs, start, desired, baseline.RouteSource!);

        if (comparison is not null)
        {
            baseline = PlanningOriginCalculator.Attach(baseline, comparison.Origin!, comparison.OriginalOriginLeg, "OriginAndServiceStops");
            plan = PlanningOriginCalculator.Attach(plan, comparison.Origin!, comparison.ProposedOriginLeg, "OriginAndServiceStops");
        }
        else if (baseline.Origin is { } baselineOrigin)
            plan = PlanningOriginCalculator.Attach(plan, baselineOrigin.Context, baselineOrigin.Leg);
        if (!input.AreaOnly)
        {
            if (baseline.Origin is null) baseline = PlanningOriginCalculator.Attach(baseline, defaultOrigin, null);
            if (plan.Origin is null) plan = PlanningOriginCalculator.Attach(plan, defaultOrigin, null);
        }
        var optimization = !input.SuggestOrder ? "NotRequested" : comparison is not null && plan.Outcome == "Calculated" ? "Completed" : "Incomplete";
        if (optimization == "Incomplete")
        {
            routeNote = "Chưa hoàn tất tối ưu. " + (routeNote ?? "Chưa đủ căn cứ tuyến/thời gian để so sánh.");
            plan = plan with { Issues = plan.Issues.Append(new PlanningIssue("OptimizationIncomplete", routeNote)).ToArray() };
        }

        var (driverOutcome, checkedAt, drivers) = input.CheckDrivers
            ? optimization == "Incomplete" ? ("InsufficientData", (DateTimeOffset?)clock.GetUtcNow(), Array.Empty<AiPlanDriver>())
                : await CheckAiDriversAsync(working, plan, ct)
            : ("NotChecked", (DateTimeOffset?)null, Array.Empty<AiPlanDriver>());
        var weight = KnownCargoWeight(manifest.Lots);
        var shiftCovered = input.CheckDrivers && plan.Outcome == "Calculated" ?
            await DriversCoveringExecution(plan.StartAt, plan.CompletionAt).CountAsync(ct) : 0;
        var assessment = new AiPlanAssessment(points, weight, null, route, routeNote, driverOutcome, checkedAt, drivers,
            routeCalls + connectionProviderCalls - connectionsBefore, matrixCalls + candidateMatrixCalls - matricesBefore, drivers.Length,
            plan.Outcome == "Calculated" ? plan.Legs.Sum(leg => leg.DistanceMeters) : null)
        { OptimizationOutcome = optimization, ComparedScenarioId = input.SuggestOrder ? reference?.Id : null,
            DriverPolicyVersion = PlanningPolicy.DriverCandidateVersion, ShiftCoveredCount = shiftCovered,
            OutsideShiftCount = input.CheckDrivers && plan.Outcome == "Calculated" ? await db.Drivers.CountAsync(ct) - shiftCovered : 0 };
        var uncheckedConditions = input.CheckDrivers
            ? DriverAssessmentNotes
            : ["Chưa kiểm xe, tài xế và ca. Chưa đặt lịch."];
        var effectiveInput = reference is null ? input : input with { StartAt = input.StartAt ?? reference.Overrides.StartAt,
            DesiredDeliveryAt = input.DesiredDeliveryAt ?? reference.Overrides.DesiredDeliveryAt, ScenarioId = reference.Id };
        return new(Guid.NewGuid(), input.HasOverrides || route is { Improved: true } ? "Trial" : reference?.Kind ?? "Original", sourceType, manifest.RequestVersion,
            proposalFingerprint ?? source, originalStart, manifest.Desired, effectiveInput, baseline, plan,
            plan.CompletionAt is { } finish && baseline.CompletionAt is { } originalFinish ? (finish - originalFinish).TotalSeconds : null,
            plan.CompletionAt is { } completion && manifest.Desired is { } originalDesired ? (completion - originalDesired).TotalSeconds : null,
            clock.GetUtcNow(), uncheckedConditions, Assessment: assessment) { CapacityPolicyVersion = PlanningPolicy.CapacityVersion };
    }

    private static readonly string[] DriverAssessmentNotes =
        ["Đánh giá tại thời điểm kiểm tra. Chưa giữ chỗ, chưa phân công. Khi phân công thật, hệ thống sẽ kiểm lại.",
         "Tài xế được kiểm theo đúng thứ tự và giờ của phương án này. Vị trí xuất phát/nối chuyến kiểm riêng bằng căn cứ tài xế; không tự đổi thứ tự hoặc tối ưu toàn chuỗi."];

    private static RouteResponse? ServiceRoute(RouteResponse? route, RouteOriginDto? origin)
    {
        if (route is null || origin is null) return route;
        var legs = route.Legs!.Skip(1).Select((leg, index) => leg with { FromIndex = index, ToIndex = index + 1 }).ToArray();
        return route with { DistanceMeters = legs.Sum(leg => leg.DistanceMeters), DurationSeconds = legs.Sum(leg => leg.DurationSeconds),
            Legs = legs, ServiceAreaChecks = route.ServiceAreaChecks.Skip(1).ToArray() };
    }

    private Manifest ResolveReferencedManifest(Manifest manifest, string source, string sourceType, string? proposalFingerprint,
        AiTimePlan reference, AiPlanPoint[] points, IReadOnlyList<PlanningIssue>? validationIssues)
    {
        if (reference.SourceType != sourceType || reference.SourceFingerprint != (proposalFingerprint ?? source) || reference.SourceVersion != manifest.RequestVersion ||
            !reference.IsCurrentPolicy
            || reference.Assessment is not { } previous ||
            HashScenario(reference.Plan.Origin?.Context) != HashScenario(new CompanyDepotSource(Depot).Read()))
            throw new ConflictException("Nguồn hoặc chính sách của phương án đã đổi.");
        var plan = reference.Plan;
        var currentOrder = manifest.Stops.ToDictionary(stop => stop.Id);
        if (plan.Outcome == "Calculated" && (plan.Stops.Count != manifest.Stops.Length ||
            plan.Stops.Select(stop => stop.StopId).Distinct().Count() != manifest.Stops.Length ||
            plan.Stops.Any(stop => !currentOrder.ContainsKey(stop.StopId))))
            throw new ConflictException("Thứ tự điểm của phương án không khớp nguồn.");
        var working = plan.Outcome == "Calculated"
            ? manifest with { Stops = plan.Stops.Select(stop => currentOrder[stop.StopId]).ToArray() }
            : manifest;
        if (plan.Outcome == "Calculated" && (points.Any(point => !point.LocationConfirmed) || validationIssues is { Count: > 0 }))
            throw new ConflictException("Nguồn hiện tại thiếu căn cứ để tiếp tục dùng tuyến tham chiếu.");
        return working;
    }

    private async Task<AiTimePlan> PreviewReferencedAiScenarioAsync(Manifest working,
        AiPlanPreviewInput input, AiTimePlan reference, AiPlanPoint[] points, CancellationToken ct)
    {
        var plan = reference.Plan;
        var previous = reference.Assessment!;
        if (input.HasOverrides)
        {
            if (plan.Outcome != "Calculated" || string.IsNullOrWhiteSpace(plan.RouteSource))
                throw new ConflictException("Cần phương án có chặng tuyến đã xác minh để thử giờ mới.");
            var start = input.StartAt ?? plan.StartAt;
            var desired = input.DesiredDeliveryAt ?? plan.DesiredDeliveryAt;
            var basis = HashScenario(new { Source = reference.SourceFingerprint, Reference = reference.Id, PreviousBasis = plan.Basis,
                Start = start?.ToUniversalTime(), Desired = desired?.ToUniversalTime(), TripTimeCalculator.PolicyVersion });
            var origin = plan.Origin;
            plan = TripTimeCalculator.Calculate(basis, plan.Stops.Select(stop => (stop.StopId, stop.Kind, (decimal?)stop.WeightKg)).ToArray(),
                plan.Legs, start, desired, plan.RouteSource);
            if (origin is not null) plan = PlanningOriginCalculator.Attach(plan, origin.Context, origin.Leg, origin.OptimizationScope);
            if (plan.Outcome != "Calculated")
                throw new ConflictException("Không tính được với mốc giờ hoặc dữ liệu chặng tuyến đã chọn. Kiểm tra lại phương án và giờ thử.");
        }

        var before = connectionProviderCalls;
        var (outcome, checkedAt, drivers) = input.CheckDrivers
            ? await CheckAiDriversAsync(working, plan, ct)
            : ("NotChecked", (DateTimeOffset?)null, Array.Empty<AiPlanDriver>());
        var shiftCovered = input.CheckDrivers && plan.Outcome == "Calculated" ?
            await DriversCoveringExecution(plan.StartAt, plan.CompletionAt).CountAsync(ct) : 0;
        return reference with
        {
            Id = Guid.NewGuid(),
            Kind = input.HasOverrides ? "Trial" : reference.Kind,
            CalculatedAt = clock.GetUtcNow(),
            Plan = plan,
            Overrides = reference.Overrides with
            {
                StartAt = input.StartAt ?? reference.Overrides.StartAt,
                DesiredDeliveryAt = input.DesiredDeliveryAt ?? reference.Overrides.DesiredDeliveryAt,
                CheckDrivers = input.CheckDrivers, SuggestOrder = false, ScenarioId = reference.Id, UseOriginal = false
            },
            CompletionDifferenceSeconds = plan.CompletionAt is { } finish && reference.Baseline.CompletionAt is { } originalFinish
                ? (finish - originalFinish).TotalSeconds : null,
            OriginalDeliveryDifferenceSeconds = plan.CompletionAt is { } completion && reference.OriginalDesiredDeliveryAt is { } originalDesired
                ? (completion - originalDesired).TotalSeconds : null,
            UncheckedConditions = input.CheckDrivers ? DriverAssessmentNotes : ["Chưa kiểm xe, tài xế và ca. Chưa đặt lịch."],
            Assessment = previous with
            {
                Points = points, DriverOutcome = outcome, DriversCheckedAt = checkedAt, Drivers = drivers, OptimizationOutcome = "NotRequested",
                DriverPolicyVersion = PlanningPolicy.DriverCandidateVersion, ShiftCoveredCount = shiftCovered,
                DriverCount = drivers.Length, RoutingCalls = connectionProviderCalls - before, MatrixCalls = 0,
                OutsideShiftCount = input.CheckDrivers && plan.Outcome == "Calculated" ?
                    await db.Drivers.CountAsync(ct) - shiftCovered : 0
            }
        };
    }

    private async Task<(string Outcome, DateTimeOffset? CheckedAt, AiPlanDriver[] Drivers)> CheckAiDriversAsync(
        Manifest manifest, PlanningResult plan, CancellationToken ct)
    {
        var checkedAt = clock.GetUtcNow();
        if (plan.Outcome != "Calculated" || plan.StartAt is null || plan.CompletionAt is null || plan.OccupiedUntil is null)
            return ("InsufficientData", checkedAt, []);
        if (!new CompanyDepotSource(Depot).Read().Verified) return ("InsufficientData", checkedAt, []);
        var evaluations = await AssessRequestCandidatesAsync(manifest, plan, ct);
        var vehicles = await db.VehicleTypes.AsNoTracking().ToDictionaryAsync(v => v.Id, v => v.MaximumWeightKg, ct);
        var candidates = new List<AiPlanDriver>();
        foreach (var evaluation in evaluations)
        {
            var driver = evaluation;
            PlanningResult? candidate = null;
            candidates.Add(new(driver.DriverCode, driver.Name, driver.VehicleTypeName,
                driver.Outcome, driver.Issues.Select(issue => issue.Message).Concat((driver.Warnings ?? []).Select(warning => warning.Message))
                    .Distinct().ToArray(), candidate, driver.ChainBasis,
                driver.VehicleTypeId is { } vehicleId && vehicles.TryGetValue(vehicleId, out var kg) ? kg : null));
        }
        var drivers = candidates.ToArray();
        var outcome = drivers.Length == 0 ? "NoEligibleDrivers" : drivers.Any(driver => driver.Outcome == "Eligible") ? "Eligible"
            : drivers.Any(driver => driver.Outcome == "InsufficientData") ? "InsufficientData" : "NoEligibleDrivers";
        return (outcome, checkedAt, drivers);
    }

    private static Guid RequestPointKey(long id)
    {
        Span<byte> value = stackalloc byte[16];
        value.Clear();
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(value, id);
        return new Guid(value);
    }

    private static string HashScenario<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}
