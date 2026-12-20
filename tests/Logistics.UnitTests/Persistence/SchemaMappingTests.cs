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
            Assert.Equal(expected.Columns.Keys.Order(), LegacyProperties(entity).Select(property => property.GetColumnName()!).Order());
            Assert.Equal(expected.PrimaryKey, entity.FindPrimaryKey()!.Properties.Select(property => property.GetColumnName()));
            foreach (var property in LegacyProperties(entity))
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
            var checks = entity.GetCheckConstraints().Where(check => check.Name is not
                ("ck_incident_continuation_status" or "ck_incident_injury_status" or "ck_incident_location"))
                .ToDictionary(check => check.Name!, check => check.Sql);
            Assert.Equal(expected.Checks.Keys.Order(), checks.Keys.Order());
            foreach (var check in expected.Checks)
            {
                var expectedSql = check.Key == "incidents_incident_type_check"
                    ? "incident_type IN ('TRAFFIC', 'ACCIDENT', 'VEHICLE_BREAKDOWN', 'DELIVERY_FAILED', 'STOP_ISSUE', 'OTHER')"
                    : check.Value;
                Assert.Equal(expectedSql, SqlSchemaReference.NormalizeWhitespace(checks[check.Key]));
            }
            var keys = entity.GetForeignKeys().Where(key => key.GetConstraintName() != "incidents_related_driver_id_fkey")
                .ToDictionary(key => key.GetConstraintName()!);
            Assert.Equal(expected.ForeignKeys.Select(key => key.Name).Order(), keys.Keys.Order());
            foreach (var key in expected.ForeignKeys)
            {
                var actual = keys[key.Name];
                Assert.Equal(key.Columns, actual.Properties.Select(property => property.GetColumnName()));
                Assert.Equal(key.Principal, actual.PrincipalEntityType.GetTableName());
                Assert.Equal(key.PrincipalColumns, actual.PrincipalKey.Properties.Select(property => property.GetColumnName()));
                Assert.Equal(key.DeleteRule switch
                {
                    "RESTRICT" => DeleteBehavior.Restrict,
                    "SET NULL" => DeleteBehavior.SetNull,
                    "NO ACTION" => DeleteBehavior.NoAction,
                    _ => throw new InvalidOperationException($"Unsupported SQL delete rule: {key.DeleteRule}")
                }, actual.DeleteBehavior);
                Assert.Equal(expected.UniqueKeys.Any(columns => columns.SequenceEqual(key.Columns)), actual.IsUnique);
            }
            var indexes = entity.GetIndexes().Where(index => index.GetDatabaseName() != "uq_incident_create_request")
                .ToDictionary(index => index.GetDatabaseName()!);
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
            var codes = Regex.Matches(check, "'([A-Z][A-Z_]+)'").Select(match => match.Groups[1].Value).Distinct().ToList();
            if (entity.GetTableName() == "incidents" && column == "incident_type") codes.Add("STOP_ISSUE");
            var converter = property.GetValueConverter()!;
            var values = Enum.GetValues(type).Cast<object>().ToArray();
            Assert.Equal(codes.Order(), values.Select(value => (string)converter.ConvertToProvider(value)!).Order());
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
            or "ai_conversations" or "ai_turns" or "ai_proposals" or "ai_draft_commands" or "ai_conversation_cards"
            // LOG-35 adds this table through a forward migration, not the immutable reference.
            or "incident_updates" or "system_settings" or "staff_profiles" or "staff_notification_reads"
            // LOG-40 adds these tables through a forward migration verified by Log40AdditiveSchemaMappingTests.
            or "customer_framework_agreements" or "customer_saved_addresses"
            or "customer_order_templates" or "customer_order_template_stops" or "customer_order_template_lots"));

    private static IEnumerable<IProperty> LegacyProperties(IEntityType entity) =>
        entity.GetProperties().Where(property => property.GetColumnName() is not ("handling_provider" or "document_branding")).Where(property => entity.GetTableName() != "incidents" || property.GetColumnName() is not
            ("related_driver_id" or "continuation_status" or "injury_status" or "creation_request_id"
                or "latitude" or "longitude" or "location_recorded_at"));

    [Fact]
    public void HandlingForwardMigrationFieldIsNullableAndMapped()
    {
        using var db=CreateContext();var entity=db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(RequestStop))!;
        var field=entity.FindProperty(nameof(RequestStop.HandlingProvider))!;
        Assert.Equal("handling_provider",field.GetColumnName());Assert.True(field.IsNullable);Assert.Equal(20,field.GetMaxLength());
    }
    [Fact]
    public void SettingsForwardMigrationUsesOneRowOptimisticVersionAndNullableQuotationBranding()
    {
        using var db=CreateContext();var model=db.GetService<IDesignTimeModel>().Model;
        var settings=model.FindEntityType(typeof(SystemSettings))!;
        Assert.Equal("system_settings",settings.GetTableName());
        Assert.Equal(nameof(SystemSettings.Id),Assert.Single(settings.FindPrimaryKey()!.Properties).Name);
        Assert.Equal(ValueGenerated.Never,settings.FindProperty(nameof(SystemSettings.Id))!.ValueGenerated);
        Assert.True(settings.FindProperty(nameof(SystemSettings.Version))!.IsConcurrencyToken);
        Assert.Equal("jsonb",settings.FindProperty(nameof(SystemSettings.Payload))!.GetColumnType());
        Assert.Contains(settings.GetCheckConstraints(),c=>c.Name=="ck_system_settings_singleton"&&c.Sql=="id = 1");
        var branding=model.FindEntityType(typeof(Quotation))!.FindProperty(nameof(Quotation.DocumentBrandingJson))!;
        Assert.Equal("document_branding",branding.GetColumnName());Assert.True(branding.IsNullable);Assert.Equal("jsonb",branding.GetColumnType());
    }
    [Fact]
    public void IncidentForwardMigrationFieldsAndRelationshipsAreMapped()
    {
        using var db = CreateContext();
        var model = db.GetService<IDesignTimeModel>().Model;
        var incident = model.FindEntityType(typeof(Incident))!;
        foreach (var column in new[] { "related_driver_id", "continuation_status", "injury_status", "creation_request_id", "latitude", "longitude", "location_recorded_at" })
            Assert.Contains(incident.GetProperties(), property => property.GetColumnName() == column && property.IsNullable);
        Assert.Contains(incident.GetForeignKeys(), key => key.GetConstraintName() == "incidents_related_driver_id_fkey");
        Assert.Contains(incident.GetCheckConstraints(), check => check.Name == "ck_incident_location");
        Assert.Contains(incident.GetCheckConstraints(), check => check.Name == "ck_incident_continuation_status");
        Assert.Contains(incident.GetCheckConstraints(), check => check.Name == "ck_incident_injury_status");
        Assert.Contains(incident.GetIndexes(), index => index.GetDatabaseName() == "uq_incident_create_request" && index.IsUnique);
        var update = model.FindEntityType(typeof(IncidentUpdate))!;
        Assert.Equal("incident_updates", update.GetTableName());
        Assert.Contains(update.GetForeignKeys(), key => key.GetConstraintName() == "incident_updates_incident_id_fkey");
        Assert.Contains(update.GetForeignKeys(), key => key.GetConstraintName() == "incident_updates_author_account_id_fkey");
    }
}
