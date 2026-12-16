extern alias DriverWeb;

using DriverAuthApiClient = DriverWeb::Logistics.Driver.Web.Services.DriverAuthApiClient;
using DriverExecutionClient = DriverWeb::Logistics.Driver.Web.Services.DriverExecutionClient;
using DriverWebMarker = DriverWeb::Logistics.Driver.Web.DriverWebMarker;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Contracts;
using Logistics.Contracts.Incidents;
using Logistics.Domain.Entities;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Incidents;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Trips;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Data.Common;
using System.Net.Http.Json;
using System.Net;
using System.Text.RegularExpressions;

namespace Logistics.IntegrationTests.Trips;

public sealed partial class TripExecutionPostgreSqlTests
{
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

public sealed partial class TripExecutionPostgreSqlTests
{
    private sealed class IncidentStorage : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "log35-upload-" + Guid.NewGuid().ToString("N"));
        public IncidentStorage() => Directory.CreateDirectory(Root);
        public ExecutionFileStore Store(IContractEvidenceContentInspector? inspector = null) =>
            new(Options.Create(new ExecutionStorageOptions { RootPath = Root }), inspector ?? new ContractEvidenceInspector());
        public void Dispose()
        {
            var path = Path.GetFullPath(Root);
            if (!path.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
                || !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(path), @"\Alog35-upload-[a-f0-9]{32}\z"))
                throw new InvalidOperationException("Refusing unsafe test-storage cleanup.");
            Directory.Delete(path, true);
        }
    }

    private static byte[] IncidentPng(int variant = 0, int length = 0)
    {
        using var bitmap = new SkiaSharp.SKBitmap(2, 2);
        bitmap.Erase(new SkiaSharp.SKColor((uint)(0xff000000 | variant)));
        using var image = SkiaSharp.SKImage.FromBitmap(bitmap);
        using var png = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        var bytes = png.ToArray();
        // Valid decoded PNG with padding, to exercise actual upload byte limits.
        if (length > bytes.Length) Array.Resize(ref bytes, length);
        return bytes;
    }

    private static async Task<IncidentResponse> UploadReport(ReturnSourceFixture f, ExecutionFileStore store)
    {
        var trip = await f.AssignAsync(f.Day.AddHours(2));
        f.Clock.Now = f.Day.AddHours(2);
        await f.CommandAsync(trip, "start");
        return await new IncidentService(f.Db, f.Clock, store).CreateAsync(f.DriverAccount,
            new(trip, null, "OTHER", "Upload fixture", "UNKNOWN", null, Guid.NewGuid()), default);
    }

    private static LogisticsDbContext UploadDb(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(Connection).AddInterceptors(interceptors).Options);

    [Log31Fact]
    public async Task IncidentSequentialAndConcurrentPhotoRetriesKeepOneAttachmentAndFile()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        using var storage = new IncidentStorage();
        var report = await UploadReport(f, storage.Store());
        var bytes = IncidentPng();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivals = 0;
        async Task<IncidentAttachmentResponse> Upload(bool wait)
        {
            await using var db = UploadDb();
            if (wait)
            {
                if (Interlocked.Increment(ref arrivals) == 2) ready.SetResult();
                await ready.Task;
            }
            return await new IncidentService(db, f.Clock, storage.Store()).UploadAsync(f.DriverAccount, report.Id,
                "image.png", "image/png", bytes, default);
        }
        var results = await Task.WhenAll(Upload(true), Upload(true));
        Assert.Equal(results[0].Id, results[1].Id);
        Assert.Equal(results[0].Id, (await Upload(false)).Id);
        await using var verify = UploadDb();
        var attachment = Assert.Single(await verify.Attachments.ToListAsync());
        Assert.Equal(attachment.StoragePath, Path.GetFileName(Assert.Single(Directory.GetFiles(storage.Root))));
        Assert.Equal(bytes, (await new IncidentService(verify, f.Clock, storage.Store())
            .DownloadAsync(f.Admin, report.Id, attachment.Id, default)).Bytes);
        Assert.Equal(report.RowVersion + 1, await verify.Incidents.Where(i => i.Id == report.Id).Select(i => i.RowVersion).SingleAsync());
        Assert.Equal(1, await verify.AuditLogs.CountAsync(a => a.EntityId == report.Id && a.Action == "INCIDENT_ATTACHMENT_ADDED"));
    }

    [Log31Fact]
    public async Task IncidentPhotoCountLimitDoesNotWriteAnEleventhFile()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        using var storage = new IncidentStorage();
        var report = await UploadReport(f, storage.Store());
        var service = new IncidentService(f.Db, f.Clock, storage.Store());
        for (var i = 0; i < 10; i++)
            await service.UploadAsync(f.DriverAccount, report.Id, "image.png", "image/png", IncidentPng(i), default);
        var paths = Directory.GetFiles(storage.Root).Order().ToArray();
        await Assert.ThrowsAsync<BadRequestException>(() => service.UploadAsync(f.DriverAccount, report.Id,
            "image.png", "image/png", IncidentPng(10), default));
        Assert.Equal(paths, Directory.GetFiles(storage.Root).Order());
        Assert.Equal(10L, await f.Id("SELECT count(*) FROM attachments"));
        // Duplicate retries remain valid even at capacity and never remove the old file.
        await service.UploadAsync(f.DriverAccount, report.Id, "image.png", "image/png", IncidentPng(), default);
        Assert.Equal(paths, Directory.GetFiles(storage.Root).Order());
    }

    [Log31Fact]
    public async Task IncidentPhotoByteLimitDoesNotWriteAnotherFile()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        using var storage = new IncidentStorage();
        var report = await UploadReport(f, storage.Store());
        var service = new IncidentService(f.Db, f.Clock, storage.Store());
        for (var i = 0; i < 2; i++)
            await service.UploadAsync(f.DriverAccount, report.Id, "image.png", "image/png", IncidentPng(i, 5_000_000), default);
        var paths = Directory.GetFiles(storage.Root).Order().ToArray();
        await Assert.ThrowsAsync<BadRequestException>(() => service.UploadAsync(f.DriverAccount, report.Id,
            "image.png", "image/png", IncidentPng(2), default));
        Assert.Equal(paths, Directory.GetFiles(storage.Root).Order());
        Assert.Equal(2L, await f.Id("SELECT count(*) FROM attachments"));
        Assert.Equal(10_000_000L, await f.Id("SELECT sum(file_size_bytes) FROM attachments"));
    }

    private sealed class AfterValidation(Func<Task> action) : IContractEvidenceContentInspector
    {
        public async Task<bool> IsValidAsync(ReadOnlyMemory<byte> bytes, ContractEvidenceFormat format, CancellationToken ct)
        {
            var valid = await new ContractEvidenceInspector().IsValidAsync(bytes, format, ct);
            await action();
            return valid;
        }
    }

    [Log31Fact]
    public async Task IncidentPhotoRechecksClosureAndPermissionBeforeWritingEvenForDuplicates()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        using var storage = new IncidentStorage();
        var report = await UploadReport(f, storage.Store());
        var service = new IncidentService(f.Db, f.Clock, storage.Store());
        var bytes = IncidentPng();
        var file = await service.UploadAsync(f.DriverAccount, report.Id, "image.png", "image/png", bytes, default);
        var paths = Directory.GetFiles(storage.Root);
        await using (var db = UploadDb())
        {
            var racing = new IncidentService(db, f.Clock, storage.Store(new AfterValidation(async () =>
            {
                var current = await service.GetAsync(f.Admin, report.Id, default);
                var accepted = await service.AcceptAsync(f.Admin, report.Id, new(current.RowVersion, null), default);
                await service.ResolveAsync(f.Admin, report.Id, new(accepted.RowVersion, "Resolved"), default);
            })));
            await Assert.ThrowsAsync<ConflictException>(() => racing.UploadAsync(f.DriverAccount, report.Id, "image.png", "image/png", bytes, default));
        }
        await Assert.ThrowsAsync<ConflictException>(() => service.UploadAsync(f.DriverAccount, report.Id,
            "image.png", "image/png", IncidentPng(1), default));
        Assert.Equal(paths, Directory.GetFiles(storage.Root));
        Assert.Equal(1L, await f.Id("SELECT count(*) FROM attachments"));
        Assert.Equal(bytes, (await service.DownloadAsync(f.Admin, report.Id, file.Id, default)).Bytes);
    }

    [Log31Fact]
    public async Task IncidentPhotoRechecksChangedActorBeforeWriting()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        using var storage = new IncidentStorage();
        var report = await UploadReport(f, storage.Store());
        await using var db = UploadDb();
        var service = new IncidentService(db, f.Clock, storage.Store(new AfterValidation(() =>
            f.Sql($"UPDATE accounts SET status='LOCKED' WHERE account_id={f.DriverAccount}"))));
        await Assert.ThrowsAsync<ForbiddenException>(() => service.UploadAsync(f.DriverAccount, report.Id,
            "image.png", "image/png", IncidentPng(), default));
        Assert.Empty(Directory.GetFiles(storage.Root));
        Assert.Equal(0L, await f.Id("SELECT count(*) FROM attachments"));
    }

    private sealed class UploadFailure(string root, bool cancel) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            Assert.Equal(2, Directory.GetFiles(root).Length); // Prior committed image plus this operation's file.
            if (cancel) throw new OperationCanceledException("Synthetic cancellation after file write", ct);
            throw new InvalidOperationException("Synthetic save failure after file write");
        }
    }

    [Log31Fact]
    public async Task IncidentFailedOrCancelledSaveCleansOnlyItsOwnFileAndRollsBackDatabase()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        using var storage = new IncidentStorage();
        var report = await UploadReport(f, storage.Store());
        var service = new IncidentService(f.Db, f.Clock, storage.Store());
        var first = await service.UploadAsync(f.DriverAccount, report.Id, "image.png", "image/png", IncidentPng(), default);
        var paths = Directory.GetFiles(storage.Root);
        var version = (await service.GetAsync(f.Admin, report.Id, default)).RowVersion;
        foreach (var cancel in new[] { false, true })
        {
            await using var db = UploadDb(new UploadFailure(storage.Root, cancel));
            var failing = new IncidentService(db, f.Clock, storage.Store());
            if (cancel) await Assert.ThrowsAsync<OperationCanceledException>(() => failing.UploadAsync(f.DriverAccount, report.Id,
                "image.png", "image/png", IncidentPng(1), default));
            else await Assert.ThrowsAsync<InvalidOperationException>(() => failing.UploadAsync(f.DriverAccount, report.Id,
                "image.png", "image/png", IncidentPng(1), default));
            Assert.Equal(paths, Directory.GetFiles(storage.Root));
            Assert.Equal(1L, await f.Id("SELECT count(*) FROM attachments"));
            Assert.Equal(version, (await service.GetAsync(f.Admin, report.Id, default)).RowVersion);
            Assert.Equal(1L, await f.Id("SELECT count(*) FROM audit_logs WHERE action='INCIDENT_ATTACHMENT_ADDED'"));
        }
        Assert.Equal(first.Id, (await service.UploadAsync(f.DriverAccount, report.Id, "image.png", "image/png", IncidentPng(), default)).Id);
        Assert.Equal(paths, Directory.GetFiles(storage.Root));
        Assert.Equal(IncidentPng(), (await service.DownloadAsync(f.Admin, report.Id, first.Id, default)).Bytes);
    }

    private sealed class LostCommitAcknowledgement : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData data, CancellationToken ct = default)
            => throw new IOException("Synthetic lost commit acknowledgement");
    }

    [Log31Fact]
    public async Task IncidentUnknownCommitOutcomeKeepsCommittedImageAndRetryDoesNotDeleteIt()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        using var storage = new IncidentStorage();
        var report = await UploadReport(f, storage.Store());
        await using (var db = UploadDb(new LostCommitAcknowledgement()))
            await Assert.ThrowsAsync<IOException>(() => new IncidentService(db, f.Clock, storage.Store())
                .UploadAsync(f.DriverAccount, report.Id, "image.png", "image/png", IncidentPng(), default));
        await using var verify = UploadDb();
        var attachment = Assert.Single(await verify.Attachments.ToListAsync());
        var path = Assert.Single(Directory.GetFiles(storage.Root));
        Assert.Equal(attachment.StoragePath, Path.GetFileName(path));
        var service = new IncidentService(verify, f.Clock, storage.Store());
        Assert.Equal(attachment.Id, (await service.UploadAsync(f.DriverAccount, report.Id, "image.png", "image/png", IncidentPng(), default)).Id);
        Assert.Equal(path, Assert.Single(Directory.GetFiles(storage.Root)));
        Assert.Equal(IncidentPng(), (await service.DownloadAsync(f.Admin, report.Id, attachment.Id, default)).Bytes);
        Assert.Equal(1, await verify.Attachments.CountAsync());
        Assert.Equal(1, await verify.AuditLogs.CountAsync(a => a.Action == "INCIDENT_ATTACHMENT_ADDED"));
    }
}
