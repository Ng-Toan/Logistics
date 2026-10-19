using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Contracts.TransportRequests;
using Logistics.IntegrationTests.Geospatial;
using Logistics.Application.Authentication.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.IntegrationTests.TransportRequests;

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
