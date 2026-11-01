using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Logistics.IntegrationTests.Persistence;

public sealed class MigrationStartupTests
{
    [Fact]
    public void InvalidDevelopmentEmailDoesNotBypassTheMigrationOrderingGuard()
    {
        var probe = new WorkerProbe();
        using var factory = new FailureFactory(probe, invalidDelivery: true);
        var error = Assert.Throws<MigrationValidationException>(() => factory.CreateClient());
        Assert.Equal("Configured and expected database differ.", error.Message);
        Assert.False(probe.Started);
        Assert.False(probe.SeederResolved);
    }

    [Fact]
    public void InvalidDevelopmentEmailStillReachesSeederWhenMigrationIsDisabled()
    {
        var probe = new WorkerProbe();
        using var factory = new FailureFactory(probe, autoMigrate: false, invalidDelivery: true);
        var error = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Equal(FailureFactory.SeederReached, error.Message);
        Assert.True(probe.SeederResolved);
        Assert.False(probe.Started);
    }

    [Fact]
    public void ProductionStillRejectsInvalidSmtpAtStartup()
    {
        var probe = new WorkerProbe();
        using var factory = new FailureFactory(probe, autoMigrate: false, invalidSmtp: true, environment: "Production");
        Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(() => factory.CreateClient());
        Assert.False(probe.Started);
        Assert.False(probe.SeederResolved);
    }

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
        var error = Assert.Throws<MigrationValidationException>(() => factory.CreateClient());
        Assert.Equal("Configured and expected database differ.", error.Message);
        Assert.Contains(nameof(DatabaseMigrationRunner), error.StackTrace);
        Assert.True(probe.ServicesConfigured);
        Assert.False(probe.Started);
        Assert.False(probe.SeederResolved);
    }

    [Fact]
    public void SeederProbeObservesSeederResolutionWhenStartupMigrationIsDisabled()
    {
        var probe = new WorkerProbe();
        using var factory = new FailureFactory(probe, autoMigrate: false);
        var error = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Equal(FailureFactory.SeederReached, error.Message);
        Assert.True(probe.ServicesConfigured);
        Assert.True(probe.SeederResolved);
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
        public bool ServicesConfigured { get; set; }
        public bool SeederResolved { get; set; }
        public bool Started { get; private set; }
        public Task StartAsync(CancellationToken cancellationToken) { Started = true; return Task.CompletedTask; }
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FailureFactory(WorkerProbe probe, bool autoMigrate = true, bool invalidDelivery = false,
        bool invalidSmtp = false, string environment = "Development") : WebApplicationFactory<Program>
    {
        public const string SeederReached = "Synthetic seeder resolution probe reached.";

        private readonly Dictionary<string, string?> configuration = new()
        {
            ["QuotationDelivery:Enabled"] = invalidDelivery ? "true" : "false",
            ["QuotationDelivery:PublicBaseUrl"] = "https://localhost:7202",
            ["QuotationDelivery:KeyRingPath"] = "relative-test-keyring",
            ["Migrations:AutoMigrate"] = autoMigrate ? "true" : "false",
            ["Migrations:ExpectedDatabase"] = "test_dbup_expected",
            ["ConnectionStrings:DefaultConnection"] = "Host=unused.invalid;Database=unexpected;Username=unused",
            ["DriverAccounts:TemporaryPasswordHours"] = "24",
            ["Jwt:Issuer"] = "migration-startup-tests",
            ["Jwt:Audience"] = "migration-startup-tests",
            ["Jwt:SigningKey"] = "synthetic-test-signing-key-at-least-32-characters",
            ["Jwt:AccessTokenMinutes"] = "15",
            ["Jwt:PasswordChangeTokenMinutes"] = "10",
            ["Jwt:RefreshTokenDays"] = "7",
            ["Smtp:Host"] = invalidSmtp ? "" : "smtp.example.invalid",
            ["Smtp:Port"] = "587",
            ["Smtp:Username"] = "synthetic-startup-only",
            ["Smtp:Password"] = "synthetic-startup-only-placeholder",
            ["Smtp:FromEmail"] = "startup@example.invalid",
            ["CustomerEmailVerification:TokenLifetimeHours"] = "24",
            ["CustomerEmailVerification:VerificationUrl"] = "https://example.invalid/verify",
            ["DevelopmentAdmin:Username"] = "synthetic-seed-must-not-run",
            // Secondary fail-fast guard if the resolution probe is accidentally removed: no database query.
            ["DevelopmentAdmin:TemporaryPassword"] = "x"
        };

        protected override IHost CreateHost(IHostBuilder builder)
        {
            // Minimal hosting reads DefaultConnection/JWT before Build invokes the web callbacks.
            // DeferredHostBuilder passes these per-factory values to the application entry point early.
            builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(configuration));
            return base.CreateHost(builder);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(environment);
            builder.ConfigureAppConfiguration((_, config) =>
            {
                // Also isolate the built host from appsettings, User Secrets and environment providers.
                config.Sources.Clear();
                config.AddInMemoryCollection(configuration);
            });
            builder.ConfigureServices(services =>
            {
                probe.ServicesConfigured = true;
                services.AddSingleton<IHostedService>(probe);
                services.RemoveAll<DevelopmentAdminSeeder>();
                services.AddScoped<DevelopmentAdminSeeder>(_ =>
                {
                    // Program resolves this service immediately before calling SeedAsync.
                    probe.SeederResolved = true;
                    throw new InvalidOperationException(SeederReached);
                });
            });
        }
    }
}
