using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Notifications;
using Logistics.Contracts.Notifications;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Notifications;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Geospatial;
using Logistics.IntegrationTests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Logistics.IntegrationTests.Notifications;

public sealed class NotificationInboxTests
{
    private static readonly DateTimeOffset BaseNow = DateTimeOffset.Parse("2026-12-24T10:00:00Z");

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    private static GeoApiTests.GeoFactory NewFactory(MutableClock? clock = null) => new(configureExtra: services =>
    {
        services.RemoveAll<IHostedService>();
        var fixedClock = clock ?? new MutableClock(BaseNow);
        services.AddScoped<INotificationInboxService>(sp =>
            new NotificationInboxService(sp.GetRequiredService<LogisticsDbContext>(), fixedClock));
        services.AddScoped<INotificationWriter>(sp =>
            new NotificationWriter(sp.GetRequiredService<LogisticsDbContext>(), fixedClock));
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(
            new Logistics.Application.Staff.StaffWorkflowOptions { Enabled = true }));
    });

    [Theory]
    [InlineData("anonymous", HttpStatusCode.Unauthorized)]
    [InlineData("staff", HttpStatusCode.Forbidden)]
    [InlineData("temp-driver", HttpStatusCode.Forbidden)]
    [InlineData("admin", HttpStatusCode.OK)]
    [InlineData("driver", HttpStatusCode.OK)]
    public async Task InboxEndpointsEnforceRoleAndCredentialEligibility(string role, HttpStatusCode expected)
    {
        using var factory = NewFactory();
        using var client = factory.CreateClient();

        if (role == "admin")
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(factory.Admin));
        }
        else if (role == "driver")
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(factory.Driver));
        }
        else if (role == "temp-driver")
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(factory.TemporaryDriver, true));
        }
        else if (role == "staff")
        {
            var staff = new Account
            {
                Id = 20,
                Username = "staff-inbox",
                Role = AccountRole.Staff,
                Status = AccountStatus.Active,
                MustChangePassword = false,
                PasswordHash = "fixture-only"
            };
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            db.Accounts.Add(staff);
            await db.SaveChangesAsync();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(staff));
        }

        using var response = await client.GetAsync("/api/notifications/inbox");
        Assert.Equal(expected, response.StatusCode);

        if (expected == HttpStatusCode.OK)
        {
            Assert.True(response.Headers.CacheControl?.NoStore);
        }
    }

    [Fact]
    public async Task InboxIsolatesAccountsStrictlyWithZeroAdminCrossAccountBypass()
    {
        var clock = new MutableClock(BaseNow);
        using var factory = NewFactory(clock);
        using var client = factory.CreateClient();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            db.Accounts.Add(new Account
            {
                Id = 30,
                Username = "driver-b",
                Role = AccountRole.Driver,
                Status = AccountStatus.Active,
                MustChangePassword = false,
                PasswordHash = "fixture-only"
            });
            db.Notifications.AddRange(
                new Notification
                {
                    Id = 1,
                    AccountId = factory.Admin.Id,
                    NotificationType = NotificationType.Incident,
                    Title = "Admin alert",
                    Message = "Only admin",
                    RelatedEntityType = "TRIP",
                    RelatedEntityId = 10,
                    CreatedAt = BaseNow,
                    UpdatedAt = BaseNow
                },
                new Notification
                {
                    Id = 2,
                    AccountId = factory.Driver.Id,
                    NotificationType = NotificationType.Assignment,
                    Title = "Driver A trip",
                    Message = "Only driver A",
                    RelatedEntityType = "TRIP",
                    RelatedEntityId = 11,
                    CreatedAt = BaseNow,
                    UpdatedAt = BaseNow
                },
                new Notification
                {
                    Id = 3,
                    AccountId = 30,
                    NotificationType = NotificationType.Schedule,
                    Title = "Driver B schedule",
                    Message = "Only driver B",
                    CreatedAt = BaseNow,
                    UpdatedAt = BaseNow
                });
            await db.SaveChangesAsync();
        }

        // Driver A cannot read or mark Admin's or Driver B's notification.
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(factory.Driver));
        var driverInbox = (await client.GetFromJsonAsync<NotificationInboxResponse>("/api/notifications/inbox"))!;
        Assert.Equal(1, driverInbox.Total);
        Assert.Equal(2, Assert.Single(driverInbox.Items).Id);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/notifications/inbox/1/read", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/notifications/inbox/3/read", null)).StatusCode);

        // Admin cannot mark Driver A's notification either.
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(factory.Admin));
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/notifications/inbox/2/read", null)).StatusCode);

        // Admin marks own notification cleanly and subsequent calls keep first ReadAt.
        var first = await (await client.PostAsync("/api/notifications/inbox/1/read", null))
            .Content.ReadFromJsonAsync<NotificationMarkReadResponse>();
        Assert.NotNull(first);
        Assert.True(first!.IsRead);
        Assert.Equal(BaseNow, first.ReadAt);
        Assert.Equal(0, first.UnreadCount);

        clock.Current = BaseNow.AddMinutes(5);
        var second = await (await client.PostAsync("/api/notifications/inbox/1/read", null))
            .Content.ReadFromJsonAsync<NotificationMarkReadResponse>();
        Assert.Equal(BaseNow, second!.ReadAt);
    }

    [Fact]
    public async Task FiltersPaginationClampingMarkAllAndClockSkewWorkCleanly()
    {
        var clock = new MutableClock(BaseNow.AddMinutes(-10)); // Clock behind CreatedAt -> clamp ReadAt >= CreatedAt
        await using var db = InMemoryDbFactory.Create();
        db.Accounts.Add(new Account
        {
            Id = 1,
            Username = "admin",
            Role = AccountRole.Admin,
            Status = AccountStatus.Active,
            MustChangePassword = false
        });
        for (var i = 1; i <= 5; i++)
        {
            db.Notifications.Add(new Notification
            {
                Id = i,
                AccountId = 1,
                NotificationType = i % 2 == 0 ? NotificationType.Payment : NotificationType.Incident,
                Title = $"Title {i}",
                Message = i == 4 ? "VNPay settled" : $"Body {i}",
                IsRead = i == 1,
                ReadAt = i == 1 ? BaseNow.AddMinutes(1) : null,
                CreatedAt = BaseNow.AddMinutes(i),
                UpdatedAt = BaseNow.AddMinutes(i)
            });
        }

        await db.SaveChangesAsync();

        var service = new NotificationInboxService(db, clock);

        var filtered = await service.ReadInboxAsync(1, new NotificationInboxQuery
        {
            Type = "payment",
            UnreadOnly = true,
            Search = "vnpay",
            Page = 999,
            PageSize = 2
        });

        Assert.Equal(4, filtered.UnreadCount);
        Assert.Equal(1, filtered.Total);
        Assert.Equal(1, filtered.Page);
        Assert.Equal(4, Assert.Single(filtered.Items).Id);

        var markAll = await service.MarkAllReadAsync(1);
        Assert.Equal(4, markAll.MarkedCount);
        Assert.Equal(0, markAll.UnreadCount);

        // Verify clock skew clamped ReadAt >= CreatedAt for every row.
        Assert.All(db.Notifications.ToList(), n =>
        {
            Assert.True(n.IsRead);
            Assert.NotNull(n.ReadAt);
            Assert.True(n.ReadAt >= n.CreatedAt);
        });
    }

    [Theory]
    [InlineData("type=Unknown")]
    [InlineData("page=0")]
    [InlineData("page=10001")]
    [InlineData("pageSize=0")]
    [InlineData("pageSize=51")]
    public async Task HttpInboxRejectsInvalidQueryParameters(string query)
    {
        using var factory = NewFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(factory.Admin));
        using var response = await client.GetAsync("/api/notifications/inbox?" + query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task NotificationWriterEnforcesStrongPayloadInvariantsAndRetainsExistingInactiveDriverHistory()
    {
        await using var db = InMemoryDbFactory.Create();
        db.Accounts.AddRange(
            new Account { Id = 1, Username = "admin-active", Role = AccountRole.Admin, Status = AccountStatus.Active, MustChangePassword = false },
            new Account { Id = 2, Username = "admin-temp", Role = AccountRole.Admin, Status = AccountStatus.Active, MustChangePassword = true },
            new Account { Id = 3, Username = "driver-locked", Role = AccountRole.Driver, Status = AccountStatus.Locked, MustChangePassword = false });
        await db.SaveChangesAsync();

        var writer = new NotificationWriter(db, new MutableClock(BaseNow));

        // Reject invalid enum, blank title/message, half-null or invalid reference pairs.
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            writer.AddForActiveAdminsAsync((NotificationType)999, "T", "M"));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            writer.AddForActiveAdminsAsync(NotificationType.System, "   ", "M"));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            writer.AddForActiveAdminsAsync(NotificationType.System, "T", "   "));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            writer.AddForActiveAdminsAsync(NotificationType.Trip, "T", "M", "TRIP", null));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            writer.AddForActiveAdminsAsync(NotificationType.Trip, "T", "M", null, 10));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            writer.AddForActiveAdminsAsync(NotificationType.Trip, "T", "M", "TRIP", 0));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            writer.AddForActiveAdminsAsync(NotificationType.Trip, "T", "M", "   ", null));

        // Valid admin fan-out notifies only active non-temp admins.
        await writer.AddForActiveAdminsAsync(NotificationType.Incident, new string('A', 250), "Detail", "TRIP", 77);
        // Valid driver write retains history for existing locked account and skips nonexistent account 999.
        await writer.AddForAccountsAsync([3, 3, 999], NotificationType.Trip, "Chuyến lỗi", "Nội dung", "TRIP", 77);
        await db.SaveChangesAsync();

        var rows = db.Notifications.OrderBy(n => n.AccountId).ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal(1, rows[0].AccountId);
        Assert.Equal(NotificationWriter.MaxTitleLength, rows[0].Title.Length);
        Assert.Equal(3, rows[1].AccountId);
        Assert.Equal("TRIP", rows[1].RelatedEntityType);
        Assert.Equal(77, rows[1].RelatedEntityId);
    }

    [Fact]
    public async Task ServiceRejectsStaffAndInactiveAccountEvenDirectly()
    {
        await using var db = InMemoryDbFactory.Create();
        db.Accounts.AddRange(
            new Account { Id = 1, Username = "staff", Role = AccountRole.Staff, Status = AccountStatus.Active, MustChangePassword = false },
            new Account { Id = 2, Username = "locked", Role = AccountRole.Driver, Status = AccountStatus.Locked, MustChangePassword = false });
        await db.SaveChangesAsync();

        var service = new NotificationInboxService(db, new MutableClock(BaseNow));
        await Assert.ThrowsAsync<ForbiddenException>(() => service.GetUnreadCountAsync(1));
        await Assert.ThrowsAsync<ForbiddenException>(() => service.GetUnreadCountAsync(2));
        await Assert.ThrowsAsync<ForbiddenException>(() => service.MarkAllReadAsync(1));
        await Assert.ThrowsAsync<ForbiddenException>(() => service.MarkReadAsync(2, 1));
    }
}
