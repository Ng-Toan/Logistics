using Logistics.Api.Quotations;
using Logistics.Application.Abstractions.Email;
using Logistics.Application.Authentication.Abstractions;
using Logistics.Application.Quotations;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Email;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Quotations;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Net.Http.Json;
using System.Net;

namespace Logistics.IntegrationTests.Quotations;

public sealed class QuotationDevelopmentConfigurationTests
{
    private sealed class NoDatabaseCommands : IQuotationCommandRunner
    {
        public Task<T> RunAsync<T>(long actor, string method, string path, string? key, object input,
            Func<long, Task<T>> execute, CancellationToken ct) => execute(1);
    }
    private sealed class NoMail : IEmailSender
    {
        public int Calls;
        public Task SendAsync(string recipient, string subject, string html, CancellationToken ct = default)
        { Calls++; throw new InvalidOperationException("SMTP must not be called by configuration tests"); }
    }

    [Theory]
    [InlineData("disabled", 503)]
    [InlineData("invalid-url", 503)]
    [InlineData("invalid-keyring", 503)]
    [InlineData("malformed-keyring", 503)]
    [InlineData("invalid-smtp", 503)]
    [InlineData("valid", 404)] // Readiness passes; nonexistent quote still cannot be published.
    public async Task Development_keeps_auth_and_customer_reads_available_and_blocks_unready_dispatch(string mode, int expected)
    {
        var directory = Path.Combine(Path.GetTempPath(), "log25-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var root = new GeoApiTests.GeoFactory(); var sender = new NoMail();
            using var factory = root.WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Migrations:AutoMigrate"] = "false",
                    ["DevelopmentAdmin:Username"] = "",
                    ["DevelopmentAdmin:TemporaryPassword"] = "",
                    ["QuotationDelivery:Enabled"] = mode == "disabled" ? "false" : "true",
                    ["QuotationDelivery:PublicBaseUrl"] = mode == "invalid-url" ? "http://example.invalid" : "https://localhost:7202",
                    ["QuotationDelivery:KeyRingPath"] = mode == "invalid-keyring" ? "relative-path" : mode == "malformed-keyring" ? Path.Combine(directory, "\0") : directory,
                    ["Smtp:Host"] = mode == "invalid-smtp" ? "" : "smtp.example.invalid"
                }));
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IEmailSender>(); services.AddSingleton<IEmailSender>(sender);
                    services.RemoveAll<IQuotationCommandRunner>(); services.AddScoped<IQuotationCommandRunner, NoDatabaseCommands>();
                });
            });
            using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost:7202"), AllowAutoRedirect = false });
            client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(root.Admin, false).Token);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/customers")).StatusCode);
            client.DefaultRequestHeaders.Add("Idempotency-Key", "configuration-test-key");
            foreach (var action in new[] { "send", "resend" })
            {
                using var response = await client.PostAsJsonAsync("/api/quotations/1/" + action, new { RowVersion = 1 });
                Assert.Equal(expected, (int)response.StatusCode);
            }
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            Assert.Empty(await db.Quotations.ToArrayAsync());
            Assert.Empty(await db.QuotationEmailOutbox.ToArrayAsync());
            Assert.Empty(await db.EmailActionTokens.Where(t => t.Scope == EmailActionScope.Quotation).ToArrayAsync());
            Assert.Equal(0, sender.Calls);
        }
        finally
        {
            Assert.Equal(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar), Path.GetDirectoryName(directory), StringComparer.OrdinalIgnoreCase);
            Directory.Delete(directory, true); // This test's new GUID directory only.
        }
    }
}

