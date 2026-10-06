using Logistics.Domain.ValueObjects;

namespace Logistics.Application.Geospatial;

public interface IRouteCostMatrixService
{
    Task<RouteCostMatrix> GetAsync(IReadOnlyList<GeoCoordinate> points, CancellationToken cancellationToken);
}
public sealed record RouteCostMatrix(double?[][] Durations, double?[][] Distances)
{
    public void Validate(int size)
    {
        bool Valid(double?[][]? values) => values?.Length == size && values.All(row => row?.Length == size &&
            row.All(x => x is null || double.IsFinite(x.Value) && x.Value >= 0));
        if (!Valid(Durations) || !Valid(Distances)) throw new GeoProviderException(GeoFailure.InvalidResponse);
        for (var i = 0; i < size; i++) for (var j = 0; j < size; j++)
            if (Durations[i][j].HasValue != Distances[i][j].HasValue) throw new GeoProviderException(GeoFailure.InvalidResponse);
    }
}
