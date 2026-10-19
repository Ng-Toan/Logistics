using Logistics.Application.Geospatial;

namespace Logistics.Infrastructure.Geospatial;

public sealed record GeocodingCacheKey(string Query, string BaseUrl, int Limit, string Operation = "forward")
{
    public override string ToString() => "GeocodingCacheKey (query omitted)";
}
public sealed record GeocodingFetch(IReadOnlyList<GeocodingResult> Results, double PhotonMilliseconds);
public sealed record GeocodingCacheResult(IReadOnlyList<GeocodingResult> Results, string CacheStatus, double? PhotonMilliseconds);

// One bounded process cache, shared by transient typed HttpClients. Errors are never retained.
public sealed class GeocodingCache(TimeProvider clock, int capacity, TimeSpan ttl, int concurrentQueries) : IDisposable
{
    private sealed record Cached(GeocodingFetch Value, DateTimeOffset Expires);
    private sealed class Pending
    {
        public readonly TaskCompletionSource<GeocodingFetch> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly CancellationTokenSource Cancellation = new();
        public int Waiters;
        public bool Finished;
    }
    private readonly object _gate = new();
    private readonly Dictionary<GeocodingCacheKey, Cached> _cache = [];
    private readonly Dictionary<GeocodingCacheKey, Pending> _pending = [];
    private readonly SemaphoreSlim _slots = new(concurrentQueries, concurrentQueries);
    private bool _disposed;

    public static string Normalize(string address) => string.Join(' ', address.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public async Task<GeocodingCacheResult> GetAsync(GeocodingCacheKey key,
        Func<CancellationToken, Task<GeocodingFetch>> fetch, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Pending? pending; bool owner = false;
        Task? cancelledFlight = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (TryCached(key, out var hit)) return new(hit!.Results, "hit", null);
            if (_pending.TryGetValue(key, out pending))
            {
                if (pending.Cancellation.IsCancellationRequested) cancelledFlight = pending.Completion.Task;
                else pending.Waiters++;
            }
        }
        if (cancelledFlight is not null)
        {
            try { await cancelledFlight.WaitAsync(token).ConfigureAwait(false); }
            catch (Exception) when (!token.IsCancellationRequested) { }
            return await GetAsync(key, fetch, token).ConfigureAwait(false);
        }
        if (pending is null)
        {
            await _slots.WaitAsync(token).ConfigureAwait(false);
            lock (_gate)
            {
                if (_disposed) { _slots.Release(); throw new ObjectDisposedException(nameof(GeocodingCache)); }
                if (TryCached(key, out var hit)) { _slots.Release(); return new(hit!.Results, "hit", null); }
                if (_pending.TryGetValue(key, out pending))
                {
                    _slots.Release();
                    if (pending.Cancellation.IsCancellationRequested) { cancelledFlight = pending.Completion.Task; pending = null; }
                }
                else { pending = new(); _pending.Add(key, pending); owner = true; }
                if (pending is not null) pending.Waiters++;
            }
        }
        if (cancelledFlight is not null)
        {
            try { await cancelledFlight.WaitAsync(token).ConfigureAwait(false); }
            catch (Exception) when (!token.IsCancellationRequested) { }
            return await GetAsync(key, fetch, token).ConfigureAwait(false);
        }
        System.Diagnostics.Debug.Assert(pending is not null);
        if (owner) _ = FetchAsync(key, pending, fetch);
        try
        {
            var result = await pending.Completion.Task.WaitAsync(token).ConfigureAwait(false);
            return new(result.Results, owner ? "miss" : "coalesced", result.PhotonMilliseconds);
        }
        finally
        {
            lock (_gate)
            {
                if (--pending.Waiters == 0)
                {
                    if (pending.Finished) pending.Cancellation.Dispose();
                    else pending.Cancellation.Cancel();
                }
            }
        }
    }

    private bool TryCached(GeocodingCacheKey key, out GeocodingFetch? value)
    {
        value = null;
        if (!_cache.TryGetValue(key, out var cached)) return false;
        if (cached.Expires <= clock.GetUtcNow()) { _cache.Remove(key); return false; }
        value = cached.Value; return true;
    }

    private async Task FetchAsync(GeocodingCacheKey key, Pending pending, Func<CancellationToken, Task<GeocodingFetch>> fetch)
    {
        GeocodingFetch? fetched = null; Exception? failure = null; bool cancelled = false;
        try
        {
            var result = await fetch(pending.Cancellation.Token).ConfigureAwait(false);
            result = result with { Results = Array.AsReadOnly(result.Results.ToArray()) };
            lock (_gate)
            {
                if (!_disposed && !pending.Cancellation.IsCancellationRequested)
                {
                    var now = clock.GetUtcNow();
                    foreach (var expired in _cache.Where(p => p.Value.Expires <= now).Select(p => p.Key).ToArray()) _cache.Remove(expired);
                    if (_cache.Count >= capacity) _cache.Remove(_cache.MinBy(p => p.Value.Expires).Key);
                    _cache[key] = new(result, now + ttl);
                }
            }
            fetched = result;
        }
        catch (OperationCanceledException) { cancelled = true; }
        catch (Exception error) { failure = error; }
        finally
        {
            lock (_gate)
            {
                _pending.Remove(key); pending.Finished = true;
                if (pending.Waiters == 0) pending.Cancellation.Dispose();
            }
            _slots.Release();
        }
        if (cancelled) pending.Completion.TrySetCanceled();
        else if (failure is not null) pending.Completion.TrySetException(failure);
        else pending.Completion.TrySetResult(fetched!);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true; _cache.Clear();
            foreach (var pending in _pending.Values) pending.Cancellation.Cancel();
        }
    }
}

public sealed class GeocodingDiagnostics
{
    public GeocodingCacheResult? Last { get; set; }
    public string ServerTiming => Last is null ? "" :
        $"geocoding-cache;desc=\"{Last.CacheStatus}\"" + (Last.PhotonMilliseconds is double duration
        ? FormattableString.Invariant($", photon;dur={duration:0.###}") : "");
}
