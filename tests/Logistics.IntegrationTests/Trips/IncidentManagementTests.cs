extern alias DriverWeb;

using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Incidents;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Incidents;
using Logistics.Infrastructure.Trips;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Logistics.Infrastructure.Persistence.Migrations;
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using DriverWebMarker = DriverWeb::Logistics.Driver.Web.DriverWebMarker;
using DriverAuthApiClient = DriverWeb::Logistics.Driver.Web.Services.DriverAuthApiClient;
using DriverExecutionClient = DriverWeb::Logistics.Driver.Web.Services.DriverExecutionClient;

namespace Logistics.IntegrationTests.Trips;

public sealed partial class TripExecutionPostgreSqlTests
{
    internal static async Task WithIncidentForWpfAsync(Func<TripExecutionApiFactory, long, HttpClient, IncidentResponse, Task> action)
    {
        await using var fixture = await ReturnSourceFixture.CreateAsync();
        var trip = await fixture.AssignAsync(fixture.Day.AddHours(2));
        fixture.Clock.Now = fixture.Day.AddHours(2);
        await fixture.CommandAsync(trip, "start");
        await WithDriverReportAsync(fixture, trip, async (backend, _, driver, report) =>
        {
            await action(backend, fixture.Admin, driver, report);
            return true;
        });
    }

    [Log31Fact]
    public async Task IncidentReportCanBeCreatedAcceptedUpdatedAndResolvedWithVersionChecks()
    {
        await using var fixture = await ReturnSourceFixture.CreateAsync();
        var trip = await fixture.AssignAsync(fixture.Day.AddHours(2));
        fixture.Clock.Now = fixture.Day.AddHours(2);
        var progress = await fixture.CommandAsync(trip, "start");
        var service = new IncidentService(fixture.Db, fixture.Clock,
            new ExecutionFileStore(Options.Create(new ExecutionStorageOptions()), new ContractEvidenceInspector()));
        var request = new IncidentCreateRequest(trip, progress.Stops[0].Id, "STOP_ISSUE", "Kho chưa chuẩn bị hàng",
            "UNKNOWN", null, Guid.NewGuid());

        var created = await service.CreateAsync(fixture.DriverAccount, request, default);
        Assert.Equal("Open", created.Status);
        Assert.Equal("STOP_ISSUE", created.Type);
        Assert.Equal(fixture.Driver, created.DriverId);
        var replay = await service.CreateAsync(fixture.DriverAccount, request, default);
        Assert.Equal(created.Id, replay.Id);
        await Assert.ThrowsAsync<ConflictException>(() => service.CreateAsync(fixture.Admin,
            request with { RequestId = Guid.NewGuid() }, default));

        var accepted = await service.AcceptAsync(fixture.Admin, created.Id, new(created.RowVersion, null), default);
        Assert.Equal("InProgress", accepted.Status);
        var updateRequest = new IncidentUpdateRequest(accepted.RowVersion, "Kho sẽ chuẩn bị lại", Guid.NewGuid());
        var updated = await service.AddUpdateAsync(fixture.DriverAccount, created.Id, updateRequest, default);
        Assert.Single(updated.Updates);
        await Assert.ThrowsAsync<ConflictException>(() => service.ResolveAsync(fixture.Admin, created.Id,
            new(accepted.RowVersion, "Đã xử lý"), default));
        var resolved = await service.ResolveAsync(fixture.Admin, created.Id, new(updated.RowVersion, "Đã nhận hàng"), default);
        Assert.Equal("Resolved", resolved.Status);
        Assert.Equal("Đã nhận hàng", (await service.GetAsync(fixture.DriverAccount, created.Id, default)).Resolution);
        await Assert.ThrowsAsync<ConflictException>(() => service.AddUpdateAsync(fixture.DriverAccount, created.Id,
            new(resolved.RowVersion, "Thông tin mới", Guid.NewGuid()), default));
    }

