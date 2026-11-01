using System.Net;
using System.Net.Http.Json;
using Logistics.Application.Abstractions.Email;
using Logistics.Application.Authentication.Abstractions;
using Logistics.Application.Quotations;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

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
