using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Geospatial;
using Logistics.Domain.ValueObjects;

namespace Logistics.Application.Geospatial;

public sealed class RouteSuggestionService(IRouteCostMatrixService matrixService, IRoutingService routing,
    IServiceAreaValidator area, PrecedenceRouteSolver solver, RouteSuggestionOptions options, CompanyDepotSource? depot = null)
{
    public RouteOriginDto CompanyDepot => depot?.Read() ?? new("CompanyDepot", "Kho công ty · Chùa Vạn Đức", null, null, false);
    public RouteOriginDto? ResolveOrigin(RouteSuggestionRequest request)
    {
        if (request.UseCompanyDepot && request.Origin is not null)
            throw new BadRequestException("Chỉ chọn một nguồn xuất phát.");
        return request.UseCompanyDepot ? CompanyDepot : request.Origin;
    }

    public Task<RouteSuggestionResponse> SuggestAsync(RouteSuggestionRequest request, CancellationToken token)
        => SuggestObservedAsync(request, null, token);

    public async Task<RouteSuggestionResponse> SuggestObservedAsync(RouteSuggestionRequest request, Action<string>? providerCall, CancellationToken token)
    {
        var origin = ResolveOrigin(request);
        if (origin is not null && (!origin.Verified || string.IsNullOrWhiteSpace(origin.VerificationSource) ||
            origin.Coordinate?.Latitude is not double lat || origin.Coordinate.Longitude is not double lon ||
            !double.IsFinite(lat) || !double.IsFinite(lon) || lat is < -90 or > 90 || lon is < -180 or > 180 || lat == 0 && lon == 0 ||
            origin.ReadyAt.HasValue && string.IsNullOrWhiteSpace(origin.ReadyAtSource)))
            throw new BadRequestException("Chưa đủ căn cứ xác minh điểm xuất phát/Kho Chùa Vạn Đức; cần xác nhận vị trí trên bản đồ và cấu hình.");
        var offset = origin is null ? 0 : 1;
        var maxStops = request.Optimize ? Math.Min(options.MaxStops, options.TableMaxStops - offset) : 500 - offset;
        var stops = Validate(request, maxStops, origin is not null);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.DeadlineSeconds));
        try
        {
            var ct = deadline.Token;
            var coordinates = (origin is null ? Enumerable.Empty<GeoCoordinate>() :
                [new GeoCoordinate(origin.Coordinate!.Latitude!.Value, origin.Coordinate.Longitude!.Value)])
                .Concat(stops.Select(p => new GeoCoordinate(p.Coordinate.Latitude!.Value, p.Coordinate.Longitude!.Value))).ToArray();
            providerCall?.Invoke("Route");
            var original = await routing.CalculateAsync(coordinates, ct);
            var pickupCount = stops.Count(p => p.Kind == "Pickup");
            var order = Enumerable.Range(0, coordinates.Length).ToArray();
            if (request.Optimize)
            {
                providerCall?.Invoke("Matrix");
                var matrix = await matrixService.GetAsync(coordinates, ct); matrix.Validate(coordinates.Length);
                order = await Task.Run(() => origin is null
                    ? solver.Solve(matrix, pickupCount, TimeSpan.FromMilliseconds(options.SolverMilliseconds), ct)
                    : solver.SolveFromOrigin(matrix, pickupCount, TimeSpan.FromMilliseconds(options.SolverMilliseconds), ct), ct);
            }
            var proposed = order.Skip(offset).Select(i => stops[i - offset]).ToArray();
            var changed = !order.SequenceEqual(Enumerable.Range(0, coordinates.Length));
            if (changed) providerCall?.Invoke("Route");
            var candidate = changed ? await routing.CalculateAsync(order.Select(i => coordinates[i]).ToArray(), ct) : original;
            ct.ThrowIfCancellationRequested();
            ValidateRoute(original); ValidateRoute(candidate);
            RouteLegMapping.ValidateAndMap(original, coordinates.Length); RouteLegMapping.ValidateAndMap(candidate, coordinates.Length);
            var improved = PrecedenceRouteSolver.Better(candidate.DurationSeconds, candidate.DistanceMeters, original.DurationSeconds, original.DistanceMeters);
            if (!improved) { candidate = original; proposed = stops; }
            var originalChecks = Checks(stops, ct); var proposedChecks = proposed.Select(p => originalChecks.Single(c => c.Id == p.Id)).ToArray();
            var originCheck = origin is null ? null : area.Validate(coordinates[0]);
            RouteResponse ToDto(RouteCalculationResult result, StopAreaCheckDto[] checks) => new(result.DistanceMeters, result.DurationSeconds,
                new("LineString", result.Geometry.Select(p => new[] { p.Longitude, p.Latitude }).ToArray()),
                (originCheck is null ? Enumerable.Empty<ServiceAreaResponse>() :
                    [new ServiceAreaResponse(origin!.Coordinate!, originCheck.IsInServiceArea, originCheck.Warning, originCheck.BoundaryVersion)])
                .Concat(checks.Select(c => c.Check)).ToArray())
                { Legs = RouteLegMapping.ValidateAndMap(result, coordinates.Length) };
            return new(stops.Select(p => p.Id).ToArray(), proposed.Select(p => p.Id).ToArray(), ToDto(original, originalChecks), ToDto(candidate, proposedChecks),
                originalChecks, proposedChecks, candidate.DurationSeconds - original.DurationSeconds, candidate.DistanceMeters - original.DistanceMeters, improved,
                !request.Optimize ? "FixedOrder" : coordinates.Length <= 12 ? "DP trên ma trận có hướng; xác nhận bằng OSRM Route" : "Heuristic có giới hạn; xác nhận bằng OSRM Route",
                maxStops, improved ? "Có đề xuất cải thiện thời gian di chuyển dự kiến." : "Chưa tìm được tuyến tốt hơn.")
            {
                Origin = origin, Scope = origin is null ? "ServiceStopsOnly" : "OriginAndServiceStops",
                OriginalOriginLeg = origin is null ? null : new(original.Legs![0].DistanceMeters, original.Legs[0].DurationSeconds),
                ProposedOriginLeg = origin is null ? null : new(candidate.Legs![0].DistanceMeters, candidate.Legs[0].DurationSeconds),
                Basis = Fingerprint(stops, origin)
            };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new GeoProviderException(GeoFailure.Timeout); }
    }
    public static string Fingerprint(IEnumerable<SuggestionStopDto> stops, RouteOriginDto? origin) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new { Stops = stops, Origin = origin, Policy = "origin-route-v1/time-distance" })));
    public static SuggestionStopDto[] Validate(RouteSuggestionRequest request, int maxStops, bool hasOrigin = false)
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
        if (!hasOrigin && points.All(p => p.Coordinate.Latitude == points[0].Coordinate.Latitude && p.Coordinate.Longitude == points[0].Coordinate.Longitude))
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
