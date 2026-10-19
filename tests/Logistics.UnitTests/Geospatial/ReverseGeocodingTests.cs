using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Application.Geospatial;
using Logistics.Contracts.Geospatial;
using Logistics.Infrastructure.Geospatial;
using Microsoft.Extensions.Options;

namespace Logistics.UnitTests.Geospatial;

public partial class GeoWpfApiClientTests
{
    [Fact]public async Task ReversePostsCanonicalCoordinateThroughBackendAndValidatesSuggestion()
    {
        using var http=Http(async(r,t)=>
        {
            Assert.Equal("/api/geo/reverse",r.RequestUri!.AbsolutePath);Assert.Equal("unit-test-access",r.Headers.Authorization!.Parameter);
            var point=await r.Content!.ReadFromJsonAsync<CoordinateDto>(cancellationToken:t);
            Assert.Equal(10.765433,point!.Latitude);Assert.Equal(106.123457,point.Longitude);
            // Provider's nearest feature need not share the pin coordinate.
            return new(HttpStatusCode.OK){Content=JsonContent.Create(new GeocodeResponse([new("Gợi ý",new(){Latitude=10.8,Longitude=106.2},null,null)]))};
        });
        var result=await new GeoApiClient(http,new TestSession()).ReverseAsync(new(){Latitude=10.765433,Longitude=106.123457},default);
        Assert.Single(result.Candidates);
    }
    [Theory][InlineData("{}")][InlineData("{\"candidates\":[null]}")][InlineData("{\"candidates\":[{\"displayName\":\"test\",\"coordinate\":{\"latitude\":91,\"longitude\":106}}]}")]
    public async Task ReverseRejectsMalformedResponse(string body)
    {
        using var http=Http((_,_)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(body,System.Text.Encoding.UTF8,"application/json")}));
        Assert.Equal(GeoApiFailure.InvalidResponse,(await Assert.ThrowsAsync<GeoApiException>(()=>new GeoApiClient(http,new TestSession()).ReverseAsync(new(){Latitude=10,Longitude=106},default))).Failure);
    }
    [Fact]public async Task ReverseValidatesBeforeHttpAndRequiresSession()
    {
        using var http=Http((_,_)=>throw new Exception("Must not send"));var session=new TestSession();var client=new GeoApiClient(http,session);
        Assert.Equal(GeoApiFailure.InvalidInput,(await Assert.ThrowsAsync<GeoApiException>(()=>client.ReverseAsync(new(){Latitude=91,Longitude=106},default))).Failure);
        session.Clear();Assert.Equal(GeoApiFailure.SessionExpired,(await Assert.ThrowsAsync<GeoApiException>(()=>client.ReverseAsync(new(){Latitude=10,Longitude=106},default))).Failure);
    }
}

public sealed class ReversePhotonTests
{
    private sealed class Handler(Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> send):HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken t)=>send(r,t); }
    private const string Valid="{\"features\":[{\"geometry\":{\"type\":\"Point\",\"coordinates\":[106.7,10.8]},\"properties\":{\"name\":\"Kho gợi ý\",\"street\":\"Đường tổng hợp\",\"city\":\"Hồ Chí Minh\"}}]}";
    [Fact]public async Task ReverseUsesInvariantLatLonAndSharesBoundedCacheButNeverForwardKey()
    {
        var calls=0;using var http=new HttpClient(new Handler((r,t)=>
        {
            calls++;Assert.Equal("/reverse",r.RequestUri!.AbsolutePath);Assert.Contains("lat=10.765433",r.RequestUri.Query);Assert.Contains("lon=106.123457",r.RequestUri.Query);Assert.Contains("limit=1",r.RequestUri.Query);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(Valid)});
        })){BaseAddress=new("https://fixture.invalid/")};
        using var cache=new GeocodingCache(TimeProvider.System,10,TimeSpan.FromMinutes(5),1);
        var provider=new PhotonGeocodingService(http,Options.Create(new GeoOptions()),cache);
        var original=CultureInfo.CurrentCulture;try
        {
            CultureInfo.CurrentCulture=CultureInfo.GetCultureInfo("vi-VN");
            var result=await provider.ReverseAsync(new(10.765433,106.123457),default);Assert.Contains("Kho gợi ý",result.Single().DisplayName);
            Assert.Equal(10.8,result.Single().Coordinate.Latitude);
            await provider.ReverseAsync(new(10.765433,106.123457),default);Assert.Equal(1,calls);
            Assert.NotEqual(new GeocodingCacheKey("x","url",1),new GeocodingCacheKey("x","url",1,"reverse"));
        }
        finally{CultureInfo.CurrentCulture=original;}
    }
    [Theory][InlineData("{\"features\":[]}",false)][InlineData("invalid",true)][InlineData("{\"features\":[{}]}",true)]
    public async Task EmptyAndMalformedReverseResponsesAreDistinct(string body,bool error)
    {
        using var http=new HttpClient(new Handler((_,_)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(body)}))){BaseAddress=new("https://fixture.invalid/")};
        var provider=new PhotonGeocodingService(http,Options.Create(new GeoOptions()));
        if(error)Assert.Equal(GeoFailure.InvalidResponse,(await Assert.ThrowsAsync<GeoProviderException>(()=>provider.ReverseAsync(new(10,106),default))).Failure);
        else Assert.Empty(await provider.ReverseAsync(new(10,106),default));
    }
    [Fact]public async Task ReverseDoesNotCacheFailureAndCallerCancellationPropagates()
    {
        var calls=0;using var http=new HttpClient(new Handler((_,t)=>++calls==1?throw new HttpRequestException():Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(Valid)}))){BaseAddress=new("https://fixture.invalid/")};
        using var cache=new GeocodingCache(TimeProvider.System,10,TimeSpan.FromMinutes(5),1);var provider=new PhotonGeocodingService(http,Options.Create(new GeoOptions()),cache);
        await Assert.ThrowsAsync<GeoProviderException>(()=>provider.ReverseAsync(new(10,106),default));
        Assert.Single(await provider.ReverseAsync(new(10,106),default));Assert.Equal(2,calls);
        using var cts=new CancellationTokenSource();cts.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>provider.ReverseAsync(new(10,106),cts.Token));
    }
}
