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
        Assert.Equal(74, db.Model.GetEntityTypes().Count());
        Assert.NotNull(db.Model.FindEntityType(typeof(SystemSettings)));
        Assert.NotNull(db.Model.FindEntityType(typeof(StaffProfile)));
        Assert.NotNull(db.Model.FindEntityType(typeof(StaffNotificationRead)));
        Assert.NotNull(db.Model.FindEntityType(typeof(AiConversationCard)));
        Assert.NotNull(db.Model.FindEntityType(typeof(AiConversation)));
        Assert.NotNull(db.Model.FindEntityType(typeof(AiTurn)));
        Assert.NotNull(db.Model.FindEntityType(typeof(AiProposal)));
        Assert.NotNull(db.Model.FindEntityType(typeof(AiDraftCommand)));
        Assert.NotNull(db.Model.FindEntityType(typeof(ContractDepositLink)));
        Assert.NotNull(db.Model.FindEntityType(typeof(GpsRealtimeOutbox)));
        Assert.NotNull(db.Model.FindEntityType(typeof(OfferRealtimeOutbox)));
        var update = db.Model.FindEntityType(typeof(IncidentUpdate))!;
        Assert.NotNull(update);
        Assert.Equal("incident_updates", update.GetTableName());
        Assert.Equal(nameof(IncidentUpdate.Id), Assert.Single(update.FindPrimaryKey()!.Properties).Name);
        var table = Microsoft.EntityFrameworkCore.Metadata.StoreObjectIdentifier.Table("incident_updates", null);
        Assert.Equal("incident_update_id", update.FindProperty(nameof(IncidentUpdate.Id))!.GetColumnName(table));
        Assert.Equal("incident_id", update.FindProperty(nameof(IncidentUpdate.IncidentId))!.GetColumnName(table));
        Assert.Equal("author_account_id", update.FindProperty(nameof(IncidentUpdate.AuthorAccountId))!.GetColumnName(table));
        Assert.Equal(2, update.GetForeignKeys().Count());
        Assert.Contains(update.GetForeignKeys(), fk => fk.PrincipalEntityType.ClrType == typeof(Incident)
            && Assert.Single(fk.Properties).Name == nameof(IncidentUpdate.IncidentId) && fk.DeleteBehavior == DeleteBehavior.Restrict);
        Assert.Contains(update.GetForeignKeys(), fk => fk.PrincipalEntityType.ClrType == typeof(Account)
            && Assert.Single(fk.Properties).Name == nameof(IncidentUpdate.AuthorAccountId) && fk.DeleteBehavior == DeleteBehavior.Restrict);
        Assert.Contains(update.GetIndexes(), index => index.IsUnique && index.Properties.Select(p => p.Name)
            .SequenceEqual(new[] { nameof(IncidentUpdate.AuthorAccountId), nameof(IncidentUpdate.RequestId) }));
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
