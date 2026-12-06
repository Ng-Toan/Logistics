using Logistics.Api.Realtime;
using Logistics.Domain.Entities;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.IntegrationTests.Realtime;

public sealed class GpsOutboxTests
{
    [Fact]
    public void IntegratedModel_RetainsReferenceEntitiesAndBothRealtimeOutboxes()
    {
        using var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>()
            .UseNpgsql("Host=unused.invalid;Database=test_model_only;Username=unused").Options);
        Assert.Equal(65, db.Model.GetEntityTypes().Count()); // 49 baseline + 10 LOG-25 + 1 LOG-26 + 5 LOG-36.
        Assert.NotNull(db.Model.FindEntityType(typeof(AiConversationCard)));
        Assert.NotNull(db.Model.FindEntityType(typeof(AiConversation)));
        Assert.NotNull(db.Model.FindEntityType(typeof(AiTurn)));
        Assert.NotNull(db.Model.FindEntityType(typeof(AiProposal)));
        Assert.NotNull(db.Model.FindEntityType(typeof(AiDraftCommand)));
        Assert.NotNull(db.Model.FindEntityType(typeof(ContractDepositLink)));
        Assert.NotNull(db.Model.FindEntityType(typeof(GpsRealtimeOutbox)));
        Assert.NotNull(db.Model.FindEntityType(typeof(OfferRealtimeOutbox)));
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(6, 60)]
    [InlineData(20, 60)]
    public void RetryDelay_IsBoundedExponential(int attempt, int expectedSeconds) =>
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), GpsRealtimeOutboxWorker.RetryDelay(attempt));

    [Fact]
    public void EachGpsSampleHasAtMostOneOutboxRecord()
    {
        using var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>()
            .UseNpgsql("Host=localhost;Database=test_model_only;Username=unused;Password=unused").Options);
        var entity = db.Model.FindEntityType(typeof(GpsRealtimeOutbox))!;
        Assert.Equal("gps_realtime_outbox", entity.GetTableName());
        Assert.Equal(nameof(GpsRealtimeOutbox.GpsLocationId), Assert.Single(entity.FindPrimaryKey()!.Properties).Name);
        Assert.Single(entity.GetForeignKeys());
    }

    [Fact]
    public void EachOfferEventHasAtMostOneOutboxRecord()
    {
        using var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>()
            .UseNpgsql("Host=localhost;Database=test_model_only;Username=unused;Password=unused").Options);
        var entity = db.Model.FindEntityType(typeof(OfferRealtimeOutbox))!;
        Assert.Equal("offer_realtime_outbox", entity.GetTableName());
        Assert.Equal(new[] { nameof(OfferRealtimeOutbox.AssignmentOfferId), nameof(OfferRealtimeOutbox.EventKind) },
            entity.FindPrimaryKey()!.Properties.Select(x => x.Name));
        Assert.Single(entity.GetForeignKeys());
    }
}