    [Log31Fact]
    public async Task AdminCanCreateForCurrentDriverAndOtherDriverCannotReadIt()
    {
        await using var fixture = await ReturnSourceFixture.CreateAsync();
        var trip = await fixture.AssignAsync(fixture.Day.AddHours(2));
        fixture.Clock.Now = fixture.Day.AddHours(2);
        await fixture.CommandAsync(trip, "start");
        var service = new IncidentService(fixture.Db, fixture.Clock,
            new ExecutionFileStore(Options.Create(new ExecutionStorageOptions()), new ContractEvidenceInspector()));
        var report = await service.CreateAsync(fixture.Admin,
            new IncidentCreateRequest(trip, null, "VEHICLE_BREAKDOWN", "Xe hỏng", "CANNOT_CONTINUE", null, Guid.NewGuid()), default);
        Assert.Equal(fixture.Admin, report.CreatedByAccountId);
        Assert.Equal(report.Id, (await service.GetAsync(fixture.DriverAccount, report.Id, default)).Id);
        var account = await fixture.Id("INSERT INTO accounts(username,password_hash,role,status,must_change_password) VALUES ('incident-other',repeat('x',60),'DRIVER','ACTIVE',false) RETURNING account_id");
        await fixture.Sql($"INSERT INTO drivers(account_id,driver_code,full_name,phone,license_number,license_expires_at) VALUES ({account},'incident-other','Other Driver','0901234578','incident-other','2031-01-01')");
        await Assert.ThrowsAsync<ForbiddenException>(() => service.GetAsync(account, report.Id, default));
        await fixture.Sql($"UPDATE accounts SET status='LOCKED' WHERE account_id={fixture.DriverAccount}");
        await Assert.ThrowsAsync<ForbiddenException>(() => service.GetAsync(fixture.DriverAccount, report.Id, default));
    }

    [Log31Fact]
    public async Task ConcurrentRetriesKeepOneReportAndSeparateIncidentsRequireConfirmation()
    {
        await using var fixture = await ReturnSourceFixture.CreateAsync();
        var trip = await fixture.AssignAsync(fixture.Day.AddHours(2));
        fixture.Clock.Now = fixture.Day.AddHours(2);
        await fixture.CommandAsync(trip, "start");
        var input = new IncidentCreateRequest(trip, null, "TRAFFIC", "Đường đang tắc", "CAN_CONTINUE", null, Guid.NewGuid());
        async Task<IncidentResponse> CreateAsync()
        {
            await using var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>()
                .UseNpgsql(Logistics.IntegrationTests.Support.Log31PostgreSql.ConnectionString).Options);
            var service = new IncidentService(db, fixture.Clock,
                new ExecutionFileStore(Options.Create(new ExecutionStorageOptions()), new ContractEvidenceInspector()));
            return await service.CreateAsync(fixture.DriverAccount, input, default);
        }

