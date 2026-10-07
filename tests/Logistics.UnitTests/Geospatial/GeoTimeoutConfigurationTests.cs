using Logistics.Application.Geospatial;
using Logistics.Infrastructure.Geospatial;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Logistics.UnitTests.Geospatial;

public class GeoTimeoutConfigurationTests
{
    [Theory]
    [InlineData(null, 15)]
    [InlineData(30, 30)]
    public void GeocodingCanUseIndependentTimeoutWhileRoutingKeepsOriginalBudget(int? geocodingSeconds, int expected)
    {
        var settings = new Dictionary<string, string?> { ["Geo:TimeoutSeconds"] = "15" };
        if (geocodingSeconds is not null) settings["Geo:GeocodingTimeoutSeconds"] = geocodingSeconds.ToString();
        var services = new ServiceCollection();
        services.AddGeospatial(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        using var photon = factory.CreateClient(nameof(IGeocodingService));
        using var osrm = factory.CreateClient(nameof(IRoutingService));
        Assert.Equal(new Uri("https://photon.komoot.io/"), photon.BaseAddress);
        Assert.Equal(TimeSpan.FromSeconds(expected), photon.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(15), osrm.Timeout);
    }
    [Theory]
    [InlineData(0)]
    [InlineData(301)]
    public void InvalidGeocodingTimeoutIsRejected(int seconds)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Geo:GeocodingTimeoutSeconds"] = seconds.ToString() }).Build();
        var services = new ServiceCollection(); services.AddGeospatial(config);
        using var provider = services.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<GeoOptions>>().Value);
    }
}
