using System.Text.RegularExpressions;
using Logistics.Domain.Entities;
using Logistics.Infrastructure.Persistence;
using Logistics.UnitTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Logistics.UnitTests.Quotations;

public sealed class QuotationOutboxMappingTests
{
    [Theory]
    [InlineData(typeof(QuotationEmailOutbox), "quotation_email_outbox")]
    [InlineData(typeof(QuotationEmailAttempt), "quotation_email_attempts")]
    public void Additive_outbox_columns_checks_and_foreign_keys_match_review_migration(Type type, string table)
    {
        var sql = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schema", "20261029_120001_LOG-25_manual_quotation_and_contracts.sql"));
        var body = Regex.Match(sql, @"CREATE TABLE public\." + table + @" \((.*?)\r?\n\);", RegexOptions.Singleline).Groups[1].Value;
        Assert.NotEmpty(body);
        var items = SqlSchemaReference.SplitExpressions(body);
        using var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql("Host=127.0.0.1;Database=model_only;Username=unused").Options);
        var entity = db.GetService<IDesignTimeModel>().Model.FindEntityType(type)!;
        var columns = items.Select(item => Regex.Match(item, @"^(\w+) (bigint|integer|smallint|uuid|text|varchar\(\d+\)|timestamptz)(?=\s|$)(.*)$", RegexOptions.Singleline))
            .Where(m => m.Success).ToDictionary(m => m.Groups[1].Value);
        Assert.Equal(columns.Keys.Order(), entity.GetProperties().Select(p => p.GetColumnName()!).Order());
        foreach (var p in entity.GetProperties())
        {
            var column = columns[p.GetColumnName()!];
            Assert.Equal(column.Groups[2].Value, SqlSchemaReference.NormalizeType(p.GetColumnType()!));
            Assert.Equal(!column.Value.Contains("NOT NULL") && !column.Value.Contains("PRIMARY KEY"), p.IsNullable);
        }
        var checks = items.Select(item => Regex.Match(item, @"(?:^|\s)CONSTRAINT (\w+) CHECK \((.*)\)$", RegexOptions.Singleline))
            .Where(m => m.Success).ToDictionary(m => m.Groups[1].Value, m => SqlSchemaReference.NormalizeWhitespace(m.Groups[2].Value));
        Assert.Equal(checks.Keys.Order(), entity.GetCheckConstraints().Select(c => c.Name).Order());
        foreach (var check in entity.GetCheckConstraints()) Assert.Equal(checks[check.Name!], SqlSchemaReference.NormalizeWhitespace(check.Sql));
        var references = columns.Values.Select(m => (Column: m.Groups[1].Value,
            Reference: Regex.Match(m.Value, @"REFERENCES public\.(\w+)\((\w+)\) ON DELETE RESTRICT")))
            .Where(x => x.Reference.Success).ToArray();
        Assert.Equal(references.Length, entity.GetForeignKeys().Count());
        foreach (var reference in references)
        {
            var fk = entity.GetForeignKeys().Single(f => f.Properties.Single().GetColumnName() == reference.Column);
            Assert.Equal(reference.Reference.Groups[1].Value, fk.PrincipalEntityType.GetTableName());
            Assert.Equal(reference.Reference.Groups[2].Value, fk.PrincipalKey.Properties.Single().GetColumnName());
            Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior);
        }
    }
}
