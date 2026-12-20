using Logistics.Application.Common.Exceptions;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Incidents;
using Logistics.Infrastructure.Trips;
using Logistics.IntegrationTests.Support;
using Microsoft.Extensions.Options;
using System.Security.Cryptography;
using System.Net;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.IntegrationTests.Staff;

public sealed class StaffIncidentScopeTests
{
    [Fact]
    public async Task Incident_file_http_endpoint_returns_exact_bytes_only_to_the_request_owner()
    {
        var root = Path.Combine(Path.GetTempPath(), "log41-incident-http-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var factory = new GeoApiTests.GeoFactory(configureExtra: services =>
        {
            services.Configure<ExecutionStorageOptions>(o => o.RootPath = root);
            services.AddSingleton(Options.Create(new Logistics.Application.Staff.StaffWorkflowOptions { Enabled = true }));
        });
        using var owner = factory.CreateClient();
        using var other = factory.CreateClient();
        var a = new Account { Id = 101, Username = "incident-a", Role = AccountRole.Staff, MustChangePassword = false, PasswordHash = "fixture-only-a" };
        var b = new Account { Id = 102, Username = "incident-b", Role = AccountRole.Staff, MustChangePassword = false, PasswordHash = "fixture-only-b" };
        var bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        string? key = null;
        try
        {
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
                var customer = new Customer { Id = 101, CustomerCode = "LOG41-HTTP", CustomerName = "Fixture" };
                var request = new TransportRequest { Id = 102, RequestCode = "LOG41-HTTP", CreatedByAccountId = 101, CustomerId = 101, Customer = customer };
                var trip = new Trip { Id = 103, TripCode = "LOG41-HTTP", RequestId = 102, Request = request };
                db.AddRange(a, b, customer, request, trip, new Incident { Id = 104, TripId = 103, Trip = trip, Description = "Scoped file fixture", ReportedAt = DateTimeOffset.UtcNow });
                key = await scope.ServiceProvider.GetRequiredService<ExecutionFileStore>().PutAsync(bytes, default);
                db.Attachments.Add(new Attachment { Id = 108, EntityType = AttachmentEntityType.Incident, EntityId = 104,
                    FileName = "LOG41-fixture.png", StoragePath = key, ContentType = "image/png", FileSizeBytes = bytes.Length,
                    FileHash = Convert.ToHexStringLower(SHA256.HashData(bytes)), CreatedAt = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync();
            }
            owner.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(a));
            other.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(b));
            using var allowed = await owner.GetAsync("/api/incidents/104/attachments/108");
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
            Assert.Equal("image/png", allowed.Content.Headers.ContentType?.MediaType);
            Assert.True(allowed.Headers.CacheControl?.NoStore);
            Assert.Equal(bytes, await allowed.Content.ReadAsByteArrayAsync());
            Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync("/api/incidents/104")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync("/api/incidents/104/attachments/108")).StatusCode);
        }
        finally { if (key is not null) File.Delete(Path.Combine(root, key)); Directory.Delete(root); }
    }

    [Fact]
    public async Task Staff_incident_list_detail_and_download_require_the_request_owner()
    {
        await using var db = InMemoryDbFactory.Create();
        var now = DateTimeOffset.UtcNow;
        db.Accounts.AddRange(new Account { Id = 101, Username = "a", Role = AccountRole.Staff, MustChangePassword = false },
            new Account { Id = 102, Username = "b", Role = AccountRole.Staff, MustChangePassword = false });
        var customer = new Customer { Id = 1, CustomerCode = "scope", CustomerName = "Fixture" };
        var request = new TransportRequest { Id = 2, RequestCode = "scope-request", CreatedByAccountId = 101, CustomerId = 1, Customer = customer };
        var trip = new Trip { Id = 3, TripCode = "scope-trip", RequestId = 2, Request = request };
        db.AddRange(customer, request, trip, new Incident { Id = 4, TripId = 3, Trip = trip, Description = "Fixture incident", ReportedAt = now });
        await db.SaveChangesAsync();
        var root = Path.Combine(Path.GetTempPath(), "log41-incident-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var store = new ExecutionFileStore(Options.Create(new ExecutionStorageOptions { RootPath = root }), new ContractEvidenceInspector());
        var service = new IncidentService(db, TimeProvider.System, store);
        Assert.Single(await service.ListAsync(101, default));
        Assert.Empty(await service.ListAsync(102, default));
        Assert.Equal(4, (await service.GetAsync(101, 4, default)).Id);
        await Assert.ThrowsAsync<NotFoundException>(() => service.GetAsync(102, 4, default));
        await Assert.ThrowsAsync<NotFoundException>(() => service.DownloadAsync(102, 4, 88, default));
        await Assert.ThrowsAsync<ForbiddenException>(() => service.CreateAsync(101, null!, default));
        await Assert.ThrowsAsync<ForbiddenException>(() => service.AddUpdateAsync(101, 4, null!, default));
        await Assert.ThrowsAsync<ForbiddenException>(() => service.UploadAsync(101, 4, "fake.png", "image/png", [], default));
        await Assert.ThrowsAsync<ForbiddenException>(() => service.AcceptAsync(101, 4, null!, default));
        await Assert.ThrowsAsync<ForbiddenException>(() => service.ResolveAsync(101, 4, null!, default));
        var bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        var key = await store.PutAsync(bytes, default);
        try
        {
            db.Attachments.Add(new Attachment { Id = 88, EntityType = AttachmentEntityType.Incident, EntityId = 4,
                FileName = "LOG41-fixture.png", StoragePath = key, ContentType = "image/png", FileSizeBytes = bytes.Length,
                FileHash = Convert.ToHexStringLower(SHA256.HashData(bytes)), CreatedAt = now });
            await db.SaveChangesAsync();
            var download = await service.DownloadAsync(101, 4, 88, default);
            Assert.Equal(bytes, download.Bytes);
            Assert.Equal("LOG41-fixture.png", download.File.FileName);
            await Assert.ThrowsAsync<NotFoundException>(() => service.DownloadAsync(102, 4, 88, default));
        }
        finally { File.Delete(Path.Combine(root, key)); Directory.Delete(root); }
    }
}
