using System.Globalization;
using Logistics.Contracts.Geospatial;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed record MapRouteLegRow(Guid FromId, Guid ToId, string Endpoints, string Metrics, string Tooltip);

public sealed partial class MapTestViewModel
{
    private SuggestionStopDto[]? _routeStopSnapshot;
    private RouteOriginDto? _routeOrigin;
    public IReadOnlyList<MapRouteLegRow> RouteLegRows
    {
        get
        {
            if (RouteResult?.Legs is not { } legs || _routeStopSnapshot is null || !MatchesSnapshot(_routeStopSnapshot)) return [];
            var points = Points.ToDictionary(p => p.Id);
            return legs.Select(l =>
            {
                var offset = _routeOrigin is null ? 0 : 1;
                if (offset == 1 && l.FromIndex == 0)
                {
                    var first = points[_routeStopSnapshot[0].Id];
                    return new MapRouteLegRow(Guid.Empty, first.Id, $"{_routeOrigin!.Label} → {first.Label}",
                        $"{l.DistanceMeters / 1000:0.##} km · {l.DurationSeconds / 60:0.##} phút", "Chặng xuất phát; không bốc/dỡ tại Kho.");
                }
                var from = points[_routeStopSnapshot[l.FromIndex - offset].Id]; var to = points[_routeStopSnapshot[l.ToIndex - offset].Id];
                return new MapRouteLegRow(from.Id, to.Id, $"{from.Label} → {to.Label}",
                    string.Create(CultureInfo.InvariantCulture, $"{l.DistanceMeters / 1000:0.##} km · {l.DurationSeconds / 60:0.##} phút"),
                    $"Từ: {from.Label} · {from.Name}\nĐến: {to.Label} · {to.Name}");
            }).ToArray();
        }
    }
    private void SetConfirmedRoute(RouteResponse result, IReadOnlyList<SuggestionStopDto> snapshot, RouteOriginDto? origin = null)
    {
        _routeOrigin = origin; _routeStopSnapshot = snapshot.ToArray(); RouteResult = result; OnPropertyChanged(nameof(RouteLegRows));
    }
}
