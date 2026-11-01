using System.Net;
using System.Net.Http.Json;
using Logistics.Application.Quotations;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Logistics.IntegrationTests.Quotations;

public sealed class QuotationDispatchHttpTests
{
    // Only replaces command transaction boundary for missing-config HTTP test. No fake
    // successful persistence result; it invokes real publisher validation and returns503.
    private sealed class NoDatabaseCommands : IQuotationCommandRunner
    {
        public Task<T> RunAsync<T>(long actor, string method, string path, string? key, object input, Func<long, Task<T>> execute, CancellationToken ct)
            => execute(1);
    }
    [Theory]
    [InlineData("send")]
    [InlineData("resend")]
    public async Task Dispatch_requires_admin_and_valid_version_before_any_write(string action)
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = factory.CreateClient();
        var path = "/api/quotations/1/" + action;
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(path, new { RowVersion = 1 })).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Driver));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path, new { RowVersion = 1 })).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Admin));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path, new { RowVersion = 1 })).StatusCode); // missing key, before transaction
    }
    [Fact]
    public async Task Missing_explicit_delivery_setup_is_503_not_success_or_fake_queue()
    {
        using var root = new GeoApiTests.GeoFactory();
        using var factory = root.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        { services.RemoveAll<IQuotationCommandRunner>(); services.AddScoped<IQuotationCommandRunner, NoDatabaseCommands>(); }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Services.GetRequiredService<Logistics.Application.Authentication.Abstractions.IJwtTokenService>()
            .CreateAccessToken(root.Admin, false).Token);
        client.DefaultRequestHeaders.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        using var response = await client.PostAsJsonAsync("/api/quotations/1/send", new { RowVersion = 1 });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("QuotationDelivery", await response.Content.ReadAsStringAsync());
    }
}
