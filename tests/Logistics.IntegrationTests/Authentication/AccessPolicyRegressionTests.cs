using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.IdentityModel.Tokens.Jwt;
using Logistics.Application.Authentication;
using Logistics.Application.Authentication.Abstractions;
using Logistics.Domain.Enums;
using Logistics.Domain.Entities;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Logistics.Contracts.Authentication;

namespace Logistics.IntegrationTests.Authentication;

public sealed class AccessPolicyRegressionTests
{
    [Fact]
    public async Task DriverProfile_UsesAuthenticatedAccount_AndReturnsReadOnlyFields()
    {
        using var factory = new GeoApiTests.GeoFactory();
        using var client = factory.CreateClient();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            db.Drivers.Add(new Driver
            {
                AccountId = factory.Driver.Id,
                DriverCode = "DRV000002",
                FullName = "Tài xế kiểm thử",
                Phone = "0901234567",
                Email = "driver@example.invalid",
                LicenseNumber = "TEST-LICENSE",
                LicenseExpiresAt = new DateOnly(2030, 1, 1),
                EmploymentStatus = DriverEmploymentStatus.Active,
                Readiness = DriverReadinessStatus.NotReady
            });
            await db.SaveChangesAsync();
        }

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(factory.Driver));
        using var response = await client.GetAsync("/api/driver/me/profile");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var profile = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal("DRV000002", profile.GetProperty("driverCode").GetString());
        Assert.Equal("Tài xế kiểm thử", profile.GetProperty("fullName").GetString());
        Assert.Equal("NOT_READY", profile.GetProperty("readiness").GetString());
        Assert.False(profile.TryGetProperty("accountId", out _));
        Assert.False(profile.TryGetProperty("passwordHash", out _));
    }

    public static IEnumerable<object[]> RestrictedEndpoints()
    {
        var endpoints = new (string Method, string Path, bool DriverOnly)[]
        {
            ("GET", "/api/drivers", false), ("GET", "/api/drivers/vehicle-types", false),
            ("GET", "/api/work-schedules/week?date=2099-01-01", false),
            ("POST", "/api/work-schedules", false),
            ("POST", "/api/work-schedules/1/entries", false),
            ("PUT", "/api/work-schedules/1/entries/1", false),
            ("DELETE", "/api/work-schedules/1/entries/1", false),
            ("POST", "/api/work-schedules/1/publish", false),
            ("POST", "/api/work-schedules/day-offs", false),
            ("GET", "/api/driver/me/work-schedules/week?date=2099-01-01", true),
            ("POST", "/api/drivers", false), ("PUT", "/api/drivers/1", false),
            ("POST", "/api/drivers/1/lock", false), ("POST", "/api/drivers/1/unlock", false),
            ("PUT", "/api/drivers/1/readiness", false), ("PUT", "/api/driver/me/readiness", true),
            ("GET", "/api/driver/me/profile", true),
            ("GET", "/api/customers", false), ("POST", "/api/customers", false),
            ("PUT", "/api/customers/1", false), ("DELETE", "/api/customers/1?rowVersion=0", false),
            ("POST", "/api/customers/1/verification-email", false),
            ("GET", "/api/transport-requests", false), ("GET", "/api/transport-requests/1", false),
            ("POST", "/api/transport-requests", false), ("PUT", "/api/transport-requests/1", false),
            ("POST", "/api/transport-requests/1/submit", false), ("POST", "/api/transport-requests/location-confirmations", false),
            ("POST", "/api/assignment-offers", false), ("POST", "/api/assignment-offers/1/accept", true)
        };
        foreach (var endpoint in endpoints)
            foreach (var caller in new[] { "anonymous", "wrong-role", "password-change" })
                yield return [endpoint.Method, endpoint.Path, endpoint.DriverOnly, caller];
    }

    [Theory]
    [MemberData(nameof(RestrictedEndpoints))]
    public async Task RestrictedEndpointRejectsBeforeBusinessOperation(string method, string path, bool driverOnly, string caller)
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = factory.CreateClient();
        if (caller != "anonymous")
        {
            var account = caller == "password-change"
                ? driverOnly ? factory.TemporaryDriver : factory.Admin
                : driverOnly ? factory.Admin : factory.Driver;
            if (caller == "password-change")
            {
                using var scope = factory.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
                var restrictedAccount = await db.Accounts.SingleAsync(a => a.Id == account.Id);
                restrictedAccount.MustChangePassword = true;
                restrictedAccount.TemporaryPasswordExpiresAt = DateTimeOffset.UtcNow.AddHours(1);
                restrictedAccount.PasswordHash = scope.ServiceProvider.GetRequiredService<IPasswordHasher>().HashPassword(restrictedAccount, "Test-only-password-123!");
                await db.SaveChangesAsync();
                account = restrictedAccount;
            }
            var token = factory.Token(account, passwordChangeOnly: caller == "password-change");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (caller == "password-change")
            {
                Assert.Equal(driverOnly ? AccountRole.Driver : AccountRole.Admin, account.Role);
                // Same token passes the real PasswordChangeOnly policy. A valid body
                // reaches the business rule requiring a different new password.
                using var allowed = await client.PostAsJsonAsync("/api/auth/change-temporary-password", new
                { CurrentPassword = "Test-only-password-123!", NewPassword = "Test-only-password-123!", ConfirmNewPassword = "Test-only-password-123!" });
                Assert.Equal(HttpStatusCode.BadRequest, allowed.StatusCode);
                var problem = await allowed.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
                Assert.Equal("Mật khẩu mới phải khác mật khẩu hiện tại.", problem.GetProperty("detail").GetString());
            }
        }
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method is "POST" or "PUT") request.Content = JsonContent.Create(new { });
        using var response = await client.SendAsync(request);
        Assert.Equal(caller == "anonymous" ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/drivers")]
    [InlineData("/api/customers")]
    [InlineData("/api/transport-requests")]
    public async Task ValidAdminCanReadListThroughActualPolicyAndService(string path)
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(factory.Admin));
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        if (path == "/api/transport-requests") Assert.Empty(json.GetProperty("items").EnumerateArray());
        else Assert.Empty(json.EnumerateArray());
    }

    [Fact]
    public async Task SubOnlyDriverTokenCanReachOfferValidation()
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = factory.CreateClient();
        // Program accepts JWT sub as account identity, as do the hub and DriverSelfController.
        var original = factory.Token(factory.Driver);
        var token = GeoApiTests.RewriteToken(original, claims => claims.Where(c => c.Type != ClaimTypes.NameIdentifier));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var claims = new JwtSecurityTokenHandler().ReadJwtToken(token).Claims.ToArray();
        Assert.DoesNotContain(claims, c => c.Type == ClaimTypes.NameIdentifier);
        Assert.Contains(claims, c => c.Type == JwtRegisteredClaimNames.Sub && c.Value == factory.Driver.Id.ToString());
        Assert.Contains(claims, c => c.Type == AccountCredentialStamp.ClaimType);
        var preserved = new JwtSecurityTokenHandler().ReadJwtToken(original).Claims.Where(c =>
            c.Type != ClaimTypes.NameIdentifier && c.Type is not ("iss" or "aud" or "nbf" or "exp"));
        Assert.True(preserved.Select(c => (c.Type, c.Value)).OrderBy(c => c.Type).ThenBy(c => c.Value)
            .SequenceEqual(claims.Where(c => c.Type is not ("iss" or "aud" or "nbf" or "exp"))
                .Select(c => (c.Type, c.Value)).OrderBy(c => c.Type).ThenBy(c => c.Value)));
        using var identity = await client.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.OK, identity.StatusCode);
        using var response = await client.PostAsync("/api/assignment-offers/0/accept", null);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("normal", HttpStatusCode.BadRequest)]
    [InlineData("missing", HttpStatusCode.Unauthorized)]
    [InlineData("invalid", HttpStatusCode.Unauthorized)]
    public async Task OfferIdentityIsValidatedThroughJwtPipeline(string identity, HttpStatusCode expected)
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = factory.CreateClient();
        var token = factory.Token(factory.Driver);
        if (identity == "missing") token = GeoApiTests.RewriteToken(token, claims => claims.Where(c =>
            c.Type != ClaimTypes.NameIdentifier && c.Type != JwtRegisteredClaimNames.Sub));
        if (identity == "invalid") token = GeoApiTests.RewriteToken(token, claims => claims.Select(c =>
            c.Type == ClaimTypes.NameIdentifier || c.Type == JwtRegisteredClaimNames.Sub ? new Claim(c.Type, "invalid-id") : c));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.PostAsync("/api/assignment-offers/0/accept", null);
        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task OldPasswordChangeTokenIsRejectedAfterSuccessfulApiPasswordChange()
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = factory.CreateClient();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            var account = await db.Accounts.SingleAsync(a => a.Id == factory.TemporaryDriver.Id);
            account.PasswordHash = scope.ServiceProvider.GetRequiredService<IPasswordHasher>().HashPassword(account, "Test-only-password-123!");
            await db.SaveChangesAsync();
        }
        using var login = await client.PostAsJsonAsync("/api/auth/driver/login", new LoginRequest
        { Username = factory.TemporaryDriver.Username, Password = "Test-only-password-123!" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var restricted = (await login.Content.ReadFromJsonAsync<LoginResponse>())!;
        Assert.True(restricted.MustChangePassword); Assert.Null(restricted.RefreshToken);
        client.DefaultRequestHeaders.Authorization = new("Bearer", restricted.AccessToken);
        using var changedResponse = await client.PostAsJsonAsync("/api/auth/change-temporary-password", new ChangePasswordRequest
        { CurrentPassword = "Test-only-password-123!", NewPassword = "Changed-test-password-456!", ConfirmNewPassword = "Changed-test-password-456!" });
        Assert.Equal(HttpStatusCode.OK, changedResponse.StatusCode);
        var changed = (await changedResponse.Content.ReadFromJsonAsync<LoginResponse>())!;
        Assert.False(changed.MustChangePassword); Assert.NotNull(changed.RefreshToken);
        // A complete valid second request must be rejected by JWT validation, before
        // password validation. The old token is unexpired but its credential stamp changed.
        Assert.True(new JwtSecurityTokenHandler().ReadJwtToken(restricted.AccessToken).ValidTo > DateTime.UtcNow);
        using var stale = await client.PostAsJsonAsync("/api/auth/change-temporary-password", new ChangePasswordRequest
        { CurrentPassword = "Changed-test-password-456!", NewPassword = "Second-test-password-789!", ConfirmNewPassword = "Second-test-password-789!" });
        Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", changed.AccessToken);
        using var current = await client.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
    }
}
