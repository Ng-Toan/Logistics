using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Authentication;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Quotations;
using Logistics.IntegrationTests.Persistence;
using Logistics.IntegrationTests.Quotations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.IntegrationTests.Log37;

public sealed partial class RoutePricingTests
{
    [DbUpFact]
    public async Task VanFareUsesAgreedBandsAndAConstantRateBeyond100Km()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase("test_log25_");
        var fixture = await CreateAsync(database);
        await using var db = await fixture.Data.Db();
        var pricing = fixture.Pricing(db);
        (double Meters, decimal Fare)[] expectations =
            [(5_000, 180_000), (5_001, 230_000), (54_000, 660_000), (62_000, 780_000),
             (100_000, 900_000), (108_000, 972_000)];

        foreach (var (meters, fare) in expectations)
        {
            fixture.Router.DistanceMeters = meters;
            var preview = await pricing.PreviewAsync(fixture.Data.RequestId, fixture.VehicleId, default);
            Assert.Equal(fare, preview.Route.FareVnd);
            Assert.Equal((decimal)meters / 1_000, preview.Route.DistanceKm);
            Assert.Equal(0, preview.Route.ExtraStops);
            Assert.Equal(2, fixture.Router.RoutedPoints.Count);
        }
    }

    [DbUpFact]
    public async Task ExtraStopAndTripFareAreSavedFromTheServerCalculation()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase("test_log25_");
        var fixture = await CreateAsync(database, extraStop: true);
        await using var db = await fixture.Data.Db();
        var pricing = fixture.Pricing(db);
        fixture.Router.DistanceMeters = 108_000;
        var preview = await pricing.PreviewAsync(fixture.Data.RequestId, fixture.VehicleId, default);
        Assert.Equal(new[] { 10.771, 10.772, 10.773 }, fixture.Router.RoutedPoints.Select(p => p.Latitude));
        Assert.Equal(1, preview.Route.ExtraStops);
        var quote = await fixture.CreateDraftAsync(db, pricing, preview.Receipt);

        await using var reloaded = await fixture.Data.Db();
        var saved = await new QuotationReadService(reloaded).GetByIdAsync(quote.Quotation.Id);
        Assert.Equal(1_002_000m, saved.Quotation.TotalAmount);
        Assert.Equal(108m, saved.Route?.DistanceKm);
        Assert.Collection(saved.Items,
            fare => { Assert.Equal("TripFare", fare.ChargeType); Assert.Equal(972_000m, fare.Amount); },
            stop => { Assert.Equal("ExtraStop", stop.ChargeType); Assert.Equal(30_000m, stop.Amount); });
    }

    [DbUpFact]
    public async Task ExpiredOrModifiedPreviewCannotBeUsedToSaveAQuote()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase("test_log25_");
        var fixture = await CreateAsync(database);
        await using var db = await fixture.Data.Db();
        var pricing = fixture.Pricing(db);
        var preview = await pricing.PreviewAsync(fixture.Data.RequestId, fixture.VehicleId, default);

        await Assert.ThrowsAsync<BadRequestException>(() => fixture.CreateDraftAsync(db, pricing, preview.Receipt + "invalid"));
        fixture.Data.Time.Advance(TimeSpan.FromMinutes(31));
        await Assert.ThrowsAsync<ConflictException>(() => fixture.CreateDraftAsync(db, pricing, preview.Receipt));
        Assert.Empty(await db.Quotations.ToListAsync());
    }

    [DbUpFact]
    public async Task UpdatedTariffPreservesSavedDraftPublicationButInvalidatesUnsavedReceipt()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase("test_log25_");
        var fixture = await CreateAsync(database);
        await using var db = await fixture.Data.Db();
        var pricing = fixture.Pricing(db);
        var initial = await pricing.PreviewAsync(fixture.Data.RequestId, fixture.VehicleId, default);
        var draft = await fixture.CreateDraftAsync(db, pricing, initial.Receipt);

        await fixture.ChangeTariffAsync(pricing, increase: 10_000);
        await fixture.PublishAsync(db, pricing, draft);
        await Assert.ThrowsAsync<ConflictException>(() => fixture.CreateDraftAsync(db, pricing, initial.Receipt));
        Assert.Single(await db.QuotationEmailOutbox.ToListAsync());

        var preview = await pricing.PreviewAsync(fixture.Data.RequestId, fixture.VehicleId, default);
        var refreshed = await fixture.CreateDraftAsync(db, pricing, preview.Receipt);
        await fixture.PublishAsync(db, pricing, refreshed);
        var token = await fixture.Data.Token(refreshed.Quotation.Id);

        await fixture.ChangeTariffAsync(pricing, increase: 20_000);
        await using var reader = await fixture.Data.Db();
        var page = await new QuotationPublicReplyService(reader, fixture.Data.Time).ReadAsync(token, default);
        Assert.NotNull(page);
        Assert.Equal(670_000m, page.Total);
        Assert.Equal(54m, page.Route?.DistanceKm);
        var protectedBasis = await Assert.ThrowsAsync<PostgresException>(() => reader.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE public.quotations SET route_price_basis=NULL WHERE quotation_id={refreshed.Quotation.Id}"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, protectedBasis.SqlState);
    }

    [DbUpFact]
    public async Task QuoteRejectsAnOverweightVehicleAndAnUnconfirmedStopBeforeRouting()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase("test_log25_");
        var fixture = await CreateAsync(database);
        await using var db = await fixture.Data.Db();
        var pricing = fixture.Pricing(db);
        var request = db.TransportRequests.Where(x => x.Id == fixture.Data.RequestId);

        await request.ExecuteUpdateAsync(p => p.SetProperty(r => r.TotalWeightKg, 901m));
        await Assert.ThrowsAsync<BadRequestException>(() => pricing.PreviewAsync(fixture.Data.RequestId, fixture.VehicleId, default));
        await request.ExecuteUpdateAsync(p => p.SetProperty(r => r.TotalWeightKg, 100m));
        await db.RequestStops.Where(s => s.RequestId == fixture.Data.RequestId && s.SequenceNumber == 2)
            .ExecuteUpdateAsync(p => p.SetProperty(s => s.LocationConfirmedAt, (DateTimeOffset?)null));
        await Assert.ThrowsAsync<BadRequestException>(() => pricing.PreviewAsync(fixture.Data.RequestId, fixture.VehicleId, default));
        Assert.Empty(fixture.Router.RoutedPoints);
    }

    private static async Task<Fixture> CreateAsync(DatabaseMigrationTests.OwnedDatabase database, bool extraStop = false)
    {
        database.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var data = await QuotationPostgreSqlFixture.Create(database.ConnectionString);
        await using var db = await data.Db();
        var vehicle = new VehicleType { Code = "VAN_900KG", Name = "Van 900 kg", MaximumWeightKg = 900, MaximumVolumeM3 = 5 };
        db.VehicleTypes.Add(vehicle);
        db.RequestStops.Add(Stop(1, StopType.Pickup, "Điểm lấy mẫu"));
        db.RequestStops.Add(Stop(2, StopType.Delivery, "Điểm giao mẫu"));
        if (extraStop) db.RequestStops.Add(Stop(3, StopType.Delivery, "Điểm giao thêm"));
        await db.SaveChangesAsync();
        await db.TransportRequests.Where(x => x.Id == data.RequestId).ExecuteUpdateAsync(p => p.SetProperty(r => r.TotalWeightKg, 100m));

        var savedStops=await db.RequestStops.Where(s=>s.RequestId==data.RequestId).OrderBy(s=>s.SequenceNumber).ToArrayAsync();
        foreach(var delivery in savedStops.Where(s=>s.StopType==StopType.Delivery))
            db.CargoLots.Add(new CargoLot { RequestId=data.RequestId,PickupStopId=savedStops[0].Id,DeliveryStopId=delivery.Id,
                CargoCode="LOTH-"+delivery.Id,CargoName="Hàng mẫu",Quantity=1,Unit="kiện",WeightKg=extraStop?50:100,CreatedAt=data.Time.GetUtcNow() });
        await db.SaveChangesAsync();
        var fixture = new Fixture(data, vehicle.Id);
        await fixture.Pricing(db).AddAsync(new(vehicle.Id, data.Time.GetUtcNow(), Fixture.VanBands, 30_000) { OperationId = Guid.NewGuid() }, data.Actor, default);
        return fixture;

        RequestStop Stop(int number, StopType type, string address) => new()
        {
            RequestId = data.RequestId, SequenceNumber = number, StopType = type, Address = address,
            HandlingProvider = "CUSTOMER", ContactName = "Kiểm thử LOG-37", ContactPhone = "0901234568",
            Latitude = 10.77m + number / 1_000m, Longitude = 106.70m, LocationConfirmedAt = data.Time.GetUtcNow()
        };
    }

    private sealed class Fixture(QuotationPostgreSqlFixture data, long vehicleId)
    {
        private readonly IOptions<JwtOptions> _jwt = Options.Create(new JwtOptions { SigningKey = Guid.NewGuid().ToString("N") });
        public QuotationPostgreSqlFixture Data => data;
        public long VehicleId => vehicleId;
        public FakeRouter Router { get; } = new();
        public static RouteTariffBand[] VanBands { get; } =
            [new(5, 180_000), new(10, 230_000), new(20, 320_000), new(30, 410_000), new(40, 495_000),
             new(50, 580_000), new(60, 660_000), new(80, 780_000), new(100, 900_000)];

        public QuotationPricingService Pricing(LogisticsDbContext db) => new(db, Router, Data.Time, _jwt);

        public Task<QuotationDetailResponse> CreateDraftAsync(LogisticsDbContext db, QuotationPricingService pricing, string receipt) =>
            new QuotationDraftService(db, new QuotationReadService(db), Data.Time, pricing: pricing).CreateAsync(new()
            {
                RequestId = Data.RequestId, UseRoutePricing = true, RoutePricingReceipt = receipt,
                Items = [new() { ClientKey = Guid.NewGuid(), SequenceNumber = 1, ChargeType = "TRIP_FARE",
                    Description = "Giá giả từ client", Quantity = 1, UnitPrice = 1 }]
            });

        public Task<QuotationDispatchResponse> PublishAsync(LogisticsDbContext db, QuotationPricingService pricing, QuotationDetailResponse draft) =>
            new QuotationDispatchService(db, new QuotationCommandRunner(db, Data.Time), new QuotationReadService(db), Data.Protector,
                Data.Options, Data.Time, pricing: pricing).DispatchAsync(Data.Actor, draft.Quotation.Id, Guid.NewGuid().ToString("N"),
                new() { RowVersion = draft.Quotation.RowVersion }, false, default);

        public Task<RouteTariffResponse> ChangeTariffAsync(QuotationPricingService pricing, decimal increase)
        {
            Data.Time.Advance(TimeSpan.FromSeconds(1));
            return pricing.AddAsync(new(VehicleId, Data.Time.GetUtcNow(), VanBands.Select(b => b with { FareVnd = b.FareVnd + increase }).ToArray(),
                30_000) { OperationId = Guid.NewGuid() }, Data.Actor, default);
        }
    }

    private sealed class FakeRouter : IRoutingService
    {
        public double DistanceMeters { get; set; } = 54_000;
        public IReadOnlyList<GeoCoordinate> RoutedPoints { get; private set; } = [];
        public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> coordinates, CancellationToken cancellationToken)
        {
            RoutedPoints = coordinates.ToArray();
            return Task.FromResult(new RouteCalculationResult(DistanceMeters, 600, RoutedPoints));
        }
    }
}
