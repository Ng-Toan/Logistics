using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Geospatial;
using Logistics.Domain.ValueObjects;

namespace Logistics.Application.Geospatial;

public sealed class GeoApplicationService(
    IGeocodingService geocodingService,
    IRoutingService routingService,
    IServiceAreaValidator serviceAreaValidator, IReverseGeocodingService? reverseGeocoding = null)
{
    public async Task<GeocodeResponse> ReverseAsync(CoordinateDto coordinate, CancellationToken cancellationToken)
    {
        var point = ToCoordinate(coordinate);
        if (reverseGeocoding is null) throw new GeoProviderException(GeoFailure.Connection);
        var results = await reverseGeocoding.ReverseAsync(point, cancellationToken);
        return new(results.Select(result => new GeocodingCandidateDto(
            result.DisplayName, ToDto(result.Coordinate), result.City, result.Country)).ToArray());
    }

    public async Task<GeocodeResponse> GeocodeAsync(GeocodeRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Address) || request.Address.Length > 1000)
            throw new BadRequestException("Địa chỉ phải có nội dung và không quá 1000 ký tự.");
        var results = await geocodingService.GeocodeAsync(request.Address.Trim(), cancellationToken);
        return new(results.Select(result => new GeocodingCandidateDto(
            result.DisplayName, ToDto(result.Coordinate), result.City, result.Country)).ToArray());
    }

    public ServiceAreaResponse Validate(CoordinateDto coordinate)
    {
        var result = serviceAreaValidator.Validate(ToCoordinate(coordinate));
        if (result.IsInServiceArea is null)
            throw new GeoProviderException(GeoFailure.ServiceAreaUnavailable);
        return ToResponse(result);
    }

    public async Task<RouteResponse> CalculateAsync(RouteRequest request, CancellationToken cancellationToken)
    {
        if (request.Coordinates is null || request.Coordinates.Count < 2)
            throw new BadRequestException("Tuyến đường cần ít nhất hai tọa độ.");
        var points = request.Coordinates.Select(ToCoordinate).ToArray();
        var result = await routingService.CalculateAsync(points, cancellationToken);
        return new(result.DistanceMeters, result.DurationSeconds,
            new("LineString", result.Geometry.Select(point => new[] { point.Longitude, point.Latitude }).ToArray()),
            points.Select(point => ToResponse(serviceAreaValidator.Validate(point))).ToArray())
        { Legs = RouteLegMapping.ValidateAndMap(result, points.Length) };
    }

    private static GeoCoordinate ToCoordinate(CoordinateDto? point)
    {
        if (point?.Latitude is null || point.Longitude is null)
            throw new BadRequestException("Mỗi tọa độ phải có Latitude và Longitude.");
        try { return new(point.Latitude.Value, point.Longitude.Value); }
        catch (ArgumentOutOfRangeException) { throw new BadRequestException("Tọa độ nằm ngoài phạm vi hợp lệ."); }
    }

    private static CoordinateDto ToDto(GeoCoordinate point) => new() { Latitude = point.Latitude, Longitude = point.Longitude };
    private static ServiceAreaResponse ToResponse(ServiceAreaResult result) =>
        new(ToDto(result.Coordinate), result.IsInServiceArea, result.Warning, result.BoundaryVersion);
}
