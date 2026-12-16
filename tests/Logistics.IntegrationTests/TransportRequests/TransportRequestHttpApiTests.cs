using Logistics.Application.Authentication.Abstractions;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Customers;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.TransportRequests;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using System.Text;

namespace Logistics.IntegrationTests.TransportRequests;

// HTTP/auth/serialization only; PostgreSQL tests separately exercise the actual service.
public sealed class RequestReviewApiTests
{
    private sealed class ReviewSpy : ITransportRequestReviewService
    {
        public long Actor; public int Calls; public bool OutcomeUnknown; public string? Reason;
        public Task<TransportRequestDetailResponse> ApproveAsync(long id,ApproveTransportRequestRequest input,long actor,CancellationToken ct=default)
        { Actor=actor;Calls++;throw new RequestReviewAcknowledgmentException([new("OutsideServiceArea","fixture warning",[7])]); }
        public Task<TransportRequestDetailResponse> RejectAsync(long id,RejectTransportRequestRequest input,long actor,CancellationToken ct=default)
        { Actor=actor;Reason=input.Reason;Calls++;throw new Logistics.Application.Common.Exceptions.ConflictException("fixture conflict"); }
        public Task<TransportRequestSoftDeleteResponse> DeleteDraftAsync(long id,DeleteTransportRequestDraftRequest input,long actor,CancellationToken ct=default)
        { Actor=actor;Calls++;if(OutcomeUnknown)throw new RequestReviewStorageException(true);return Task.FromResult(new TransportRequestSoftDeleteResponse(id,"SYNTHETIC",DateTimeOffset.UtcNow,8)); }
    }

    [Theory]
    [InlineData("approve")] [InlineData("reject")] [InlineData("delete")]
    public async Task RoutesRequireAdminAndValidateInput(string action)
    {
        using var source=new GeoApiTests.GeoFactory(); var spy=new ReviewSpy();
        using var factory=source.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>{s.RemoveAll<ITransportRequestReviewService>();s.AddSingleton<ITransportRequestReviewService>(spy);}));
        using var client=factory.CreateClient();
        Task<HttpResponseMessage> Send(string body="{}") => action=="delete" ? client.DeleteAsync("/api/transport-requests/1")
            : client.PostAsync("/api/transport-requests/1/"+action,new StringContent(body,Encoding.UTF8,"application/json"));
        using var anonymous=await Send();Assert.Equal(HttpStatusCode.Unauthorized,anonymous.StatusCode);
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(source.Driver).Token);
        using var driver=await Send();Assert.Equal(HttpStatusCode.Forbidden,driver.StatusCode);
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(source.Admin).Token);
        using var invalid=await Send();Assert.Equal(HttpStatusCode.BadRequest,invalid.StatusCode);Assert.Equal(0,spy.Calls);
    }

    [Fact]
    public async Task UnknownCommitOutcomeIsExplicitAndDoesNotLeakProviderDetails()
    {
        using var source=new GeoApiTests.GeoFactory(); var spy=new ReviewSpy { OutcomeUnknown=true };
        using var factory=source.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>{s.RemoveAll<ITransportRequestReviewService>();s.AddSingleton<ITransportRequestReviewService>(spy);}));
        using var client=factory.CreateClient();client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(source.Admin).Token);
        using var response=await client.DeleteAsync("/api/transport-requests/1?rowVersion=0");
        Assert.Equal(HttpStatusCode.ServiceUnavailable,response.StatusCode);
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("RequestOutcomeUnknown",json.RootElement.GetProperty("code").GetString());
        Assert.True(json.RootElement.GetProperty("outcomeUnknown").GetBoolean());
        Assert.Equal(1,spy.Calls);
    }

    [Fact]
    public async Task ActorComesFromPrincipalAndWarningIsStructured()
    {
        using var source=new GeoApiTests.GeoFactory(); var spy=new ReviewSpy();
        using var factory=source.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>{s.RemoveAll<ITransportRequestReviewService>();s.AddSingleton<ITransportRequestReviewService>(spy);}));
        using var client=factory.CreateClient();client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(source.Admin).Token);
        using var response=await client.PostAsJsonAsync("/api/transport-requests/1/approve",new {rowVersion=0,actorAccountId=999,approvedAt="2000-01-01T00:00:00Z",status="Approved"});
        Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);Assert.Equal(source.Admin.Id,spy.Actor);
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("OutsideWarningAcknowledgmentRequired",json.RootElement.GetProperty("code").GetString());
        Assert.Equal(1,json.RootElement.GetProperty("warnings").GetArrayLength());
        Assert.True(json.RootElement.GetProperty("errors").TryGetProperty("AcknowledgeOutsideWarning",out _));
        using var deleted=await client.DeleteAsync("/api/transport-requests/1?rowVersion=0");
        Assert.Equal(HttpStatusCode.OK,deleted.StatusCode);
        Assert.Equal(8,(await deleted.Content.ReadFromJsonAsync<TransportRequestSoftDeleteResponse>())!.RowVersion);
        using var rejected=await client.PostAsJsonAsync("/api/transport-requests/1/reject",new{rowVersion=0,reason="Lý do kiểm thử"});
        Assert.Equal(HttpStatusCode.Conflict,rejected.StatusCode);
    }

    [Theory]
    [InlineData(4, false)] [InlineData(5, true)] [InlineData(9, true)] [InlineData(10, true)] [InlineData(500, true)] [InlineData(501, false)]
    public async Task RejectionLengthIsValidatedBeforeTheService(int length, bool valid)
        => await CheckReason(" \t" + new string('Á', length) + "\n\u00a0", valid);

    [Theory]
    [InlineData(null, false)] [InlineData("", false)] [InlineData(" \t\n\u00a0", false)]
    [InlineData("1234567890", false)] [InlineData("١٢٣٤٥٦٧٨٩٠", false)]
    [InlineData("----------", false)] [InlineData("😀😀😀😀😀", false)]
    [InlineData("  Thiếu địa chỉ giao hàng  ", true)] [InlineData("Không đủ\nhàng để giao", true)]
    [InlineData("  Trễ hàng  ", true)] [InlineData("  Trễ  ", false)] [InlineData("12345", false)]
    public async Task RejectionRequiresLettersIncludingForDirectHttpCalls(string? reason, bool valid)
        => await CheckReason(reason, valid);

    private static async Task CheckReason(string? reason, bool valid)
    {
        using var source = new GeoApiTests.GeoFactory(); var spy = new ReviewSpy();
        using var factory = source.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        { s.RemoveAll<ITransportRequestReviewService>(); s.AddSingleton<ITransportRequestReviewService>(spy); }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(source.Admin).Token);
        using var response = await client.PostAsJsonAsync("/api/transport-requests/1/reject", new { rowVersion = 0, reason });
        // The spy returns a conflict when validation permits the service call; it never writes data.
        Assert.Equal(valid ? HttpStatusCode.Conflict : HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(valid ? 1 : 0, spy.Calls);
        if (valid) Assert.Equal(reason!.Trim(), spy.Reason);
        else
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True(json.RootElement.GetProperty("errors").TryGetProperty("Reason", out _));
        }
    }
}

