using Logistics.Api.Quotations;
using Logistics.Application.Abstractions.Email;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Logistics.Infrastructure.Quotations;
using Logistics.Infrastructure.Email;
using Logistics.Application.Quotations;
using Microsoft.Extensions.Options;

namespace Logistics.IntegrationTests.Quotations;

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
    [Fact] public void Persisted_keyring_survives_provider_recreation_and_wrong_application_is_rejected()
    {
        var keys = Path.Combine(Path.GetTempPath(), "log25-acceptance-tests", Guid.NewGuid().ToString("N"), "keys");
        Directory.CreateDirectory(keys); // Test-only keyring retained outside repo; no app configuration changes.
        QuotationPayloadProtector Provider(string app) => new(Options.Create(new QuotationDeliveryOptions {
            Enabled=true, PublicBaseUrl="https://test.example.invalid", KeyRingPath=keys, ApplicationName=app
        }), Options.Create(new SmtpOptions {Host="unused.invalid",Username="unused",Password="unused",FromEmail="test@example.invalid"}));
        const string payload = "synthetic persisted quotation payload";
        var encrypted = Provider("LOG25.Test").Protect(payload);
        Assert.NotEqual(payload,encrypted);
        Assert.Equal(payload,Provider("LOG25.Test").Unprotect(encrypted));
        Assert.NotEmpty(Directory.GetFiles(keys,"*.xml"));
        Assert.Throws<QuotationDeliveryUnavailableException>(()=>Provider("different-test-app").Unprotect(encrypted));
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
        Directory.CreateDirectory(inbox); // Retain test artifacts outside repo.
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
}
