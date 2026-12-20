using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Authentication;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Quotations;
using Logistics.IntegrationTests.Persistence;
using Logistics.IntegrationTests.Quotations;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.IntegrationTests.Pricing;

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

public sealed partial class RoutePricingTests
{
    private static HandlingTariffBand[] HandlingBands(decimal extra=0)=>[new(500,150000+extra),new(1000,250000+extra),new(1500,350000+extra),new(2000,450000+extra),new(2500,550000+extra)];
    [DbUpFact] public async Task HandlingIsSavedPerPointAndTariffChangesDoNotChangeSavedQuote()
    {
        using var database=new DatabaseMigrationTests.OwnedDatabase("test_log25_");var fixture=await CreateAsync(database);await using var db=await fixture.Data.Db();
        await db.RequestStops.Where(s=>s.RequestId==fixture.Data.RequestId).ExecuteUpdateAsync(p=>p.SetProperty(s=>s.HandlingProvider,"COMPANY"));
        var service=fixture.Pricing(db);var preview=await service.PreviewAsync(fixture.Data.RequestId,fixture.VehicleId,default);
        Assert.Equal(300000,preview.Route.Handling!.TotalVnd);Assert.Equal(960000,preview.Route.TotalVnd);
        var draft=await fixture.CreateDraftAsync(db,service,preview.Receipt);
        Assert.Equal(960000,draft.Quotation.TotalAmount);Assert.Equal(2,draft.Items.Count(i=>i.ChargeType=="SpecialHandling"));
        var json=await db.Quotations.Where(q=>q.Id==draft.Quotation.Id).Select(q=>q.RoutePriceBasisJson).SingleAsync();
        fixture.Data.Time.Advance(TimeSpan.FromSeconds(1));
        var handling=new HandlingPricingService(db,fixture.Data.Time);
        await handling.AddAsync(new(fixture.Data.Time.GetUtcNow(),HandlingBands(10000)){OperationId=Guid.NewGuid()},fixture.Data.Actor,default);
        await fixture.ChangeTariffAsync(service,10000);
        await Assert.ThrowsAsync<ConflictException>(()=>fixture.CreateDraftAsync(db,service,preview.Receipt));
        var input=new UpdateQuotationDraftRequest { RequestId=fixture.Data.RequestId,RowVersion=draft.Quotation.RowVersion,ValidUntil=draft.Quotation.ValidUntil.AddHours(1),UseRoutePricing=true,
            Items=draft.Items.Select(i=>new QuotationChargeInput{Id=i.Id,ClientKey=Guid.NewGuid(),SequenceNumber=i.SequenceNumber,ChargeType=i.ChargeType switch{"TripFare"=>"TRIP_FARE","ExtraStop"=>"EXTRA_STOP","SpecialHandling"=>"SPECIAL_HANDLING",_=>i.ChargeType},Description=i.Description,Quantity=i.Quantity,UnitPrice=i.UnitPrice}).ToList() };
        var saved=await new QuotationDraftService(db,new QuotationReadService(db),fixture.Data.Time,pricing:service).UpdateAsync(draft.Quotation.Id,input);
        Assert.Equal(draft.Quotation.TotalAmount,saved.Quotation.TotalAmount);
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(json!),System.Text.Json.Nodes.JsonNode.Parse((await db.Quotations.SingleAsync(q=>q.Id==draft.Quotation.Id)).RoutePriceBasisJson!)));
        await fixture.PublishAsync(db,service,saved);
        var current=await service.PreviewAsync(fixture.Data.RequestId,fixture.VehicleId,default);
        Assert.Equal(320000,current.Route.Handling!.TotalVnd);Assert.Equal(990000,current.Route.TotalVnd);
        var page=await new QuotationPublicReplyService(db,fixture.Data.Time).ReadAsync(await fixture.Data.Token(saved.Quotation.Id),default);Assert.Equal(saved.Quotation.TotalAmount,page!.Total);Assert.Equal(300000,page.Route!.Handling!.TotalVnd);Assert.Contains("Bốc/dỡ",System.Net.WebUtility.HtmlDecode(QuotationSheetTemplate.Body(page)));
    }
    [DbUpFact] public async Task WeightChoiceAndLotLinkChangesInvalidateReceiptsEvenWithinSamePriceBand()
    {
        using var database=new DatabaseMigrationTests.OwnedDatabase("test_log25_");var fixture=await CreateAsync(database,true);await using var db=await fixture.Data.Db();var service=fixture.Pricing(db);
        var preview=await service.PreviewAsync(fixture.Data.RequestId,fixture.VehicleId,default);
        await db.CargoLots.Where(l=>l.RequestId==fixture.Data.RequestId).ExecuteUpdateAsync(p=>p.SetProperty(l=>l.WeightKg,49m));
        await Assert.ThrowsAsync<ConflictException>(()=>fixture.CreateDraftAsync(db,service,preview.Receipt));
        preview=await service.PreviewAsync(fixture.Data.RequestId,fixture.VehicleId,default);
        await db.RequestStops.Where(s=>s.RequestId==fixture.Data.RequestId && s.SequenceNumber==1).ExecuteUpdateAsync(p=>p.SetProperty(s=>s.HandlingProvider,"COMPANY"));
        await Assert.ThrowsAsync<ConflictException>(()=>fixture.CreateDraftAsync(db,service,preview.Receipt));
        preview=await service.PreviewAsync(fixture.Data.RequestId,fixture.VehicleId,default);
        var deliveries=await db.RequestStops.Where(s=>s.RequestId==fixture.Data.RequestId && s.SequenceNumber>1).OrderBy(s=>s.SequenceNumber).Select(s=>s.Id).ToArrayAsync();
        await db.CargoLots.Where(l=>l.RequestId==fixture.Data.RequestId && l.DeliveryStopId==deliveries[0]).ExecuteUpdateAsync(p=>p.SetProperty(l=>l.DeliveryStopId,deliveries[1]));
        await Assert.ThrowsAsync<ConflictException>(()=>fixture.CreateDraftAsync(db,service,preview.Receipt));
    }
    [DbUpFact] public async Task HandlingRetryConcurrentReplayDifferentPayloadRollbackAndIntentionalNewVersion()
    {
        using var database=new DatabaseMigrationTests.OwnedDatabase("test_log25_");var fixture=await CreateAsync(database);
        var operation=new HandlingTariffInput(fixture.Data.Time.GetUtcNow(),HandlingBands()){OperationId=Guid.NewGuid()};
        async Task<HandlingTariffResponse> Save(HandlingTariffInput input){await using var db=await fixture.Data.Db();return await new HandlingPricingService(db,fixture.Data.Time).AddAsync(input,fixture.Data.Actor,default);}
        var responses=await Task.WhenAll(Save(operation),Save(operation));Assert.Equal(responses[0].Id,responses[1].Id);
        fixture.Data.Time.Advance(TimeSpan.FromSeconds(1));var replay=await Save(operation);Assert.Equal(responses[0].Id,replay.Id);Assert.Equal(responses[0].EffectiveFrom,replay.EffectiveFrom);Assert.Equal(responses[0].Bands,replay.Bands);
        await Assert.ThrowsAsync<ConflictException>(()=>Save(operation with{Bands=HandlingBands(1)}));
        var next=await Save(operation with{OperationId=Guid.NewGuid()});Assert.NotEqual(next.Id,responses[0].Id);
        fixture.Data.Time.Advance(TimeSpan.FromSeconds(1));var brokenInput=operation with{OperationId=Guid.NewGuid()};
        await using(var broken=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(database.ConnectionString).AddInterceptors(new CommitFailure()).Options))
            await Assert.ThrowsAsync<InvalidOperationException>(()=>new HandlingPricingService(broken,fixture.Data.Time).AddAsync(brokenInput,fixture.Data.Actor,default));
        fixture.Data.Time.Advance(TimeSpan.FromSeconds(1));var retry=await Save(brokenInput);Assert.Equal(retry.Id,(await Save(brokenInput)).Id);
        Assert.Equal(4L,(long)database.Scalar("SELECT count(*) FROM public.handling_tariffs")!);
    }
    [DbUpFact] public async Task FutureTariffSwitchesAtItsEffectiveInstantAndListDoesNotShowHistory()
    {
        using var database=new DatabaseMigrationTests.OwnedDatabase("test_log25_");var fixture=await CreateAsync(database);await using var db=await fixture.Data.Db();var service=new HandlingPricingService(db,fixture.Data.Time);
        await db.RequestStops.Where(s=>s.RequestId==fixture.Data.RequestId).ExecuteUpdateAsync(p=>p.SetProperty(s=>s.HandlingProvider,"COMPANY"));
        var when=fixture.Data.Time.GetUtcNow().AddHours(1);var future=await service.AddAsync(new(when,HandlingBands(50000)){OperationId=Guid.NewGuid()},fixture.Data.Actor,default);
        var pricing=fixture.Pricing(db);Assert.Equal(300000,(await pricing.PreviewAsync(fixture.Data.RequestId,fixture.VehicleId,default)).Route.Handling!.TotalVnd);
        Assert.Equal(2,(await service.ListAsync(default)).Count);
        fixture.Data.Time.Advance(TimeSpan.FromHours(1));var at=await pricing.PreviewAsync(fixture.Data.RequestId,fixture.VehicleId,default);Assert.Equal(future.Id,at.Route.Handling!.TariffId);Assert.Equal(400000,at.Route.Handling.TotalVnd);Assert.Single(await service.ListAsync(default));
    }
    [DbUpFact] public async Task LegacyRouteBasisWithoutHandlingKeepsPriceAndDoesNotInferProvider()
    {
        using var database=new DatabaseMigrationTests.OwnedDatabase("test_log25_");var fixture=await CreateAsync(database);await using var db=await fixture.Data.Db();var pricing=fixture.Pricing(db);
        var preview=await pricing.PreviewAsync(fixture.Data.RequestId,fixture.VehicleId,default);var draft=await fixture.CreateDraftAsync(db,pricing,preview.Receipt);
        var raw=System.Text.Json.Nodes.JsonNode.Parse((await db.Quotations.SingleAsync(q=>q.Id==draft.Quotation.Id)).RoutePriceBasisJson!)!.AsObject();
        raw.Remove("SourceHash");raw.Remove("NeedsReprice");raw["Route"]!.AsObject().Remove("Handling");raw["Route"]!.AsObject().Remove("TotalVnd");var legacy=raw.ToJsonString();
        await db.RequestStops.Where(s=>s.RequestId==fixture.Data.RequestId).ExecuteUpdateAsync(p=>p.SetProperty(s=>s.HandlingProvider,(string?)null));
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.quotations SET route_price_basis=CAST({legacy} AS jsonb) WHERE quotation_id={draft.Quotation.Id}");
        await fixture.ChangeTariffAsync(pricing,10000);
        var saved=await new QuotationReadService(db).GetByIdAsync(draft.Quotation.Id);Assert.Null(saved.Route!.Handling);Assert.Equal(draft.Quotation.TotalAmount,saved.Quotation.TotalAmount);
        await fixture.PublishAsync(db,pricing,saved);var page=await new QuotationPublicReplyService(db,fixture.Data.Time).ReadAsync(await fixture.Data.Token(saved.Quotation.Id),default);
        Assert.Equal(saved.Quotation.TotalAmount,page!.Total);Assert.Null(page.Route!.Handling);
        var missing=await Assert.ThrowsAsync<ValidationException>(()=>pricing.PreviewAsync(fixture.Data.RequestId,fixture.VehicleId,default));Assert.Contains("Stops[0].HandlingProvider",missing.Errors.Keys);
        Assert.All(await db.RequestStops.Where(s=>s.RequestId==fixture.Data.RequestId).ToArrayAsync(),s=>Assert.Null(s.HandlingProvider));
    }
    [DbUpFact] public async Task HandlingMigrationUpgradesOldQuotesAndRerunDoesNotApplyAgain()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase("test_log25_");
        var catalog = new MigrationCatalog();
        var before = new MigrationCatalog(
            catalog.Scripts.TakeWhile(s => s.Name != "20261215_120000_LOG_37_handling_pricing.sql"),
            catalog.ExpectedLegacySchemaHash);
        database.Run(before, MigrationOperation.Bootstrap);
        var tag = Guid.NewGuid().ToString("N")[..10];
        var customerId = (long)database.Scalar($"""
            INSERT INTO public.customers(customer_code, customer_name, customer_type, phone, email, email_verified_at, is_active)
            VALUES ('Q37_{tag}', 'Legacy Handling Test', 'INDIVIDUAL', '0901234567', '{tag}@example.invalid', CURRENT_TIMESTAMP, true)
            RETURNING customer_id;
            """)!;
        var requestId = (long)database.Scalar($"""
            INSERT INTO public.transport_requests(request_code, customer_id, source_type, request_type, status, approved_at)
            VALUES ('R37_{tag}', {customerId}, 'MANUAL', 'NORMAL', 'APPROVED', CURRENT_TIMESTAMP)
            RETURNING request_id;
            """)!;
        database.Execute($"""
            INSERT INTO public.request_stops(request_id, stop_type, sequence_number, contact_name, contact_phone, address, latitude, longitude, location_confirmed_at)
            VALUES
                ({requestId}, 'PICKUP', 1, 'Sender Name', '0901112222', '123 Legacy Pickup', 10.77, 106.70, CURRENT_TIMESTAMP),
                ({requestId}, 'DELIVERY', 2, 'Receiver Name', '0903334444', '456 Legacy Delivery', 10.78, 106.71, CURRENT_TIMESTAMP);
            """);
        var quotationId = (long)database.Scalar($"""
            INSERT INTO public.quotations(quotation_number, request_id, version_number, status, subtotal_amount, discount_amount, total_amount, valid_until)
            VALUES ('QUO37_{tag}', {requestId}, 1, 'DRAFT', 150000, 0, 150000, CURRENT_TIMESTAMP + interval '7 days')
            RETURNING quotation_id;
            """)!;
        database.Execute($"""
            INSERT INTO public.quotation_charge_items(quotation_id, charge_type, description, quantity, unit_price, amount, sequence_number)
            VALUES ({quotationId}, 'TRIP_FARE', 'Legacy line', 1, 150000, 150000, 1);
            """);
        var count = (long)database.Scalar("SELECT count(*) FROM logistics_migrations.history")!;
        database.Run(catalog, MigrationOperation.Migrate);
        Assert.Equal(catalog.Scripts.Count, (long)database.Scalar("SELECT count(*) FROM logistics_migrations.history")!);
        Assert.True(catalog.Scripts.Count > count);
        await using var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>()
            .UseNpgsql(database.ConnectionString)
            .Options);
        var read = await new QuotationReadService(db).GetByIdAsync(quotationId);
        Assert.Equal(150000m, read.Quotation.TotalAmount);
        Assert.Null(read.Route);
        var journal = (string)database.Scalar("SELECT string_agg(script_name||sha256,'|' ORDER BY ordinal) FROM logistics_migrations.history")!;
        database.Run(catalog, MigrationOperation.Migrate);
        Assert.Equal(journal, database.Scalar("SELECT string_agg(script_name||sha256,'|' ORDER BY ordinal) FROM logistics_migrations.history"));
        Assert.Equal(0L, (long)database.Scalar("SELECT count(*) FROM public.request_stops WHERE handling_provider IS NOT NULL")!);
    }
    [DbUpFact] public async Task DefinedHandlingCannotBeClearedToNullOnUpdateWhileHistoricalNullIsPreserved()
    {
        using var database=new DatabaseMigrationTests.OwnedDatabase("test_log25_");var fixture=await CreateAsync(database);await using var db=await fixture.Data.Db();
        var customerId=await db.TransportRequests.Where(r=>r.Id==fixture.Data.RequestId).Select(r=>r.CustomerId).SingleAsync();
        var (_,writer)=new Logistics.IntegrationTests.AiAssistant.AiPostgreSqlFixture().Services(db,
            new Logistics.IntegrationTests.AiAssistant.McpProtocolTests.ScriptModel((_,_)=>throw new InvalidOperationException()),
            new Logistics.IntegrationTests.AiAssistant.AiPostgreSqlFixture.Actor(fixture.Data.Actor),null);
        var create=Logistics.IntegrationTests.AiAssistant.AiPostgreSqlFixture.Payload(customerId,confirmed:true);
        create.Stops[0]=new(){ClientKey=create.Stops[0].ClientKey,StopType=create.Stops[0].StopType,SequenceNumber=1,HandlingProvider="COMPANY",ContactName=create.Stops[0].ContactName,ContactPhone=create.Stops[0].ContactPhone,Address=create.Stops[0].Address,Latitude=create.Stops[0].Latitude,Longitude=create.Stops[0].Longitude,LocationConfirmationToken=create.Stops[0].LocationConfirmationToken};
        var created=await writer.CreateDraftAsync(create);
        static Logistics.Contracts.TransportRequests.UpdateTransportRequestDraftRequest ToUpdate(Logistics.Contracts.TransportRequests.TransportRequestDetailResponse detail, Func<int,string?> provider)
        {
            var keys=detail.Stops.ToDictionary(s=>s.Id,_=>Guid.NewGuid());
            return new()
            {
                CustomerId=detail.Request.CustomerId,RowVersion=detail.Request.RowVersion,
                RequestedPickupAt=detail.RequestedPickupAt,RequestedDeliveryAt=detail.RequestedDeliveryAt,
                Stops=detail.Stops.Select((s,i)=>new Logistics.Contracts.TransportRequests.RequestStopInput
                {
                    Id=s.Id,ClientKey=keys[s.Id],StopType=s.StopType=="Pickup"?"PICKUP":"DELIVERY",SequenceNumber=s.SequenceNumber,
                    HandlingProvider=provider(i),ContactName=s.ContactName,ContactPhone=s.ContactPhone,Address=s.Address,Latitude=s.Latitude,Longitude=s.Longitude
                }).ToList(),
                CargoLots=detail.CargoLots.Select(l=>new Logistics.Contracts.TransportRequests.CargoLotInput
                {
                    Id=l.Id,ClientKey=Guid.NewGuid(),CargoName=l.CargoName,Unit=l.Unit,Quantity=l.Quantity,WeightKg=l.WeightKg,
                    PickupStopKey=keys[l.PickupStopId],DeliveryStopKey=keys[l.DeliveryStopId]
                }).ToList()
            };
        }
        var cleared=await Assert.ThrowsAsync<ValidationException>(()=>writer.UpdateDraftAsync(created.Request.Id,ToUpdate(created,i=>i==0?null:created.Stops[i].HandlingProvider)));
        Assert.Contains("Stops[0].HandlingProvider",cleared.Errors.Keys);
        var afterFailedUpdate=await db.RequestStops.AsNoTracking().Where(s=>s.RequestId==created.Request.Id).OrderBy(s=>s.SequenceNumber).ToArrayAsync();
        Assert.Equal(["COMPANY","CUSTOMER"],afterFailedUpdate.Select(s=>s.HandlingProvider));
        var switched=await writer.UpdateDraftAsync(created.Request.Id,ToUpdate(created,i=>i==0?"CUSTOMER":"COMPANY"));
        Assert.Equal(["CUSTOMER","COMPANY"],switched.Stops.OrderBy(s=>s.SequenceNumber).Select(s=>s.HandlingProvider));
        // Simulate a historical pre-LOG-37 draft where handling_provider was NULL in DB; editing other fields keeps NULL and allows submit.
        var pickupId=switched.Stops.OrderBy(s=>s.SequenceNumber).First().Id;
        await db.RequestStops.Where(s=>s.Id==pickupId).ExecuteUpdateAsync(p=>p.SetProperty(s=>s.HandlingProvider,(string?)null));
        db.ChangeTracker.Clear();
        var keptNull=await writer.UpdateDraftAsync(switched.Request.Id,ToUpdate(switched,i=>i==0?null:"COMPANY"));
        Assert.Null(keptNull.Stops.OrderBy(s=>s.SequenceNumber).First().HandlingProvider);
        Assert.Equal("COMPANY",keptNull.Stops.OrderBy(s=>s.SequenceNumber).Last().HandlingProvider);
        var clearedSecond=await Assert.ThrowsAsync<ValidationException>(()=>writer.UpdateDraftAsync(keptNull.Request.Id,ToUpdate(keptNull,_=>null)));
        Assert.Contains("Stops[1].HandlingProvider",clearedSecond.Errors.Keys);
        var submitted=await writer.SubmitAsync(keptNull.Request.Id,new(){RowVersion=keptNull.Request.RowVersion});
        Assert.Equal("PendingReview",submitted.Request.Status);
        Assert.Null(submitted.Stops.OrderBy(s=>s.SequenceNumber).First().HandlingProvider);
        Assert.Equal("COMPANY",submitted.Stops.OrderBy(s=>s.SequenceNumber).Last().HandlingProvider);
    }
}

