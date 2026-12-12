using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.TransportRequests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Logistics.IntegrationTests.Geospatial;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Logistics.IntegrationTests.TransportRequests;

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