        var results = await Task.WhenAll(CreateAsync(), CreateAsync());
        Assert.Equal(results[0].Id, results[1].Id);
        Assert.Equal(1L, await fixture.Id($"SELECT count(*) FROM incidents WHERE trip_id={trip}"));
        var service = new IncidentService(fixture.Db, fixture.Clock,
            new ExecutionFileStore(Options.Create(new ExecutionStorageOptions()), new ContractEvidenceInspector()));
        await Assert.ThrowsAsync<ConflictException>(() => service.CreateAsync(fixture.Admin,
            input with { RequestId = Guid.NewGuid() }, default));
        var other = await service.CreateAsync(fixture.Admin, input with { RequestId = Guid.NewGuid(), ConfirmAdditional = true }, default);
        Assert.NotEqual(results[0].Id, other.Id);
    }

    [Log31Fact]
    public async Task IncidentMigrationPreservesLegacyDeliveryFailedRecords()
    {
        await using var fixture = await ReturnSourceFixture.CreateAsync(beforeLog35: true);
        var trip = await fixture.AssignAsync(fixture.Day.AddHours(2));
        fixture.Clock.Now = fixture.Day.AddHours(2);
        await fixture.CommandAsync(trip, "start");
        var id = await fixture.Id($"INSERT INTO incidents(trip_id,reported_by_account_id,incident_type,severity,status,description) VALUES ({trip},{fixture.DriverAccount},'DELIVERY_FAILED','MEDIUM','OPEN','Old delivery failure') RETURNING incident_id");
        await fixture.ApplyAsync(new MigrationCatalog().Scripts.Single(script => script.Name.Contains("LOG_35_incident_reporting")));
        var service = new IncidentService(fixture.Db, fixture.Clock,
            new ExecutionFileStore(Options.Create(new ExecutionStorageOptions()), new ContractEvidenceInspector()));
        var old = await service.GetAsync(fixture.DriverAccount, id, default);
        Assert.Equal("DELIVERY_FAILED", old.Type);
        Assert.Equal("Old delivery failure", old.Description);
        Assert.Null(old.DriverId);
        var report = await service.CreateAsync(fixture.Admin,
            new IncidentCreateRequest(trip, null, "OTHER", "New report", "UNKNOWN", null, Guid.NewGuid(), true), default);
        Assert.Equal("OTHER", report.Type);
    }

    [Log31Fact]
    public async Task IncidentHttpFlowChecksRolesAndShowsResolutionToDriver()
    {
        await using var fixture = await ReturnSourceFixture.CreateAsync();
        var trip = await fixture.AssignAsync(fixture.Day.AddHours(2));
        fixture.Clock.Now = fixture.Day.AddHours(2);
        await fixture.CommandAsync(trip, "start");
        using var factory = new TripExecutionApiFactory();
        using var driver = factory.CreateClient();
        using var admin = factory.CreateClient();
        using var anonymous = factory.CreateClient();
        driver.DefaultRequestHeaders.Authorization = new("Bearer", await factory.TokenAsync(fixture.DriverAccount));
        admin.DefaultRequestHeaders.Authorization = new("Bearer", await factory.TokenAsync(fixture.Admin));
        var input = new IncidentCreateRequest(trip, null, "TRAFFIC", "Chậm do kẹt xe", "CAN_CONTINUE", null, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/incidents")).StatusCode);
        var createdResponse = await driver.PostAsJsonAsync("/api/incidents", input);
        Assert.Equal(HttpStatusCode.OK, createdResponse.StatusCode);
        var report = (await createdResponse.Content.ReadFromJsonAsync<IncidentResponse>())!;
        Assert.Equal(HttpStatusCode.Forbidden, (await driver.PostAsJsonAsync($"/api/incidents/{report.Id}/accept", new IncidentTransitionRequest(report.RowVersion, null))).StatusCode);
        var acceptedResponse = await admin.PostAsJsonAsync($"/api/incidents/{report.Id}/accept", new IncidentTransitionRequest(report.RowVersion, null));
        Assert.Equal(HttpStatusCode.OK, acceptedResponse.StatusCode);
        var accepted = (await acceptedResponse.Content.ReadFromJsonAsync<IncidentResponse>())!;
        var resolvedResponse = await admin.PostAsJsonAsync($"/api/incidents/{report.Id}/resolve", new IncidentTransitionRequest(accepted.RowVersion, "Đường đã thông"));
        Assert.Equal(HttpStatusCode.OK, resolvedResponse.StatusCode);
        var visible = await driver.GetFromJsonAsync<IncidentResponse>($"/api/incidents/{report.Id}");
        Assert.Equal("Đường đã thông", visible!.Resolution);
    }

    [Log31Fact]
    public async Task ConcurrentSupplementAndClosureCannotHideAnUpdate()
    {
        await using var fixture = await ReturnSourceFixture.CreateAsync();
        var trip = await fixture.AssignAsync(fixture.Day.AddHours(2));
        fixture.Clock.Now = fixture.Day.AddHours(2);
        await fixture.CommandAsync(trip, "start");
        var service = new IncidentService(fixture.Db, fixture.Clock,
            new ExecutionFileStore(Options.Create(new ExecutionStorageOptions()), new ContractEvidenceInspector()));
        var report = await service.CreateAsync(fixture.DriverAccount,
            new IncidentCreateRequest(trip, null, "TRAFFIC", "Kẹt xe", "CAN_CONTINUE", null, Guid.NewGuid()), default);
        var accepted = await service.AcceptAsync(fixture.Admin, report.Id, new(report.RowVersion, null), default);

        async Task<(bool Success, string Operation)> TryAsync(bool closing)
        {
            await using var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>()
                .UseNpgsql(Logistics.IntegrationTests.Support.Log31PostgreSql.ConnectionString).Options);
            var concurrent = new IncidentService(db, fixture.Clock,
                new ExecutionFileStore(Options.Create(new ExecutionStorageOptions()), new ContractEvidenceInspector()));
            try
            {
                if (closing) await concurrent.ResolveAsync(fixture.Admin, report.Id, new(accepted.RowVersion, "Đã xử lý"), default);
                else await concurrent.AddUpdateAsync(fixture.DriverAccount, report.Id, new(accepted.RowVersion, "Thông tin mới", Guid.NewGuid()), default);
                return (true, closing ? "close" : "update");
            }
            catch (ConflictException) { return (false, closing ? "close" : "update"); }
        }

        var results = await Task.WhenAll(TryAsync(true), TryAsync(false));
        Assert.Single(results, result => result.Success);
        var final = await service.GetAsync(fixture.Admin, report.Id, default);
        if (results.Single(result => result.Success).Operation == "update")
        {
            Assert.Equal("InProgress", final.Status);
            Assert.Single(final.Updates);
        }
        else
        {
            Assert.Equal("Resolved", final.Status);
            Assert.Empty(final.Updates);
        }
    }

    [Log31Fact]
    public async Task AllIncidentTypesValidateTheirSpecificRequiredFields()
    {
        await using var fixture = await ReturnSourceFixture.CreateAsync();
        var trip = await fixture.AssignAsync(fixture.Day.AddHours(2));
        fixture.Clock.Now = fixture.Day.AddHours(2);
        var progress = await fixture.CommandAsync(trip, "start");
        var service = new IncidentService(fixture.Db, fixture.Clock,
            new ExecutionFileStore(Options.Create(new ExecutionStorageOptions()), new ContractEvidenceInspector()));
        var basic = new IncidentCreateRequest(trip, null, "OTHER", "Báo cáo", "UNKNOWN", null, Guid.NewGuid(), true);
        await Assert.ThrowsAsync<BadRequestException>(() => service.CreateAsync(fixture.DriverAccount, basic with { Description = "  " }, default));
        await Assert.ThrowsAsync<BadRequestException>(() => service.CreateAsync(fixture.DriverAccount, basic with { Type = "STOP_ISSUE" }, default));
        await Assert.ThrowsAsync<BadRequestException>(() => service.CreateAsync(fixture.DriverAccount, basic with { Type = "ACCIDENT" }, default));
        await Assert.ThrowsAsync<BadRequestException>(() => service.CreateAsync(fixture.DriverAccount, basic with { Latitude = 10, Longitude = null }, default));
        await Assert.ThrowsAsync<BadRequestException>(() => service.CreateAsync(fixture.DriverAccount, basic with { TripStopId = -1 }, default));
        foreach (var type in new[] { "TRAFFIC", "VEHICLE_BREAKDOWN", "ACCIDENT", "STOP_ISSUE", "OTHER" })
        {
            var report = await service.CreateAsync(fixture.DriverAccount, basic with { Type = type,
                TripStopId = type == "STOP_ISSUE" ? progress.Stops[0].Id : null,
                Injuries = type == "ACCIDENT" ? "UNKNOWN" : null, RequestId = Guid.NewGuid() }, default);
            Assert.Equal(type, report.Type);
        }
        var positioned = basic with { RequestId = Guid.NewGuid(), Latitude = 10.12345678m, Longitude = 106.12345678m,
            LocationRecordedAt = fixture.Clock.Now.AddTicks(7) };
        var saved = await service.CreateAsync(fixture.DriverAccount, positioned, default);
        Assert.Equal(saved.Id, (await service.CreateAsync(fixture.DriverAccount, positioned, default)).Id);
    }

    [Log31Fact]
    public async Task IncidentPhotoValidationAndAccessFollowTheIncident()
    {
        await using var fixture = await ReturnSourceFixture.CreateAsync();
        var trip = await fixture.AssignAsync(fixture.Day.AddHours(2));
        fixture.Clock.Now = fixture.Day.AddHours(2);
        await fixture.CommandAsync(trip, "start");
        var storage = Path.Combine(Path.GetTempPath(), "log35-incident-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(storage);
        try
        {
            var service = new IncidentService(fixture.Db, fixture.Clock,
                new ExecutionFileStore(Options.Create(new ExecutionStorageOptions { RootPath = storage }), new ContractEvidenceInspector()));
            var report = await service.CreateAsync(fixture.DriverAccount,
                new IncidentCreateRequest(trip, null, "OTHER", "Thiếu chứng từ", "UNKNOWN", null, Guid.NewGuid()), default);
            await Assert.ThrowsAsync<BadRequestException>(() => service.UploadAsync(fixture.DriverAccount, report.Id,
                "image.jpg", "image/jpeg", [1, 2, 3], default));
            var bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
            var file = await service.UploadAsync(fixture.DriverAccount, report.Id, "image.png", "image/png", bytes, default);
            var duplicate = await service.UploadAsync(fixture.DriverAccount, report.Id, "image.png", "image/png", bytes, default);
            Assert.Equal(file.Id, duplicate.Id);
            var download = await service.DownloadAsync(fixture.Admin, report.Id, file.Id, default);
            Assert.Equal(bytes, download.Bytes);
            var latest = await service.GetAsync(fixture.Admin, report.Id, default);
            Assert.Single(latest.Attachments);
            Assert.True(latest.RowVersion > report.RowVersion);
        }
        finally
        {
            if (Path.GetFullPath(storage).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(storage).StartsWith("log35-incident-test-", StringComparison.Ordinal))
                Directory.Delete(storage, recursive: true);
        }
    }

    [Log31Fact]
    public async Task DriverWebProxyToApiAndAdminResolutionWorksWithRealPostgreSql()
    {
        await using var fixture = await ReturnSourceFixture.CreateAsync();
        var trip = await fixture.AssignAsync(fixture.Day.AddHours(2));
        fixture.Clock.Now = fixture.Day.AddHours(2);
        await fixture.CommandAsync(trip, "start");
        await WithDriverReportAsync(fixture, trip, async (backend, backendClient, driver, report) =>
        {
            backendClient.DefaultRequestHeaders.Authorization = new("Bearer", await backend.TokenAsync(fixture.Admin));
            var accept = await backendClient.PostAsJsonAsync($"/api/incidents/{report.Id}/accept", new IncidentTransitionRequest(report.RowVersion, null));
            Assert.Equal(HttpStatusCode.OK, accept.StatusCode);
            var accepted = (await accept.Content.ReadFromJsonAsync<IncidentResponse>())!;
            var resolve = await backendClient.PostAsJsonAsync($"/api/incidents/{report.Id}/resolve", new IncidentTransitionRequest(accepted.RowVersion, "Đường đã thông"));
            Assert.Equal(HttpStatusCode.OK, resolve.StatusCode);
            var reports = await driver.GetFromJsonAsync<List<IncidentResponse>>("/driver-data/incidents");
            Assert.Equal("Đường đã thông", Assert.Single(reports!).Resolution);
            return true;
        });
    }

    private static async Task<T> WithDriverReportAsync<T>(ReturnSourceFixture fixture, long trip,
        Func<TripExecutionApiFactory, HttpClient, HttpClient, IncidentResponse, Task<T>> action)
    {
        var account = await fixture.Db.Accounts.SingleAsync(item => item.Id == fixture.DriverAccount);
        const string testPassword = "Log35-Only-Test-Password-123!";
        account.PasswordHash = new PasswordHasher<Logistics.Domain.Entities.Account>().HashPassword(account, testPassword);
        await fixture.Db.SaveChangesAsync();
        using var backend = new TripExecutionApiFactory();
        using var backendClient = backend.CreateClient();
        using var driverWeb = new WebApplicationFactory<DriverWebMarker>().WithWebHostBuilder(builder =>
            builder.UseEnvironment("Testing").UseStaticWebAssets().UseSetting("ReloadStaticAssetsAtRuntime", "false")
                .ConfigureAppConfiguration((_, config) =>
                {
                    config.Sources.Clear();
                    config.AddInMemoryCollection(new Dictionary<string, string?> { ["Api:BaseUrl"] = "https://localhost:7202/" });
                })
                .ConfigureTestServices(services =>
                {
                    services.RemoveAll<DriverAuthApiClient>();
                    services.AddTransient(_ => new DriverAuthApiClient(new HttpClient(backend.Server.CreateHandler()) { BaseAddress = new Uri("https://localhost:7202/") }));
                    services.RemoveAll<DriverExecutionClient>();
                    services.AddTransient(_ => new DriverExecutionClient(new HttpClient(backend.Server.CreateHandler()) { BaseAddress = new Uri("https://localhost:7202/") }));
                }));
        using var driver = driverWeb.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        var loginPage = await driver.GetStringAsync("/account/login");
        var loginToken = Regex.Match(loginPage, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(loginToken);
        using var login = await driver.PostAsync("/account/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Username"] = account.Username, ["Password"] = testPassword, ["__RequestVerificationToken"] = loginToken
        }));
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        var overview = await driver.GetStringAsync("/Home/Overview");
        var token = Regex.Match(overview, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/driver-data/incidents")
        {
            Content = JsonContent.Create(new IncidentCreateRequest(trip, null, "TRAFFIC", "Kẹt xe", "CAN_CONTINUE", null, Guid.NewGuid()))
        };
        request.Headers.Add("RequestVerificationToken", token);
        using var created = await driver.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var report = (await created.Content.ReadFromJsonAsync<IncidentResponse>())!;
        return await action(backend, backendClient, driver, report);
    }
}
