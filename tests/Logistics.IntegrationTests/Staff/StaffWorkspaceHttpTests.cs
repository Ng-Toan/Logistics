using System.Net;
using System.Net.Http.Json;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Staff;
using Logistics.Contracts.TransportRequests;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.IntegrationTests.Persistence;

namespace Logistics.IntegrationTests.Staff;

public sealed partial class StaffWorkflowHttpTests
{
    [DbUpFact]
    public async Task Profile_validation_rolls_back_create_and_concurrent_commands_keep_one_winner()
    {
        using var data = new DatabaseMigrationTests.OwnedDatabase();
        data.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        using var factory = new Factory(data.ConnectionString);
        await Seed(factory);
        using var admin = factory.CreateClient();
        Bearer(admin, await Login(admin, "admin", "log29-admin"));
        const string temporary = "fixture-profile-password!";
        foreach (var profile in new[]
        {
            new StaffProfileInput(" "),
            new StaffProfileInput("12345"),
            new("Test", "123"),
            new("Test", "901234567"),
            new("Test", "09012345678"),
            new("Test", "1234567890"),
            new("Test", "09012abc67"),
            new("Test", Email: "invalid"),
            new("Test", Email: "abc@def"),
            new("Test", Email: "abc@.com"),
            new("Test", Email: "abc@def."),
            new("Test", Email: "a b@c.com"),
            new("Test", Email: "abc..d@x.com"),
            new("Test", Email: "@x.com"),
            new("Test", Department: new string('x', 151)),
            new("Test", JobTitle: "Chuyên viên\tA")
        })
        {
            using var invalid = await admin.PostAsJsonAsync("/api/staff-accounts", new CreateStaffRequest("invalid-profile", temporary, profile));
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        foreach (var badUsername in new[] { "ab", "bad user", "bad@user", "nhânviên" })
        {
            using var invalid = await admin.PostAsJsonAsync("/api/staff-accounts", new CreateStaffRequest(badUsername, temporary, new("Nguyễn Hợp Lệ")));
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        Assert.Equal(0L, data.Scalar("SELECT count(*) FROM public.accounts WHERE username='invalid-profile' OR username IN ('ab','bad user','bad@user','nhânviên')"));
        var created = await Task.WhenAll(Enumerable.Range(0, 2).Select(i =>
            Send<StaffAccountResponse>(admin, "/api/staff-accounts",
                new CreateStaffRequest($"parallel-profile-{i}", temporary, new(" Test ", Department: "  ")), HttpStatusCode.Created)));
        Assert.Equal(2, created.Select(a => a.StaffCode).Distinct().Count());
        Assert.All(created, a => { Assert.Equal("Test", a.FullName); Assert.Null(a.Department); });
        var account = created[0];
        var edits = await Task.WhenAll(Enumerable.Range(0, 2).Select(i => Put(admin,
            $"/api/staff-accounts/{account.AccountId}", new UpdateStaffProfileRequest(account.ProfileRowVersion, new($"Edited {i}")))));
        try
        {
            Assert.Single(edits, r => r.StatusCode == HttpStatusCode.OK);
            Assert.Single(edits, r => r.StatusCode == HttpStatusCode.Conflict);
        }
        finally { foreach (var response in edits) response.Dispose(); }
        var command = new ResetStaffPasswordRequest(account.RowVersion, Guid.NewGuid());
        var resets = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => admin.PostAsJsonAsync(
            $"/api/staff-accounts/{account.AccountId}/reset-password", command)));
        try
        {
            Assert.Single(resets, r => r.StatusCode == HttpStatusCode.OK);
            Assert.Single(resets, r => r.StatusCode == HttpStatusCode.Conflict);
        }
        finally { foreach (var response in resets) response.Dispose(); }
        Assert.Equal(1L, data.Scalar($"SELECT count(*) FROM public.audit_logs WHERE entity_id={account.AccountId} AND action='STAFF_PASSWORD_RESET'"));
    }

