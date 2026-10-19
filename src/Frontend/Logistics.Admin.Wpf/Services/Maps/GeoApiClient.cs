using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Contracts.Geospatial;

namespace Logistics.Admin.Wpf.Services.Maps;

public sealed class GeoApiClient(HttpClient httpClient, IAuthenticationSession session) : IGeoApiClient, IMeasuredGeocodingClient, IReverseGeoApiClient
{
    public async Task<GeocodeResponse> ReverseAsync(CoordinateDto coordinate, CancellationToken cancellationToken)
    {
        if (!IsValidCoordinate(coordinate)) throw new GeoApiException(GeoApiFailure.InvalidInput);
        var result = await SendAsync<GeocodeResponse>("api/geo/reverse", coordinate, cancellationToken).ConfigureAwait(false);
        if (result.Candidates is null || result.Candidates.Any(item => item is null
            || string.IsNullOrWhiteSpace(item.DisplayName) || !IsValidCoordinate(item.Coordinate)))
            throw new GeoApiException(GeoApiFailure.InvalidResponse);
        return result;
    }

    // Current osrm-routed --max-viaroute-size default; Compose does not override it.
    public const int MaxRoutePoints = 500;
    public async Task<RouteResponse> CalculateRouteAsync(RouteRequest request, CancellationToken cancellationToken)
    {
        if (request.Coordinates is not { Count: >= 2 and <= MaxRoutePoints } points || points.Any(p => !IsValidCoordinate(p)))
            throw new GeoApiException(GeoApiFailure.InvalidInput);
        var result = await SendAsync<RouteResponse>("api/geo/routes", request, cancellationToken);
        ValidateRouteResponse(result, points);
        return result;
    }

    public static void ValidateRouteResponse(RouteResponse result, IReadOnlyList<CoordinateDto> points)
    {
        if (result is null || !double.IsFinite(result.DistanceMeters) || result.DistanceMeters < 0
            || !double.IsFinite(result.DurationSeconds) || result.DurationSeconds < 0
            || result.Geometry?.Type != "LineString" || result.Geometry.Coordinates is not { Count: >= 2 } coordinates
            || coordinates.Any(p => p is not { Length: 2 } || !double.IsFinite(p[0]) || !double.IsFinite(p[1])
                || p[0] is < -180 or > 180 || p[1] is < -90 or > 90)
            )
            throw new GeoApiException(GeoApiFailure.InvalidResponse);
        MatchRouteChecks(result, points);
        if (!RouteLegValidation.IsValid(result.DistanceMeters, result.DurationSeconds, result.Legs, points.Count))
            throw new GeoApiException(GeoApiFailure.InvalidResponse);
    }

    public static ServiceAreaResponse[] MatchRouteChecks(RouteResponse result, IReadOnlyList<CoordinateDto> points)
    {
        // Backend returns one check per occurrence. Consume each check once.
        var checks = result.ServiceAreaChecks;
        if (checks is null || checks.Count != points.Count || checks.Any(c => c is null || !IsValidCoordinate(c.Coordinate)))
            throw new GeoApiException(GeoApiFailure.InvalidResponse);
        var used = new bool[checks.Count];
        var ordered = new ServiceAreaResponse[points.Count];
        for (var i = 0; i < points.Count; i++)
        {
            var match = -1;
            for (var j = 0; j < checks.Count; j++)
                if (!used[j] && SameCoordinate(checks[j].Coordinate, points[i])) { match = j; break; }
            if (match < 0) throw new GeoApiException(GeoApiFailure.InvalidResponse);
            used[match] = true; ordered[i] = checks[match];
        }
        return ordered;
    }

    public static bool SameCoordinate(CoordinateDto first, CoordinateDto second) =>
        first.Latitude == second.Latitude && first.Longitude == second.Longitude;

    public async Task<GeocodeResponse> GeocodeAsync(GeocodeRequest request, CancellationToken cancellationToken)
        => (await GeocodeMeasuredAsync(request, cancellationToken)).Response;

    public async Task<MeasuredGeocodeResponse> GeocodeMeasuredAsync(GeocodeRequest request, CancellationToken cancellationToken)
    {
        GeoSearchTiming? timing = null;
        var result = await SendAsync<GeocodeResponse>("api/geo/geocode", request, cancellationToken, (response, elapsed, timestamp) =>
            timing = GeoSearchTiming.FromHeader(elapsed, timestamp,
                response.Headers.TryGetValues("Server-Timing", out var values) ? string.Join(",", values) : "")).ConfigureAwait(false);
        if (result.Candidates is null || result.Candidates.Any(item => item is null
            || string.IsNullOrWhiteSpace(item.DisplayName) || !IsValidCoordinate(item.Coordinate)))
            throw new GeoApiException(GeoApiFailure.InvalidResponse);
        return new(result, timing!);
    }

