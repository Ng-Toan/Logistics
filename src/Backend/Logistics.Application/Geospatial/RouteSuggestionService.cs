using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Geospatial;
using Logistics.Domain.ValueObjects;

namespace Logistics.Application.Geospatial;

public sealed class RouteSuggestionService(IRouteCostMatrixService matrixService, IRoutingService routing,
    IServiceAreaValidator area, PrecedenceRouteSolver solver, RouteSuggestionOptions options)
{
    public async Task<RouteSuggestionResponse> SuggestAsync(RouteSuggestionRequest request, CancellationToken token)
    {
        var stops = Validate(request, options.EffectiveMaxStops);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.DeadlineSeconds));
        try
        {
            var ct = deadline.Token;
            var coordinates = stops.Select(p => new GeoCoordinate(p.Coordinate.Latitude!.Value, p.Coordinate.Longitude!.Value)).ToArray();
            var original = await routing.CalculateAsync(coordinates, ct);
            var matrix = await matrixService.GetAsync(coordinates, ct); matrix.Validate(stops.Length);
            var pickupCount = stops.Count(p => p.Kind == "Pickup");
            var order = await Task.Run(() => solver.Solve(matrix, pickupCount, TimeSpan.FromMilliseconds(options.SolverMilliseconds), ct), ct);
            var proposed = order.Select(i => stops[i]).ToArray();
            var changed = !order.SequenceEqual(Enumerable.Range(0, stops.Length));
            var candidate = changed ? await routing.CalculateAsync(order.Select(i => coordinates[i]).ToArray(), ct) : original;
            ct.ThrowIfCancellationRequested();
            ValidateRoute(original); ValidateRoute(candidate);
            RouteLegMapping.ValidateAndMap(original, stops.Length); RouteLegMapping.ValidateAndMap(candidate, stops.Length);
            var improved = PrecedenceRouteSolver.Better(candidate.DurationSeconds, candidate.DistanceMeters, original.DurationSeconds, original.DistanceMeters);
            if (!improved) { candidate = original; proposed = stops; }
            var originalChecks = Checks(stops, ct); var proposedChecks = proposed.Select(p => originalChecks.Single(c => c.Id == p.Id)).ToArray();
            RouteResponse ToDto(RouteCalculationResult result, StopAreaCheckDto[] checks) => new(result.DistanceMeters, result.DurationSeconds,
                new("LineString", result.Geometry.Select(p => new[] { p.Longitude, p.Latitude }).ToArray()), checks.Select(c => c.Check).ToArray())
                { Legs = RouteLegMapping.ValidateAndMap(result, checks.Length) };
            return new(stops.Select(p => p.Id).ToArray(), proposed.Select(p => p.Id).ToArray(), ToDto(original, originalChecks), ToDto(candidate, proposedChecks),
                originalChecks, proposedChecks, candidate.DurationSeconds - original.DurationSeconds, candidate.DistanceMeters - original.DistanceMeters, improved,
                stops.Length <= 12 ? "DP trên ma trận có hướng; xác nhận bằng OSRM Route" : "Heuristic có giới hạn; xác nhận bằng OSRM Route",
                options.EffectiveMaxStops, improved ? "Có đề xuất cải thiện thời gian di chuyển dự kiến." : "Chưa tìm được tuyến tốt hơn.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new GeoProviderException(GeoFailure.Timeout); }
    }
    public static SuggestionStopDto[] Validate(RouteSuggestionRequest request, int maxStops)
    {
        if (request.Stops is not { Count: >= 2 } points || points.Count > maxStops)
            throw new BadRequestException($"Đề xuất tuyến cần 2 đến {maxStops} điểm.");
        var ids = new HashSet<Guid>(); var deliveries = false; var pickups = 0; var deliveryCount = 0;
        foreach (var point in points)
        {
            if (point is null || point.Id == Guid.Empty || !ids.Add(point.Id) || point.Kind is not ("Pickup" or "Delivery") ||
                point.Coordinate?.Latitude is not double lat || point.Coordinate.Longitude is not double lon || !double.IsFinite(lat) || !double.IsFinite(lon) || lat is < -90 or > 90 || lon is < -180 or > 180)
                throw new BadRequestException("ID, loại điểm hoặc tọa độ đề xuất không hợp lệ.");
            if (point.Kind == "Delivery") { deliveries = true; deliveryCount++; }
            else { if (deliveries) throw new BadRequestException("Tất cả điểm lấy phải nằm trước điểm giao."); pickups++; }
        }
        if (pickups == 0 || deliveryCount == 0) throw new BadRequestException("Cần ít nhất một điểm lấy và một điểm giao.");
        if (points.All(p => p.Coordinate.Latitude == points[0].Coordinate.Latitude && p.Coordinate.Longitude == points[0].Coordinate.Longitude))
            throw new BadRequestException("Tất cả điểm cùng tọa độ; không có quãng đường để đề xuất.");
        return points.ToArray();
    }
    private StopAreaCheckDto[] Checks(SuggestionStopDto[] stops, CancellationToken token) => stops.Select(p =>
    {
        token.ThrowIfCancellationRequested(); var check = area.Validate(new(p.Coordinate.Latitude!.Value, p.Coordinate.Longitude!.Value));
        return new StopAreaCheckDto(p.Id, new(p.Coordinate, check.IsInServiceArea, check.Warning, check.BoundaryVersion));
    }).ToArray();
    private static void ValidateRoute(RouteCalculationResult result)
    {
        if (!double.IsFinite(result.DistanceMeters) || result.DistanceMeters < 0 || !double.IsFinite(result.DurationSeconds) || result.DurationSeconds < 0 || result.Geometry is not { Count: >= 2 } || result.Geometry.Any(p => p is null))
            throw new GeoProviderException(GeoFailure.InvalidResponse);
    }
}
