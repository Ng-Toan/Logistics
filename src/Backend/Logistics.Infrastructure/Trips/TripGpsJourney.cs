using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Application.Trips;
using Logistics.Contracts.Trips;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Realtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Logistics.Infrastructure.Trips;

internal sealed partial class TripExecutionService
{
    public async Task<GpsJourney> ReadGpsJourneyAsync(long actor, long id, CancellationToken ct)
    {
        var result = await ReadGpsJourneyCoreAsync(actor,id,ct);
        var configured = settings is null ? new Logistics.Contracts.Settings.SystemSettingsData() : await settings.ReadAsync(ct);
        return result with { UpdateIntervalSeconds=configured.GpsUpdateIntervalSeconds, ProximityMeters=configured.GpsProximityMeters };
    }
    private async Task<GpsJourney> ReadGpsJourneyCoreAsync(long actor, long id, CancellationToken ct)
    {
        await AccessAsync(actor, id, false, ct);
        if ((await ActorAsync(actor, ct)).Role != AccountRole.Driver)
            throw new ForbiddenException("Chỉ tài xế sở hữu công việc được sử dụng nguồn GPS.");
        var enabled = simulation?.CurrentValue.Enabled == true;
        DriverGpsScope.Scope scope;
        try { scope = await DriverGpsScope.ReadAsync(db, actor, id, ct, company.Value); }
        catch (ForbiddenException e) { return new(enabled, false, e.Message); }
        if (!enabled) return new(false, true, "Mô phỏng GPS đang tắt.", scope.Basis);
        if (routing is null) return new(true, true, "Chưa có dịch vụ tuyến đường.", scope.Basis);
        var depotBasis = System.Text.Json.JsonSerializer.Serialize(new { company.Value.Verified,
            company.Value.Latitude, company.Value.Longitude, company.Value.VerificationSource });
        var cacheKey = $"driver-gps:{actor}:{scope.Basis}:{depotBasis}";
        if (routeCache?.TryGetValue(cacheKey, out GpsJourney? cached) == true && cached is not null) return cached;
        var trip = scope.Trip;
        var stops = await db.TripStops.AsNoTracking().Include(s => s.RequestStop).Where(s => s.TripId == id)
            .OrderBy(s => s.StopType == StopType.Pickup ? 0 : 1).ThenBy(s => s.PlannedSequence).ToListAsync(ct);
        GpsJourney Missing(string reason) => new(true, true, reason, scope.Basis);
        GeoCoordinate? from = null, to = null;
        string fromLabel, toLabel, kind, key, routeBasis;
        double? seconds = null;
        bool atDestination;
        if (scope.Returning)
        {
            if (await ReturnBlockAsync(trip, scope.Driver, ct) is { } blocked) return Missing(blocked);
            if (trip.WorkEndLatitude is null || trip.WorkEndLongitude is null) return Missing("Thiếu điểm xuất phát thực tế về Kho.");
            from = new((double)trip.WorkEndLatitude, (double)trip.WorkEndLongitude);
            to = new((double)trip.DepotLatitude!.Value, (double)trip.DepotLongitude!.Value);
            fromLabel = trip.WorkEndAddress ?? "Điểm hoàn tất thực tế"; toLabel = CompanyHandoverOptions.Address;
            kind = "DepotReturn"; key = "depot-return"; atDestination = false;
            seconds = trip.DepotReturnRouteSeconds; routeBasis = "SavedDepotReturnDuration/AdditionalRoutingGeometry";
        }
        else
        {
            var planRead = await new TripPlanningService(db, routing, clock, company).ReadTripPlanAsync(id, ct);
            if (!planRead.IsCurrent || planRead.Plan is not { } plan) return Missing("Kế hoạch thiếu hoặc hết hiệu lực. Cần điều phối kiểm tra trước khi mô phỏng.");
            var next = stops.FirstOrDefault(s => !Terminal(s));
            var previous = next is null ? stops.LastOrDefault(s => s.ArrivedAt != null && !s.SkippedNoCargo)
                : stops.TakeWhile(s => s.Id != next.Id).LastOrDefault(s => s.ArrivedAt != null && !s.SkippedNoCargo);
            if (next is not null)
            {
                if (next.RequestStop.LocationConfirmedAt is null) return Missing("Điểm đến chưa có tọa độ đã xác nhận.");
                if (next.StopType == StopType.Delivery)
                {
                    var relevant = await db.CargoLots.AsNoTracking().Where(l => l.RequestId == trip.RequestId && l.DeliveryStopId == next.RequestStopId).Select(l => l.Id).ToArrayAsync(ct);
                    if (!await db.StopCargoResults.AnyAsync(r => relevant.Contains(r.CargoLotId)
                        && r.TripStop.TripId == id && r.TripStop.StopType == StopType.Pickup && r.ActualQuantity > 0, ct))
                        return Missing("Không có hàng để giao tại điểm tiếp theo. Hãy ghi kết quả 0 theo luồng nghiệp vụ; không mô phỏng một lần đến giả.");
                }
                to = new((double)next.Latitude, (double)next.Longitude); toLabel = next.Address;
                kind = "Stop"; key = "stop:" + next.Id; atDestination = next.ArrivedAt != null;
                if (previous is not null)
                {
                    seconds = plan.Legs.SingleOrDefault(l => l.FromStopId == previous.RequestStopId && l.ToStopId == next.RequestStopId)?.DurationSeconds;
                    routeBasis = seconds is null ? "ActualPreviousStop/AdditionalRouting" : "SavedPlanningLeg/AdditionalRoutingGeometry";
                }
                else routeBasis = "AssignmentConnection/AdditionalRouting";
            }
            else
            {
                if (previous is null) return Missing("Thiếu điểm thực tế cuối cùng để đi bàn giao.");
                var lots = await db.CargoLots.AsNoTracking().Where(l => l.RequestId == trip.RequestId).ToListAsync(ct);
                if ((await RemainingAsync(stops, lots, ct)).Count == 0)
                    return Missing("Không còn hàng cần bàn giao công ty. Hãy xác nhận Kết thúc công việc theo tiến trình hiện hành.");
                if (!company.Value.Verified) return Missing("Chưa có tọa độ công ty đã xác minh. Không thể chạy đoạn bàn giao.");
                var handover = await db.ReturnHandovers.AsNoTracking().SingleOrDefaultAsync(h => h.TripId == id, ct);
                if (handover is not null && handover.CompanyAddress is null) return Missing("Bàn giao lịch sử thiếu căn cứ địa điểm.");
                var latitude = handover?.CompanyLatitude ?? company.Value.Latitude;
                var longitude = handover?.CompanyLongitude ?? company.Value.Longitude;
                if (latitude is null || longitude is null) return Missing("Bàn giao thiếu tọa độ đã xác minh.");
                to = new((double)latitude, (double)longitude); toLabel = handover?.CompanyAddress ?? CompanyHandoverOptions.Address;
                kind = "CompanyHandover"; key = "company"; atDestination = handover?.ArrivedAt != null;
                routeBasis = "ActualPreviousStop/CompanyHandover/AdditionalRouting";
            }
            if (previous is not null)
            {
                from = new((double)previous.Latitude, (double)previous.Longitude); fromLabel = previous.Address;
            }
            else if (scope.Assignment.ConnectionMode == "Direct" && scope.Assignment.ConnectionSourceTripId is { } sourceId)
            {
                var source = await db.Trips.AsNoTracking().SingleAsync(t => t.Id == sourceId, ct);
                if (source.WorkCompletedAt is null || source.WorkEndLatitude is null || source.WorkEndLongitude is null
                    || source.DepotReturnStartedAt != null) return Missing("Chưa có nguồn nối thẳng thực tế hợp lệ.");
                from = new((double)source.WorkEndLatitude, (double)source.WorkEndLongitude); fromLabel = source.WorkEndAddress ?? "Điểm hoàn tất chuyến trước";
            }
            else if ((scope.Assignment.ConnectionMode is "FromDepot" or "ViaDepot"
                || (scope.Assignment.ConnectionSourceTripId is null && scope.Assignment.ChainBasis is not null)) && company.Value.Verified)
            {
                if (scope.Assignment.ConnectionMode == "ViaDepot" && scope.Assignment.ConnectionSourceTripId is { } sourceId2
                    && !await db.Trips.AnyAsync(t => t.Id == sourceId2 && (t.DepotReturnedAt != null || t.WorkEndSource!.StartsWith("Company:")), ct))
                    return Missing("Cần xác nhận đã về Kho trước khi chạy đoạn từ Kho.");
                from = new((double)company.Value.Latitude!.Value, (double)company.Value.Longitude!.Value); fromLabel = CompanyHandoverOptions.Address;
            }
            else return Missing("Thiếu căn cứ điểm xuất phát từ phân công hoặc tọa độ Kho đã xác minh.");
        }
        RouteCalculationResult route;
        try { route = await routing.CalculateAsync([from!, to!], ct); }
        catch (GeoProviderException) { return Missing("Chưa lấy được hình học tuyến đường bộ. Hãy tải lại đoạn sau."); }
        if (!TripPlanningService.ValidRoute(route, 2) || route.Geometry is not { Count: >= 2 } || route.Geometry.Any(p => p is null))
            return Missing("Tuyến đường bộ thiếu hình học hoặc thời lượng hợp lệ.");
        seconds ??= route.Legs![0].DurationSeconds;
        if (!double.IsFinite(seconds.Value) || seconds <= 0) return Missing("Đoạn di chuyển chưa có thời lượng dương hợp lệ.");
        var after = await DriverGpsScope.ReadAsync(db, actor, id, ct, company.Value);
        if (scope.Basis != after.Basis || simulation?.CurrentValue.Enabled != true) throw new ConflictException("Căn cứ đã thay đổi khi tính tuyến. Hãy tải lại tiến trình.");
        var result = new GpsJourney(true, true, null, scope.Basis, new(key, kind, fromLabel, toLabel, seconds.Value,
            route.DistanceMeters, routeBasis, atDestination,
            route.Geometry.Select(p => new GpsJourneyPoint((decimal)p.Latitude, (decimal)p.Longitude)).ToArray(),
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { route.Geometry, seconds, routeBasis })))));
        routeCache?.Set(cacheKey, result, TimeSpan.FromMinutes(5));
        return result;
    }
}
