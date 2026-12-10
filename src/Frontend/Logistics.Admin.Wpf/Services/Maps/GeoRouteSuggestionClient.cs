using System.Net.Http;
using Logistics.Contracts.Geospatial;

namespace Logistics.Admin.Wpf.Services.Maps;

// Dedicated HttpClient/deadline: manual route and geocoding budgets stay unchanged.
public sealed class GeoRouteSuggestionClient(HttpClient http, IAuthenticationSession session) : IGeoRouteSuggestionClient
{
    public async Task<RouteOriginDto?> ReadCompanyDepotAsync(CancellationToken token) =>
        await new GeoApiClient(http, session).SendAsync<RouteOriginDto>("api/geo/company-depot", new { }, token);
    public async Task<RouteSuggestionResponse> SuggestAsync(RouteSuggestionRequest request, CancellationToken token)
    {
        var result = await new GeoApiClient(http, session).SendAsync<RouteSuggestionResponse>("api/geo/routes/suggest", request, token, timeoutSeconds: 70);
        Validate(result, request.Stops ?? []); return result;
    }
    public static void Validate(RouteSuggestionResponse result, IReadOnlyList<SuggestionStopDto> stops)
    {
        void Require([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool condition) { if (!condition) throw new GeoApiException(GeoApiFailure.InvalidResponse); }
        Require(result is not null && stops.Count >= 2 && result.OriginalOrder is not null && result.ProposedOrder is not null);
        Require(result!.OriginalOrder.SequenceEqual(stops.Select(p => p.Id)) && result.ProposedOrder.Count == stops.Count &&
            result.ProposedOrder.Distinct().Count() == stops.Count && result.ProposedOrder.All(id => stops.Any(p => p.Id == id)) &&
            (result.Origin is not null || result.ProposedOrder[0] == stops[0].Id));
        Require(result.Origin is null ? result.Scope == "ServiceStopsOnly" :
            result.Scope == "OriginAndServiceStops" && result.Origin.Verified && GeoApiClient.IsValidCoordinate(result.Origin.Coordinate));
        var proposed = result.ProposedOrder.Select(id => stops.Single(p => p.Id == id)).ToArray();
        var seenDelivery = false;
        foreach (var p in proposed) { if (p.Kind == "Delivery") seenDelivery = true; else Require(p.Kind == "Pickup" && !seenDelivery); }
        void ValidatePlan(RouteResponse route, IReadOnlyList<StopAreaCheckDto> checks, IReadOnlyList<SuggestionStopDto> plan)
        {
            var coordinates = (result.Origin is null ? Enumerable.Empty<CoordinateDto>() : [result.Origin.Coordinate!])
                .Concat(plan.Select(p => p.Coordinate)).ToArray();
            GeoApiClient.ValidateRouteResponse(route, coordinates);
            var offset = result.Origin is null ? 0 : 1;
            Require(checks is not null && checks.Count == plan.Count);
            for (var i = 0; i < plan.Count; i++)
                Require(checks![i] is not null && checks[i].Id == plan[i].Id && GeoApiClient.IsValidCoordinate(checks[i].Check?.Coordinate) &&
                    GeoApiClient.SameCoordinate(checks[i].Check.Coordinate, plan[i].Coordinate) &&
                    route.ServiceAreaChecks[i + offset].IsInServiceArea == checks[i].Check.IsInServiceArea &&
                    GeoApiClient.SameCoordinate(route.ServiceAreaChecks[i + offset].Coordinate, plan[i].Coordinate));
        }
        ValidatePlan(result.OriginalRoute, result.OriginalAreaChecks, stops); ValidatePlan(result.ProposedRoute, result.ProposedAreaChecks, proposed);
        var seconds = result.ProposedRoute.DurationSeconds - result.OriginalRoute.DurationSeconds;
        var meters = result.ProposedRoute.DistanceMeters - result.OriginalRoute.DistanceMeters;
        Require(double.IsFinite(result.DurationDeltaSeconds) && double.IsFinite(result.DistanceDeltaMeters) && Math.Abs(result.DurationDeltaSeconds - seconds) <= .000001 && Math.Abs(result.DistanceDeltaMeters - meters) <= .000001);
        var improved = seconds < -.000001 || Math.Abs(seconds) <= .000001 && meters < -.000001;
        Require(improved == result.IsImproved && (improved || result.ProposedOrder.SequenceEqual(result.OriginalOrder) && Math.Abs(seconds) <= .000001 && Math.Abs(meters) <= .000001));
    }
}