public sealed class ContactPhoneApiTests
{
    [Theory][InlineData("123456789")][InlineData("+12025550123")][InlineData("09012345678")]
    public async Task BypassingWpfStillReturnsExactPhoneFieldBeforeAnyDatabaseWrite(string phone)
    {
        using var source=new GeoApiTests.GeoFactory(); using var client=source.CreateClient();
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",source.Token(source.Admin));
        using var response=await client.PostAsJsonAsync("/api/transport-requests",new CreateTransportRequestDraftRequest
        {
            CustomerId=1,Stops=[new RequestStopInput { ClientKey=Guid.NewGuid(),StopType="PICKUP",SequenceNumber=1,
                ContactName="Liên hệ giả lập",ContactPhone=phone,Address="Địa chỉ kiểm thử",Latitude=10,Longitude=106 }]
        });
        Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains(json.RootElement.GetProperty("errors").EnumerateObject(),p=>p.Name.Contains("ContactPhone",StringComparison.OrdinalIgnoreCase));
        using var scope=source.Services.CreateScope();
        Assert.Empty(scope.ServiceProvider.GetRequiredService<Logistics.Infrastructure.Persistence.LogisticsDbContext>().TransportRequests);
    }
}

// Isolated InMemory factory. Invalid time must be rejected before starting a SQL transaction.
public sealed class RequestedTimeApiTests
{
    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.Parse("2026-10-16T03:00:00Z");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateAndUpdate_RejectPastTimeWithFieldErrorAndNoWrites(bool update)
    {
        using var source = new GeoApiTests.GeoFactory();
        using var factory = source.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            // Freeze only business time; bearer token lifetime retains the real auth clock.
            services.RemoveAll<ITransportRequestWriteService>();
            services.AddScoped<ITransportRequestWriteService>(provider =>
                ActivatorUtilities.CreateInstance<TransportRequestWriteService>(provider, new Clock()));
        }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(source.Admin).Token);
        var at = DateTimeOffset.Parse("2026-10-16T02:59:00Z");
        using var response = update
            ? await client.PutAsJsonAsync("/api/transport-requests/1", new UpdateTransportRequestDraftRequest
                { CustomerId = 1, RowVersion = 0, RequestedDeliveryAt = at })
            : await client.PostAsJsonAsync("/api/transport-requests", new CreateTransportRequestDraftRequest
                { CustomerId = 1, RequestedDeliveryAt = at });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(json.RootElement.GetProperty("errors").TryGetProperty("RequestedDeliveryAt", out _));
        using var scope = factory.Services.CreateScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<LogisticsDbContext>().TransportRequests.ToListAsync());
    }
}