public sealed partial class RoutePricingTests
{
    private static RouteTariffInput Operation(Fixture fixture) => new(fixture.VehicleId,
        new(fixture.Data.Time.GetUtcNow().ToOffset(TimeSpan.FromHours(7)).Date, TimeSpan.FromHours(7)), Fixture.VanBands, 30000)
        { OperationId = Guid.NewGuid() };

    [DbUpFact]
    public async Task LostResponseRetryReplaysWithoutANewTariffOrStalingItsReceipt()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase("test_log25_");
        var fixture = await CreateAsync(database); await using var db = await fixture.Data.Db();
        fixture.Data.Time.Advance(TimeSpan.FromSeconds(1));
        var service = fixture.Pricing(db); var input = Operation(fixture);
        var first = await service.AddAsync(input, fixture.Data.Actor, default);
        var preview = await service.PreviewAsync(fixture.Data.RequestId, fixture.VehicleId, default);
        fixture.Data.Time.Advance(TimeSpan.FromSeconds(1));
        var retry = await service.AddAsync(input, fixture.Data.Actor, default);
        Assert.Equal(first.Id, retry.Id); Assert.Equal(first.EffectiveFrom, retry.EffectiveFrom);
        await fixture.CreateDraftAsync(db, service, preview.Receipt);
        await Assert.ThrowsAsync<ConflictException>(() => service.AddAsync(input with { ExtraStopVnd = 40000 }, fixture.Data.Actor, default));
        Assert.Equal(2, await db.Database.SqlQueryRaw<long>("""SELECT count(*) AS "Value" FROM public.route_tariffs""").SingleAsync());
        var deliberate = await service.AddAsync(input with { OperationId = Guid.NewGuid() }, fixture.Data.Actor, default);
        Assert.NotEqual(first.Id, deliberate.Id); Assert.Equal(3, await db.Database.SqlQueryRaw<long>("""SELECT count(*) AS "Value" FROM public.route_tariffs""").SingleAsync());
    }

    [DbUpFact]
    public async Task ConcurrentSameOperationHasOneTariffAndDifferentPayloadIsRejected()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase("test_log25_");
        var fixture = await CreateAsync(database); fixture.Data.Time.Advance(TimeSpan.FromSeconds(1));
        var input = Operation(fixture);
        async Task<RouteTariffResponse> Save(RouteTariffInput payload)
        { await using var db = await fixture.Data.Db(); return await fixture.Pricing(db).AddAsync(payload, fixture.Data.Actor, default); }
        var responses = await Task.WhenAll(Save(input), Save(input));
        Assert.Equal(responses[0].Id, responses[1].Id);
        await Assert.ThrowsAsync<ConflictException>(() => Save(input with { ExtraStopVnd = 1 }));
        await using var verify = await fixture.Data.Db();
        Assert.Equal(2, await verify.Database.SqlQueryRaw<long>("""SELECT count(*) AS "Value" FROM public.route_tariffs""").SingleAsync());
        Assert.Single(await verify.IdempotencyRequests.Where(r => r.RequestPath == "/api/route-pricing/tariffs" && r.IdempotencyKey == input.OperationId.ToString("N")).ToArrayAsync());
    }

    [DbUpFact]
    public async Task ReturnedQuoteOnlyResubmitsWhenThePersistedGeneratedContentOrBasisChanges()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase("test_log25_");
        var fixture = await CreateAsync(database, extraStop: true); await using var db = await fixture.Data.Db();
        var service = fixture.Pricing(db);
        var preview = await service.PreviewAsync(fixture.Data.RequestId, fixture.VehicleId, default);
        var draft = await fixture.CreateDraftAsync(db, service, preview.Receipt);
        var id = draft.Quotation.Id; var actor = fixture.Data.Actor;
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.quotations SET internal_review_status='RETURNED', internal_review_submitted_by={actor}, internal_review_submitted_at={fixture.Data.Time.GetUtcNow()}, internal_review_decided_by={actor}, internal_review_decided_at={fixture.Data.Time.GetUtcNow()}, internal_review_return_reason='Synthetic review correction' WHERE quotation_id={id}");
        var reader = new Logistics.Infrastructure.Quotations.QuotationReadService(db);
        var current = await reader.GetByIdAsync(id);
        var input = new UpdateQuotationDraftRequest { RequestId=fixture.Data.RequestId, RowVersion=current.Quotation.RowVersion,
            ValidUntil=current.Quotation.ValidUntil, UseRoutePricing=true, RoutePricingReceipt=preview.Receipt,
            Items=[new(){ClientKey=Guid.NewGuid(),SequenceNumber=1,ChargeType="ADJUSTMENT",Description="Discarded client proposal",Quantity=1,UnitPrice=9999}] };
        var writer = new Logistics.Infrastructure.Quotations.QuotationDraftService(db, reader, fixture.Data.Time, pricing:service);
        var unchanged = await writer.UpdateAsync(id, input);
        Assert.Equal("RETURNED", unchanged.Quotation.InternalReview!.Status);
        Assert.Equal(current.Quotation.TotalAmount, unchanged.Quotation.TotalAmount);
        Assert.Equal(current.Items.Select(l=>l.Amount), unchanged.Items.Select(l=>l.Amount));
        await fixture.ChangeTariffAsync(service, 10000);
        var refreshed = await service.PreviewAsync(fixture.Data.RequestId, fixture.VehicleId, default);
        var corrected = await writer.UpdateAsync(id, new() { RequestId=input.RequestId, RowVersion=unchanged.Quotation.RowVersion,
            ValidUntil=input.ValidUntil, UseRoutePricing=true, RoutePricingReceipt=refreshed.Receipt, Items=input.Items });
        Assert.Equal("NOT_SUBMITTED", corrected.Quotation.InternalReview!.Status);
        Assert.True(corrected.Quotation.TotalAmount > unchanged.Quotation.TotalAmount);
        Assert.Equal(refreshed.Route.TariffId, corrected.Route!.TariffId);
    }

    private sealed class CommitFailure : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<IdempotencyRequest>().Any(e => e.Entity.ProcessingStatus == IdempotencyProcessingStatus.Completed))
                throw new InvalidOperationException("Synthetic failure after tariff INSERT but before commit");
            return ValueTask.FromResult(result);
        }
    }

    [DbUpFact]
    public async Task RetryAfterTransactionRollbackCanCommitTheSameOperation()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase("test_log25_");
        var fixture = await CreateAsync(database); fixture.Data.Time.Advance(TimeSpan.FromSeconds(1));
        var input = Operation(fixture);
        await using (var broken = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>()
            .UseNpgsql(database.ConnectionString).AddInterceptors(new CommitFailure()).Options))
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Pricing(broken).AddAsync(input, fixture.Data.Actor, default));
        await using var db = await fixture.Data.Db(); var service = fixture.Pricing(db);
        Assert.Single(await service.ListAsync(default));
        Assert.False(await db.IdempotencyRequests.AnyAsync(r => r.IdempotencyKey == input.OperationId.ToString("N")));
        var saved = await service.AddAsync(input, fixture.Data.Actor, default);
        Assert.Equal(saved.Id, (await service.AddAsync(input, fixture.Data.Actor, default)).Id);
        Assert.Equal(2, await db.Database.SqlQueryRaw<long>("""SELECT count(*) AS "Value" FROM public.route_tariffs""").SingleAsync());
    }
}
