using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Geospatial;

namespace Logistics.UnitTests.Geospatial;

public class GeocodingLatencyTests
{
    [Theory]
    [InlineData("geocoding-cache;desc=\"miss\", photon;dur=123.456", "miss", 123.456)]
    [InlineData("geocoding-cache;desc=\"hit\"", "hit", null)]
    [InlineData("geocoding-cache;desc=\"coalesced\", photon;dur=100", "coalesced", 100.0)]
    [InlineData("photon;dur=NaN, geocoding-cache;desc=\"untrusted\"", "unknown", null)]
    [InlineData("photon;dur=-5", "unknown", null)]
    public void TimingHeadersAreParsedWithoutEchoingArbitraryData(string header,string cache,double? photon)
    {
        var result=GeoSearchTiming.FromHeader(10,Stopwatch.GetTimestamp(),header);
        Assert.Equal(cache,result.CacheStatus); Assert.Equal(photon,result.PhotonMilliseconds);
    }

    [Fact]
    public async Task ClientMeasuresSingleRequestAndIncludesBodyReceiveButNoAutomaticRetry()
    {
        using var handler=new Handler(); using var http=new HttpClient(handler){BaseAddress=new("https://api.test/")};
        var client=new GeoApiClient(http,new Session());
        var result=await client.GeocodeMeasuredAsync(new(){Address="test"},default);
        Assert.Equal(1,handler.Calls); Assert.True(result.Timing.HttpMilliseconds>=20);
        Assert.Equal("miss",result.Timing.CacheStatus); Assert.Equal(123.456,result.Timing.PhotonMilliseconds);
        Assert.True(Stopwatch.GetElapsedTime(result.Timing.ResponseTimestamp).TotalMilliseconds>=0);
        handler.Fail=true;
        await Assert.ThrowsAsync<GeoApiException>(()=>client.GeocodeMeasuredAsync(new(){Address="test"},default));
        Assert.Equal(2,handler.Calls);
    }

    [Fact]
    public async Task ResultsPublishWithoutWaitingForAnyAreaCheckAndBusyUiCanContinueWhileAwaiting()
    {
        var api=new Fake(); using var model=new MapTestViewModel(api){Address="test"};
        var running=model.SearchAsync(); Assert.True(model.IsSearching); Assert.False(running.IsCompleted);
        model.Address="input still editable"; await model.SearchAsync(); Assert.Equal(1,api.Calls);
        api.Completion.SetResult(new(new([MapTestViewModelTests.BenThanh]),new(100,Stopwatch.GetTimestamp(),90,"miss")));
        await running; Assert.Single(model.Candidates); Assert.Equal(0,api.AreaCalls);
        Assert.Null(model.SelectedResult); Assert.Contains("chờ frame",model.SearchTimingText);
        model.MarkSearchRendered(model.SearchRenderVersion); Assert.DoesNotContain("chờ frame",model.SearchTimingText);
        model.SelectedResult=model.Candidates[0]; Assert.Equal(1,api.AreaCalls); Assert.True(model.IsValidating);
    }

    [Fact]
    public async Task LateMeasuredResponseCannotReplaceMapPreviewOrCurrentTiming()
    {
        var api=new Fake(); using var model=new MapTestViewModel(api){Address="test"};
        var running=model.SearchAsync(); model.MapPickEnabled=true; model.SelectMapPoint(MapTestViewModelTests.DiAn.Coordinate);
        api.Completion.SetResult(new(new([MapTestViewModelTests.BenThanh]),new(100,Stopwatch.GetTimestamp(),90,"miss")));
        await running; Assert.Empty(model.Candidates); Assert.Equal("Chọn trên bản đồ",model.PreviewSource);
        Assert.Equal("Chưa có số đo tìm kiếm.",model.SearchTimingText);
    }
    private sealed class Fake : IGeoApiClient, IMeasuredGeocodingClient
    {
        public int Calls,AreaCalls;
        public TaskCompletionSource<MeasuredGeocodeResponse> Completion=new();
        public Task<MeasuredGeocodeResponse> GeocodeMeasuredAsync(GeocodeRequest r,CancellationToken t){Calls++;return Completion.Task;}
        public Task<GeocodeResponse> GeocodeAsync(GeocodeRequest r,CancellationToken t)=>throw new NotSupportedException();
        public Task<ServiceAreaResponse> ValidateServiceAreaAsync(CoordinateDto c,CancellationToken t){AreaCalls++;return new TaskCompletionSource<ServiceAreaResponse>().Task;}
        public Task<RouteResponse> CalculateRouteAsync(RouteRequest r,CancellationToken t)=>throw new NotSupportedException();
    }
    private sealed class Handler : HttpMessageHandler
    {
        public int Calls; public bool Fail;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Calls++; await Task.Delay(25,token);
            var response=new HttpResponseMessage(Fail?HttpStatusCode.BadGateway:HttpStatusCode.OK){Content=JsonContent.Create(new GeocodeResponse([MapTestViewModelTests.BenThanh]))};
            response.Headers.TryAddWithoutValidation("Server-Timing","geocoding-cache;desc=\"miss\", photon;dur=123.456"); return response;
        }
    }
    private sealed class Session : IAuthenticationSession
    {
        public long? AccountId=>1;
        public string? Username=>"test";
        public string? Role=>"Admin";
        public string? AccessToken=>"test-token";
        public DateTimeOffset? AccessTokenExpiresAt=>DateTimeOffset.UtcNow.AddMinutes(5);
        public string? RefreshToken=>null;
        public DateTimeOffset? RefreshTokenExpiresAt=>null;
        public bool IsAuthenticated=>true;
        public void Set(LoginResponse response)=>throw new NotSupportedException();
        public void Update(CurrentUserResponse response)=>throw new NotSupportedException();
        public void Clear(){}
    }
}
