using System.Security.Cryptography;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Trips;

internal sealed partial class TripPlanningService
{
    internal static void SetConnection(TripAssignment assignment, DriverPlanningResult result)
    {
        var source = result.Connections.FirstOrDefault(c => c.Direction == "Previous" && c.TripId > 0);
        assignment.ConnectionSourceTripId = source?.TripId;
        assignment.ConnectionMode = source?.Mode;
        assignment.ChainBasis = result.ChainBasis;
    }

    internal async Task UpdateFollowingConnectionAsync(long trip, long driver, DriverPlanningResult result, CancellationToken ct)
    {
        if(result.ChainUpdates is {Count:>0})
        {
            foreach(var update in result.ChainUpdates)
            {
                var current=await db.TripAssignments.SingleAsync(a=>a.TripId==update.TripId && a.DriverId==driver && a.IsCurrent,ct);
                current.ConnectionSourceTripId=update.SourceTripId;current.ConnectionMode=update.Mode;current.ChainBasis=result.ChainBasis;
            }
            return;
        }
        var next = result.Connections.FirstOrDefault(c => c.Direction == "Next");
        if (next is null) return;
        var assignment = await db.TripAssignments.SingleAsync(a => a.TripId == next.TripId && a.DriverId == driver && a.IsCurrent, ct);
        assignment.ConnectionSourceTripId = trip;
        assignment.ConnectionMode = next.Mode;
        assignment.ChainBasis = result.ChainBasis;
    }

