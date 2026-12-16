using Logistics.Application.Common.Exceptions;
using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Quotations;
using Logistics.IntegrationTests.Persistence;
using Logistics.IntegrationTests.Quotations;
using Microsoft.EntityFrameworkCore;
namespace Logistics.IntegrationTests.Log37;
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
        using var database=new DatabaseMigrationTests.OwnedDatabase("test_log25_");var catalog=new MigrationCatalog();var before=new MigrationCatalog(catalog.Scripts.TakeWhile(s=>s.Name!="20261215_120000_LOG_37_handling_pricing.sql"),catalog.ExpectedLegacySchemaHash);
        database.Run(before,MigrationOperation.Bootstrap);var data=await QuotationPostgreSqlFixture.Create(database.ConnectionString);var draft=await data.CreateDraft();
        var count=(long)database.Scalar("SELECT count(*) FROM logistics_migrations.history")!;
        database.Run(catalog,MigrationOperation.Migrate);Assert.Equal(catalog.Scripts.Count,(long)database.Scalar("SELECT count(*) FROM logistics_migrations.history")!);Assert.True(catalog.Scripts.Count>count);
        await using var db=await data.Db();var read=await new QuotationReadService(db).GetByIdAsync(draft.Quotation.Id);Assert.Equal(draft.Quotation.TotalAmount,read.Quotation.TotalAmount);Assert.Null(read.Route);
        var journal=(string)database.Scalar("SELECT string_agg(script_name||sha256,'|' ORDER BY ordinal) FROM logistics_migrations.history")!;
        database.Run(catalog,MigrationOperation.Migrate);Assert.Equal(journal,database.Scalar("SELECT string_agg(script_name||sha256,'|' ORDER BY ordinal) FROM logistics_migrations.history"));
        Assert.Equal(0L,(long)database.Scalar("SELECT count(*) FROM public.request_stops WHERE handling_provider IS NOT NULL")!);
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
