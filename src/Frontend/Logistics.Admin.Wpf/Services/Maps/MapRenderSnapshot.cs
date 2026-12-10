using Logistics.Contracts.Geospatial;

namespace Logistics.Admin.Wpf.Services.Maps;

// Only presentation data crosses the browser bridge, never sessions or the ViewModel.
public sealed record MapRenderPoint(Guid Id, string Label, string Name, string? Address, string Source,
    double Latitude, double Longitude, string Kind, string Area, bool Selected,
    string AreaCode = "Unverified", string AreaMessage = "", string DisplayAddress = "");

public sealed record MapRenderSnapshot(bool PickEnabled, MapRenderPoint[] Points, MapRenderPoint? Preview,
    LineStringDto? Geometry, long RouteRevision, Guid? FocusId, long FocusRevision,
    long DraftRevision = 0, long DraftEditSequence = 0, string? DraftKind = null, string DraftError = "",
    Guid? PopupPointId = null, long PopupRevision = 0, string PopupMode = "view",
    Guid? ErrorPointId = null, string PointError = "", Guid? CompletedActionId = null,
    bool RequestMode = false, bool SimulationMode = false, long FitRevision = 0, bool Follow = false,
    MapRenderPoint? Depot = null);
