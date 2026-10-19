using Logistics.Infrastructure.Geospatial;
using Microsoft.Extensions.Options;

namespace Logistics.UnitTests.ProviderChecks;

public sealed class PhotonProviderFactAttribute:FactAttribute
{
    public PhotonProviderFactAttribute()
    {
        if(Environment.GetEnvironmentVariable("LOGISTICS_PHOTON_LIVE")!="1")
            Skip="Opt-in live Photon probe. Uses public test coordinates only; no DB or secrets.";
    }
}
public sealed class PhotonProviderProbe
{
    [PhotonProviderFact]
    public async Task CurrentPhotonAdapterCanSearchAndReversePublicBenThanhCoordinate()
    {
        var options=new GeoOptions();
        using var http=new HttpClient{BaseAddress=new Uri(options.PhotonBaseUrl),Timeout=TimeSpan.FromSeconds(30)};
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Logistics-Geo-MVP/1.0");
        var adapter=new PhotonGeocodingService(http,Options.Create(options));
        var forward=await adapter.GeocodeAsync("Chợ Bến Thành, Hồ Chí Minh",default);
        var reverse=await adapter.ReverseAsync(new(10.772530,106.698036),default);
        Assert.NotEmpty(forward);Assert.NotEmpty(reverse);Assert.All(reverse,r=>Assert.False(string.IsNullOrWhiteSpace(r.DisplayName)));
    }
}
