using Logistics.Application.Geospatial;
using Logistics.Infrastructure.Geospatial;
using Microsoft.Extensions.Options;
using System.Net;

namespace Logistics.UnitTests.Geospatial;

public class GeocodingCacheTests
{
    private static GeocodingCacheKey Key(string query = "Chợ Bến Thành", int limit = 10, string url = "https://provider.test/") => new(GeocodingCache.Normalize(query), url, limit);
    private static GeocodingFetch Value => new([new("test", new(10.77,106.69), null, null)], 123);
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task NormalizationPreservesVietnameseAndParametersArePartOfKey()
    {
        using var cache = new GeocodingCache(TimeProvider.System, 10, TimeSpan.FromMinutes(5), 2);
        int calls = 0; Task<GeocodingFetch> Fetch(CancellationToken _) { calls++; return Task.FromResult(Value); }
        Assert.Equal("Chợ Bến Thành", GeocodingCache.Normalize(" \tChợ  Bến\n Thành "));
        Assert.Equal("miss", (await cache.GetAsync(Key(), Fetch, default)).CacheStatus);
        Assert.Equal("hit", (await cache.GetAsync(Key("  Chợ  Bến Thành "), Fetch, default)).CacheStatus);
        await cache.GetAsync(Key("Cho Ben Thanh"), Fetch, default);
        await cache.GetAsync(Key(limit:5), Fetch, default);
        await cache.GetAsync(Key(url:"https://other.test/"), Fetch, default);
        Assert.Equal(4,calls); Assert.DoesNotContain("Chợ",Key().ToString());
    }

    [Fact]
    public async Task TtlCapacityEmptyResultsAndReturnedCollectionsAreBounded()
    {
        var clock = new Clock(); using var cache = new GeocodingCache(clock, 2, TimeSpan.FromSeconds(5), 2);
        int calls=0; Task<GeocodingFetch> Fetch(CancellationToken _) { calls++; return Task.FromResult(new GeocodingFetch([],12)); }
        await cache.GetAsync(Key("one"),Fetch,default); clock.Now+=TimeSpan.FromSeconds(1);
        await cache.GetAsync(Key("two"),Fetch,default); clock.Now+=TimeSpan.FromSeconds(1);
        await cache.GetAsync(Key("three"),Fetch,default);
        Assert.Equal("miss",(await cache.GetAsync(Key("one"),Fetch,default)).CacheStatus);
        Assert.Equal("hit",(await cache.GetAsync(Key("one"),Fetch,default)).CacheStatus);
        clock.Now+=TimeSpan.FromSeconds(5);
        Assert.Equal("miss",(await cache.GetAsync(Key("one"),Fetch,default)).CacheStatus);
        Assert.Equal(5,calls);
    }

