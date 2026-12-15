using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Logistics.IntegrationTests.Log37;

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