// Exercises the actual shared guard against isolated InMemory data, not PostgreSQL locking.
public sealed class CustomerEligibilityRecheckTests
{
    [Fact]
    public async Task Guard_ReadsCurrentCustomerStateInsteadOfEarlierUiSnapshot()
    {
        using var factory = new GeoApiTests.GeoFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<ICustomerService>();
        var customer = new Customer { Id = 991, CustomerCode = "Fixture", CustomerName = "Fixture",
            Email = "fixture@example.invalid", Phone = "0901234567", IsActive = true, EmailVerifiedAt = DateTimeOffset.UtcNow };
        db.Customers.Add(customer); await db.SaveChangesAsync();
        await service.EnsureEligibleForRequestAsync(customer.Id);
        customer.IsActive = false; await db.SaveChangesAsync();
        await Assert.ThrowsAsync<BadRequestException>(() => service.EnsureEligibleForRequestAsync(customer.Id));
        customer.IsActive = true; customer.EmailVerifiedAt = null; await db.SaveChangesAsync();
        await Assert.ThrowsAsync<BadRequestException>(() => service.EnsureEligibleForRequestAsync(customer.Id));
        await Assert.ThrowsAsync<NotFoundException>(() => service.EnsureEligibleForRequestAsync(999999));
    }
}

// Query logic only; InMemory does not establish PostgreSQL transaction/constraint guarantees.
public sealed class PaginationTests
{
    [Fact]
    public async Task ExcessPrecisionAtHttpBoundary_ReturnsFieldValidationWithoutDatabaseWrite()
    {
        using var factory = new GeoApiTests.GeoFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(factory.Admin));
        using var response = await client.PostAsync("/api/transport-requests/location-confirmations",
            new StringContent("{\"clientKey\":\"11111111-1111-1111-1111-111111111111\",\"address\":\"Địa chỉ fixture\",\"latitude\":10.00000000000000000000000000000000001,\"longitude\":106}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains(json.RootElement.GetProperty("errors").EnumerateObject(), field => field.Name.Contains("latitude", StringComparison.OrdinalIgnoreCase));
    }
    [Fact]
    public async Task FilterAndPage_ReturnMatchingTotalAndStableOrder()
    {
        using var factory = new GeoApiTests.GeoFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        var customer = new Customer { Id = 1, CustomerName = "Customer query fixture" };
        db.Customers.Add(customer);
        for (var id = 1; id <= 5; id++) db.TransportRequests.Add(new TransportRequest
        { Id = id, RequestCode = $"REQ{id:D6}", CustomerId = 1, Customer = customer,
            Status = id == 5 ? TransportRequestStatus.PendingReview : TransportRequestStatus.Draft,
            CreatedAt = new DateTimeOffset(2026, 10, 14, 0, 0, 0, TimeSpan.Zero) });
        await db.SaveChangesAsync();
        var service = new TransportRequestReadService(db);
        var page = await service.GetPageAsync(new() { Page = 2, PageSize = 2, Status = "Draft", Search = "fixture" });
        Assert.Equal(4, page.TotalCount);
        Assert.Equal(new long[] { 2, 1 }, page.Items.Select(r => r.Id));
        Assert.Empty((await service.GetPageAsync(new() { Page = int.MaxValue, PageSize = 100 })).Items);
        Assert.Equal(5, (await service.GetPageAsync(new() { Search = "  FIXTURE  " })).TotalCount);
        Assert.Equal(3, Assert.Single((await service.GetPageAsync(new() { Search = "req000003" })).Items).Id);
        Assert.Equal(4, (await service.GetPageAsync(new() { Search = "CUSTOMER", Status = "Draft" })).TotalCount);
        Assert.Empty((await service.GetPageAsync(new() { Search = "no match", Status = "Draft" })).Items);
        await Assert.ThrowsAsync<Logistics.Application.Common.Exceptions.BadRequestException>(() => service.GetPageAsync(new() { Status = "invalid" }));
    }
}
