using System.Text.RegularExpressions;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Logistics.UnitTests.Persistence;

public sealed class SchemaMappingTests
{
    private static LogisticsDbContext CreateContext() => new(new DbContextOptionsBuilder<LogisticsDbContext>()
        .UseNpgsql("Host=127.0.0.1;Database=model_only;Username=unused").Options);

    [Fact]
    public void EveryTableColumnTypeNullabilityAndDefault_MatchesSqlReference()
    {
        var schema = SqlSchemaReference.Load();
        using var db = CreateContext();
        var model = db.GetService<IDesignTimeModel>().Model;
        Assert.Equal(48, schema.Tables.Count);
        Assert.Equal(schema.Tables.Keys.Order(), ReferenceEntities(model.GetEntityTypes()).Select(entity => entity.GetTableName()!).Order());
        foreach (var entity in ReferenceEntities(model.GetEntityTypes()))
        {
            var expected = schema.Tables[entity.GetTableName()!];
            Assert.Equal(expected.Columns.Keys.Order(), entity.GetProperties().Select(property => property.GetColumnName()!).Order());
            Assert.Equal(expected.PrimaryKey, entity.FindPrimaryKey()!.Properties.Select(property => property.GetColumnName()));
            foreach (var property in entity.GetProperties())
            {
                var column = expected.Columns[property.GetColumnName()!];
                Assert.False(property.IsShadowProperty());
                Assert.Equal(SqlSchemaReference.NormalizeType(column.Type), SqlSchemaReference.NormalizeType(property.GetColumnType()!));
                Assert.Equal(column.Nullable, property.IsNullable);
                Assert.Equal(SqlSchemaReference.NormalizeDefault(column.DefaultSql), SqlSchemaReference.NormalizeDefault(property.GetDefaultValueSql()));
            }
        }
    }

    [Fact]
    public void ChecksForeignKeysAndPropertyIndexes_MatchSqlReference()
    {
        var schema = SqlSchemaReference.Load();
        using var db = CreateContext();
        foreach (var entity in ReferenceEntities(db.GetService<IDesignTimeModel>().Model.GetEntityTypes()))
        {
            var expected = schema.Tables[entity.GetTableName()!];
            var checks = entity.GetCheckConstraints().ToDictionary(check => check.Name!, check => check.Sql);
            Assert.Equal(expected.Checks.Keys.Order(), checks.Keys.Order());
            foreach (var check in expected.Checks) Assert.Equal(check.Value, SqlSchemaReference.NormalizeWhitespace(checks[check.Key]));
            var keys = entity.GetForeignKeys().ToDictionary(key => key.GetConstraintName()!);
            Assert.Equal(expected.ForeignKeys.Select(key => key.Name).Order(), keys.Keys.Order());
            foreach (var key in expected.ForeignKeys)
            {
                var actual = keys[key.Name];
                Assert.Equal(key.Columns, actual.Properties.Select(property => property.GetColumnName()));
                Assert.Equal(key.Principal, actual.PrincipalEntityType.GetTableName());
                Assert.Equal(key.PrincipalColumns, actual.PrincipalKey.Properties.Select(property => property.GetColumnName()));
                Assert.Equal(key.DeleteRule == "RESTRICT" ? DeleteBehavior.Restrict : DeleteBehavior.SetNull, actual.DeleteBehavior);
                Assert.Equal(expected.UniqueKeys.Any(columns => columns.SequenceEqual(key.Columns)), actual.IsUnique);
            }
            var indexes = entity.GetIndexes().ToDictionary(index => index.GetDatabaseName()!);
            Assert.Equal(expected.Indexes.Select(index => index.Name).Order(), indexes.Keys.Order());
            foreach (var index in expected.Indexes)
            {
                var actual = indexes[index.Name];
                Assert.Equal(index.Columns, actual.Properties.Select(property => property.GetColumnName()));
                Assert.Equal(index.Unique, actual.IsUnique);
                Assert.Equal(index.Filter, actual.GetFilter());
                Assert.Equal(index.Descending, actual.IsDescending?.ToArray() ?? new bool[index.Columns.Length]);
            }
        }
    }

    [Fact]
    public void EveryPersistedEnum_ContainsExactlyTheSqlCodes_AndRoundTrips()
    {
        var schema = SqlSchemaReference.Load();
        using var db = CreateContext();
        foreach (var entity in ReferenceEntities(db.GetService<IDesignTimeModel>().Model.GetEntityTypes()))
        foreach (var property in entity.GetProperties())
        {
            var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
            if (!type.IsEnum) continue;
            var column = property.GetColumnName()!;
            var table = schema.Tables[entity.GetTableName()!];
            var checkName = $"{entity.GetTableName()}_{column}_check";
            var check = table.Checks.GetValueOrDefault(checkName) ?? table.Checks[column == "shift_type" ? "ck_schedule_entry_shift" : "ck_cargo_supplement_source"];
            if (column == "shift_type")
                check = Regex.Match(check, @"ARRAY\['MORNING'.*?\]").Value;
            var codes = Regex.Matches(check, "'([A-Z][A-Z_]+)'").Select(match => match.Groups[1].Value).Distinct().Order().ToArray();
            var converter = property.GetValueConverter()!;
            var values = Enum.GetValues(type).Cast<object>().ToArray();
            Assert.Equal(codes, values.Select(value => (string)converter.ConvertToProvider(value)!).Order());
            foreach (var value in values) Assert.Equal(value, converter.ConvertFromProvider(converter.ConvertToProvider(value)));
        }
    }

