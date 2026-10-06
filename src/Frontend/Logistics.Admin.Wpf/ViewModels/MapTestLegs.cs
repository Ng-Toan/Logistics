using System.Globalization;
using Logistics.Contracts.Geospatial;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed record MapRouteLegRow(Guid FromId, Guid ToId, string Endpoints, string Metrics, string Tooltip);

public sealed partial class MapTestViewModel
{
    private SuggestionStopDto[]? _routeStopSnapshot;
    public IReadOnlyList<MapRouteLegRow> RouteLegRows
    {
        get
        {
            if (RouteResult?.Legs is not { } legs || _routeStopSnapshot is null || !MatchesSnapshot(_routeStopSnapshot)) return [];
            var points = Points.ToDictionary(p => p.Id);
            return legs.Select(l =>
            {
                var from = points[_routeStopSnapshot[l.FromIndex].Id]; var to = points[_routeStopSnapshot[l.ToIndex].Id];
                return new MapRouteLegRow(from.Id, to.Id, $"{from.Label} → {to.Label}",
                    string.Create(CultureInfo.InvariantCulture, $"{l.DistanceMeters / 1000:0.##} km · {l.DurationSeconds / 60:0.##} phút"),
                    $"Từ: {from.Label} · {from.Name}\nĐến: {to.Label} · {to.Name}");
            }).ToArray();
        }
    }
    private void SetConfirmedRoute(RouteResponse result, IReadOnlyList<SuggestionStopDto> snapshot)
    {
        _routeStopSnapshot = snapshot.ToArray(); RouteResult = result; OnPropertyChanged(nameof(RouteLegRows));
    }
}
