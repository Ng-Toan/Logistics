using System.Text.Json.Serialization;

namespace Logistics.Contracts.Reports;

public static class ReportFilterConstants
{
    public static readonly DateOnly MinSupportedDate = new(2000, 1, 1);
    public static readonly DateOnly MaxSupportedDate = new(2099, 12, 31);
    public const int MaxInclusiveDays = 366;
    public const int TopCustomersLimit = 20;

    public const string GroupByDay = "DAY";
    public const string GroupByWeek = "WEEK";
    public const string GroupByMonth = "MONTH";

    public const string ChannelAll = "ALL";
    public const string ChannelStandard = "STANDARD";
    public const string ChannelRegular = "REGULAR";

    public const string PresetLast7Days = "LAST_7_DAYS";
    public const string PresetThisMonth = "THIS_MONTH";
    public const string PresetLastMonth = "LAST_MONTH";
    public const string PresetThisQuarter = "THIS_QUARTER";
    public const string PresetThisYear = "THIS_YEAR";

    public const string FormatExcel = "XLSX";
    public const string FormatCsv = "CSV";
    public const string FormatPdf = "PDF";

    public const string TopCustomersCohortNote =
        "Thực thu phát sinh trong kỳ; bảng Top 20 không cần khớp tổng công ty.";
    public const string SlaCohortLabel = "Đơn hoàn tất vận hành trong kỳ";
    public const string TripCohortLabel = "Chuyến vận chuyển dự kiến trong kỳ";
    public const string IncidentCohortLabel = "Sự cố phát sinh trong kỳ";
    public const string PayrollBasisNote =
        "Chi phí lương tính theo bảng lương tháng đã chốt (gồm phụ cấp bổ sung của tháng đó, không tính theo ngày chi tiền thực tế).";
}

public sealed record ReportQuery(
    DateOnly FromDate,
    DateOnly ToDate,
    string GroupBy = ReportFilterConstants.GroupByDay,
    string OrderChannel = ReportFilterConstants.ChannelAll,
    long? OperationsDriverId = null);

public sealed record ReportBucket(
    DateOnly BucketKey,
    DateOnly BucketStart,
    DateOnly BucketEnd,
    string Label);

public sealed record ReportFinanceExclusion(
    long RootRequestId,
    string Reason,
    DateTimeOffset? OperationsFinishedAt = null);

public sealed record ReportRecognizedRevenue(
    decimal KnownAmountVnd,
    bool IsComplete,
    int EligibleRequestCount,
    IReadOnlyList<ReportFinanceExclusion> PeriodExclusions,
    IReadOnlyList<ReportFinanceExclusion> UnattributedFinanceIssues);

public sealed record ReportAmountBucket(
    string Key,
    string Label,
    decimal AmountVnd,
    int TransactionCount);

public sealed record ReportCashAttributionIssue(
    long PaymentTransactionId,
    string Reason,
    decimal PaidAmountVnd);

public sealed record ReportCashCollected(
    decimal TotalVnd,
    decimal StandardVnd,
    decimal RegularVnd,
    decimal UnattributedVnd,
    int TransactionCount,
    IReadOnlyList<ReportAmountBucket> ByPurpose,
    IReadOnlyList<ReportAmountBucket> ByProvider,
    IReadOnlyList<ReportCashAttributionIssue> AttributionIssues);

public sealed record ReportPayrollSummary(
    decimal? FinalizedTotalVnd,
    decimal FinalizedKnownAmountVnd,
    decimal BaseKnownVnd,
    decimal SupplementsKnownVnd,
    IReadOnlyList<DateOnly> IncludedMonths,
    int ExpectedDriverMonthCount,
    int MissingOrNewCount,
    int DraftCount,
    int ApprovedCount,
    int PaidCount,
    int InvalidStatementsCount,
    bool IsCoverageComplete,
    string BasisNote);

public sealed record ReportPeriodPoint(
    DateOnly BucketStart,
    DateOnly BucketEnd,
    string Label,
    int CompletedRequestCount,
    decimal RecognizedRevenueVnd,
    decimal CashCollectedVnd);

public sealed record ReportDeliverySla(
    string CohortLabel,
    int OnTimeCount,
    int LateCount,
    int EvaluatedCount,
    int UnevaluatedCount,
    int UnattributedOperationalCount,
    decimal? OnTimePercentage);

public sealed record ReportStatusCount(
    string Key,
    string Label,
    int Count);

public sealed record ReportTripCohort(
    string CohortLabel,
    int TotalTrips,
    int UnassignedTrips,
    IReadOnlyList<ReportStatusCount> ByCurrentStatus);

public sealed record ReportIncidentCohort(
    string CohortLabel,
    int TotalIncidents,
    int UnknownDriverIncidents,
    IReadOnlyList<ReportStatusCount> ByType,
    IReadOnlyList<ReportStatusCount> ByCurrentStatus,
    IReadOnlyList<ReportStatusCount> ByContinuationStatus);

public sealed record ReportCustomerRow(
    long CustomerId,
    string CustomerCode,
    string CustomerName,
    string OrderChannel,
    int CompletedRequestCount,
    decimal RecognizedRevenueVnd,
    decimal CashCollectedVnd,
    int EvaluatedDeliveryCount,
    int OnTimeDeliveryCount,
    decimal? OnTimePercentage);

public sealed record ReportDriverOperationsRow(
    long? DriverId,
    string DriverCode,
    string DriverName,
    int TotalTrips,
    int CompletedTrips,
    int FailedTrips,
    int CancelledTrips,
    int ActiveOrPendingTrips,
    int IncidentCount,
    int CannotContinueIncidentCount);

public sealed record ReportCompanyHeader(
    string CompanyName,
    string? Address,
    string? Phone,
    string? Email,
    string? TaxCode,
    [property: JsonIgnore] byte[]? LogoBytes = null);

public sealed record ReportSnapshot(
    DateTimeOffset GeneratedAtUtc,
    ReportQuery EffectiveQuery,
    ReportRecognizedRevenue RecognizedRevenue,
    ReportCashCollected CashCollected,
    ReportPayrollSummary Payroll,
    decimal? RevenueLessDriverPayrollVnd,
    string? RevenueLessDriverPayrollUnavailableReason,
    IReadOnlyList<ReportPeriodPoint> RevenueAndCashSeries,
    ReportDeliverySla DeliverySla,
    ReportTripCohort TripCohort,
    ReportIncidentCohort IncidentCohort,
    IReadOnlyList<ReportCustomerRow> TopCustomers,
    IReadOnlyList<ReportDriverOperationsRow> DriverOperations,
    ReportCompanyHeader CompanyHeader)
{
    public string TopCustomersCohortNote { get; init; } = ReportFilterConstants.TopCustomersCohortNote;
    public bool IsEvidenceUnavailable { get; init; }
}

public sealed record ReportExportProgress(
    string Phase,
    bool IsIndeterminate,
    long BytesReceived,
    long? TotalBytes,
    string Message)
{
    public double? Percent =>
        TotalBytes is > 0
            ? Math.Clamp(100.0 * BytesReceived / TotalBytes.Value, 0.0, 100.0)
            : null;
}