    private async Task<IReadOnlyList<ChainConnectionUpdate>> RecheckOtherChainConnectionsAsync(Trip proposed,long driver,
        List<PlanningIssue> issues,List<DriverCondition> conditions,List<PlanningWarning> warnings,bool allowProvider,CancellationToken ct)
    {
        var others=await db.TripAssignments.AsNoTracking().Where(a=>a.DriverId==driver && a.IsCurrent && a.TripId!=proposed.Id)
            .Select(a=>a.Trip).OrderBy(t=>t.Id).ToArrayAsync(ct);
        var updates=new List<ChainConnectionUpdate>();
        foreach(var other in others)
        {
            if(other.ExecutionStartAt is not {} start || other.OccupiedUntil is not {} occupied)continue; // Main evaluation reports missing plans.
            var manifest=await LoadAsync(other.RequestId,other.Id,ct);
            if(!HistoricalPlanMatches(manifest,other))
            {
                var message=$"Kế hoạch chuyến {other.TripCode} đã thay đổi căn cứ; chưa kiểm được chuỗi mới.";
                issues.Add(new("OtherPlanStale",message));conditions.Add(new("OtherPlanStale","InsufficientData",message,"Kiểm tra kế hoạch chuyến liên quan.",[],[Resource(other)]));
                continue;
            }
            var shift=await db.WorkScheduleEntries.AsNoTracking().Where(e=>e.DriverId==driver
                && e.EntryType==Domain.Enums.ScheduleEntryType.Shift && e.WorkSchedule.Status==Domain.Enums.WorkScheduleStatus.Published
                && e.StartAt<=start && e.EndAt>=other.ExecutionCompletionAt).OrderBy(e=>e.Id).FirstOrDefaultAsync(ct);
            var neighborConditions=new List<DriverCondition>();var neighborConnections=new List<ConnectionCheck>();
            await EvaluateConnectionsAsync(other,driver,manifest,start,occupied,issues,neighborConditions,neighborConnections,
                warnings,shift?.StartAt,shift?.EndAt,allowProvider,ct,proposed);
            conditions.AddRange(neighborConditions.Select(c=>c with { Message=$"Kiểm lại {other.TripCode}: {c.Message}",
                Resources=c.Resources.Append(Resource(other)).DistinctBy(r=>new{r.Kind,r.Id}).ToArray() }));
            var previous=neighborConnections.FirstOrDefault(c=>c.Direction=="Previous" && c.TripId>0);
            var routeBasis=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(neighborConnections.Select(c=>new {
                c.TripId,c.Direction,c.TimeBasis,c.Mode,c.TravelSeconds,c.FromLatitude,c.FromLongitude,c.ToLatitude,c.ToLongitude }))));
            updates.Add(new(other.Id,previous?.TripId,previous?.Mode,routeBasis));
        }
        return updates;
    }

    private async Task<string> ChainBasisAsync(long driver, long target, CancellationToken ct, CandidateBatchInput? batch = null)
    {
        if (batch is not null)
        {
            var batchAssignments = batch.DriverAssignmentsByDriverId.TryGetValue(driver, out var loadedAssignments)
                ? loadedAssignments
                : [];
            var batchShifts = batch.AllShiftsByDriverId.TryGetValue(driver, out var loadedShifts)
                ? loadedShifts
                : [];
            var batchSources = batchAssignments
                .Select(a => new
                {
                    a.Id,
                    a.TripId,
                    a.IsCurrent,
                    a.StartedAt,
                    a.EndedAt,
                    a.ConnectionSourceTripId,
                    a.ConnectionMode,
                    a.Trip.RowVersion,
                    a.Trip.PlanningBasis,
                    a.Trip.DepotReturnStartedAt,
                    a.Trip.DepotReturnEstimatedAt,
                    a.Trip.DepotReturnedAt
                })
                .ToArray();
            var batchShiftRows = batchShifts
                .Select(e => new
                {
                    e.Id,
                    e.StartAt,
                    e.EndAt,
                    e.EntryType,
                    e.ShiftType,
                    Status = e.ScheduleStatus
                })
                .ToArray();
            return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                Policy = Application.Trips.TripTimeCalculator.PolicyVersion,
                sources = batchSources,
                shifts = batchShiftRows,
                Depot.Verified,
                Depot.Latitude,
                Depot.Longitude,
                Depot.VerificationSource
            })));
        }

        var sources = await db.TripAssignments.AsNoTracking().Where(a => a.DriverId == driver && a.TripId != target)
            .OrderBy(a => a.Id).Select(a => new { a.Id, a.TripId, a.IsCurrent, a.StartedAt, a.EndedAt,
                a.ConnectionSourceTripId, a.ConnectionMode, a.Trip.RowVersion, a.Trip.PlanningBasis,
                a.Trip.DepotReturnStartedAt, a.Trip.DepotReturnEstimatedAt, a.Trip.DepotReturnedAt }).ToArrayAsync(ct);
        var shifts = await db.WorkScheduleEntries.AsNoTracking().Where(e=>e.DriverId==driver).OrderBy(e=>e.Id)
            .Select(e=>new {e.Id,e.StartAt,e.EndAt,e.EntryType,e.ShiftType,e.WorkSchedule.Status}).ToArrayAsync(ct);
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            { Policy = Application.Trips.TripTimeCalculator.PolicyVersion, sources, shifts, Depot.Verified, Depot.Latitude, Depot.Longitude, Depot.VerificationSource })));
    }

    private static bool HistoricalPlanMatches(Manifest manifest, Trip trip) => trip.PlanningBasis == manifest.Basis
        || (trip.PlanningPolicyVersion == 2 && trip.PlanningBasis == manifest.PreviousBasis)
        || (trip.PlanningPolicyVersion == 1 && trip.PlanningBasis == manifest.LegacyBasis);

    private async Task DepotConnectionAsync(Trip source, Trip related, string direction, string basis,
        DateTimeOffset departure, DateTimeOffset arrival, GeoCoordinate? from, GeoCoordinate? to, long? stopId,
        List<PlanningIssue> issues, List<DriverCondition> conditions, List<ConnectionCheck> connections,
        bool allowProvider, CancellationToken ct)
    {
        var mode = "ViaDepot";
        var origin = basis;
        DateTimeOffset? depotArrival = null;
        string? evidence = Depot.VerificationSource;
        GeoCoordinate? depot = Depot.Verified ? new((double)Depot.Latitude!.Value, (double)Depot.Longitude!.Value) : null;
        double? seconds = null;
        var legs = new List<ConnectionLeg>();
        var outcome = "InsufficientData";
        string? failure = null;
        var code = "ConnectionTime";
        var missingReturnReadiness = source.DepotReturnStartedAt is not null &&
            source.DepotReturnedAt is null && source.DepotReturnEstimatedAt is null;
        // Once return starts, only the persisted depot/ETA or actual confirmation can be the origin.
        if (source.DepotReturnStartedAt is not null)
        {
            depot = source.DepotLatitude is { } lat && source.DepotLongitude is { } lon && source.DepotLocationSource is not null
                ? new((double)lat, (double)lon) : null;
            departure = source.DepotReturnedAt ?? source.DepotReturnEstimatedAt ?? departure;
            origin = source.DepotReturnedAt is null ? "ReturningEstimated" : "ReturnedActual";
            depotArrival = departure;
            from = depot;
            evidence = source.DepotLocationSource;
            mode = "FromDepot";
        }
        // No proposed departure in the past. ETA remains estimated even when the clock has passed it.
        if ((source.DepotReturnStartedAt is not null || basis == "DepotShiftStart") && departure < clock.GetUtcNow()) departure = clock.GetUtcNow();
        var available = (arrival - departure).TotalSeconds;
        try
        {
            if (missingReturnReadiness) failure = "Đã bắt đầu về Kho nhưng thiếu ETA hoặc xác nhận đã về Kho; không dùng vị trí giao cũ.";
            else if (depot is null) failure = "Chưa có tọa độ Kho đã xác minh.";
            else if (from is null || to is null) failure = "Thiếu tọa độ điểm có căn cứ để tính hành trình.";
            else
            {
                async Task<double> Seconds(GeoCoordinate a, GeoCoordinate b)
                {
                    // A proven identical location needs no route; this is not a fallback on provider failure.
                    if (a == b) return 0;
                    var route = await ConnectionRouteAsync(a, b, allowProvider, ct);
                    if (!ValidRoute(route, 2)) throw new GeoProviderException(GeoFailure.InvalidResponse);
                    return route.Legs![0].DurationSeconds;
                }
                void Leg(string kind, GeoCoordinate a, GeoCoordinate b, double duration, DateTimeOffset at)
                    => legs.Add(new(kind,(decimal)a.Latitude,(decimal)a.Longitude,(decimal)b.Latitude,(decimal)b.Longitude,duration,at,at.AddSeconds(duration)));
                if (basis == "DepotShiftStart" || mode == "FromDepot" || source.WorkEndSource?.StartsWith("Company:", StringComparison.Ordinal) == true)
                {
                    mode = "FromDepot";
                    seconds = await Seconds(from, to);
                    Leg("FromDepot",from,to,seconds.Value,departure);
                }
                else
                {
                    var back = await Seconds(from, depot);
                    var onward = await Seconds(depot, to);
                    seconds = back + onward;
                    depotArrival = departure.AddSeconds(back);
                    Leg("ToDepot",from,depot,back,departure);
                    Leg("FromDepot",depot,to,onward,depotArrival.Value);
                    if (seconds > available)
                    {
                        var direct = await Seconds(from, to);
                        // Direct is selected only before return begins, and persisted at assignment time.
                        seconds = direct; mode = "Direct"; depotArrival = null;
                        legs.Clear();Leg("Direct",from,to,direct,departure);
                    }
                }
                outcome = seconds <= available ? "Passed" : "Failed";
            }
        }
        catch (GeoProviderException ex)
        {
            code = ex.Failure == GeoFailure.InvalidResponse ? "ConnectionRoute" : "ConnectionProvider";
            failure = ex.Failure == GeoFailure.NoRoute ? "Không tìm được tuyến hành trình." : "Chưa tính được tuyến hành trình. Hãy đánh giá lại.";
        }
        var originText=origin switch { "DepotShiftStart"=>"Kho đầu ca", "ActualCompletion"=>"hoàn tất thực tế", "PlannedOccupiedUntil"=>"hết chiếm lịch kế hoạch", "ReturningEstimated"=>"đang về Kho theo dự kiến", "ReturnedActual"=>"đã về Kho thực tế", _=>"chưa đủ căn cứ" };
        var modeText=mode switch { "Direct"=>"nối thẳng", "ViaDepot"=>"qua Kho", _=>"từ Kho" };
        var message = failure ?? $"{related.TripCode}: {originText}, {modeText}; cần {seconds / 60:0.##} phút, có {available / 60:0.##} phút; thiếu {Math.Max(0, (seconds ?? 0) - available) / 60:0.##} phút.";
        if (outcome != "Passed") issues.Add(new(code, message));
        conditions.Add(new(code, outcome, message, "Kiểm tra các chặng và trao đổi phương án; không tự đổi giờ chuyến.",
            [new("Di chuyển", seconds is null ? null : (decimal)seconds, (decimal)available, "giây")],
            related.Id > 0 ? [Resource(related)] : [], departure, arrival, ReferenceType: origin));
        connections.Add(new(related.Id, direction, seconds, available, origin, departure, stopId,
            from is null ? null : (decimal)from.Latitude, from is null ? null : (decimal)from.Longitude,
            related.TripCode, related.Status.ToString(), outcome, arrival,
            seconds is null ? null : Math.Max(0, seconds.Value - available),
            to is null ? null : (decimal)to.Latitude, to is null ? null : (decimal)to.Longitude, mode, evidence, depotArrival,legs));
    }

    private async Task TerminalReturnAsync(Trip trip, Manifest manifest, DateTimeOffset occupied, DateTimeOffset? shiftEnd,
        List<PlanningIssue> issues, List<DriverCondition> conditions, List<ConnectionCheck> connections,
        List<PlanningWarning> warnings, bool allowProvider, CancellationToken ct)
    {
        var lastStop = manifest.TripStops?.LastOrDefault();
        var last = lastStop is null ? manifest.Stops.LastOrDefault() : manifest.Stops.SingleOrDefault(s=>s.Id==lastStop.RequestStopId);
        if (!Depot.Verified || last is null)
        {
            var message = "Chưa có tọa độ Kho đã xác minh để tính chặng về cuối chuỗi.";
            issues.Add(new("DepotCoordinates", message));
            conditions.Add(new("DepotReturn", "InsufficientData", message, "Bổ sung địa điểm Kho đã xác minh.", [], []));
            return;
        }
        try
        {
            var from = new GeoCoordinate((double)last.Latitude, (double)last.Longitude);
            var to = new GeoCoordinate((double)Depot.Latitude!.Value, (double)Depot.Longitude!.Value);
            var route = await ConnectionRouteAsync(from, to, allowProvider, ct);
            if (!ValidRoute(route, 2)) throw new GeoProviderException(GeoFailure.InvalidResponse);
            var seconds = route.Legs![0].DurationSeconds;
            var eta = occupied.AddSeconds(seconds);
            connections.Add(new(trip.Id, "TerminalReturn", seconds, null, "PlannedOccupiedUntil", occupied,
                FromLatitude: last.Latitude, FromLongitude: last.Longitude, TripCode: trip.TripCode,
                Outcome: "Passed", ArrivalAt: eta, ToLatitude: Depot.Latitude, ToLongitude: Depot.Longitude,
                Mode: "ToDepot", CoordinateSource: Depot.VerificationSource, DepotArrivalAt: eta));
            if (shiftEnd is { } end && eta > end)
                warnings.Add(new("DepotReturnAfterShift", "Dự kiến về Kho sau kết ca. Chỉ xác nhận phân công sau khi đã trao đổi với tài xế ngoài hệ thống.", eta, end, (eta - end).TotalSeconds));
        }
        catch (GeoProviderException)
        {
            const string message = "Chưa tính được tuyến về Kho cuối chuỗi.";
            issues.Add(new("DepotReturnRoute", message));
            conditions.Add(new("DepotReturn", "InsufficientData", message, "Đánh giá lại tuyến đường.", [], []));
        }
    }
}
