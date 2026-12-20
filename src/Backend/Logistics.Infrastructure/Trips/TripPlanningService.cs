using System.Security.Cryptography;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Application.Trips;
using Logistics.Contracts.Geospatial;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure.Trips;

internal sealed partial class TripPlanningService(LogisticsDbContext db, IRoutingService routing, TimeProvider clock,
    IOptions<CompanyHandoverOptions>? company = null, RouteSuggestionService? routeSuggestions = null) : ITripPlanningService
{
    private CompanyHandoverOptions Depot => company?.Value ?? new();
    private readonly Dictionary<string, RouteCalculationResult> connectionRoutes = new();
    private int connectionProviderCalls;
    private int candidateMatrixCalls;

    private async Task<RouteCalculationResult> ConnectionRouteAsync(GeoCoordinate from, GeoCoordinate to, bool allowProvider, CancellationToken token)
    {
        var key = JsonSerializer.Serialize(new[] { from, to });
        if (connectionRoutes.TryGetValue(key, out var cached)) return cached;
        if (!allowProvider) throw new GeoProviderException(GeoFailure.InvalidResponse);
        connectionProviderCalls++;
        var route = await routing.CalculateAsync([from, to], token);
        connectionRoutes[key] = route;
        return route;
    }
    internal sealed record Manifest(long RequestId, long RequestVersion, DateTimeOffset? Desired,
        RequestStop[] Stops, CargoLot[] Lots, TripStop[]? TripStops, string? DepotBasis = null, DateTimeOffset? OriginalStartAt = null)
    {
        public string Basis => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            { PolicyVersion = TripTimeCalculator.PolicyVersion, CapacityPolicyVersion = PlanningPolicy.CapacityVersion, Manifest = WeightBasis, DepotBasis })));
        private string WeightBasis => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = 1, RequestId, RequestVersion, Desired,
            Stops = Stops.Select(s => new { s.Id, s.StopType, s.SequenceNumber, s.Latitude, s.Longitude, s.LocationConfirmedAt }),
            Lots = Lots.Select(l => new { l.Id, l.PickupStopId, l.DeliveryStopId, l.Quantity, l.WeightKg }),
            TripStops = TripStops?.Select(s => new { s.Id, s.RequestStopId, s.StopType, s.PlannedSequence, s.Latitude, s.Longitude })
        })));
        // Preserve historical time/connection evidence without reusing old capacity conclusions.
        public string PreviousBasis => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            { PolicyVersion = 2, Manifest = LegacyBasis, DepotBasis })));
        public string LegacyBasis => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = 1, RequestId, RequestVersion, Desired,
            Stops = Stops.Select(s => new { s.Id, s.StopType, s.SequenceNumber, s.Latitude, s.Longitude, s.LocationConfirmedAt }),
            Lots = Lots.Select(l => new { l.Id, l.PickupStopId, l.DeliveryStopId, l.Quantity, l.WeightKg, l.VolumeM3 }),
            TripStops = TripStops?.Select(s => new { s.Id, s.RequestStopId, s.StopType, s.PlannedSequence, s.Latitude, s.Longitude })
        })));
    }

    internal async Task<Manifest> LoadAsync(long requestId, long? tripId, CancellationToken token)
    {
        var request = await db.TransportRequests.AsNoTracking().SingleOrDefaultAsync(r => r.Id == requestId && r.DeletedAt == null, token)
            ?? throw new NotFoundException("Không tìm thấy yêu cầu.");
        var stops = await db.RequestStops.AsNoTracking().Where(s => s.RequestId == requestId)
            .OrderBy(s => s.SequenceNumber).ThenBy(s => s.Id).ToArrayAsync(token);
        var lots = await db.CargoLots.AsNoTracking().Where(l => l.RequestId == requestId).OrderBy(l => l.Id).ToArrayAsync(token);
        var tripStops = tripId is { } id ? await db.TripStops.AsNoTracking().Where(s => s.TripId == id)
            .OrderBy(s => s.PlannedSequence).ThenBy(s => s.Id).ToArrayAsync(token) : null;
        var planningVersion=request.RowVersion;
        if(tripId is {} plannedTrip&&db.Database.IsNpgsql())
            planningVersion=await StatusOnlyPlanningVersionAsync(requestId,plannedTrip,request.RowVersion,token);
        return new(requestId, planningVersion, request.RequestedDeliveryAt, stops, lots, tripStops,
            JsonSerializer.Serialize(new { Depot.Verified, Depot.Latitude, Depot.Longitude, Depot.VerificationSource }), request.RequestedPickupAt);
    }

    // Keep the stored plan/hash intact. Only a contiguous, audited chain of status-only
    // request updates at assignment/departure may reuse its original revision. All actual manifest
    // fields are still fingerprinted; any unaccounted request revision keeps the plan stale.
    private Task<long> StatusOnlyPlanningVersionAsync(long request,long trip,long current,CancellationToken ct)=>
        db.Database.SqlQuery<long>($"""
            WITH events AS (
             SELECT CASE WHEN jsonb_typeof(metadata->'versionBefore')='number' AND metadata->>'versionBefore' ~ '^[0-9]+$' AND length(metadata->>'versionBefore')<=19
               THEN CASE WHEN (metadata->>'versionBefore')::numeric<=9223372036854775807 THEN (metadata->>'versionBefore')::bigint END END AS b,
              CASE WHEN jsonb_typeof(metadata->'versionAfter')='number' AND metadata->>'versionAfter' ~ '^[0-9]+$' AND length(metadata->>'versionAfter')<=19
               THEN CASE WHEN (metadata->>'versionAfter')::numeric<=9223372036854775807 THEN (metadata->>'versionAfter')::bigint END END AS a
             FROM public.audit_logs WHERE entity_type='TRANSPORT_REQUEST' AND entity_id={request}
              AND action='REQUEST_FULFILLMENT_STATUS' AND actor_type IN('ADMIN','DRIVER') AND actor_account_id IS NOT NULL
              AND metadata->>'from' IN('READY_FOR_DISPATCH','DISPATCHED','IN_PROGRESS','COMPLETED','CLOSED')
              AND metadata->>'to' IN('READY_FOR_DISPATCH','DISPATCHED','IN_PROGRESS','COMPLETED','CLOSED')
              AND EXISTS(SELECT 1 FROM public.trips WHERE trip_id={trip} AND request_id={request})
            ) SELECT CASE WHEN count(*)>0 AND count(DISTINCT b)=count(*) AND min(b)::numeric+count(*)={current}
              AND max(a)={current} AND bool_and(b IS NOT NULL AND a IS NOT NULL AND a::numeric=b::numeric+1)
             THEN min(b) ELSE {current} END AS "Value" FROM events
            """).SingleAsync(ct);

    public async Task<PlanningResult> PreviewRequestAsync(long requestId, DateTimeOffset? start, CancellationToken token)
        => await CalculateAsync(await LoadAsync(requestId, null, token), start, token);

    public async Task<IReadOnlyList<DriverPlanningResult>> RequestCandidatesAsync(long requestId, DateTimeOffset? start, CancellationToken token)
    {
        var manifest = await LoadAsync(requestId, null, token);
        var plan = await CalculateAsync(manifest, start, token);
        return await AssessRequestCandidatesAsync(manifest, plan, token);
    }

    private async Task<IReadOnlyList<DriverPlanningResult>> AssessRequestCandidatesAsync(Manifest manifest, PlanningResult plan, CancellationToken token)
    {
        var trip = new Trip { RequestId = manifest.RequestId, ExecutionStartAt = plan.StartAt?.ToUniversalTime(),
            ExecutionCompletionAt = plan.CompletionAt?.ToUniversalTime(), OccupiedUntil = plan.OccupiedUntil?.ToUniversalTime(),
            PlanningBasis = manifest.Basis, PlanningSnapshot = JsonSerializer.Serialize(plan), PlanningPolicyVersion = plan.PolicyVersion };
        var results = new List<DriverPlanningResult>();
        var candidateQuery = plan.Outcome == "Calculated" && plan.StartAt.HasValue && plan.CompletionAt.HasValue
            ? DriversCoveringExecution(plan.StartAt, plan.CompletionAt) : db.Drivers.AsNoTracking();
        foreach (var driver in await candidateQuery.OrderBy(d => d.Id).ToArrayAsync(token))
            results.Add(await EvaluateAsync(trip, driver, manifest, token, requireDispatch: false));
        return results;
    }

    // The same published shift interval as EvaluateAsync: execution, not occupied buffer.
    private IQueryable<Driver> DriversCoveringExecution(DateTimeOffset? start, DateTimeOffset? completion)
    {
        var beginUtc = start?.ToUniversalTime(); var finishUtc = completion?.ToUniversalTime();
        return db.Drivers.AsNoTracking().Where(d => beginUtc != null && finishUtc != null &&
            db.WorkScheduleEntries.Any(e => e.DriverId == d.Id && e.EntryType == ScheduleEntryType.Shift &&
                e.WorkSchedule.Status == WorkScheduleStatus.Published && e.StartAt <= beginUtc && e.EndAt >= finishUtc));
    }

    public async Task<PlanningResult> PreviewTripAsync(long tripId, CancellationToken token)
    {
        var trip = await db.Trips.AsNoTracking().SingleOrDefaultAsync(t => t.Id == tripId, token)
            ?? throw new NotFoundException("Không tìm thấy chuyến.");
        return await CalculateAsync(await LoadAsync(trip.RequestId, trip.Id, token), trip.ExecutionStartAt ?? trip.PlannedStartAt, token);
    }

    public async Task<TripPlanningReadResponse> ReadTripPlanAsync(long tripId, CancellationToken token)
    {
        var trip = await db.Trips.AsNoTracking().SingleOrDefaultAsync(t => t.Id == tripId, token)
            ?? throw new NotFoundException("Không tìm thấy chuyến.");
        PlanningResult? plan = null;
        if (trip.PlanningSnapshot is not null)
        {
            try { plan = JsonSerializer.Deserialize<PlanningResult>(trip.PlanningSnapshot); }
            catch (JsonException) { /* Historical/corrupt snapshot is not a valid plan. */ }
        }
        if(plan is not null) plan=plan with {PolicyVersion=trip.PlanningPolicyVersion??1};
        var current = plan is not null && trip.PlanningPolicyVersion == TripTimeCalculator.PolicyVersion && trip.PlanningBasis == plan.Basis
            && (await LoadAsync(trip.RequestId, tripId, token)).Basis == plan.Basis;
        return new(trip.RowVersion, plan, current, current ? [] : [new("PlanMissingOrStale", "Kế hoạch thiếu hoặc lỗi thời; không tự diễn giải giờ cũ.")]);
    }

    internal async Task<PlanningResult> CalculateAsync(Manifest manifest, DateTimeOffset? start, CancellationToken token,
        RouteResponse? verifiedRoute = null, Action? providerCall = null)
    {
        var basis = manifest.Basis;
        PlanningResult Missing(string code, string message) => TripTimeCalculator.Incomplete(basis, manifest.Desired, [new(code, message)]);
        var stops = manifest.Stops;
        if (manifest.TripStops is { } ts)
        {
            if (ts.Length != stops.Length || ts.Select(s => s.RequestStopId).Distinct().Count() != stops.Length
                || ts.Any(s => !stops.Any(r => r.Id == s.RequestStopId && r.StopType == s.StopType
                    && r.Latitude == s.Latitude && r.Longitude == s.Longitude)))
                return Missing("ManifestChanged", "Điểm chuyến không còn khớp yêu cầu; cần kiểm tra lại kế hoạch.");
            stops = ts.Select(s => stops.Single(r => r.Id == s.RequestStopId)).ToArray();
        }
        if (stops.Length < 2 || stops.Any(s => s.LocationConfirmedAt is null
            || s.Latitude is < -90 or > 90 || s.Longitude is < -180 or > 180))
            return Missing("Coordinates", "Thiếu tọa độ đã xác nhận tại điểm.");
        if (manifest.Lots.Length == 0 || manifest.Lots.Any(l => l.WeightKg <= 0
            || !stops.Any(s => s.Id == l.PickupStopId && s.StopType == StopType.Pickup)
            || !stops.Any(s => s.Id == l.DeliveryStopId && s.StopType == StopType.Delivery)))
            return Missing("Cargo", "Thiếu khối lượng hoặc liên kết lô hàng hợp lệ.");
        var weights = stops.Select(s => (s.Id, s.StopType.ToString(), (decimal?)manifest.Lots
            .Where(l => s.StopType == StopType.Pickup ? l.PickupStopId == s.Id : l.DeliveryStopId == s.Id).Sum(l => l.WeightKg))).ToArray();
        if (weights.Any(w => TripTimeCalculator.HandlingSeconds(w.Item3) is null))
            return Missing("HandlingWeight", "Khối lượng từng điểm chưa có căn cứ tính trong bảng (0, 2.500] kg.");
        try
        {
            PlannedLeg[] legs;
            if (verifiedRoute is not null)
            {
                if (!RouteLegValidation.IsValid(verifiedRoute.DistanceMeters, verifiedRoute.DurationSeconds, verifiedRoute.Legs, stops.Length))
                    return Missing("RouteLegs", "Provider trả thiếu hoặc sai chặng.");
                legs = verifiedRoute.Legs!.Select(l => new PlannedLeg(stops[l.FromIndex].Id, stops[l.ToIndex].Id, l.DistanceMeters, l.DurationSeconds)).ToArray();
            }
            else
            {
                providerCall?.Invoke();
                var route = await routing.CalculateAsync(stops.Select(s => new GeoCoordinate((double)s.Latitude, (double)s.Longitude)).ToArray(), token);
                if (!ValidRoute(route, stops.Length)) return Missing("RouteLegs", "Provider trả thiếu hoặc sai chặng.");
                legs = route.Legs!.Select((l, i) => new PlannedLeg(stops[i].Id, stops[i + 1].Id, l.DistanceMeters, l.DurationSeconds)).ToArray();
            }
            var plan = TripTimeCalculator.Calculate(basis, weights, legs, start, manifest.Desired, "IRoutingService/OSRM");
            var origin = new CompanyDepotSource(Depot).Read();
            OriginLegDto? originLeg = null;
            // Timing remains pickup-to-delivery. The inbound leg is separate and is never
            // added to execution or buffer; driver connections own schedule feasibility.
            if (origin.Verified && verifiedRoute is null)
            {
                try
                {
                    var inbound = await ConnectionRouteAsync(new(origin.Coordinate!.Latitude!.Value, origin.Coordinate.Longitude!.Value),
                        new((double)stops[0].Latitude, (double)stops[0].Longitude), true, token);
                    if (ValidRoute(inbound, 2)) originLeg = new(inbound.DistanceMeters, inbound.DurationSeconds);
                }
                catch (GeoProviderException) { /* Explicitly incomplete origin, no invented estimate. */ }
            }
            return PlanningOriginCalculator.Attach(plan, origin, originLeg);
        }
        catch (GeoProviderException ex) { return Missing("Route" + ex.Failure, ex.Message); }
    }

    internal static bool ValidRoute(RouteCalculationResult route, int count) => RouteLegValidation.IsValid(
        route.DistanceMeters, route.DurationSeconds,
        route.Legs?.Select((l, i) => new RouteLegDto(i, i + 1, l.DistanceMeters, l.DurationSeconds)).ToArray(), count);

    public Task<PlanningResult> ApplyAsync(long tripId, ApplyTripPlanInput input, long actorId, CancellationToken token)
        => PlanningConcurrency.ExecuteAsync(() => ApplyCoreAsync(tripId, input, actorId, token));

    private async Task<PlanningResult> ApplyCoreAsync(long tripId, ApplyTripPlanInput input, long actorId, CancellationToken token)
    {
        if (!await db.Accounts.AnyAsync(a => a.Id == actorId && a.Role == AccountRole.Admin && a.Status == AccountStatus.Active && !a.MustChangePassword, token))
            throw new ForbiddenException("Chỉ Admin đang hoạt động được lưu kế hoạch.");
        var before = await db.Trips.AsNoTracking().SingleOrDefaultAsync(t => t.Id == tripId, token)
            ?? throw new NotFoundException("Không tìm thấy chuyến.");
        var plan = await CalculateAsync(await LoadAsync(before.RequestId, tripId, token), input.StartAt.ToUniversalTime(), token);
        if (plan.Outcome != "Calculated" || plan.StartAt <= clock.GetUtcNow()) throw new BadRequestException("Kế hoạch chưa đủ căn cứ hoặc giờ bắt đầu đã qua.");
        if (plan.Basis != input.Basis) throw new ConflictException("Căn cứ kế hoạch đã thay đổi. Hãy xem trước lại.");
        await using var tx = await db.Database.BeginTransactionAsync(token);
        await Logistics.Infrastructure.TransportRequests.RequestFulfillmentService.LockAsync(db,before.RequestId,token);
        var trip = (await db.Trips.FromSqlInterpolated($"SELECT * FROM public.trips WHERE trip_id={tripId} FOR UPDATE").ToListAsync(token)).Single();
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.transport_requests WHERE request_id={trip.RequestId} FOR UPDATE", token);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.accounts WHERE account_id={actorId} FOR SHARE", token);
        if (!await db.Accounts.AsNoTracking().AnyAsync(a => a.Id == actorId && a.Role == AccountRole.Admin && a.Status == AccountStatus.Active && !a.MustChangePassword, token))
            throw new ForbiddenException("Tài khoản Admin không còn hoạt động.");
        if (trip.RowVersion != input.RowVersion || trip.Status != TripStatus.WaitingAssignment || trip.CurrentDriverId != null
            || trip.ActualStartAt != null || await db.TripAssignments.AnyAsync(a => a.TripId == tripId, token)
            || (await LoadAsync(trip.RequestId, tripId, token)).Basis != plan.Basis)
            throw new ConflictException("Chuyến hoặc căn cứ đã thay đổi. Hãy tải lại.");
        SetPlan(trip, plan);
        db.AuditLogs.Add(new AuditLog { ActorAccountId = actorId, ActorType = AuditActorType.Admin,
            Action = "TRIP_PLAN_APPLIED", EntityType = "TRIP", EntityId = tripId,
            Description = "Lưu kế hoạch thực hiện và khoảng chiếm lịch từ bộ tính chung.", CreatedAt = clock.GetUtcNow() });
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
        return plan;
    }

    private static void SetPlan(Trip trip, PlanningResult plan)
    {
        trip.ExecutionStartAt = plan.StartAt;
        trip.ExecutionCompletionAt = plan.CompletionAt;
        trip.OccupiedUntil = plan.OccupiedUntil;
        trip.PlanningBasis = plan.Basis;
        trip.PlanningSnapshot = JsonSerializer.Serialize(plan);
        trip.PlanningPolicyVersion = plan.PolicyVersion;
    }

    public async Task<IReadOnlyList<DriverPlanningResult>> CandidatesAsync(long tripId, CancellationToken token)
    {
        var trip = await db.Trips.AsNoTracking().SingleOrDefaultAsync(t => t.Id == tripId, token) ?? throw new NotFoundException("Không tìm thấy chuyến.");
        var manifest = await LoadAsync(trip.RequestId, tripId, token);
        var result = new List<DriverPlanningResult>();
        foreach (var driver in await db.Drivers.AsNoTracking().OrderBy(d => d.Id).ToArrayAsync(token))
            result.Add(await EvaluateAsync(trip, driver, manifest, token));
        return result;
    }

    internal async Task<DriverPlanningResult> EvaluateDepartureAsync(Trip trip,Driver driver,CancellationToken ct)
    {
        var actual=(Trip)db.Entry(trip).CurrentValues.ToObject();
        // Recheck the same policy at the actual departure time, including a late start.
        if(actual.ExecutionStartAt is {} start && clock.GetUtcNow() is var now && now>start)
        {
            var delay=now-start;
            actual.ExecutionStartAt=now;actual.ExecutionCompletionAt+=delay;actual.OccupiedUntil+=delay;
        }
        return await EvaluateAsync(actual,driver,await LoadAsync(trip.RequestId,trip.Id,ct),ct,replanAssigned:true,departing:true);
    }
    internal async Task<DriverPlanningResult> EvaluateAsync(Trip trip, Driver driver, Manifest manifest, CancellationToken token, bool allowProvider = true, bool requireDispatch = true, bool replanAssigned = false,bool departing=false)
    {
        var issues = new List<PlanningIssue>();
        var connections = new List<ConnectionCheck>();
        var warnings = new List<PlanningWarning>();
        var conditions = new List<DriverCondition>();
        IReadOnlyList<ChainConnectionUpdate> chainUpdates = [];
        void Fail(string code, string message, bool insufficient = false)
        { Add(code, insufficient ? "InsufficientData" : "Failed", message, "Kiểm tra thông tin tại chức năng quản lý tương ứng."); }
        void Add(string code, string outcome, string message, string guidance,
            EvaluationValue[]? values = null, EvaluationResource[]? resources = null)
        {
            conditions.Add(new(code, outcome, message, guidance, values ?? [], resources ?? []));
            if (outcome != "Passed") issues.Add(new(code, message));
        }
        var account = await db.Accounts.AsNoTracking().SingleAsync(a => a.Id == driver.AccountId, token);
        var vehicle = driver.VehicleTypeId is { } v ? await db.VehicleTypes.AsNoTracking().SingleOrDefaultAsync(x => x.Id == v, token) : null;
        Add("AccountRole", account.Role == AccountRole.Driver ? "Passed" : "Failed", account.Role == AccountRole.Driver ? "Tài khoản có vai trò tài xế." : "Tài khoản không có vai trò tài xế.", "Kiểm tra tài khoản tài xế.");
        Add("AccountStatus", account.Status == AccountStatus.Active ? "Passed" : "Failed", account.Status == AccountStatus.Active ? "Tài khoản đang hoạt động." : "Tài khoản chưa ở trạng thái hoạt động.", "Kiểm tra trạng thái tài khoản tài xế.");
        Add("PasswordChange", !account.MustChangePassword ? "Passed" : "Failed", !account.MustChangePassword ? "Tài khoản đã hoàn tất yêu cầu đổi mật khẩu." : "Tài xế chưa hoàn tất yêu cầu đổi mật khẩu.", "Tài xế cần hoàn tất đổi mật khẩu tại chức năng tài khoản.");
        Add("Employment", driver.EmploymentStatus == DriverEmploymentStatus.Active ? "Passed" : "Failed", driver.EmploymentStatus == DriverEmploymentStatus.Active ? "Tài xế đang làm việc." : "Tài xế không ở trạng thái đang làm việc.", "Kiểm tra hồ sơ việc làm tài xế.");
        Add("Vehicle", vehicle is { IsActive: true } ? "Passed" : vehicle is null ? "InsufficientData" : "Failed",
            vehicle is null ? "Chưa có loại xe để đối chiếu sức chở." : vehicle.IsActive ? $"Loại xe {vehicle.Name} đang hoạt động." : $"Loại xe {vehicle.Name} ngừng hoạt động.",
            "Kiểm tra loại xe trong hồ sơ tài xế và danh mục xe.", resources: vehicle is null ? [] : [new("VehicleType",vehicle.Id,vehicle.Name)]);
        if (requireDispatch)
        {
            var request = await db.TransportRequests.AsNoTracking().SingleAsync(r => r.Id == trip.RequestId, token);
            var dispatchable=request.Status==TransportRequestStatus.ReadyForDispatch
                || replanAssigned&&request.Status==TransportRequestStatus.Dispatched;
            Add("RequestStatus",dispatchable?"Passed":"Failed",dispatchable?"Yêu cầu đủ điều kiện điều phối.":"Yêu cầu chưa đủ điều kiện điều phối.","Kiểm tra yêu cầu vận chuyển.");
            Add("RequestApproval",request.ApprovedAt is not null ? "Passed" : "Failed",request.ApprovedAt is not null ? "Yêu cầu đã được duyệt." : "Yêu cầu chưa được duyệt.","Kiểm tra bước duyệt yêu cầu.");
            var requireActiveAgreement = !replanAssigned && !departing && request.RequestType == TransportRequestType.Normal;
            var paid = await TripDepositGuard.HasDispatchAuthorizationAsync(
                db,
                trip.RequestId,
                requireActiveAgreement,
                clock.GetUtcNow(),
                token);
            if(request.RequestType==TransportRequestType.Redelivery){var source=await TripManagementService.WarehouseManifestReadyAsync(db,request.Id,token);Add("WarehouseSource",source?"Passed":"Failed",source?"Nguồn Kho và lượng/kg giữ chỗ hợp lệ.":"Nguồn Kho, điểm giao hoặc lượng/kg giữ chỗ không còn hợp lệ.","Kiểm tra hồ sơ Quản lý giao bổ sung.");}
            Add("ContractDeposit",paid ? "Passed" : "Failed",paid ? "Hợp đồng/cọc đáp ứng điều kiện phân công." : "Chưa có hợp đồng và khoản cọc đáp ứng điều kiện phân công.","Kiểm tra hợp đồng và xác nhận cọc của yêu cầu.");
            var waiting=trip.ActualStartAt is null && (replanAssigned
                ? trip.Status == TripStatus.Assigned && trip.CurrentDriverId == driver.Id && trip.WorkCompletedAt is null
                : trip.Status == TripStatus.WaitingAssignment && trip.CurrentDriverId is null);
            Add("TripState",waiting ? "Passed" : "Failed",replanAssigned
                ? waiting ? "Chuyến giữ nguyên tài xế đã phân công và chưa khởi hành." : "Chuyến hoặc tài xế hiện tại không còn đủ điều kiện đổi kế hoạch."
                : waiting ? "Chuyến đang chờ phân công và chưa khởi hành." : "Chuyến không còn chờ phân công, đã có tài xế hoặc đã khởi hành.","Mở chi tiết chuyến để kiểm tra trạng thái hiện tại.");
        }
        EvaluateCapacity(manifest.Lots,vehicle,conditions,issues);
        long? shiftId = null;
        DateTimeOffset? shiftStart = null, shiftEnd = null;
        string? shiftType = null;
        if (trip.ExecutionStartAt is not { } start || trip.ExecutionCompletionAt is not { } completion
            || trip.OccupiedUntil is not { } occupied || trip.PlanningBasis != manifest.Basis || trip.PlanningSnapshot is null
            || trip.PlanningPolicyVersion != TripTimeCalculator.PolicyVersion)
        {
            Fail("PlanMissingOrStale", "Kế hoạch chuyến hiện tại thiếu mốc thời gian hoặc không còn khớp dữ liệu yêu cầu; cần xem trước và lưu lại.", true);
            Fail("License", "Chưa kiểm được hạn giấy phép vì chưa có giờ hoàn tất hợp lệ.", true);
            Fail("Shift", "Chưa kiểm được ca vì chưa có khoảng thực hiện hợp lệ.", true);
            Fail("Connections", "Chưa kiểm được nối tiếp vì chưa có khoảng chiếm lịch hợp lệ.", true);
        }
        else
        {
            Add("Plan", "Passed", requireDispatch ? "Kế hoạch đã lưu khớp dữ liệu yêu cầu hiện hành." :
                "Phương án đánh giá khớp dữ liệu tại thời điểm kiểm tra.", "");
            if(!departing)Add("PlanElapsed",start > clock.GetUtcNow() ? "Passed" : "Failed",start > clock.GetUtcNow() ? "Giờ bắt đầu thực hiện chưa qua." : "Giờ thực hiện đã qua; cần xử lý lại kế hoạch.","Kiểm tra phương án thời gian của chuyến.");
            var license=driver.LicenseExpiresAt >= DateOnly.FromDateTime(completion.ToOffset(TimeSpan.FromHours(7)).DateTime);
            Add("License",license ? "Passed" : "Failed",$"Giấy phép hết hạn {driver.LicenseExpiresAt:dd/MM/yyyy}; hoàn tất thực hiện {Local(completion)}: {(license ? "đáp ứng" : "không đáp ứng")}.","Kiểm tra giấy phép trong hồ sơ tài xế.");
            var shift = await db.WorkScheduleEntries.AsNoTracking().Where(e => e.DriverId == driver.Id && e.EntryType == ScheduleEntryType.Shift
                && e.WorkSchedule.Status == WorkScheduleStatus.Published && e.StartAt <= start && e.EndAt >= completion)
                .OrderBy(e => e.StartAt).ThenBy(e => e.Id)
                .Select(e => new { e.Id, e.StartAt, e.EndAt, e.ShiftType }).FirstOrDefaultAsync(token);
            shiftId = shift?.Id; shiftStart = shift?.StartAt; shiftEnd = shift?.EndAt; shiftType = shift?.ShiftType?.ToString();
            if (shiftId is not null)
                conditions.Add(new("Shift","Passed",$"Ca công bố bao phủ khoảng thực hiện {Local(start)} – {Local(completion)} (chưa gồm dự phòng).","",[],[new("Shift",shiftId.Value,$"Ca #{shiftId}")],start,completion,shiftStart,shiftEnd,shiftType));
            else
            {
                var related=await db.WorkScheduleEntries.AsNoTracking().Where(e=>e.DriverId==driver.Id && e.EntryType==ScheduleEntryType.Shift && e.WorkSchedule.Status==WorkScheduleStatus.Published && e.StartAt < completion && e.EndAt > start).OrderBy(e=>e.StartAt).ToArrayAsync(token);
                if(related.Length==0)
                {
                    Fail("Shift",$"Chưa có ca đã công bố bao phủ khoảng thực hiện {Local(start)} – {Local(completion)} (chưa gồm dự phòng).");
                    conditions[^1]=conditions[^1] with {RequiredStartAt=start,RequiredEndAt=completion,Guidance="Kiểm tra lịch làm việc đã công bố của tài xế."};
                }
                foreach(var entry in related)
                {
                    var over=Math.Max(0,(completion-entry.EndAt).TotalSeconds);var early=Math.Max(0,(entry.StartAt-start).TotalSeconds);
                    var message=$"Ca công bố {Local(entry.StartAt)} – {Local(entry.EndAt)} không bao phủ khoảng thực hiện {Local(start)} – {Local(completion)}; vượt cuối ca {over/60:0.##} phút, sớm hơn đầu ca {early/60:0.##} phút (chưa gồm dự phòng).";
                    issues.Add(new("Shift",message));conditions.Add(new("Shift","Failed",message,"Kiểm tra lịch làm việc đã công bố; không tự đổi giờ chuyến.",[new("Vượt cuối ca",(decimal)over,0,"giây"),new("Sớm hơn đầu ca",(decimal)early,0,"giây")],[new("Shift",entry.Id,$"Ca #{entry.Id}")],start,completion,entry.StartAt,entry.EndAt,entry.ShiftType?.ToString()));
                }
            }
            await EvaluateConnectionsAsync(trip, driver.Id, manifest, start, occupied, issues, conditions, connections, warnings, shiftStart, shiftEnd,
                allowProvider && !conditions.Any(c => c.Outcome == "Failed"), token);
            if(replanAssigned) chainUpdates=await RecheckOtherChainConnectionsAsync(trip,driver.Id,issues,conditions,warnings,allowProvider,token);
        }
        var chainBasis = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {
            Source = await ChainBasisAsync(driver.Id, trip.Id, token),
            Routes = connections.Select(c=>new {c.TripId,c.Direction,c.TimeBasis,c.Mode,c.TravelSeconds,c.FromLatitude,c.FromLongitude,c.ToLatitude,c.ToLongitude}), chainUpdates
        })));
        return new(driver.Id, driver.DriverCode, driver.FullName, driver.VehicleTypeId, vehicle?.Name,
            DriverEvaluation.Aggregate(conditions), issues, shiftId, connections, shiftStart, shiftEnd, shiftType,conditions,
            chainBasis, warnings, chainUpdates);
    }

    private sealed record PreviousWork(Trip Trip, DateTimeOffset At, ActualCompletionEvidence.Basis? Actual,
        bool IsActual, bool IsValid, string? MissingReason = null);

    private async Task EvaluateConnectionsAsync(Trip trip, long driverId, Manifest manifest,
        DateTimeOffset start, DateTimeOffset occupied, List<PlanningIssue> issues, List<DriverCondition> conditions, List<ConnectionCheck> connections,
        List<PlanningWarning> warnings, DateTimeOffset? shiftStart, DateTimeOffset? shiftEnd, bool allowProvider, CancellationToken token, Trip? proposed = null)
    {
        void Fail(string code, string message, bool insufficient = false, Trip? related = null)
        {
            issues.Add(new(code, message));
            conditions.Add(new(code, insufficient ? "InsufficientData" : "Failed", message,
                "Mở chuyến liên quan để kiểm tra kế hoạch hoặc bằng chứng hoàn tất tại chức năng phụ trách; không tự suy giờ từ dữ liệu cũ.",[], related is null ? [] : [Resource(related)]));
        }
        var history = await db.TripAssignments.AsNoTracking().Where(a => a.DriverId == driverId && a.TripId != trip.Id)
            .Include(a => a.Trip).ToArrayAsync(token);
        var active = new List<Trip>();
        var previousWork = new List<PreviousWork>();
        foreach (var group in history.GroupBy(a => a.TripId))
        {
            var other = proposed?.Id == group.Key ? proposed : group.First().Trip;
            if(other.Status==TripStatus.Failed)
            {
                // Termination releases the assignment, but is not a location fix.
                // Handover and explicit no-cargo arrival are separate evidence, with one shared reader.
                var location=await FailedTripLocation.ReadAsync(db,other.Id,driverId,token);
                ActualCompletionEvidence.Basis? endpoint=null;
                if(location is {} actual)
                    endpoint=new(actual.At,new TripStop{Latitude=actual.Latitude,Longitude=actual.Longitude,Address=actual.Address,ArrivedAt=actual.At,CompletedAt=actual.At});
                previousWork.Add(new(other,endpoint?.CompletedAt??group.Max(a=>a.EndedAt??a.StartedAt??a.AssignedAt),
                    endpoint,true,endpoint!=null,"Chuyến giao thất bại chưa có vị trí thực tế. Tài xế mở chuyến thất bại: bàn giao nếu còn hàng; nếu không còn hàng, chỉ bấm Đã về Kho khi thực tế đã tới Kho, rồi điều phối kiểm lại nối chuyến."));
                continue;
            }
            if (await CompanyWorkUnresolvedAsync(other, token))
            {
                Fail("CompanyWorkUnresolved", $"Chuyến {other.TripCode} còn công việc bàn giao công ty hoặc thiếu căn cứ kết thúc. Cần hoàn tất bàn giao/kết thúc công việc; chưa xác định được giờ và địa điểm nối tiếp.", true, other);
                connections.Add(new(other.Id, "Previous", null, null, "CompanyWorkUnresolved", TripCode: other.TripCode,
                    TripStatus: other.Status.ToString(), Outcome: "InsufficientData"));
                continue;
            }
            if (other.WorkCompletedAt is not null || other.CompletedAt is not null || other.Status == TripStatus.Completed)
            {
                var stops = await db.TripStops.AsNoTracking().Where(s => s.TripId == other.Id).ToArrayAsync(token);
                var assignments = await db.TripAssignments.AsNoTracking().Where(a => a.TripId == other.Id).ToArrayAsync(token);
                var expectedStops = await db.RequestStops.AsNoTracking().Where(s => s.RequestId == other.RequestId).Select(s => s.Id).ToArrayAsync(token);
                var actual = ActualCompletionEvidence.Resolve(other, driverId, assignments, stops, expectedStops, clock.GetUtcNow());
                // An earlier driver's handover is not the endpoint of a later driver's completion.
                var ended = group.Where(a => !a.IsCurrent).Select(a => a.EndedAt).Max();
                var hint = actual?.CompletedAt ?? other.WorkCompletedAt ?? ended ?? other.CompletedAt ?? stops.Max(s => s.CompletedAt)
                    ?? other.ActualStartAt ?? group.Max(a => a.StartedAt ?? a.AssignedAt);
                previousWork.Add(new(other, hint, actual, true, actual is not null,actual is null ? MissingActual(other,stops,expectedStops,assignments,clock.GetUtcNow()) : null));
                if (actual is not null || other.Status == TripStatus.Completed || !group.Any(a => a.IsCurrent)) continue;
            }
            if (!group.Any(a => a.IsCurrent))
            {
                // Mid-trip handover location is outside this task. Only the latest such work can block a conclusion.
                previousWork.Add(new(other, group.Max(a => a.EndedAt ?? a.UnassignedAt ?? a.StartedAt ?? a.AssignedAt), null, true, false));
                continue;
            }
            active.Add(other);
            var missingFields=new List<string>();
            if(other.PlanningSnapshot is null)missingFields.Add("kế hoạch đã lưu");
            if(other.ExecutionStartAt is null)missingFields.Add("giờ bắt đầu thực hiện");
            if(other.ExecutionCompletionAt is null)missingFields.Add("giờ hoàn tất thực hiện");
            if(other.OccupiedUntil is null)missingFields.Add("giờ hết chiếm lịch");
            if (other.ExecutionStartAt is not { } os || other.OccupiedUntil is not { } oe || missingFields.Count>0)
            { Fail("OtherPlanMissing", $"Chuyến {other.TripCode} ({other.Status}) thiếu {string.Join(", ",missingFields)}; chưa kiểm được xung đột khoảng chiếm lịch và di chuyển nối tiếp.", true,other); continue; }
            if (oe <= clock.GetUtcNow())
                Fail("UnfinishedTrip", $"Chuyến {other.TripCode} ({other.Status}) đã qua giờ hết chiếm lịch kế hoạch nhưng chưa có hoàn tất thực tế; chưa xác định được thời điểm giải phóng tài xế.", true,other);
            if (TripTimeCalculator.Overlaps(start, occupied, os, oe))
                Fail("Overlap", $"Trùng khoảng chiếm lịch chuyến {other.TripCode} ({Local(os)} – {Local(oe)}), gồm dự phòng.",related:other);
            else conditions.Add(new("Overlap","Passed",$"Khoảng chiếm lịch không trùng chuyến {other.TripCode}.","",[],[Resource(other)],start,occupied,os,oe));
            if (oe <= start && other.CompletedAt is null) previousWork.Add(new(other, oe, null, false, true));
        }
        var previous = previousWork.Where(w => w.At <= start || (w.IsActual && !w.IsValid && w.Trip.ActualStartAt <= start))
            .OrderByDescending(w => w.At).ToArray();
        PreviousWork? chosen = previous.FirstOrDefault();
        // A failed trip's explicit location remains its evidence even across shifts;
        // do not replace it with the assumed depot-at-shift-start origin.
        if (chosen is { IsValid: true } && shiftStart is { } ss && chosen.At < ss
            && chosen.Trip.DepotReturnStartedAt is null && chosen.Trip.Status!=TripStatus.Failed)
            chosen = null;
        if (chosen is not null && previous.Count(w => w.At == chosen.At) > 1)
        {
            var tied=previous.Where(w=>w.At==chosen.At).Select(w=>w.Trip).ToArray();
            Fail("PreviousWorkAmbiguous", "Không xác định duy nhất công việc kết thúc gần nhất: " + string.Join(", ",tied.Select(t=>t.TripCode)), true);
            conditions[^1]=conditions[^1] with {Resources=tied.Select(Resource).ToArray()};chosen = null;
        }
        var next = active.Where(t => t.ExecutionStartAt >= occupied).OrderBy(t => t.ExecutionStartAt).FirstOrDefault();
        var currentStops = manifest.TripStops is { } current
            ? current.Select(s => new GeoCoordinate((double)s.Latitude, (double)s.Longitude)).ToArray()
            : manifest.Stops.Select(s => new GeoCoordinate((double)s.Latitude, (double)s.Longitude)).ToArray();
        if (chosen is not null)
        {
            if (!chosen.IsValid)
            {
                Fail("ActualCompletionData", $"Chuyến {chosen.Trip.TripCode} ({chosen.Trip.Status}): {chosen.MissingReason ?? "chưa có căn cứ thời gian/địa điểm bàn giao giữa chuyến"}; chưa kiểm được nối tiếp, không suy ra từ kế hoạch.", true,chosen.Trip);
                connections.Add(new(chosen.Trip.Id, "Previous", null, null, "ActualCompletionUnavailable",TripCode:chosen.Trip.TripCode,TripStatus:chosen.Trip.Status.ToString(),Outcome:"InsufficientData"));
            }
            else
            {
                var endpoint = chosen.Actual?.Endpoint;
                if (!chosen.IsActual)
                {
                    var otherManifest = await LoadAsync(chosen.Trip.RequestId, chosen.Trip.Id, token);
                    if (!HistoricalPlanMatches(otherManifest, chosen.Trip) || otherManifest.TripStops!.Length < 2)
                        Fail("OtherPlanStale", $"Kế hoạch chuyến {chosen.Trip.TripCode} ({chosen.Trip.Status}) không khớp căn cứ yêu cầu hiện tại hoặc thiếu điểm; chưa xác định được điểm di chuyển nối tiếp.", true,chosen.Trip);
                    else endpoint = otherManifest.TripStops[^1];
                }
                await DepotConnectionAsync(chosen.Trip, chosen.Trip, "Previous", chosen.IsActual ? "ActualCompletion" : "PlannedOccupiedUntil",
                    chosen.At, start, endpoint is null ? null : new((double)endpoint.Latitude, (double)endpoint.Longitude),
                    currentStops.FirstOrDefault(), endpoint?.Id is > 0 ? endpoint.Id : null,
                    issues, conditions, connections, allowProvider, token);
            }
        }
        if (next is not null)
        {
            var nextManifest = await LoadAsync(next.RequestId, next.Id, token);
            GeoCoordinate? destination = null;
            if (!HistoricalPlanMatches(nextManifest, next) || nextManifest.TripStops!.Length < 2)
                Fail("OtherPlanStale", $"Kế hoạch chuyến {next.TripCode} ({next.Status}) không khớp căn cứ yêu cầu hiện tại hoặc thiếu điểm; chưa xác định được điểm di chuyển nối tiếp.", true,next);
            else destination = new((double)nextManifest.TripStops[0].Latitude, (double)nextManifest.TripStops[0].Longitude);
            await DepotConnectionAsync(trip, next, "Next", "PlannedOccupiedUntil", occupied, next.ExecutionStartAt!.Value,
                currentStops.LastOrDefault(), destination, manifest.TripStops?.LastOrDefault()?.Id,
                issues, conditions, connections, allowProvider, token);
        }
        if(chosen is null && !conditions.Any(c=>c.Code=="PreviousWorkAmbiguous"))
        {
            await DepotConnectionAsync(new Trip(), new Trip { TripCode = "Kho đầu ca" }, "ShiftStart", "DepotShiftStart",
                shiftStart ?? start, start, Depot.Verified ? new((double)Depot.Latitude!.Value, (double)Depot.Longitude!.Value) : null,
                currentStops.FirstOrDefault(), null, issues, conditions, connections, allowProvider, token);
            conditions.Add(new("PreviousConnection",conditions.Any(c=>c.Code=="OtherPlanMissing") ? "InsufficientData" : "Passed",
                conditions.Any(c=>c.Code=="OtherPlanMissing") ? "Chưa xác định được chuyến trước vì thiếu kế hoạch liên quan." : "Không có chuyến trước liên quan được xác định trong lịch sử phân công.","Kiểm tra chuyến liên quan nếu có mục dữ liệu thiếu.",[],[]));
        }
        if(next is null)
        {
            await TerminalReturnAsync(trip, manifest, occupied, shiftEnd, issues, conditions, connections, warnings, allowProvider, token);
            conditions.Add(new("NextConnection",conditions.Any(c=>c.Code=="OtherPlanMissing") ? "InsufficientData" : "Passed",
                conditions.Any(c=>c.Code=="OtherPlanMissing") ? "Chưa xác định được chuyến sau vì thiếu kế hoạch liên quan." : "Không có chuyến sau liên quan được xác định trong lịch phân công.","Kiểm tra chuyến liên quan nếu có mục dữ liệu thiếu.",[],[]));
        }

    }
    public async Task<IReadOnlyList<TripAssignmentHistory>> HistoryAsync(long tripId, CancellationToken token)
    {
        if (!await db.Trips.AnyAsync(t => t.Id == tripId, token)) throw new NotFoundException("Không tìm thấy chuyến.");
        return await db.TripAssignments.AsNoTracking().Where(a => a.TripId == tripId).OrderByDescending(a => a.AssignedAt).ThenByDescending(a => a.Id)
            .Select(a => new TripAssignmentHistory(a.Id, a.DriverId, a.Driver.FullName, a.AssignedAt, a.IsCurrent)).ToArrayAsync(token);
    }
}
