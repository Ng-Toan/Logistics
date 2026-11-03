using System.Globalization;
using Logistics.Infrastructure.Persistence.Migrations;

namespace Logistics.IntegrationTests.Persistence;

public sealed class MigrationDiscoveryTests
{
    private static Dictionary<string, string> Resources()
    {
        var assembly = typeof(MigrationCatalog).Assembly;
        return assembly.GetManifestResourceNames().Where(n => n.StartsWith("MigrationSql.", StringComparison.Ordinal))
            .ToDictionary(n => n, n =>
            {
                using var stream = assembly.GetManifestResourceStream(n)!;
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }, StringComparer.Ordinal);
    }

    private static MigrationCatalog Discover(Dictionary<string, string> resources, IEnumerable<string>? order = null) =>
        MigrationCatalog.Discover(order ?? resources.Keys, name => resources[name], new MigrationCatalog().ExpectedLegacySchemaHash);

    [Fact]
    public void DiscoversNewSqlWithoutRegistrationAndKeepsLegacySingleAndSeedsOutsideScope()
    {
        var resources = Resources();
        resources.Add("MigrationSql.20261023_090015_LOG_55_add_contract_documents.sql", "SELECT 1;");
        resources.Add("Unrelated.seed.sql", "BEGIN; not a migration;");
        resources.Add("TestFixture.request_review_schema_fixture.sql", "not a migration;");
        var catalog = Discover(resources);
        Assert.Equal(new MigrationCatalog().Scripts[0], catalog.Scripts[0]);
        Assert.Equal(new MigrationCatalog().Scripts.Count + 1, catalog.Scripts.Count);
        Assert.Equal("20261023_090015_LOG_55_add_contract_documents.sql", catalog.Scripts[1].Name);
        Assert.DoesNotContain("MigrationCatalog", typeof(MigrationCatalog).Assembly.GetManifestResourceNames());
        Assert.All(MigrationCatalog.LegacyFiles, name => Assert.Contains("MigrationSql." + name, Resources().Keys));
        Assert.DoesNotContain(Resources().Keys, name => name.Contains("seed", StringComparison.OrdinalIgnoreCase) || name.Contains("fixture", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ResourceOrderAndCurrentCultureDoNotAffectOrdinalMigrationOrder()
    {
        var resources = Resources();
        resources.Add("MigrationSql.20261023_090016_LOG_55_second.sql", "SELECT 2;");
        resources.Add("MigrationSql.20261023_090015_LOG_55_first.sql", "SELECT 1;");
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            var forward = Discover(resources).Scripts;
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("vi-VN");
            var reversed = Discover(resources, resources.Keys.Reverse()).Scripts;
            Assert.Equal(forward, reversed);
            Assert.Equal("20261023_090015_LOG_55_first.sql", reversed[1].Name);
        }
        finally { CultureInfo.CurrentCulture = original; }
    }

    [Theory]
    [InlineData("unexpected.sql")]
    [InlineData("20261102_090015_KAN-59_new_script.sql")]
    [InlineData("20270230_090015_LOG_55_bad_date.sql")]
    [InlineData("20261323_090015_LOG_55_bad_month.sql")]
    [InlineData("20261023_240015_LOG_55_bad_hour.sql")]
    [InlineData("20261023_096015_LOG_55_bad_minute.sql")]
    [InlineData("20261023_090060_LOG_55_bad_second.sql")]
    [InlineData("20261023_090015_LOG-55_wrong_key.sql")]
    [InlineData("20261023_090015_LOG_55_Upper_case.sql")]
    [InlineData("20261023_090015_LOG_55_mô_tả.sql")]
    [InlineData("20261023_090015_LOG_55_double__underscore.sql")]
    [InlineData("20261023_090015_LOG_55_description.SQL")]
    [InlineData("20261023_090015_LOG_55_description.sql\n")]
    [InlineData("nested/20261023_090015_LOG_55_nested.sql")]
    public void RejectsEveryUnexpectedSqlAndReportsItsFilename(string name)
    {
        var resources = Resources();
        resources.Add("MigrationSql." + name, "SELECT 1;");
        Assert.Contains(name, Assert.Throws<MigrationValidationException>(() => Discover(resources)).Message);
    }

    [Fact]
    public void RejectsDuplicateTimestampNameAndCaseOnlyCollision()
    {
        var resources = Resources();
        const string name = "MigrationSql.20261023_090015_LOG_55_first.sql";
        resources.Add(name, "SELECT 1;");
        resources.Add("MigrationSql.20261023_090015_LOG_56_second.sql", "SELECT 2;");
        Assert.Contains("Duplicate migration timestamp", Assert.Throws<MigrationValidationException>(() => Discover(resources)).Message);
        resources.Remove("MigrationSql.20261023_090015_LOG_56_second.sql");
        Assert.Contains("Duplicate SQL resource", Assert.Throws<MigrationValidationException>(() => Discover(resources, resources.Keys.Append(name))).Message);
        resources.Add(name.ToUpperInvariant().Replace("MIGRATIONSQL.", "MigrationSql."), "SELECT 2;");
        Assert.Contains("case-insensitive", Assert.Throws<MigrationValidationException>(() => Discover(resources)).Message);
    }

    [Fact]
    public void MissingOrChangedLegacyResourceStillFailsBeforeAnyDatabaseAccess()
    {
        var resources = Resources();
        var key = "MigrationSql." + MigrationCatalog.LegacyFiles[1];
        var original = resources[key];
        resources.Remove(key);
        Assert.Contains(MigrationCatalog.LegacyFiles[1], Assert.Throws<MigrationValidationException>(() => Discover(resources)).Message);
        resources.Add(key, original + "\n-- changed\n");
        Assert.Contains("legacy SQL changed", Assert.Throws<MigrationValidationException>(() => Discover(resources)).Message);
    }

    [Fact]
    public void ReleasedLog25KeepsItsNameHashAndOrderAndRejectsChangedSqlOrClaimedHash()
    {
        var catalog = new MigrationCatalog();
        var script = Assert.Single(catalog.Scripts, s => s.Name == MigrationCatalog.Log25Name);
        Assert.Equal(MigrationCatalog.Log25Sha256, MigrationCatalog.Hash(script.Sql));
        Assert.Equal(MigrationCatalog.Log25Sha256, script.Sha256);
        Assert.Equal(MigrationCatalog.LegacyName, catalog.Scripts[0].Name);
        var resources = Resources();
        resources["MigrationSql." + script.Name] += "\n-- changed\n";
        Assert.Contains("LOG-25 SQL changed", Assert.Throws<MigrationValidationException>(() => Discover(resources)).Message);
        Assert.Throws<MigrationValidationException>(() => new MigrationCatalog(
            [catalog.Scripts[0], script with { Sha256 = new string('0', 64) }], catalog.ExpectedLegacySchemaHash));
    }
}