    public async Task<ServiceAreaResponse> ValidateServiceAreaAsync(CoordinateDto coordinate, CancellationToken cancellationToken)
    {
        if (!IsValidCoordinate(coordinate)) throw new GeoApiException(GeoApiFailure.InvalidInput);
        var result = await SendAsync<ServiceAreaResponse>("api/geo/service-area/validate", coordinate, cancellationToken);
        if (!IsValidCoordinate(result.Coordinate) || result.Coordinate.Latitude != coordinate.Latitude
            || result.Coordinate.Longitude != coordinate.Longitude)
            throw new GeoApiException(GeoApiFailure.InvalidResponse);
        return result;
    }

    public static bool IsValidCoordinate(CoordinateDto? coordinate) =>
        coordinate?.Latitude is double lat && coordinate.Longitude is double lon
        && double.IsFinite(lat) && double.IsFinite(lon) && lat is >= -90 and <= 90 && lon is >= -180 and <= 180;

    internal async Task<T> SendAsync<T>(string path, object body, CancellationToken cancellationToken,
        Action<HttpResponseMessage, double, long>? received = null, int? timeoutSeconds = null)
    {
        if (string.IsNullOrWhiteSpace(session.AccessToken))
            throw new GeoApiException(GeoApiFailure.SessionExpired);
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        request.Content = JsonContent.Create(body);
        // Geocoding may take up to 30 seconds at the backend. Other map requests keep their previous 20-second budget.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds ?? (path is "api/geo/geocode" or "api/geo/reverse" ? 40 : 20)));
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        HttpStatusCode? receivedStatus = null;
        try
        {
            using var response = await httpClient.SendAsync(request, deadline.Token).ConfigureAwait(false);
            receivedStatus = response.StatusCode;
            var timestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            received?.Invoke(response, System.Diagnostics.Stopwatch.GetElapsedTime(start, timestamp).TotalMilliseconds, timestamp);
            if (!response.IsSuccessStatusCode)
            {
                var problem = await ApiProblemDetails.ReadAsync(response, deadline.Token).ConfigureAwait(false);
                // Use known ProblemDetails codes; never display arbitrary provider/exception text.
                var failure = response.StatusCode switch
                {
                    HttpStatusCode.BadRequest => GeoApiFailure.InvalidInput,
                    HttpStatusCode.Unauthorized => GeoApiFailure.SessionExpired,
                    HttpStatusCode.Forbidden => GeoApiFailure.Forbidden,
                    HttpStatusCode.UnprocessableEntity => problem.Code == "NoRoute" ? GeoApiFailure.NoRoute : GeoApiFailure.InvalidInput,
                    HttpStatusCode.ServiceUnavailable => GeoApiFailure.ServiceAreaUnavailable,
                    HttpStatusCode.GatewayTimeout or HttpStatusCode.RequestTimeout => GeoApiFailure.Timeout,
                    HttpStatusCode.BadGateway => problem.Code switch
                    {
                        "Connection" => GeoApiFailure.Connection,
                        "Timeout" => GeoApiFailure.Timeout,
                        "InvalidResponse" => GeoApiFailure.InvalidResponse,
                        _ => GeoApiFailure.Provider
                    },
                    _ => GeoApiFailure.Server
                };
                throw new GeoApiException(failure, response.StatusCode);
            }
            return await response.Content.ReadFromJsonAsync<T>(cancellationToken: deadline.Token).ConfigureAwait(false)
                ?? throw new GeoApiException(GeoApiFailure.InvalidResponse);
        }
        catch (GeoApiException error)
        { error.ElapsedMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds; throw; }
        catch (AuthenticationRefreshException error)
        { throw TimedFailure(error.Failure switch { AuthenticationRefreshFailure.Timeout => GeoApiFailure.Timeout, AuthenticationRefreshFailure.Connection => GeoApiFailure.Connection, _ => GeoApiFailure.Provider }); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw TimedFailure(GeoApiFailure.Timeout); }
        catch (HttpRequestException) { throw TimedFailure(GeoApiFailure.Connection); }
        catch (JsonException) { throw TimedFailure(GeoApiFailure.InvalidResponse); }
        catch (NotSupportedException) { throw TimedFailure(GeoApiFailure.InvalidResponse); }
        GeoApiException TimedFailure(GeoApiFailure failure) => new(failure, receivedStatus) { ElapsedMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds };
    }
}
