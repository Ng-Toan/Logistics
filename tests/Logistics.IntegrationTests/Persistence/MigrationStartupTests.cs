using Logistics.Infrastructure.Persistence.Migrations;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Logistics.IntegrationTests.Persistence;

public sealed class MigrationStartupTests
{
    [Fact]
    public void ProductionDefaultsToNoStartupMigrationAndExplicitEnableFailsClosed()
    {
        using var host = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Production" }).Build();
        var environment = host.Services.GetRequiredService<IHostEnvironment>();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        Assert.False(DatabaseMigrationRunner.ShouldMigrateOnStartup(configuration, environment));
        configuration["Migrations:AutoMigrate"] = "true";
        Assert.Throws<MigrationValidationException>(() => DatabaseMigrationRunner.ShouldMigrateOnStartup(configuration, environment));
    }

    [Fact]
    public void MigrationFailureStopsHttpHostAndHostedWorkersBeforeSeeder()
    {
        var probe = new WorkerProbe();
        using var factory = new FailureFactory(probe);
        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("Configured and expected database differ", error.ToString());
        Assert.False(probe.Started);
    }

    [Fact]
    public void FutureCatalogSortsOrdinalAndRejectsDuplicateNamesAndTransactionControls()
    {
        var catalog = new MigrationCatalog();
        Assert.Throws<MigrationValidationException>(() => DatabaseMigrationTests.Append(catalog, "old.sql", "SELECT 1;"));
        Assert.Throws<MigrationValidationException>(() => DatabaseMigrationTests.Append(catalog, "20261022_100001_LOG_55_nested.sql", "BEGIN; SELECT 1; COMMIT;"));
        Assert.Throws<MigrationValidationException>(() => DatabaseMigrationTests.Append(catalog, "20261022_100001_LOG_55_comments.sql", "/* outer /* nested */ */ -- note\nBEGIN; SELECT 1; COMMIT;"));
        Assert.Throws<MigrationValidationException>(() => DatabaseMigrationTests.Append(catalog, "20261022_100001_LOG_55_concurrent.sql", "CREATE INDEX CONCURRENTLY test ON public.customers(customer_id);"));
        var one = DatabaseMigrationTests.Append(catalog, "20261022_100002_LOG_55_one.sql", "SELECT 1;");
        var reordered = DatabaseMigrationTests.Append(one, "20261022_100001_LOG_55_older.sql", "SELECT 1;");
        Assert.Equal("20261022_100001_LOG_55_older.sql", reordered.Scripts[1].Name);
        Assert.Throws<MigrationValidationException>(() => DatabaseMigrationTests.Append(one, one.Scripts[1].Name, "SELECT 2;"));
    }

    [Fact]
    public void CommandErrorsReturnNonzeroAndDoNotPrintCredentials()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["database-command"] = "status",
            ["Migrations:ExpectedDatabase"] = "expected",
            ["ConnectionStrings:DefaultConnection"] = "Host=unused;Database=unexpected;Password=SYNTHETIC_SECRET"
        }).Build();
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, MigrationCommands.Execute(configuration, output, error));
        Assert.DoesNotContain("SYNTHETIC_SECRET", output.ToString() + error);
        Assert.Contains("expected database differ", error.ToString());
    }

    private sealed class WorkerProbe : IHostedService
    {
        public bool Started { get; private set; }
        public Task StartAsync(CancellationToken cancellationToken) { Started = true; return Task.CompletedTask; }
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FailureFactory(WorkerProbe probe) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Migrations:AutoMigrate"] = "true",
                ["Migrations:ExpectedDatabase"] = "test_dbup_expected",
                ["ConnectionStrings:DefaultConnection"] = "Host=unused.invalid;Database=unexpected;Username=unused",
                ["Jwt:SigningKey"] = "synthetic-test-signing-key-at-least-32-characters",
                ["DevelopmentAdmin:Username"] = "synthetic-seed-must-not-run",
                ["DevelopmentAdmin:TemporaryPassword"] = "x"
            }));
            builder.ConfigureServices(services => services.AddSingleton<IHostedService>(probe));
        }
    }
}