    [Fact]
    public async Task ConcurrentQueriesShareProviderAndOneCancelledWaiterDoesNotCancelOthers()
    {
        using var cache = new GeocodingCache(TimeProvider.System,10,TimeSpan.FromMinutes(1),2);
        var pending = new TaskCompletionSource<GeocodingFetch>(); int calls=0; CancellationToken providerToken=default;
        Task<GeocodingFetch> Fetch(CancellationToken token) { calls++; providerToken=token; return pending.Task; }
        using var caller = new CancellationTokenSource();
        var first=cache.GetAsync(Key(),Fetch,caller.Token);
        var others=Enumerable.Range(0,20).Select(_=>cache.GetAsync(Key(),Fetch,default)).ToArray();
        caller.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>first);
        Assert.False(providerToken.IsCancellationRequested);
        pending.SetResult(Value); var results=await Task.WhenAll(others);
        Assert.Equal(1,calls); Assert.All(results,r=>Assert.Equal("coalesced",r.CacheStatus));
        var hit=await cache.GetAsync(Key(),Fetch,default); Assert.Equal("hit",hit.CacheStatus); Assert.Null(hit.PhotonMilliseconds);
        Assert.True(((IList<GeocodingResult>)hit.Results).IsReadOnly);
    }

    [Theory]
    [InlineData(GeoFailure.Http)]
    [InlineData(GeoFailure.Timeout)]
    [InlineData(GeoFailure.InvalidResponse)]
    public async Task ProviderErrorsAreNotCachedOrRetried(GeoFailure failure)
    {
        using var cache = new GeocodingCache(TimeProvider.System,10,TimeSpan.FromMinutes(1),2);
        int calls=0;
        Task<GeocodingFetch> Fetch(CancellationToken _) { calls++; throw new GeoProviderException(failure); }
        await Assert.ThrowsAsync<GeoProviderException>(()=>cache.GetAsync(Key(),Fetch,default));
        Assert.Equal(1,calls);
        await Assert.ThrowsAsync<GeoProviderException>(()=>cache.GetAsync(Key(),Fetch,default)); Assert.Equal(2,calls);
    }

    [Fact]
    public async Task AllWaitersCancelProviderAndNewRequestDoesNotJoinCancelledFlight()
    {
        using var cache = new GeocodingCache(TimeProvider.System,10,TimeSpan.FromMinutes(1),2);
        var ignoredCancellation = new TaskCompletionSource<GeocodingFetch>(); int calls=0; CancellationToken providerToken=default;
        Task<GeocodingFetch> Fetch(CancellationToken t) { calls++; providerToken=t; return calls==1 ? ignoredCancellation.Task : Task.FromResult(Value); }
        using var cts = new CancellationTokenSource(); var first=cache.GetAsync(Key(),Fetch,cts.Token);
        cts.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>first); Assert.True(providerToken.IsCancellationRequested);
        var next=cache.GetAsync(Key(),Fetch,default); Assert.Equal(1,calls);
        ignoredCancellation.SetResult(Value); var result=await next;
        Assert.Equal("miss",result.CacheStatus); Assert.Equal(2,calls);
    }

    [Fact]
    public async Task DistinctInFlightQueriesAreLimitedAndWaitingRequestsCanCancel()
    {
        using var cache = new GeocodingCache(TimeProvider.System,10,TimeSpan.FromMinutes(1),1);
        var pending=new TaskCompletionSource<GeocodingFetch>(); int calls=0;
        Task<GeocodingFetch> Fetch(CancellationToken _) { calls++; return pending.Task; }
        var first=cache.GetAsync(Key("first"),Fetch,default);
        using var cancel=new CancellationTokenSource(); var second=cache.GetAsync(Key("second"),Fetch,cancel.Token);
        Assert.Equal(1,calls); cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>second);
        pending.SetResult(Value); await first; Assert.Equal(1,calls);
    }

    [Fact]
    public async Task PhotonServicesUseSameCacheButKeepDiagnosticsPerRequest()
    {
        using var cache=new GeocodingCache(TimeProvider.System,10,TimeSpan.FromMinutes(1),2);
        using var handler=new Handler(); using var http=new HttpClient(handler){BaseAddress=new("https://provider.test/")};
        var first=new GeocodingDiagnostics(); var second=new GeocodingDiagnostics();
        await new PhotonGeocodingService(http,Options.Create(new GeoOptions()),cache,first).GeocodeAsync("  Chợ Bến   Thành ",default);
        await new PhotonGeocodingService(http,Options.Create(new GeoOptions()),cache,second).GeocodeAsync("Chợ Bến Thành",default);
        Assert.Equal(1,handler.Calls); Assert.Equal("miss",first.Last!.CacheStatus); Assert.Equal("hit",second.Last!.CacheStatus);
        Assert.DoesNotContain("Chợ",first.ServerTiming); Assert.Contains("photon;dur=",first.ServerTiming); Assert.DoesNotContain("photon",second.ServerTiming);
    }
    private sealed class Handler : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken t)
        { Calls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("{\"features\":[]}")}); }
    }
}