    [Fact]
    public void TriggerGeneratedVersionsAndTimestamps_AreReadBack_AndIdentityIsAlways()
    {
        var schema = SqlSchemaReference.Load();
        using var db = CreateContext();
        foreach (var entity in ReferenceEntities(db.GetService<IDesignTimeModel>().Model.GetEntityTypes()))
        {
            var table = schema.Tables[entity.GetTableName()!];
            foreach (var property in entity.GetProperties())
            {
                if (property.GetColumnName() == "row_version")
                {
                    Assert.True(property.IsConcurrencyToken);
                    Assert.Equal(typeof(long), property.ClrType);
                    Assert.Equal(ValueGenerated.OnAddOrUpdate, property.ValueGenerated);
                }
                if (table.UpdatesTimestamp && property.GetColumnName() == "updated_at")
                    Assert.Equal(ValueGenerated.OnAddOrUpdate, property.ValueGenerated);
                if (table.IdentityColumns.Contains(property.GetColumnName()!))
                    Assert.Equal("IdentityAlwaysColumn", property.FindAnnotation("Npgsql:ValueGenerationStrategy")?.Value?.ToString());
            }
        }
    }

    [Theory]
    [InlineData(typeof(AssignmentOffer))]
    [InlineData(typeof(TripAssignment))]
    [InlineData(typeof(RoutePlan))]
    [InlineData(typeof(DispatchRecommendation))]
    public void MultipleHistoryRowsForOneTrip_RemainTracked(Type dependentType)
    {
        using var db = CreateContext();
        var trip = new Trip { Id = 100 };
        db.Attach(trip);
        for (var index = 1; index <= 2; index++)
        {
            var dependent = Activator.CreateInstance(dependentType)!;
            dependentType.GetProperty("Id")!.SetValue(dependent, (long)index);
            dependentType.GetProperty("TripId")!.SetValue(dependent, trip.Id);
            dependentType.GetProperty("Trip")!.SetValue(dependent, trip);
            if (dependentType.GetProperty("DriverId") is { } driverId) driverId.SetValue(dependent, 10L + index);
            if (dependent is AssignmentOffer offer && index == 1)
            {
                offer.Status = AssignmentOfferStatus.Rejected;
                offer.RespondedAt = DateTimeOffset.UtcNow;
            }
            if (dependent is TripAssignment assignment && index == 1)
            {
                assignment.IsCurrent = false;
                assignment.EndedAt = DateTimeOffset.UtcNow;
                assignment.UnassignedAt = assignment.EndedAt;
                assignment.UnassignmentReason = "Driver replaced";
            }
            db.Add(dependent);
        }
        db.ChangeTracker.DetectChanges();
        Assert.Equal(2, db.ChangeTracker.Entries().Count(entry => entry.Entity.GetType() == dependentType && entry.State == EntityState.Added));
    }

    [Fact]
    public void MultipleOffersForOneDriver_RemainTracked()
    {
        using var db = CreateContext();
        var driver = new Driver { Id = 10 };
        db.Attach(driver);
        db.Add(new AssignmentOffer { Id = 1, DriverId = driver.Id, Driver = driver, TripId = 101,
            Status = AssignmentOfferStatus.Rejected, RespondedAt = DateTimeOffset.UtcNow });
        db.Add(new AssignmentOffer { Id = 2, DriverId = driver.Id, Driver = driver, TripId = 102 });
        db.ChangeTracker.DetectChanges();
        Assert.Equal(2, db.ChangeTracker.Entries<AssignmentOffer>().Count(entry => entry.State == EntityState.Added));
    }

    // LOG-17's additive outbox is defined by its versioned SQL migration, not the original dump.
    private static IEnumerable<IEntityType> ReferenceEntities(IEnumerable<IEntityType> entities) =>
        entities.Where(entity => entity.GetTableName() is not ("gps_realtime_outbox" or "offer_realtime_outbox"
            or "quotation_email_outbox" or "quotation_email_attempts" or "contract_email_jobs" or "contract_email_attempts"
            or "current_contracts" or "contract_snapshots" or "contract_document_sets"
            or "contract_document_files" or "contract_signing_records" or "contract_pdf_exports"
            // Additive LOG-36 tables are verified against the migrated PostgreSQL schema in AiMigrationTests.
            or "ai_conversations" or "ai_turns" or "ai_proposals" or "ai_draft_commands" or "ai_conversation_cards"));
}
