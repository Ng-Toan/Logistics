using System.Globalization;
using System.Text.RegularExpressions;
using Logistics.Contracts.Geospatial;

namespace Logistics.Admin.Wpf.Services.Maps;

public sealed record GeoSearchTiming(double HttpMilliseconds, long ResponseTimestamp, double? PhotonMilliseconds, string CacheStatus)
{
    public static GeoSearchTiming FromHeader(double httpMilliseconds, long timestamp, string header)
    {
        var cache = Regex.Match(header, "geocoding-cache;desc=\"(hit|miss|coalesced)\"");
        var photon = Regex.Match(header, @"(?:^|,)\s*photon;dur=([0-9]+(?:\.[0-9]+)?)\s*(?:,|$)");
        double? duration = photon.Success && double.TryParse(photon.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number) ? number : null;
        return new(httpMilliseconds, timestamp, duration, cache.Success ? cache.Groups[1].Value : "unknown");
    }
}
public sealed record MeasuredGeocodeResponse(GeocodeResponse Response, GeoSearchTiming Timing);
public interface IMeasuredGeocodingClient
{
    Task<MeasuredGeocodeResponse> GeocodeMeasuredAsync(GeocodeRequest request, CancellationToken cancellationToken);
}
