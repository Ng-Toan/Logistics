using Logistics.Contracts.Quotations;
using Logistics.IntegrationTests.Geospatial;
using System.Net.Http.Json;
using System.Net;

namespace Logistics.IntegrationTests.Pricing;

public sealed class RouteTariffHttpTests
{
    [Fact]
    public async Task HandlingTariffPostRequiresAdminAndOperationIdentity()
    {
        using var factory=new GeoApiTests.GeoFactory();using var client=factory.CreateClient();
        var input=new HandlingTariffInput(DateTimeOffset.Parse("2030-01-01T00:00:00Z"),[new(500,150000)]);
        Assert.Equal(HttpStatusCode.Unauthorized,(await client.PostAsJsonAsync("/api/route-pricing/handling-tariffs",input)).StatusCode);
        client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Driver));
        Assert.Equal(HttpStatusCode.Forbidden,(await client.PostAsJsonAsync("/api/route-pricing/handling-tariffs",input)).StatusCode);
        client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Admin));
        var missing=await client.PostAsJsonAsync("/api/route-pricing/handling-tariffs",input);Assert.Equal(HttpStatusCode.BadRequest,missing.StatusCode);Assert.Contains("OperationId",await missing.Content.ReadAsStringAsync());
    }
    [Fact]
    public async Task TariffPostRequiresAdminAndAnExplicitOperationIdentity()
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = factory.CreateClient();
        var input = new RouteTariffInput(1,DateTimeOffset.Parse("2030-01-01T00:00:00Z"),[new(100,900000)],30000);
        using var anonymous=await client.PostAsJsonAsync("/api/route-pricing/tariffs",input);
        Assert.Equal(HttpStatusCode.Unauthorized,anonymous.StatusCode);
        client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Driver));
        using var driver=await client.PostAsJsonAsync("/api/route-pricing/tariffs",input);
        Assert.Equal(HttpStatusCode.Forbidden,driver.StatusCode);
        client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Admin));
        using var missing=await client.PostAsJsonAsync("/api/route-pricing/tariffs",input);
        Assert.Equal(HttpStatusCode.BadRequest,missing.StatusCode);
        Assert.Contains("OperationId",await missing.Content.ReadAsStringAsync());
    }
}