public sealed class QuotationWorkerReadinessTests
{
    private sealed class Protection(TaskCompletionSource observed) : IQuotationPayloadProtector
    {
        private int calls;
        public void EnsureReady()
        {
            if (Interlocked.Increment(ref calls) >= 2) observed.TrySetResult();
            throw new QuotationDeliveryUnavailableException("SYNTHETIC_SECRET_MUST_NOT_BE_LOGGED");
        }
        public string Protect(string value) => throw new InvalidOperationException();
        public string Unprotect(string value) => throw new InvalidOperationException();
    }
    private sealed class NoMail : IEmailSender
    {
        public int Calls;
        public Task SendAsync(string recipient, string subject, string html, CancellationToken ct = default)
        { Calls++; throw new InvalidOperationException(); }
    }
    private sealed class CaptureLogger : ILogger<QuotationOutboxWorker>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        { lock (Messages) Messages.Add(format(state, error)); }
    }
    [Fact]
    public async Task Repeated_configuration_failure_does_not_log_each_poll_or_connect_or_send()
    {
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var protection = new Protection(observed); var sender = new NoMail(); var log = new CaptureLogger();
        var options = Options.Create(new QuotationDeliveryOptions
        { Enabled = true, PublicBaseUrl = "https://example.invalid", KeyRingPath = "synthetic", PollSeconds = 1 });
        var contexts = new List<LogisticsDbContext>();
        var services = new ServiceCollection();
        services.AddScoped(_ =>
        {
            var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>()
                .UseNpgsql("Host=unused.invalid;Database=never_connect;Username=unused").Options);
            lock (contexts) contexts.Add(db);
            return new QuotationOutboxProcessor(db, protection, sender, options, TimeProvider.System);
        });
        using var provider = services.BuildServiceProvider();
        using var worker = new QuotationOutboxWorker(provider.GetRequiredService<IServiceScopeFactory>(), options, log);
        await worker.StartAsync(default);
        try { await observed.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { await worker.StopAsync(default); }
        Assert.Single(log.Messages);
        Assert.DoesNotContain("SYNTHETIC_SECRET", string.Join(" ", log.Messages));
        Assert.Equal(0, sender.Calls);
        foreach (var context in contexts) await context.DisposeAsync();
    }
}

public sealed class Log25AcceptanceTests
{
    [Theory]
    [InlineData("Host=localhost;Port=5433;Database=LogisticsDB;Username=logistics", true)]
    [InlineData("Host=remote;Port=5433;Database=LogisticsDB;Username=logistics", false)]
    [InlineData("Host=localhost;Port=5432;Database=LogisticsDB;Username=logistics", false)]
    [InlineData("Host=localhost;Port=5433;Database=other;Username=logistics", false)]
    public void Local_capture_requires_explicit_local_target(string connection, bool allowed)
    {
        if (allowed) Log25Acceptance.ValidateConnection(connection, local: true);
        else Assert.Throws<InvalidOperationException>(() => Log25Acceptance.ValidateConnection(connection, local: true));
    }
    [Theory]
    [InlineData("Host=127.0.0.1;Port=5432;Database=test_log25_manual;Username=log25_runner")]
    [InlineData("Host=127.0.0.1;Port=55425;Database=logistics;Username=log25_runner")]
    [InlineData("Host=127.0.0.1;Port=55425;Database=test_log25_part1;Username=log25_runner")]
    [InlineData("Host=remote;Port=55425;Database=test_log25_manual;Username=log25_runner")]
    public void Guard_refuses_application_auto_suite_or_remote_database(string connection)
        => Assert.Throws<InvalidOperationException>(() => Log25Acceptance.ValidateConnection(connection));

    [Fact] public async Task Acceptance_mail_is_captured_locally_without_smtp()
    {
        var inbox = Path.Combine(Path.GetTempPath(), "log25-acceptance-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(inbox);
        try
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Log25Acceptance.EnvironmentName });
            builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?> {
                ["ConnectionStrings:DefaultConnection"] = "Host=127.0.0.1;Port=55425;Database=test_log25_manual;Username=log25_runner",
                ["Log25Acceptance:InboxPath"] = inbox });
            Log25Acceptance.Configure(builder);
            await using var provider = builder.Services.BuildServiceProvider();
            await provider.GetRequiredService<IEmailSender>().SendAsync("nobody@example.invalid", "Test", "<p>captured</p>");
            var content = await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(inbox)));
            Assert.Contains("LOCAL TEST CAPTURE", content); Assert.Contains("captured", content);
        }
        finally { if (Directory.Exists(inbox)) Directory.Delete(inbox, true); }
    }
}
