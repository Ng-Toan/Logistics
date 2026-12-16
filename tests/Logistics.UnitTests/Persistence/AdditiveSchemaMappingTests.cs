using System.Text.RegularExpressions;
using Logistics.Domain.Entities;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Logistics.UnitTests.Persistence;

public sealed class AdditiveSchemaMappingTests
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

    [Theory]
    [InlineData(typeof(CurrentContract), "current_contracts", "20261029_120001_LOG-25_manual_quotation_and_contracts.sql")]
    [InlineData(typeof(ContractSnapshot), "contract_snapshots", "20261029_120001_LOG-25_manual_quotation_and_contracts.sql")]
    [InlineData(typeof(ContractDocumentSet), "contract_document_sets", "20261029_120001_LOG-25_manual_quotation_and_contracts.sql")]
    [InlineData(typeof(ContractDocumentFile), "contract_document_files", "20261029_120001_LOG-25_manual_quotation_and_contracts.sql")]
    [InlineData(typeof(ContractSigningRecord), "contract_signing_records", "20261029_120001_LOG-25_manual_quotation_and_contracts.sql")]
    [InlineData(typeof(ContractPdfExport), "contract_pdf_exports", "20261029_120001_LOG-25_manual_quotation_and_contracts.sql")]
    public void Additive_model_columns_checks_and_composite_links_match_reviewed_ddl(Type type, string table, string file)
    {
        var sql = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schema", file));
        var body = Regex.Match(sql, @"CREATE TABLE public\." + table + @" \((.*?)\r?\n\);", RegexOptions.Singleline).Groups[1].Value;
        Assert.NotEmpty(body); var items = SqlSchemaReference.SplitExpressions(body).ToList();
        var delta = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schema", file));
        foreach (Match m in Regex.Matches(delta, @"ALTER TABLE public\." + table + @" ADD COLUMN (.*?);")) items.Add(m.Groups[1].Value);
        foreach (Match m in Regex.Matches(delta, @"ALTER TABLE public\." + table + @" ADD CONSTRAINT (\w+) CHECK \((.*?)\);")) items.Add("CONSTRAINT " + m.Groups[1].Value + " CHECK (" + m.Groups[2].Value + ")");
        if (table == "contract_document_files") items.Add("CONSTRAINT uq_document_file_position UNIQUE (set_id, position)");
        using var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql("Host=127.0.0.1;Database=model_only;Username=unused").Options);
        var e = db.GetService<IDesignTimeModel>().Model.FindEntityType(type)!;
        var columns = items.Select(x => Regex.Match(x, @"^(\w+) (bigint|integer|boolean|jsonb|varchar\(\d+\)|timestamptz)(?=\s|$)(.*)$", RegexOptions.Singleline)).Where(m => m.Success).ToDictionary(m => m.Groups[1].Value);
        Assert.Equal(columns.Keys.Order(), e.GetProperties().Select(x => x.GetColumnName()).Order());
        foreach (var p in e.GetProperties())
        {
            var c = columns[p.GetColumnName()!];
            Assert.Equal(c.Groups[2].Value, SqlSchemaReference.NormalizeType(p.GetColumnType()!));
            Assert.Equal(!c.Value.Contains("NOT NULL") && !c.Value.Contains("PRIMARY KEY"), p.IsNullable);
        }
        var checks = items.Select(x => Regex.Match(x, @"^CONSTRAINT (\w+) CHECK \((.*)\)$", RegexOptions.Singleline)).Where(m => m.Success).ToDictionary(m => m.Groups[1].Value, m => SqlSchemaReference.NormalizeWhitespace(m.Groups[2].Value));
        Assert.Equal(checks.Keys.Order(), e.GetCheckConstraints().Select(x => x.Name).Order());
        foreach (var c in e.GetCheckConstraints()) Assert.Equal(checks[c.Name!], SqlSchemaReference.NormalizeWhitespace(c.Sql));
        Assert.Equal(columns.Values.Where(m => m.Value.Contains("PRIMARY KEY")).Select(m => m.Groups[1].Value), e.FindPrimaryKey()!.Properties.Select(x => x.GetColumnName()));
        var unique = items.Select(x => Regex.Match(x, @"^CONSTRAINT (\w+) UNIQUE \((.*?)\)$")).Where(m => m.Success).ToDictionary(m => m.Groups[1].Value, m => SqlSchemaReference.SplitExpressions(m.Groups[2].Value));
        var actualUnique = e.GetIndexes().Where(x => x.IsUnique).Select(x => (Name: x.GetDatabaseName()!, Columns: x.Properties.Select(p => p.GetColumnName()!).ToArray()))
            .Concat(e.GetKeys().Where(x => !x.IsPrimaryKey()).Select(x => (Name: x.GetName()!, Columns: x.Properties.Select(p => p.GetColumnName()!).ToArray()))).ToDictionary(x => x.Name, x => x.Columns);
        Assert.Equal(unique.Keys.Order(), actualUnique.Keys.Order());
        foreach (var key in unique) Assert.Equal(key.Value, actualUnique[key.Key]);
        var fks = items.Select(x => Regex.Match(x, @"^CONSTRAINT (\w+) FOREIGN KEY \((.*?)\) REFERENCES public\.(\w+)\((.*?)\) ON DELETE RESTRICT$")).Where(m => m.Success).ToDictionary(m => m.Groups[1].Value);
        Assert.Equal(fks.Keys.Order(), e.GetForeignKeys().Select(x => x.GetConstraintName()).Order());
        foreach (var fk in e.GetForeignKeys())
        {
            var m = fks[fk.GetConstraintName()!];
            Assert.Equal(SqlSchemaReference.SplitExpressions(m.Groups[2].Value), fk.Properties.Select(x => x.GetColumnName()));
            Assert.Equal(m.Groups[3].Value, fk.PrincipalEntityType.GetTableName());
            Assert.Equal(SqlSchemaReference.SplitExpressions(m.Groups[4].Value), fk.PrincipalKey.Properties.Select(x => x.GetColumnName()));
            Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior);
        }
    }

    [Fact]
    public void Multiple_contract_versions_can_track_same_quote_without_changing_payment_identity()
    {
        using var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql("Host=127.0.0.1;Database=model_only;Username=unused").Options);
        var q = new Quotation { Id = 1 }; db.Attach(q);
        db.Add(new Contract { Id = 10, RequestId = 1, QuotationId = 1, Quotation = q, VersionNumber = 1 });
        db.Add(new Contract { Id = 11, RequestId = 1, QuotationId = 1, Quotation = q, VersionNumber = 2 });
        db.ChangeTracker.DetectChanges();
        Assert.Equal(2, db.ChangeTracker.Entries<Contract>().Count());
        var payment = db.Model.FindEntityType(typeof(PaymentTransaction))!.GetForeignKeys().Single(x => x.PrincipalEntityType.ClrType == typeof(Contract));
        Assert.Equal(new[] { "Id" }, payment.PrincipalKey.Properties.Select(x => x.Name));
    }
}
