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
        int ExtraStops, decimal ExtraStopVnd, string RouteHash, DateTimeOffset ExpiresAt, long? HandlingTariffId = null, decimal HandlingTotal = 0, int PricingVersion = 1);
    private sealed record StandardPreviewInput(
        RoutePoint[] Points,
        VehicleType Vehicle,
        decimal TotalWeightKg,
        string SourceHash,
        TariffRow Tariff,
        DateTimeOffset EvaluatedAt);
    private sealed record FastTrackPreviewInput(
        long AgreementId,
        string AgreementNumber,
        RoutePoint[] Points,
        VehicleType Vehicle,
        decimal TotalWeightKg,
        string SourceHash,
        TariffRow Tariff,
        DateTimeOffset EvaluatedAt);
    internal sealed record Prepared(string BasisJson, List<QuotationChargeInput> Lines);
    private sealed record StoredBasis(QuotationRouteBasis Route, string RouteHash, string? SourceHash = null, bool NeedsReprice = false);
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
        var now = clock.GetUtcNow();
        return rows.Where(t => t.EffectiveFrom > now || t.Id == rows.First(r => r.VehicleTypeId == t.VehicleTypeId && r.EffectiveFrom <= now).Id).Select(t => new RouteTariffResponse(t.Id, t.VehicleTypeId, t.VehicleName, t.EffectiveFrom,
            Bands(t), t.ExtraStopVnd)).ToArray();
    }

    public Task<RouteTariffResponse> AddAsync(RouteTariffInput input, long accountId, CancellationToken ct)
    {
        if (input.OperationId == Guid.Empty) throw new BadRequestException("Cần mã thao tác lưu bảng giá (OperationId).");
        return new QuotationCommandRunner(db, clock).RunAsync(accountId, "POST", "/api/route-pricing/tariffs",
            input.OperationId.ToString("N"), input, _ => AddCoreAsync(input, accountId, ct), ct);
    }
    private async Task<RouteTariffResponse> AddCoreAsync(RouteTariffInput input, long accountId, CancellationToken ct)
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
        StaffScope.Audit(db, actor, now, "ROUTE_TARIFF", id, "ROUTE_TARIFF_CREATED", new { effective, input.Bands, input.ExtraStopVnd }, fallbackAccountId: accountId);
        await db.SaveChangesAsync(ct);
        return new(id, vehicle.Id, vehicle.Name, effective, input.Bands, input.ExtraStopVnd);
    }

    public async Task<QuotationRoutePreview> PreviewAsync(long requestId, long vehicleId, CancellationToken ct)
    {
        // Caller-owned transaction exception: never open, commit, dispose, or mark READ ONLY the caller's transaction.
        if (db.Database.CurrentTransaction is not null)
        {
            var input = await LoadStandardPreviewInputAsync(requestId, vehicleId, clock.GetUtcNow(), ct);
            var meters = await CalculateRouteMetersAsync(input.Points, ct);
            var handling = await HandlingAsync(requestId, ct, input.EvaluatedAt);
            return BuildStandardPreview(requestId, input, meters, handling);
        }

        StandardPreviewInput phase1;
        await using (var phase1Snapshot = await BeginReadOnlySnapshotAsync(ct))
        {
            phase1 = await LoadStandardPreviewInputAsync(requestId, vehicleId, clock.GetUtcNow(), ct);
            if (phase1Snapshot is not null)
            {
                await phase1Snapshot.CommitAsync(ct);
            }
        }

        // Execute OSRM HTTP call with zero database transactions open.
        var routeMeters = await CalculateRouteMetersAsync(phase1.Points, ct);

        await using var phase3Snapshot = await BeginReadOnlySnapshotAsync(ct);
        var phase3 = await LoadStandardPreviewInputAsync(requestId, vehicleId, clock.GetUtcNow(), ct);
        if (phase3.SourceHash != phase1.SourceHash
            || phase3.Vehicle.Id != phase1.Vehicle.Id
            || phase3.TotalWeightKg != phase1.TotalWeightKg)
        {
            throw new ConflictException("Dữ liệu yêu cầu đã thay đổi trong lúc tính tuyến. Vui lòng xem trước lại.");
        }

        var phase3Handling = await HandlingAsync(requestId, ct, phase3.EvaluatedAt);
        var preview = BuildStandardPreview(requestId, phase3, routeMeters, phase3Handling);
        if (phase3Snapshot is not null)
        {
            await phase3Snapshot.CommitAsync(ct);
        }

        return preview;
    }

    private QuotationRoutePreview BuildStandardPreview(
        long requestId,
        StandardPreviewInput input,
        decimal meters,
        HandlingPriceBasis handling)
    {
        var basis = Calculate(input.Tariff, input.Points, meters) with { Handling = handling };
        var receipt = new Receipt(
            requestId,
            input.Vehicle.Id,
            meters,
            input.Tariff.Id,
            basis.FareVnd,
            basis.ExtraStops,
            basis.ExtraStopVnd,
            input.SourceHash,
            input.EvaluatedAt.AddMinutes(30),
            handling.TariffId,
            handling.TotalVnd,
            2);
        var payload = JsonSerializer.SerializeToUtf8Bytes(receipt);
        return new(basis, Convert.ToBase64String(payload) + "." + Convert.ToBase64String(Sign(payload)));
    }

    private async Task<StandardPreviewInput> LoadStandardPreviewInputAsync(
        long requestId,
        long vehicleId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var request = await db.TransportRequests.AsNoTracking().ForStaff(actor).SingleOrDefaultAsync(x => x.Id == requestId, ct)
            ?? throw new NotFoundException("Không tìm thấy yêu cầu vận chuyển.");
        var errors = new QuotationDraftRules(clock).ValidateRequest(request);
        if (errors.Count > 0)
        {
            throw new ValidationException(errors);
        }

        var points = await PointsAsync(requestId, ct);
        var vehicle = await db.VehicleTypes.AsNoTracking().SingleOrDefaultAsync(v => v.Id == vehicleId, ct)
            ?? throw new NotFoundException("Không tìm thấy nhóm xe.");
        CheckVehicle(vehicle, request.TotalWeightKg);
        var tariff = await ActiveTariffAsync(vehicle.Id, now, ct);
        var sourceHash = await SourceHashAsync(requestId, points, ct);
        return new StandardPreviewInput(points, vehicle, request.TotalWeightKg, sourceHash, tariff, now);
    }

    internal async Task<Prepared> PrepareAsync(QuotationDraftInput input, TransportRequest request, CancellationToken ct)
    {
        var receipt = Decode(input.RoutePricingReceipt);
        if (receipt.PricingVersion != 2 || receipt.RequestId != request.Id || receipt.ExpiresAt <= clock.GetUtcNow())
            throw new ConflictException("Căn cứ báo giá hết hạn hoặc không thuộc yêu cầu này. Hãy tính lại cước.");
        var points = await PointsAsync(request.Id, ct);
        if (await SourceHashAsync(request.Id, points, ct) != receipt.RouteHash)
            throw new ConflictException("Các điểm lấy/giao đã thay đổi. Hãy tính lại cước.");
        var vehicle = await LockVehicleAsync(receipt.VehicleTypeId, false, ct);
        CheckVehicle(vehicle, request.TotalWeightKg);
        var tariff = await ActiveTariffAsync(vehicle.Id, clock.GetUtcNow(), ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock_shared({HandlingPricingService.LockId})", ct);
        var handling = await HandlingAsync(request.Id, ct);
        var basis = Calculate(tariff, points, receipt.Meters) with { Handling = handling };
        if (basis.TariffId != receipt.TariffId || basis.FareVnd != receipt.Fare || basis.ExtraStops != receipt.ExtraStops
            || basis.ExtraStopVnd != receipt.ExtraStopVnd || handling.TariffId != receipt.HandlingTariffId || handling.TotalVnd != receipt.HandlingTotal)
            throw new ConflictException("Bảng giá đã thay đổi. Hãy tính lại cước trước khi lưu.");
        return new(JsonSerializer.Serialize(new StoredBasis(basis, Hash(points), receipt.RouteHash)), ChargeLines(basis));
    }

    public async Task<Logistics.Contracts.TransportRequests.FastTrackPricingPreviewResponse> PreviewForFastTrackAsync(
        long requestId,
        long? vehicleTypeId,
        CancellationToken ct)
    {
        // Caller-owned transaction exception: never open, commit, dispose, or mark READ ONLY the caller's transaction.
        if (db.Database.CurrentTransaction is not null)
        {
            var input = await LoadFastTrackPreviewInputAsync(requestId, vehicleTypeId, clock.GetUtcNow(), ct);
            var meters = await CalculateRouteMetersAsync(input.Points, ct);
            var handling = await HandlingAsync(requestId, ct, input.EvaluatedAt);
            return BuildFastTrackPreview(requestId, input, meters, handling);
        }

        FastTrackPreviewInput phase1;
        await using (var phase1Snapshot = await BeginReadOnlySnapshotAsync(ct))
        {
            phase1 = await LoadFastTrackPreviewInputAsync(requestId, vehicleTypeId, clock.GetUtcNow(), ct);
            if (phase1Snapshot is not null)
            {
                await phase1Snapshot.CommitAsync(ct);
            }
        }

        // Execute OSRM HTTP call with zero database transactions open.
        var routeMeters = await CalculateRouteMetersAsync(phase1.Points, ct);

        await using var phase3Snapshot = await BeginReadOnlySnapshotAsync(ct);
        var phase3 = await LoadFastTrackPreviewInputAsync(requestId, vehicleTypeId, clock.GetUtcNow(), ct);
        if (phase3.SourceHash != phase1.SourceHash
            || phase3.Vehicle.Id != phase1.Vehicle.Id
            || phase3.AgreementId != phase1.AgreementId
            || phase3.TotalWeightKg != phase1.TotalWeightKg)
        {
            throw new ConflictException("Dữ liệu yêu cầu đã thay đổi trong lúc tính tuyến. Vui lòng xem trước lại.");
        }

        var phase3Handling = await HandlingAsync(requestId, ct, phase3.EvaluatedAt);
        var response = BuildFastTrackPreview(requestId, phase3, routeMeters, phase3Handling);
        if (phase3Snapshot is not null)
        {
            await phase3Snapshot.CommitAsync(ct);
        }

        return response;
    }

    private Logistics.Contracts.TransportRequests.FastTrackPricingPreviewResponse BuildFastTrackPreview(
        long requestId,
        FastTrackPreviewInput input,
        decimal meters,
        HandlingPriceBasis handling)
    {
        var basis = Calculate(input.Tariff, input.Points, meters) with { Handling = handling };
        var totalAmount = basis.FareVnd + (basis.ExtraStops * basis.ExtraStopVnd) + handling.TotalVnd;
        if (!QuotationMoney.IsWholeVnd(totalAmount) || totalAmount <= 0)
        {
            throw new BadRequestException("Tổng cước duyệt nhanh không hợp lệ.");
        }

        var expiresAt = input.EvaluatedAt.AddMinutes(30);
        var receipt = new Receipt(
            requestId,
            input.Vehicle.Id,
            meters,
            input.Tariff.Id,
            basis.FareVnd,
            basis.ExtraStops,
            basis.ExtraStopVnd,
            input.SourceHash,
            expiresAt,
            handling.TariffId,
            handling.TotalVnd,
            2);
        var payload = JsonSerializer.SerializeToUtf8Bytes(receipt);
        var token = Convert.ToBase64String(payload) + "." + Convert.ToBase64String(Sign(payload));

        return new Logistics.Contracts.TransportRequests.FastTrackPricingPreviewResponse(
            requestId,
            input.AgreementId,
            input.AgreementNumber,
            input.Vehicle.Id,
            input.Vehicle.Name,
            totalAmount,
            basis,
            token,
            expiresAt);
    }

    private async Task<FastTrackPreviewInput> LoadFastTrackPreviewInputAsync(
        long requestId,
        long? vehicleTypeId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var request = await db.TransportRequests.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == requestId && x.DeletedAt == null, ct)
            ?? throw new NotFoundException("Không tìm thấy yêu cầu vận chuyển.");
        if (request.Status != TransportRequestStatus.PendingReview)
        {
            throw new ConflictException("Chỉ xem trước giá hợp đồng nguyên tắc cho yêu cầu đang chờ duyệt.");
        }

        if (request.FrameworkAgreementId is not { } faId)
        {
            throw new BadRequestException("Yêu cầu này không gắn hợp đồng nguyên tắc.");
        }

        var agreement = await db.CustomerFrameworkAgreements.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == faId, ct)
            ?? throw new ConflictException("Không tìm thấy hợp đồng nguyên tắc của yêu cầu.");
        if (agreement.CustomerId != request.CustomerId
            || !Logistics.Application.RegularCustomers.FrameworkAgreementRules.IsCurrentlyValid(
                agreement.Status,
                agreement.EffectiveFrom,
                agreement.EffectiveTo,
                now))
        {
            throw new ConflictException("Hợp đồng nguyên tắc không còn hiệu lực để tính giá duyệt nhanh.");
        }

        long? templateVehicleId = null;
        if (vehicleTypeId is null && request.SourceTemplateId is { } sourceTemplateId)
        {
            templateVehicleId = await db.CustomerOrderTemplates.AsNoTracking()
                .Where(t => t.Id == sourceTemplateId)
                .Select(t => t.DefaultVehicleTypeId)
                .SingleOrDefaultAsync(ct);
        }

        var targetVehicleId = vehicleTypeId ?? templateVehicleId ?? agreement.DefaultVehicleTypeId
            ?? throw new BadRequestException("Vui lòng chọn loại xe để tính giá duyệt nhanh.");
        var points = await PointsAsync(requestId, ct);
        var missingHandling = await db.RequestStops.AsNoTracking()
            .AnyAsync(s => s.RequestId == requestId && (s.HandlingProvider == null || s.HandlingProvider == ""), ct);
        if (missingHandling)
        {
            throw new BadRequestException("Mọi điểm dừng của đơn hợp đồng nguyên tắc phải chọn bên bốc/dỡ trước khi tính giá.");
        }

        var vehicle = await db.VehicleTypes.AsNoTracking().SingleOrDefaultAsync(v => v.Id == targetVehicleId, ct)
            ?? throw new NotFoundException("Không tìm thấy nhóm xe.");
        CheckVehicle(vehicle, request.TotalWeightKg);

        var tariff = await ActiveTariffAsync(vehicle.Id, now, ct);
        var sourceHash = await SourceHashAsync(requestId, points, ct);
        return new FastTrackPreviewInput(
            agreement.Id,
            agreement.AgreementNumber,
            points,
            vehicle,
            request.TotalWeightKg,
            sourceHash,
            tariff,
            now);
    }

    private async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?> BeginReadOnlySnapshotAsync(CancellationToken ct)
    {
        if (!db.Database.IsNpgsql())
        {
            return null;
        }

        var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        try
        {
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    private async Task<decimal> CalculateRouteMetersAsync(RoutePoint[] points, CancellationToken ct)
    {
        var route = await routing.CalculateAsync(
            points.Select(p => new GeoCoordinate((double)p.Latitude, (double)p.Longitude)).ToArray(),
            ct);
        if (!double.IsFinite(route.DistanceMeters) || route.DistanceMeters is < 0 or > 100_000_000)
        {
            throw new BadRequestException("Quãng đường định tuyến không hợp lệ.");
        }

        return Math.Round((decimal)route.DistanceMeters, 3, MidpointRounding.AwayFromZero);
    }

    internal async Task<(long VehicleTypeId, decimal TotalAmount, string BasisJson)> VerifyAndFreezeFastTrackAsync(
        string? receiptToken,
        TransportRequest request,
        CancellationToken ct)
    {
        var receipt = Decode(receiptToken);
        if (receipt.PricingVersion != 2 || receipt.RequestId != request.Id || receipt.ExpiresAt <= clock.GetUtcNow())
        {
            throw new ConflictException("Căn cứ tính giá duyệt nhanh đã hết hạn hoặc không thuộc yêu cầu này. Hãy tính lại cước.");
        }

        var points = await PointsAsync(request.Id, ct);
        if (await SourceHashAsync(request.Id, points, ct) != receipt.RouteHash)
        {
            throw new ConflictException("Điểm dừng, khối lượng hoặc bên bốc/dỡ đã thay đổi. Hãy tính lại cước trước khi duyệt.");
        }

        var vehicle = await LockVehicleAsync(receipt.VehicleTypeId, false, ct);
        CheckVehicle(vehicle, request.TotalWeightKg);
        var tariff = await ActiveTariffAsync(vehicle.Id, clock.GetUtcNow(), ct);
        if (db.Database.IsNpgsql())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock_shared({HandlingPricingService.LockId})",
                ct);
        }

        var handling = await HandlingAsync(request.Id, ct);
        var basis = Calculate(tariff, points, receipt.Meters) with { Handling = handling };
        if (basis.TariffId != receipt.TariffId
            || basis.FareVnd != receipt.Fare
            || basis.ExtraStops != receipt.ExtraStops
            || basis.ExtraStopVnd != receipt.ExtraStopVnd
            || handling.TariffId != receipt.HandlingTariffId
            || handling.TotalVnd != receipt.HandlingTotal)
        {
            throw new ConflictException("Bảng giá tuyến hoặc bốc/dỡ đã thay đổi. Hãy tính lại cước trước khi duyệt.");
        }

        var totalAmount = basis.FareVnd + (basis.ExtraStops * basis.ExtraStopVnd) + handling.TotalVnd;
        if (!QuotationMoney.IsWholeVnd(totalAmount) || totalAmount <= 0)
        {
            throw new ConflictException("Tổng cước duyệt nhanh không hợp lệ.");
        }

        var basisJson = JsonSerializer.Serialize(new StoredBasis(basis, Hash(points), receipt.RouteHash));
        return (vehicle.Id, totalAmount, basisJson);
    }

    internal async Task VerifyPublicationAsync(Quotation quote, TransportRequest request,
        IReadOnlyList<QuotationChargeItem> lines, CancellationToken ct)
    {
        var stored = ReadStored(quote.RoutePriceBasisJson);
        if (stored is null) return;
        var basis = stored.Route;
        var vehicle = await LockVehicleAsync(basis.VehicleTypeId, false, ct);
        CheckVehicle(vehicle, request.TotalWeightKg);
        var points = await PointsAsync(request.Id, ct);
        // Publication validates immutable saved evidence, not whichever tariff is active today.
        if (stored.NeedsReprice || Hash(points) != stored.RouteHash || stored.SourceHash is not null && await SourceHashAsync(request.Id, points, ct) != stored.SourceHash
            || !LinesMatch(ChargeLines(basis), lines))
            throw new ConflictException("Tuyến, khối lượng hoặc bên bốc/dỡ đã thay đổi. Hãy tính lại và kiểm tra giá trước khi lưu/phát hành.");
    }

    internal async Task<Prepared> PreserveSavedAsync(Quotation quote, TransportRequest request, IReadOnlyList<QuotationChargeInput> input, CancellationToken ct)
    {
        var lines = await db.QuotationChargeItems.AsNoTracking().Where(l=>l.QuotationId==quote.Id).ToArrayAsync(ct);
        await VerifyPublicationAsync(quote, request, lines, ct);
        var stored=ReadStored(quote.RoutePriceBasisJson) ?? throw new ConflictException("Thiếu căn cứ báo giá đã lưu.");
        var expected=ChargeLines(stored.Route);
        if (!expected.Select(l=>(l.SequenceNumber,l.ChargeType,l.Quantity,l.UnitPrice,l.Description)).SequenceEqual(
            input.OrderBy(l=>l.SequenceNumber).Select(l=>(l.SequenceNumber,l.ChargeType,l.Quantity,l.UnitPrice,l.Description))))
            throw new ConflictException("Không được sửa số tiền đã sinh. Hãy bấm Tính cước để xác nhận căn cứ mới.");
        return new(quote.RoutePriceBasisJson!, input.ToList());
    }
    private static bool LinesMatch(IReadOnlyList<QuotationChargeInput> expected, IReadOnlyList<QuotationChargeItem> lines) =>
        expected.Select(l=>(l.SequenceNumber,l.ChargeType,l.Quantity,l.UnitPrice,l.Description)).SequenceEqual(
            lines.OrderBy(l=>l.SequenceNumber).Select(l=>(l.SequenceNumber,
                l.ChargeType switch { QuotationChargeType.TripFare=>"TRIP_FARE", QuotationChargeType.ExtraStop=>"EXTRA_STOP", QuotationChargeType.SpecialHandling=>"SPECIAL_HANDLING", _=>l.ChargeType.ToString().ToUpperInvariant() },
                (decimal?)l.Quantity,(decimal?)l.UnitPrice,l.Description)));

    private async Task<HandlingPriceBasis> HandlingAsync(
        long requestId,
        CancellationToken ct,
        DateTimeOffset? evaluatedAt = null)
    {
        var stops = await db.RequestStops.AsNoTracking().Where(s => s.RequestId == requestId).OrderBy(s => s.SequenceNumber).ThenBy(s => s.Id).ToArrayAsync(ct);
        var lots = await db.CargoLots.AsNoTracking().Where(l => l.RequestId == requestId).OrderBy(l => l.Id).ToArrayAsync(ct);
        return await new HandlingPricingService(db, clock, actor).CalculateAsync(
            stops.Select(s => new HandlingPoint(s.Id, s.SequenceNumber, s.StopType.ToString(), s.Address, s.HandlingProvider)).ToArray(),
            lots.Select(l => new HandlingLot(l.Id, l.PickupStopId, l.DeliveryStopId, l.WeightKg)).ToArray(),
            ct,
            evaluatedAt);
    }
    private async Task<string> SourceHashAsync(long requestId, RoutePoint[] points, CancellationToken ct)
    {
        var choices=await db.RequestStops.AsNoTracking().Where(s=>s.RequestId==requestId).OrderBy(s=>s.Id).Select(s=>new { s.Id,s.HandlingProvider }).ToArrayAsync(ct);
        var lots=await db.CargoLots.AsNoTracking().Where(l=>l.RequestId==requestId).OrderBy(l=>l.Id).Select(l=>new { l.Id,l.PickupStopId,l.DeliveryStopId,l.WeightKg }).ToArrayAsync(ct);
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { points,choices,lots })));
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
        if (basis.Handling is { } handling)
            foreach(var p in handling.Points.Where(p=>p.Provider=="COMPANY"))
                rows.Add(new() { ClientKey=Guid.NewGuid(), SequenceNumber=rows.Count+1, ChargeType="SPECIAL_HANDLING",
                    Description=HandlingPricePresentation.Describe(p),
                    Quantity=1, UnitPrice=p.PriceVnd });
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
            if (value is null || value.Length > 65536) throw new FormatException();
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
        SHA256.HashData(Encoding.UTF8.GetBytes("Logistics.LOG37.RoutePricing.v2\0" + jwt.Value.SigningKey)), payload);
    private static string Hash(RoutePoint[] points) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(points)));
}