    [DbUpFact]
    public async Task Workspace_dashboard_and_stable_notification_reads_are_private_and_idempotent()
    {
        using var data = new DatabaseMigrationTests.OwnedDatabase();
        data.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        using var factory = new Factory(data.ConnectionString);
        var customer = await Seed(factory);
        using var admin = factory.CreateClient();
        using var a = factory.CreateClient();
        using var b = factory.CreateClient();
        Bearer(admin, await Login(admin, "admin", "log29-admin"));
        await StartStaff(admin, a, "workspace-a");
        await StartStaff(admin, b, "workspace-b");
        var request = await CreateRequest(a, customer, false);
        var route = $"/api/transport-requests/{request.Request.Id}";
        request = await Send<TransportRequestDetailResponse>(a, route + "/submit", new { request.Request.RowVersion });
        await Send<TransportRequestDetailResponse>(admin, route + "/reject", new { request.Request.RowVersion, reason = "Bổ sung thông tin test" });
        var dashboard = (await a.GetFromJsonAsync<StaffDashboardResponse>("/api/staff/workspace/dashboard"))!;
        Assert.Equal(1, dashboard.Returned);
        Assert.Contains(dashboard.ActionItems, i => i.Id == request.Request.Id && i.Reason == "Bổ sung thông tin test");
        var other = (await b.GetFromJsonAsync<StaffDashboardResponse>("/api/staff/workspace/dashboard"))!;
        Assert.Empty(other.ActionItems);
        Assert.Empty(other.Recent);
        var first = (await a.GetFromJsonAsync<StaffNotificationResponse>("/api/staff/workspace/notifications"))!;
        Assert.Equal(1, first.UnreadCount);
        var key = Assert.Single(first.Items).Key;
        var again = (await a.GetFromJsonAsync<StaffNotificationResponse>("/api/staff/workspace/notifications"))!;
        Assert.Equal(key, Assert.Single(again.Items).Key);
        Assert.Equal(1, again.UnreadCount);
        await Expect(b, "/api/staff/workspace/notifications/read", new StaffNotificationReadRequest(key), HttpStatusCode.NotFound);
        var parallelReads = await Task.WhenAll(
            Send<StaffNotificationResponse>(a, "/api/staff/workspace/notifications/read", new StaffNotificationReadRequest(key)),
            Send<StaffNotificationResponse>(a, "/api/staff/workspace/notifications/read", new StaffNotificationReadRequest(key)));
        Assert.All(parallelReads, read => Assert.Equal(0, read.UnreadCount));
        Assert.Equal(0, (await Send<StaffNotificationResponse>(a, "/api/staff/workspace/notifications/read", new StaffNotificationReadRequest(key))).UnreadCount);
        await Send<StaffNotificationResponse>(b, "/api/staff/workspace/notifications/read", new StaffNotificationReadRequest(All: true));
        Assert.Equal(1L, data.Scalar("SELECT count(*) FROM public.staff_notification_reads"));
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/staff/workspace/dashboard")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await a.PostAsJsonAsync("/api/route-pricing/tariffs", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await a.PostAsJsonAsync("/api/route-pricing/handling-tariffs", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await a.GetAsync("/api/route-pricing/vehicles")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await a.GetAsync("/api/route-pricing/tariffs")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await a.GetAsync("/api/route-pricing/handling-tariffs")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await a.GetAsync("/api/quotations?status=REVIEW_Returned")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await a.GetAsync("/api/contracts?status=REVIEW_Returned")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.GetAsync("/api/quotations?status=REVIEW_Invalid")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.GetAsync("/api/contracts?status=REVIEW_Invalid")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await a.GetAsync("/api/incidents")).StatusCode);
        foreach (var endpoint in new[] { "/api/incidents", "/api/incidents/999/updates", "/api/incidents/999/accept", "/api/incidents/999/resolve" })
            Assert.Equal(HttpStatusCode.Forbidden, (await a.PostAsJsonAsync(endpoint, new { })).StatusCode);
        using var upload = new MultipartFormDataContent();
        upload.Add(new ByteArrayContent([1, 2, 3]), "file", "fixture.png");
        Assert.Equal(HttpStatusCode.Forbidden, (await a.PostAsync("/api/incidents/999/attachments", upload)).StatusCode);
    }

