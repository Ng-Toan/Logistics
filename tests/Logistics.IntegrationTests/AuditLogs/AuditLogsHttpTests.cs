using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Contracts.AuditLogs;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.AuditLogs;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Dashboard;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.IntegrationTests.AuditLogs;

public sealed class AuditLogsHttpTests
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    [Theory]
    [InlineData("anonymous", 401)]
    [InlineData("driver", 403)]
    [InlineData("staff", 403)]
    [InlineData("password-change", 403)]
    public async Task EndpointsRequireAdminAccessSession(string role, int expected)
    {
        using var factory = DashboardReadServiceTests.Factory();
        using var client = factory.CreateClient();

        if (role == "driver")
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(factory.Driver));
        }
        else if (role == "password-change")
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(factory.TemporaryDriver, true));
        }
        else if (role == "staff")
        {
            var staff = new Account
            {
                Id = 20,
                Username = "staff-audit-fixture",
                Role = AccountRole.Staff,
                MustChangePassword = false,
                PasswordHash = "fixture-only"
            };
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            db.Accounts.Add(staff);
            await db.SaveChangesAsync();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(staff));
        }

        using var listResponse = await client.GetAsync("/api/audit-logs");
        Assert.Equal(expected, (int)listResponse.StatusCode);

        using var detailResponse = await client.GetAsync("/api/audit-logs/1");
        Assert.Equal(expected, (int)detailResponse.StatusCode);
    }

    [Fact]
    public async Task AdminReadsAllActorTypesWithNoStoreHeadersAndDeterministicSort()
    {
        using var factory = DashboardReadServiceTests.Factory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(factory.Admin));

        var sameTimestamp = DateTimeOffset.UtcNow.AddHours(-2);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            var staff = new Account
            {
                Id = 25,
                Username = "staff.user",
                Role = AccountRole.Staff,
                MustChangePassword = false,
                PasswordHash = "fixture-only"
            };
            db.Accounts.Add(staff);

            db.AuditLogs.AddRange(
                new AuditLog
                {
                    Id = 101,
                    ActorAccountId = factory.Admin.Id,
                    ActorType = AuditActorType.Admin,
                    Action = "SETTINGS_UPDATED",
                    EntityType = "SYSTEM_SETTING",
                    EntityId = 1,
                    Description = "Admin updated settings",
                    CreatedAt = sameTimestamp
                },
                new AuditLog
                {
                    Id = 102,
                    ActorAccountId = staff.Id,
                    ActorType = AuditActorType.Staff,
                    Action = "QUOTE_REVIEWED",
                    EntityType = "QUOTATION",
                    EntityId = 77,
                    Description = "Staff reviewed quote",
                    CreatedAt = sameTimestamp
                },
                new AuditLog
                {
                    Id = 103,
                    ActorAccountId = factory.Driver.Id,
                    ActorType = AuditActorType.Driver,
                    Action = "TRIP_STARTED",
                    EntityType = "TRIP",
                    EntityId = 88,
                    Description = "Driver started trip",
                    CreatedAt = sameTimestamp
                },
                new AuditLog
                {
                    Id = 104,
                    ActorAccountId = null,
                    ActorType = AuditActorType.System,
                    Action = "DEPOSIT_EXPIRED",
                    EntityType = "CONTRACT",
                    EntityId = 99,
                    Description = "System expired deposit",
                    CreatedAt = sameTimestamp
                },
                new AuditLog
                {
                    Id = 105,
                    ActorAccountId = null,
                    ActorType = AuditActorType.CustomerEmail,
                    Action = "EMAIL_VERIFIED",
                    EntityType = "CUSTOMER",
                    EntityId = 55,
                    Description = "Customer verified email",
                    CreatedAt = sameTimestamp
                });
            await db.SaveChangesAsync();
        }

        using var listResponse = await client.GetAsync("/api/audit-logs?page=1&pageSize=20");
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        Assert.True(listResponse.Headers.CacheControl?.NoStore);

        var page = (await listResponse.Content.ReadFromJsonAsync<AuditLogPageResponse>())!;
        Assert.Equal(5, page.Total);
        Assert.Equal(1, page.TotalPages);
        Assert.Equal(1, page.Page);
        Assert.Equal([105L, 104L, 103L, 102L, 101L], page.Items.Select(x => x.Id).ToArray());

        Assert.Equal("CUSTOMER_EMAIL", page.Items[0].ActorType);
        Assert.Null(page.Items[0].ActorAccountId);
        Assert.Null(page.Items[0].ActorUsername);

        Assert.Equal("SYSTEM", page.Items[1].ActorType);
        Assert.Null(page.Items[1].ActorAccountId);
        Assert.Null(page.Items[1].ActorUsername);

        Assert.Equal("STAFF", page.Items[3].ActorType);
        Assert.Equal("staff.user", page.Items[3].ActorUsername);

        using var detailResponse = await client.GetAsync("/api/audit-logs/104");
        Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
        Assert.True(detailResponse.Headers.CacheControl?.NoStore);

        var detail = (await detailResponse.Content.ReadFromJsonAsync<AuditLogDetailResponse>())!;
        Assert.Equal("SYSTEM", detail.ActorType);
        Assert.Null(detail.ActorAccountId);
        Assert.Null(detail.ActorUsername);
        Assert.Null(detail.MetadataJson);
        Assert.False(detail.HasMetadata);
    }

    [Fact]
    public async Task DetailRedactsNestedSecretKeysWithoutMutatingPersistedMetadata()
    {
        using var factory = DashboardReadServiceTests.Factory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(factory.Admin));

        var rawJson = """
            {
              "note": "Cập nhật cấu hình",
              "api_key": "live-key-123",
              "private-key": "pem-data",
              "protectedPayload": "cipher-text",
              "nested": {
                "PasswordHash": "hash-abc",
                "Refresh Token": "tok-xyz",
                "safeField": "ok"
              },
              "items": [
                {
                  "clientSecret": "sec-1",
                  "authorization": "Bearer abc",
                  "cookie": "sid=999",
                  "display": "kept"
                }
              ]
            }
            """;

        var persistedDoc = JsonDocument.Parse(rawJson);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            db.AuditLogs.Add(new AuditLog
            {
                Id = 201,
                ActorAccountId = factory.Admin.Id,
                ActorType = AuditActorType.Admin,
                Action = "CONFIG_SAVED",
                EntityType = "CONFIG",
                EntityId = 1,
                Description = "Saved config",
                Metadata = persistedDoc,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        using var response = await client.GetAsync("/api/audit-logs/201");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);

        var detail = (await response.Content.ReadFromJsonAsync<AuditLogDetailResponse>())!;
        Assert.True(detail.HasMetadata);
        Assert.NotNull(detail.MetadataJson);
        Assert.DoesNotContain("live-key-123", detail.MetadataJson);
        Assert.DoesNotContain("pem-data", detail.MetadataJson);
        Assert.DoesNotContain("cipher-text", detail.MetadataJson);
        Assert.DoesNotContain("hash-abc", detail.MetadataJson);
        Assert.DoesNotContain("tok-xyz", detail.MetadataJson);
        Assert.DoesNotContain("sec-1", detail.MetadataJson);
        Assert.DoesNotContain("Bearer abc", detail.MetadataJson);
        Assert.DoesNotContain("sid=999", detail.MetadataJson);
        Assert.Contains(AuditLogQueryConstants.RedactedValue, detail.MetadataJson);
        Assert.Contains("Cập nhật cấu hình", detail.MetadataJson);
        Assert.Contains("kept", detail.MetadataJson);

        // Persisted JsonDocument remains intact and unmutated.
        Assert.Equal("live-key-123", persistedDoc.RootElement.GetProperty("api_key").GetString());
    }

    [Fact]
    public void RedactorReturnsSafeFallbackOnExcessiveNestingDepth()
    {
        var nested = string.Concat(Enumerable.Repeat("{\"a\":", 20)) + "\"secret-value\"" + new string('}', 20);
        using var doc = JsonDocument.Parse(nested);

        var redacted = AuditMetadataRedactor.RedactToPrettyJson(doc);

        Assert.Equal(AuditLogQueryConstants.RedactionFallback, redacted);
        Assert.DoesNotContain("secret-value", redacted);
    }

    [Fact]
    public async Task ValidationHandlesDatesWildcardsOverflowEmptyAndPageClamping()
    {
        using var factory = DashboardReadServiceTests.Factory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(factory.Admin));

        var todayVn = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(VietnamOffset).DateTime);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            db.AuditLogs.AddRange(
                new AuditLog
                {
                    Id = 301,
                    ActorAccountId = factory.Admin.Id,
                    ActorType = AuditActorType.Admin,
                    Action = "RATE_CHANGED",
                    EntityType = "TARIFF",
                    EntityId = 42,
                    Description = "Discount 100%_test",
                    CreatedAt = DateTimeOffset.UtcNow
                },
                new AuditLog
                {
                    Id = 302,
                    ActorAccountId = factory.Admin.Id,
                    ActorType = AuditActorType.Admin,
                    Action = "OTHER_ACTION",
                    EntityType = "OTHER",
                    EntityId = 43,
                    Description = "Plain text description",
                    CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
                });
            await db.SaveChangesAsync();
        }

        // One-sided date, reversed range, max date, >366 days, invalid paging/actor/id
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/audit-logs?fromDate={todayVn:yyyy-MM-dd}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/audit-logs?toDate={todayVn:yyyy-MM-dd}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/audit-logs?fromDate={todayVn:yyyy-MM-dd}&toDate={todayVn.AddDays(-1):yyyy-MM-dd}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/audit-logs?fromDate=9999-01-01&toDate=9999-12-31")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/audit-logs?fromDate={todayVn.AddDays(-366):yyyy-MM-dd}&toDate={todayVn:yyyy-MM-dd}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/audit-logs?page=0")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/audit-logs?page=10001")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/audit-logs?pageSize=0")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/audit-logs?pageSize=51")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/audit-logs?actorType=UNKNOWN")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/audit-logs/0")).StatusCode);

        // Inclusive 366 days is allowed.
        var maxRange = await client.GetAsync($"/api/audit-logs?fromDate={todayVn.AddDays(-365):yyyy-MM-dd}&toDate={todayVn:yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.OK, maxRange.StatusCode);

        // Literal wildcard search matches only the entry containing "%_".
        var wildcardPage = (await client.GetFromJsonAsync<AuditLogPageResponse>("/api/audit-logs?search=%25_"))!;
        Assert.Equal(1, wildcardPage.Total);
        Assert.Equal(301, Assert.Single(wildcardPage.Items).Id);

        // Whitespace search behaves as empty filter.
        var whitespacePage = (await client.GetFromJsonAsync<AuditLogPageResponse>("/api/audit-logs?search=%20%20%20"))!;
        Assert.Equal(2, whitespacePage.Total);

        // Integer overflow search string returns empty result cleanly (never 500).
        var overflowPage = (await client.GetFromJsonAsync<AuditLogPageResponse>("/api/audit-logs?search=999999999999999999999999999"))!;
        Assert.Equal(0, overflowPage.Total);
        Assert.Equal(1, overflowPage.Page);
        Assert.Equal(1, overflowPage.TotalPages);
        Assert.Empty(overflowPage.Items);

        // Page clamping when requested page exceeds TotalPages.
        var clampedPage = (await client.GetFromJsonAsync<AuditLogPageResponse>("/api/audit-logs?page=99&pageSize=1"))!;
        Assert.Equal(2, clampedPage.Total);
        Assert.Equal(2, clampedPage.TotalPages);
        Assert.Equal(2, clampedPage.Page);
        Assert.Single(clampedPage.Items);

        // Read-only: controller exposes no mutating endpoints.
        using var postAttempt = await client.PostAsync("/api/audit-logs", null);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, postAttempt.StatusCode);
    }
}
