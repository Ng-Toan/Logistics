using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Application.Quotations;
using Logistics.Application.Staff;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Authentication;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Staff;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure.Quotations;

public sealed class QuotationPricingService(LogisticsDbContext db, IRoutingService routing, TimeProvider clock,
    IOptions<JwtOptions> jwt, IStaffWorkflowActor? actor = null)
{
    private sealed record TariffRow(long Id, long VehicleTypeId, string VehicleName, DateTimeOffset EffectiveFrom,
        string BandsJson, decimal ExtraStopVnd);
    private sealed record RoutePoint(long Id, int Order, string Type, string Address, decimal Latitude, decimal Longitude);
    private sealed record Receipt(long RequestId, long VehicleTypeId, decimal Meters, long TariffId, decimal Fare,
        int ExtraStops, decimal ExtraStopVnd, string RouteHash, DateTimeOffset ExpiresAt);
    internal sealed record Prepared(string BasisJson, List<QuotationChargeInput> Lines);
    private sealed record StoredBasis(QuotationRouteBasis Route, string RouteHash);
    private static readonly TimeSpan Vietnam = TimeSpan.FromHours(7);

    public async Task<IReadOnlyList<RoutePricingVehicle>> VehiclesAsync(CancellationToken ct) =>
        await db.VehicleTypes.AsNoTracking().Where(v => v.IsActive).OrderBy(v => v.MaximumWeightKg)
            .Select(v => new RoutePricingVehicle(v.Id, v.Name, v.MaximumWeightKg)).ToArrayAsync(ct);

    public async Task<IReadOnlyList<RouteTariffResponse>> ListAsync(CancellationToken ct)
    {
        var rows = await db.Database.SqlQuery<TariffRow>($"""
            SELECT t.tariff_id AS "Id", t.vehicle_type_id AS "VehicleTypeId", v.vehicle_type_name AS "VehicleName",
                   t.effective_from AS "EffectiveFrom", t.bands::text AS "BandsJson", t.extra_stop_vnd AS "ExtraStopVnd"
            FROM public.route_tariffs t JOIN public.vehicle_types v USING(vehicle_type_id)
            ORDER BY t.effective_from DESC, t.tariff_id DESC
            """).ToArrayAsync(ct);
        return rows.Select(t => new RouteTariffResponse(t.Id, t.VehicleTypeId, t.VehicleName, t.EffectiveFrom,
            Bands(t), t.ExtraStopVnd)).ToArray();
    }

    public async Task<RouteTariffResponse> AddAsync(RouteTariffInput input, long accountId, CancellationToken ct)
    {
        if (input.VehicleTypeId <= 0 || input.Bands is null || input.Bands.Count is < 1 or > 100
            || input.Bands.Any(b => b is null || b.ThroughKm <= 0 || !QuotationMoney.IsWholeVnd(b.FareVnd) || b.FareVnd <= 0)
            || input.Bands[^1].ThroughKm != 100 || !QuotationMoney.IsWholeVnd(input.ExtraStopVnd)
            || input.Bands.Zip(input.Bands.Skip(1)).Any(pair => pair.First.ThroughKm >= pair.Second.ThroughKm
                || pair.First.FareVnd > pair.Second.FareVnd))
            throw new BadRequestException("Các mốc km phải tăng dần và kết thúc ở 100 km. Cước phải là số nguyên VND, dương và không giảm giữa các dải.");
        var now = clock.GetUtcNow();
        if (input.EffectiveFrom.ToOffset(Vietnam).Date < now.ToOffset(Vietnam).Date)
            throw new BadRequestException("Ngày hiệu lực phải từ hôm nay trở đi.");
        var effective = input.EffectiveFrom <= now ? now : input.EffectiveFrom.ToUniversalTime();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var vehicle = await LockVehicleAsync(input.VehicleTypeId, true, ct);
        if (!vehicle.IsActive) throw new BadRequestException("Loại xe đã ngừng sử dụng.");
        if (await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM public.route_tariffs
            WHERE vehicle_type_id = {vehicle.Id} AND effective_from = {effective}
            """).AnyAsync(ct))
            throw new ConflictException("Đã có bảng giá cho loại xe tại thời điểm hiệu lực này.");
        var bands = JsonSerializer.Serialize(input.Bands);
        // Use identity allocation explicitly so the scalar query stays a SELECT.
        var id = await db.Database.SqlQueryRaw<long>(
            "SELECT nextval(pg_get_serial_sequence('public.route_tariffs', 'tariff_id')) AS \"Value\"").SingleAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO public.route_tariffs(tariff_id, vehicle_type_id, effective_from, bands, extra_stop_vnd, created_by_account_id)
            OVERRIDING SYSTEM VALUE VALUES ({id}, {vehicle.Id}, {effective}, CAST({bands} AS jsonb), {input.ExtraStopVnd}, {accountId})
            """, ct);
        await tx.CommitAsync(ct);
        return new(id, vehicle.Id, vehicle.Name, effective, input.Bands, input.ExtraStopVnd);
    }

    public async Task<QuotationRoutePreview> PreviewAsync(long requestId, long vehicleId, CancellationToken ct)
    {
        var request = await db.TransportRequests.AsNoTracking().ForStaff(actor).SingleOrDefaultAsync(x => x.Id == requestId, ct)
            ?? throw new NotFoundException("Không tìm thấy yêu cầu vận chuyển.");
        var errors = new QuotationDraftRules(clock).ValidateRequest(request);
        if (errors.Count > 0) throw new ValidationException(errors);
        var points = await PointsAsync(requestId, ct);
        var vehicle = await db.VehicleTypes.AsNoTracking().SingleOrDefaultAsync(v => v.Id == vehicleId, ct)
            ?? throw new NotFoundException("Không tìm thấy nhóm xe.");
        CheckVehicle(vehicle, request.TotalWeightKg);
        var now = clock.GetUtcNow();
        var tariff = await ActiveTariffAsync(vehicle.Id, now, ct);
        var route = await routing.CalculateAsync(points.Select(p =>
            new GeoCoordinate((double)p.Latitude, (double)p.Longitude)).ToArray(), ct);
        if (!double.IsFinite(route.DistanceMeters) || route.DistanceMeters is < 0 or > 100_000_000)
            throw new BadRequestException("Quãng đường định tuyến không hợp lệ.");
        var meters = Math.Round((decimal)route.DistanceMeters, 3, MidpointRounding.AwayFromZero);
        var basis = Calculate(tariff, points, meters);
        var receipt = new Receipt(requestId, vehicle.Id, meters, tariff.Id, basis.FareVnd,
            basis.ExtraStops, basis.ExtraStopVnd, Hash(points), now.AddMinutes(30));
        var payload = JsonSerializer.SerializeToUtf8Bytes(receipt);
        return new(basis, Convert.ToBase64String(payload) + "." + Convert.ToBase64String(Sign(payload)));
    }

    internal async Task<Prepared> PrepareAsync(QuotationDraftInput input, TransportRequest request, CancellationToken ct)
    {
        var receipt = Decode(input.RoutePricingReceipt);
        if (receipt.RequestId != request.Id || receipt.ExpiresAt <= clock.GetUtcNow())
            throw new ConflictException("Căn cứ báo giá hết hạn hoặc không thuộc yêu cầu này. Hãy tính lại cước.");
        var points = await PointsAsync(request.Id, ct);
        if (Hash(points) != receipt.RouteHash)
            throw new ConflictException("Các điểm lấy/giao đã thay đổi. Hãy tính lại cước.");
        var vehicle = await LockVehicleAsync(receipt.VehicleTypeId, false, ct);
        CheckVehicle(vehicle, request.TotalWeightKg);
        var tariff = await ActiveTariffAsync(vehicle.Id, clock.GetUtcNow(), ct);
        var basis = Calculate(tariff, points, receipt.Meters);
        if (basis.TariffId != receipt.TariffId || basis.FareVnd != receipt.Fare || basis.ExtraStops != receipt.ExtraStops
            || basis.ExtraStopVnd != receipt.ExtraStopVnd)
            throw new ConflictException("Bảng giá đã thay đổi. Hãy tính lại cước trước khi lưu.");
        return new(JsonSerializer.Serialize(new StoredBasis(basis, receipt.RouteHash)), ChargeLines(basis));
    }

    internal async Task VerifyPublicationAsync(Quotation quote, TransportRequest request,
        IReadOnlyList<QuotationChargeItem> lines, CancellationToken ct)
    {
        var stored = ReadStored(quote.RoutePriceBasisJson);
        if (stored is null) return;
        var basis = stored.Route;
        var vehicle = await LockVehicleAsync(basis.VehicleTypeId, false, ct);
        CheckVehicle(vehicle, request.TotalWeightKg);
        var tariff = await ActiveTariffAsync(vehicle.Id, clock.GetUtcNow(), ct);
        var points = await PointsAsync(request.Id, ct);
        var current = Calculate(tariff, points, basis.DistanceKm * 1000);
        if (Hash(points) != stored.RouteHash || current.TariffId != basis.TariffId || current.FareVnd != basis.FareVnd
            || current.ExtraStops != basis.ExtraStops || current.ExtraStopVnd != basis.ExtraStopVnd
            || !current.Stops.SequenceEqual(basis.Stops)
            || !ChargeLines(basis).Select(l => (l.SequenceNumber, l.ChargeType, l.Quantity, l.UnitPrice, l.Description))
                .SequenceEqual(lines.OrderBy(l => l.SequenceNumber).Select(l => (l.SequenceNumber,
                    l.ChargeType switch { QuotationChargeType.TripFare => "TRIP_FARE", QuotationChargeType.ExtraStop => "EXTRA_STOP", _ => "" },
                    (decimal?)l.Quantity, (decimal?)l.UnitPrice, l.Description))))
            throw new ConflictException("Tuyến hoặc bảng giá áp dụng đã thay đổi. Mở nháp, tính lại và kiểm tra cước trước khi phát hành.");
    }

    internal static QuotationRouteBasis? ReadBasis(string? json) => ReadStored(json)?.Route;
    private static StoredBasis? ReadStored(string? json) =>
        json is null ? null : JsonSerializer.Deserialize<StoredBasis>(json);

    private static List<QuotationChargeInput> ChargeLines(QuotationRouteBasis basis)
    {
        List<QuotationChargeInput> rows = [new() { ClientKey = Guid.NewGuid(), SequenceNumber = 1,
            ChargeType = "TRIP_FARE", Description = "Cước chuyến", Quantity = 1, UnitPrice = basis.FareVnd }];
        if (basis.ExtraStops > 0)
            rows.Add(new() { ClientKey = Guid.NewGuid(), SequenceNumber = 2, ChargeType = "EXTRA_STOP",
                Description = "Phụ phí điểm dừng thêm", Quantity = basis.ExtraStops, UnitPrice = basis.ExtraStopVnd });
        return rows;
    }

    private async Task<RoutePoint[]> PointsAsync(long requestId, CancellationToken ct)
    {
        var stops = await db.RequestStops.AsNoTracking().Where(s => s.RequestId == requestId)
            .OrderBy(s => s.SequenceNumber).ThenBy(s => s.Id).ToArrayAsync(ct);
        if (stops.Length < 2 || stops[0].StopType != StopType.Pickup || stops[^1].StopType != StopType.Delivery
            || stops.Any(s => s.LocationConfirmedAt is null))
            throw new BadRequestException("Cần điểm lấy, điểm giao và vị trí đã xác nhận cho toàn bộ tuyến.");
        return stops.Select(s => new RoutePoint(s.Id, s.SequenceNumber, s.StopType.ToString(), s.Address,
            s.Latitude, s.Longitude)).ToArray();
    }

    private async Task<VehicleType> LockVehicleAsync(long id, bool exclusive, CancellationToken ct)
    {
        var source = exclusive
            ? db.VehicleTypes.FromSqlInterpolated($"SELECT * FROM public.vehicle_types WHERE vehicle_type_id={id} FOR UPDATE")
            : db.VehicleTypes.FromSqlInterpolated($"SELECT * FROM public.vehicle_types WHERE vehicle_type_id={id} FOR SHARE");
        return (await source.AsNoTracking().ToListAsync(ct)).SingleOrDefault()
            ?? throw new NotFoundException("Không tìm thấy nhóm xe.");
    }

    private async Task<TariffRow> ActiveTariffAsync(long vehicle, DateTimeOffset now, CancellationToken ct)
    {
        var matches = await db.Database.SqlQuery<TariffRow>($"""
            SELECT t.tariff_id AS "Id", t.vehicle_type_id AS "VehicleTypeId", v.vehicle_type_name AS "VehicleName",
                   t.effective_from AS "EffectiveFrom", t.bands::text AS "BandsJson", t.extra_stop_vnd AS "ExtraStopVnd"
            FROM public.route_tariffs t JOIN public.vehicle_types v USING(vehicle_type_id)
            WHERE t.vehicle_type_id = {vehicle} AND t.effective_from <= {now}
            ORDER BY t.effective_from DESC LIMIT 1
            """).ToArrayAsync(ct);
        return matches.SingleOrDefault() ?? throw new BadRequestException("Chưa có bảng giá đang hiệu lực cho nhóm xe đã chọn.");
    }

    private static RouteTariffBand[] Bands(TariffRow tariff) =>
        JsonSerializer.Deserialize<RouteTariffBand[]>(tariff.BandsJson) ?? [];

    private static QuotationRouteBasis Calculate(TariffRow tariff, RoutePoint[] points, decimal meters)
    {
        var km = meters / 1000m;
        var bands = Bands(tariff);
        var at100 = bands.SingleOrDefault(b => b.ThroughKm == 100)
            ?? throw new BadRequestException("Bảng giá thiếu mốc 100 km.");
        var fare = km > 100
            ? QuotationMoney.LineAmount(1, at100.FareVnd + (km - 100) * (at100.FareVnd / 100))
            : bands.FirstOrDefault(b => km <= b.ThroughKm)?.FareVnd
                ?? throw new BadRequestException("Bảng giá thiếu dải quãng đường áp dụng.");
        if (!QuotationMoney.IsWholeVnd(fare) || fare <= 0)
            throw new BadRequestException("Cước chuyến vượt giới hạn.");
        return new(tariff.Id, tariff.VehicleTypeId, tariff.VehicleName, km, fare, points.Length - 2,
            tariff.ExtraStopVnd, points.Select(p => new QuotationRouteStop(p.Order, p.Type, p.Address)).ToArray());
    }

    private static void CheckVehicle(VehicleType vehicle, decimal weight)
    {
        if (!vehicle.IsActive || vehicle.MaximumWeightKg <= 0 || weight <= 0 || weight > vehicle.MaximumWeightKg)
            throw new BadRequestException("Nhóm xe không hoạt động hoặc không đủ tải trọng cho yêu cầu.");
    }

    private Receipt Decode(string? value)
    {
        try
        {
            if (value is null || value.Length > 16384) throw new FormatException();
            var parts = value.Split('.');
            if (parts.Length != 2) throw new FormatException();
            var payload = Convert.FromBase64String(parts[0]);
            if (!CryptographicOperations.FixedTimeEquals(Sign(payload), Convert.FromBase64String(parts[1])))
                throw new FormatException();
            return JsonSerializer.Deserialize<Receipt>(payload) ?? throw new FormatException();
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw new BadRequestException("Hãy tính cước theo bảng giá trước khi lưu báo giá.");
        }
    }

    private byte[] Sign(byte[] payload) => HMACSHA256.HashData(
        SHA256.HashData(Encoding.UTF8.GetBytes("Logistics.LOG37.RoutePricing.v1\0" + jwt.Value.SigningKey)), payload);
    private static string Hash(RoutePoint[] points) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(points)));
}
