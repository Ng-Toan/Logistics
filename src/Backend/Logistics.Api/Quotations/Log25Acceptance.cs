using System.Text;
using Logistics.Application.Abstractions.Email;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Authentication;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Logistics.Api.Quotations;

// Explicit isolated acceptance host. This code is dormant in all other environments.
// No SMTP connection is opened; captured mail is test evidence, not delivery evidence.
public static class Log25Acceptance
{
    public const string EnvironmentName = "Log25Acceptance";
    public const string LocalEnvironmentName = "Log25LocalCapture";
    public const string DatabaseName = "test_log25_manual";

    public static void Configure(WebApplicationBuilder builder)
    {
        var local = builder.Environment.IsEnvironment(LocalEnvironmentName);
        if (!local && !builder.Environment.IsEnvironment(EnvironmentName)) return;
        ValidateConnection(builder.Configuration.GetConnectionString("DefaultConnection"), local);
        if (local && builder.Configuration.GetValue<bool>("Log25Acceptance:SeedData"))
            throw new InvalidOperationException("Local capture never permits seeding.");
        var inbox = builder.Configuration["Log25Acceptance:InboxPath"];
        if (string.IsNullOrWhiteSpace(inbox) || !Path.IsPathFullyQualified(inbox) || !Directory.Exists(inbox))
            throw new InvalidOperationException("Log25Acceptance requires an existing absolute test inbox directory.");
        builder.Services.RemoveAll<IEmailSender>();
        builder.Services.AddSingleton<IEmailSender>(new LocalInbox(inbox));
        builder.Services.RemoveAll<Logistics.Application.Contracts.IContractEmailTransport>();
        builder.Services.AddScoped<Logistics.Application.Contracts.IContractEmailTransport>(provider =>
            new LocalContractInbox(inbox, provider.GetRequiredService<Logistics.Application.Contracts.IContractFileStore>(),
                provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Logistics.Infrastructure.Email.SmtpOptions>>()));
    }

    public static void ValidateConnection(string? connection, bool local = false)
    {
        var settings = new NpgsqlConnectionStringBuilder(connection ?? "");
        if (local)
        {
            if (settings.Host is not ("localhost" or "127.0.0.1") || settings.Port != 5433
                || settings.Database != "LogisticsDB" || settings.Username != "logistics"
                || settings.Multiplexing || !string.IsNullOrEmpty(settings.SearchPath))
                throw new InvalidOperationException("Local capture only permits localhost:5433/LogisticsDB as logistics.");
            return;
        }
        if (settings.Host != "127.0.0.1" || settings.Port != 55425 || settings.Database != DatabaseName
            || settings.Username != "log25_runner" || settings.Multiplexing || !string.IsNullOrEmpty(settings.SearchPath))
            throw new InvalidOperationException("Acceptance API only permits 127.0.0.1:55425/test_log25_manual as log25_runner.");
    }

    public static async Task InitializeAsync(WebApplication app)
    {
        var local = app.Environment.IsEnvironment(LocalEnvironmentName);
        if (!local && !app.Environment.IsEnvironment(EnvironmentName)) return;
        app.Logger.LogWarning("LOG25 LOCAL CAPTURE: guarded database, LOCAL FILE MAIL ONLY. No SMTP delivery evidence; no local seeding.");
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        ValidateConnection(db.Database.GetConnectionString(), local);
        await db.Database.OpenConnectionAsync();
        await using (var command = db.Database.GetDbConnection().CreateCommand())
        {
            command.CommandText = "SELECT current_database()";
            if ((string?)await command.ExecuteScalarAsync() != (local ? "LogisticsDB" : DatabaseName))
                throw new InvalidOperationException("Connected DB identity does not match acceptance database.");
        }
        if (local || !app.Configuration.GetValue<bool>("Log25Acceptance:SeedData")) return;
        // Seeding is separately opt-in; all writes below occur only on the verified DB.
        await scope.ServiceProvider.GetRequiredService<DevelopmentAdminSeeder>().SeedAsync();
        if (await db.TransportRequests.AnyAsync(r => r.RequestCode == "LOG25-ACCEPTANCE")) return;
        var now = DateTimeOffset.UtcNow;
        var customer = new Customer { CustomerCode = "LOG25-ACCEPTANCE", CustomerName = "LOG25 synthetic acceptance customer",
            Type = CustomerType.Individual, Phone = "0901234567", Email = "log25-test@example.invalid",
            IsActive = true, EmailVerifiedAt = now, CreatedAt = now, UpdatedAt = now };
        db.Customers.Add(customer);
        db.TransportRequests.Add(new TransportRequest { RequestCode = "LOG25-ACCEPTANCE", Customer = customer,
            SourceType = TransportRequestSourceType.Manual, RequestType = TransportRequestType.Normal,
            Status = TransportRequestStatus.Approved, ApprovedAt = now });
        await db.SaveChangesAsync();
        app.Logger.LogWarning("Created synthetic APPROVED request LOG25-ACCEPTANCE. This fixture does not prove Map/review workflows.");
    }

    internal sealed class LocalInbox(string directory) : IEmailSender
    {
        public async Task SendAsync(string recipientEmail, string subject, string htmlBody, CancellationToken ct = default)
        {
            // Ignore recipient for transport. No sockets, SMTP credentials or remote provider.
            var path = Path.Combine(directory, $"{DateTimeOffset.UtcNow:yyyyMMdd_HHmmssfff}_{Guid.NewGuid():N}.html");
            await File.WriteAllTextAsync(path, "<!-- LOCAL TEST CAPTURE; NOT SENT VIA SMTP -->\n" + htmlBody, Encoding.UTF8, ct);
        }
    }

    // Explicit acceptance environment only; no SMTP connection or fake payment adapter.
    internal sealed class LocalContractInbox(string directory, Logistics.Application.Contracts.IContractFileStore store,
        Microsoft.Extensions.Options.IOptions<Logistics.Infrastructure.Email.SmtpOptions> smtp) : Logistics.Application.Contracts.IContractEmailTransport
    {
        public async Task<Logistics.Application.Contracts.ContractTransportResult> SendAsync(
            Logistics.Application.Contracts.ContractEmailPayload payload, string link, CancellationToken ct)
        {
            using var message = await Logistics.Infrastructure.Contracts.ContractMimeMessage.Build(payload, link, smtp.Value, store, ct);
            await message.WriteToAsync(Path.Combine(directory, $"contract_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmssfff}_{Guid.NewGuid():N}.eml"), ct);
            return new("SENT", null); // Local capture success only, never SMTP delivery evidence.
        }
    }
}
