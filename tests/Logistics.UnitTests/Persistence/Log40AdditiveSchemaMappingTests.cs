using System.Text.RegularExpressions;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Logistics.UnitTests.Persistence;

public sealed class Log40AdditiveSchemaMappingTests
{
    private static string LoadLog40Sql() =>
        File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "Schema",
            "20261219_150000_LOG_40_regular_customer_workflow.sql"));

    private static LogisticsDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<LogisticsDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=model_only;Username=unused")
            .Options);

    [Fact]
    public void Framework_agreement_status_enum_matches_sql_check_and_round_trips()
    {
        var sql = LoadLog40Sql();
        var checkMatch = Regex.Match(
            sql,
            @"customer_framework_agreements_status_check\s+CHECK\s*\(([^)]+)\)",
            RegexOptions.Singleline);
        Assert.True(checkMatch.Success);

        var sqlCodes = Regex.Matches(checkMatch.Groups[1].Value, "'([A-Z_]+)'")
            .Select(m => m.Groups[1].Value)
            .Order()
            .ToArray();

        using var db = CreateContext();
        var property = db.GetService<IDesignTimeModel>()
            .Model
            .FindEntityType(typeof(CustomerFrameworkAgreement))!
            .FindProperty(nameof(CustomerFrameworkAgreement.Status))!;
        var converter = property.GetValueConverter()!;
        var values = Enum.GetValues<FrameworkAgreementStatus>();

        Assert.Equal(
            sqlCodes,
            values.Select(v => (string)converter.ConvertToProvider(v)!).Order().ToArray());

        foreach (var value in values)
        {
            Assert.Equal(value, converter.ConvertFromProvider(converter.ConvertToProvider(value)));
        }
    }

    [Theory]
    [InlineData(typeof(CustomerFrameworkAgreement), "customer_framework_agreements")]
    [InlineData(typeof(CustomerSavedAddress), "customer_saved_addresses")]
    [InlineData(typeof(CustomerOrderTemplate), "customer_order_templates")]
    [InlineData(typeof(CustomerOrderTemplateStop), "customer_order_template_stops")]
    [InlineData(typeof(CustomerOrderTemplateLot), "customer_order_template_lots")]
    public void Additive_log40_tables_match_migration_columns_keys_and_volume_exclusion(Type entityType, string tableName)
    {
        var sql = LoadLog40Sql();
        var bodyMatch = Regex.Match(
            sql,
            @"CREATE TABLE public\." + tableName + @" \((.*?)\r?\n\);",
            RegexOptions.Singleline);
        Assert.True(bodyMatch.Success, $"Missing CREATE TABLE public.{tableName} in LOG-40 migration.");

        var body = bodyMatch.Groups[1].Value;
        Assert.DoesNotContain("volume_m3", body, StringComparison.OrdinalIgnoreCase);

        using var db = CreateContext();
        var entity = db.GetService<IDesignTimeModel>().Model.FindEntityType(entityType)!;
        Assert.Equal(tableName, entity.GetTableName());

        var items = SqlSchemaReference.SplitExpressions(body);
        var expectedColumns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in items)
        {
            var trimmed = SqlSchemaReference.NormalizeWhitespace(raw.Trim());
            if (trimmed.StartsWith("CONSTRAINT ", StringComparison.Ordinal))
            {
                continue;
            }

            var match = Regex.Match(
                trimmed,
                @"^(\w+)\s+(bigint|integer|boolean|jsonb|text|varchar\(\d+\)|numeric\(\d+,\d+\)|timestamptz)(?=\s|$)");
            Assert.True(match.Success, $"Unrecognized column definition in {tableName}: {trimmed}");
            expectedColumns.Add(match.Groups[1].Value);
        }

        Assert.Equal(
            expectedColumns.Order(),
            entity.GetProperties().Select(p => p.GetColumnName()!).Order());

        var pkColumn = entity.FindPrimaryKey()!.Properties.Single();
        Assert.Equal(ValueGenerated.OnAdd, pkColumn.ValueGenerated);
        Assert.Equal(
            Npgsql.EntityFrameworkCore.PostgreSQL.Metadata.NpgsqlValueGenerationStrategy.IdentityAlwaysColumn,
            pkColumn.GetValueGenerationStrategy());
    }

    [Fact]
    public void Template_lot_composite_foreign_keys_enforce_stop_ownership_and_type()
    {
        using var db = CreateContext();
        var model = db.GetService<IDesignTimeModel>().Model;
        var stop = model.FindEntityType(typeof(CustomerOrderTemplateStop))!;
        var lot = model.FindEntityType(typeof(CustomerOrderTemplateLot))!;

        var altKey = Assert.Single(stop.GetKeys(), k => !k.IsPrimaryKey());
        Assert.Equal("uq_template_stops_id_type", altKey.GetName());
        Assert.Equal(
            new[] { "template_id", "template_stop_id", "stop_type" },
            altKey.Properties.Select(p => p.GetColumnName()).ToArray());

        var pickupFk = lot.GetForeignKeys().Single(f => f.GetConstraintName() == "fk_template_lots_pickup_stop");
        Assert.Equal(
            new[] { "template_id", "pickup_template_stop_id", "pickup_stop_type" },
            pickupFk.Properties.Select(p => p.GetColumnName()).ToArray());
        Assert.Equal(DeleteBehavior.Restrict, pickupFk.DeleteBehavior);

        var deliveryFk = lot.GetForeignKeys().Single(f => f.GetConstraintName() == "fk_template_lots_delivery_stop");
        Assert.Equal(
            new[] { "template_id", "delivery_template_stop_id", "delivery_stop_type" },
            deliveryFk.Properties.Select(p => p.GetColumnName()).ToArray());
        Assert.Equal(DeleteBehavior.Restrict, deliveryFk.DeleteBehavior);
    }

    [Fact]
    public void Payment_transaction_contract_id_and_request_id_are_both_nullable()
    {
        using var db = CreateContext();
        var payment = db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(PaymentTransaction))!;
        Assert.True(payment.FindProperty(nameof(PaymentTransaction.ContractId))!.IsNullable);
        Assert.True(payment.FindProperty(nameof(PaymentTransaction.RequestId))!.IsNullable);
        Assert.Contains(payment.GetCheckConstraints(), c => c.Name == "ck_payment_target_xor");
        Assert.Contains(payment.GetIndexes(), i => i.GetDatabaseName() == "ux_payment_request_one_exact_success" && i.IsUnique);
        Assert.Contains(payment.GetIndexes(), i => i.GetDatabaseName() == "uq_final_pending_request" && i.IsUnique);
    }
}
