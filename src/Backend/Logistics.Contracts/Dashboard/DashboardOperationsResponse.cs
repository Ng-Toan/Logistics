namespace Logistics.Contracts.Dashboard;

public sealed record DashboardOperationsResponse(
    DateOnly Date,
    DateTimeOffset GeneratedAt,
    int TripsToday,
    int WorkingDrivers,
    int ActiveDrivers,
    int OperatingTrips,
    IReadOnlyList<DashboardTripResponse> Trips,
    DashboardInsightsResponse? Insights = null);

public sealed record DashboardTripResponse(
    long Id,
    string TripCode,
    string CustomerName,
    string? DriverName,
    string Status,
    int ProcessedStops,
    int TotalStops,
    int SkippedStops);

public sealed record DashboardInsightsResponse(
    decimal? CompletedValueToday,
    int FinanceExcluded,
    int OnTimeDeliveries,
    int EvaluatedDeliveries,
    int ExcludedDeliveries,
    IReadOnlyList<DashboardDailyValue> DailyValues,
    IReadOnlyList<DashboardAlertResponse> Alerts,
    IReadOnlyList<DashboardLiveTrip> LiveTrips)
{
    // Existing count properties remain wire-compatible; their unit is one original request.
    public decimal? CustomerOnTimePercentage { get; init; }
    public string TimingBasis { get; init; } = "REQUEST_CUSTOMER_DELIVERY_COMPLETION";
    public IReadOnlyList<DashboardFinanceExclusion> FinanceExclusions { get; init; } = [];
    public int TrendDays { get; init; } = 7;
    public IReadOnlyList<DashboardDailyTripCount> DailyTripCounts { get; init; } = [];
    public IReadOnlyList<DashboardTripStatusCount> TodayTripStatuses { get; init; } = [];
    public DashboardPendingWorkSummary? PendingWork { get; init; }
}

public sealed record DashboardFinanceExclusion(long RootRequestId, string Reason);

public sealed record DashboardDailyValue(DateOnly Date, decimal Amount);

public sealed record DashboardDailyTripCount(DateOnly Date, int TripCount);

public sealed record DashboardTripStatusCount(string Status, string Label, int Count);

public sealed record DashboardPendingWorkSummary(
    bool InternalReviewEnabled,
    int PendingReviewRequests,
    int? PendingReviewQuotations,
    int? PendingReviewContracts,
    int OpenIncidents,
    int CannotContinueIncidents,
    int AwaitingReconciliationTrips);

public sealed record DashboardAlertResponse(
    string Kind,
    string Title,
    string Description,
    int Count,
    long? TripId = null);

public sealed record DashboardGpsPoint(
    long LocationId,
    decimal Latitude,
    decimal Longitude,
    DateTimeOffset RecordedAt,
    bool IsSimulated);

public sealed record DashboardLiveTrip(
    long TripId,
    string TripCode,
    long? DriverId,
    string? DriverName,
    DateTimeOffset WorkStartedAt,
    DashboardGpsPoint? Position)
{
    public int GpsStaleSeconds { get; init; } = 90;
}