    [DbUpFact]
    public async Task Staff_profile_preserves_legacy_accounts_and_reset_revokes_sessions()
    {
        using var data = new DatabaseMigrationTests.OwnedDatabase();
        data.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        using var factory = new Factory(data.ConnectionString);
        await Seed(factory);
        using var admin = factory.CreateClient();
        using var staff = factory.CreateClient();
        Bearer(admin, await Login(admin, "admin", "log29-admin"));
        var created = await CreateStaff(admin, "profile-test");
        var id = created.AccountId;
        Bearer(staff, await Login(staff, "staff", "profile-test", Temporary));
        var activeSession = await ChangeTemporary(staff);
        Bearer(staff, activeSession);
        var old = (await staff.GetFromJsonAsync<StaffProfileResponse>("/api/staff/workspace/profile"))!;
        Assert.Null(old.FullName);
        using var update = await Put(admin, $"/api/staff-accounts/{id}", new UpdateStaffProfileRequest(0,
            new(" Nguyễn Test ", "0901234567", "staff@example.invalid", " CSKH ", " Hồ sơ ")));
        var saved = await Result<StaffAccountResponse>(update, HttpStatusCode.OK);
        Assert.Equal("Nguyễn Test", saved.FullName);
        Assert.Equal("CSKH", saved.Department);
        Assert.Equal($"NV-{id:D6}", saved.StaffCode);
        using var stale = await Put(admin, $"/api/staff-accounts/{id}", new UpdateStaffProfileRequest(0, new("Stale")));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var forbidden = await Put(staff, $"/api/staff-accounts/{id}", new UpdateStaffProfileRequest(saved.ProfileRowVersion, new("Forbidden")));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        var current = (await admin.GetFromJsonAsync<StaffAccountResponse>($"/api/staff-accounts/{id}"))!;
        var input = new ResetStaffPasswordRequest(current.RowVersion, Guid.NewGuid());
        var reset = await Send<StaffAccountUnlockResponse>(admin, $"/api/staff-accounts/{id}/reset-password", input);
        Assert.True(reset.Account.MustChangePassword);
        Assert.Equal(HttpStatusCode.Unauthorized, (await staff.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await staff.GetAsync("/api/staff/workspace/dashboard")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(staff, "/api/auth/refresh",
            new RefreshTokenRequest { RefreshToken = activeSession.RefreshToken! })).StatusCode);
        Assert.Equal(0L, data.Scalar($"SELECT count(*) FROM public.refresh_tokens WHERE account_id={id} AND revoked_at IS NULL"));
        await Expect(admin, $"/api/staff-accounts/{id}/reset-password", input, HttpStatusCode.Conflict);
        var tempLogin = await Login(staff, "staff", current.Username, reset.TemporaryPassword);
        Assert.True(tempLogin.MustChangePassword);
        Assert.Null(tempLogin.RefreshToken);
        Bearer(staff, tempLogin);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync("/api/staff/workspace/profile")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync("/api/staff/workspace/dashboard")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync("/api/incidents")).StatusCode);
        Bearer(staff, await Send<LoginResponse>(staff, "/api/auth/change-temporary-password",
            new ChangePasswordRequest { CurrentPassword = reset.TemporaryPassword, NewPassword = Password, ConfirmNewPassword = Password }));
        var refreshedProfile = (await staff.GetFromJsonAsync<StaffProfileResponse>("/api/staff/workspace/profile"))!;
        Assert.Equal("Nguyễn Test", refreshedProfile.FullName);
        Assert.Equal($"NV-{id:D6}", refreshedProfile.StaffCode);
        Assert.Equal(1L, data.Scalar($"SELECT count(*) FROM public.audit_logs WHERE entity_id={id} AND action='STAFF_PASSWORD_RESET'"));
        var leakedCount = data.Scalar($"SELECT count(*) FROM public.audit_logs WHERE entity_id={id} AND (COALESCE(reason,'') LIKE '%{reset.TemporaryPassword}%' OR COALESCE(description,'') LIKE '%{reset.TemporaryPassword}%')");
        Assert.Equal(0L, leakedCount);
    }
}
