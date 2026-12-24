using Logistics.Application.Common.Exceptions;
using Logistics.Application.Reports;
using Logistics.Contracts.Reports;

namespace Logistics.UnitTests.Reports;

public sealed class ReportFilterValidatorTests
{
    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(1999, 12, 31)]
    [InlineData(2100, 1, 1)]
    [InlineData(9999, 12, 30)]
    public void ValidateAndNormalize_RejectsDatesOutsideSupportedDomain(int year, int month, int day)
    {
        var date = new DateOnly(year, month, day);
        var query = new ReportQuery(date, date);

        Assert.Throws<BadRequestException>(() => ReportFilterValidator.ValidateAndNormalize(query));
    }

    [Fact]
    public void ValidateAndNormalize_AcceptsDomainBoundaries()
    {
        var minQuery = new ReportQuery(new DateOnly(2000, 1, 1), new DateOnly(2000, 1, 1));
        var minNormalized = ReportFilterValidator.ValidateAndNormalize(minQuery);
        Assert.Equal(new DateTimeOffset(1999, 12, 31, 17, 0, 0, TimeSpan.Zero), minNormalized.StartUtc);
        Assert.Equal(new DateTimeOffset(2000, 1, 1, 17, 0, 0, TimeSpan.Zero), minNormalized.EndExclusiveUtc);

        var maxQuery = new ReportQuery(new DateOnly(2099, 12, 31), new DateOnly(2099, 12, 31));
        var maxNormalized = ReportFilterValidator.ValidateAndNormalize(maxQuery);
        Assert.Equal(new DateTimeOffset(2099, 12, 30, 17, 0, 0, TimeSpan.Zero), maxNormalized.StartUtc);
        Assert.Equal(new DateTimeOffset(2099, 12, 31, 17, 0, 0, TimeSpan.Zero), maxNormalized.EndExclusiveUtc);
    }

    [Fact]
    public void ValidateAndNormalize_EnforcesInclusive366DayLimitAndLeapYear()
    {
        var leapYear = new ReportQuery(new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31));
        var normalized = ReportFilterValidator.ValidateAndNormalize(leapYear);
        Assert.True(normalized.IsWholeCalendarMonthRange);

        var tooLong = new ReportQuery(new DateOnly(2024, 1, 1), new DateOnly(2025, 1, 1));
        Assert.Throws<BadRequestException>(() => ReportFilterValidator.ValidateAndNormalize(tooLong));
    }

    [Fact]
    public void ValidateAndNormalize_RejectsReversedRangeInvalidEnumsAndInvalidDriverId()
    {
        Assert.Throws<BadRequestException>(() => ReportFilterValidator.ValidateAndNormalize(
            new ReportQuery(new DateOnly(2026, 5, 10), new DateOnly(2026, 5, 9))));
        Assert.Throws<BadRequestException>(() => ReportFilterValidator.ValidateAndNormalize(
            new ReportQuery(new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 10), GroupBy: "YEAR")));
        Assert.Throws<BadRequestException>(() => ReportFilterValidator.ValidateAndNormalize(
            new ReportQuery(new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 10), OrderChannel: "VIP")));
        Assert.Throws<BadRequestException>(() => ReportFilterValidator.ValidateAndNormalize(
            new ReportQuery(new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 10), OperationsDriverId: 0)));
        Assert.Throws<BadRequestException>(() => ReportFilterValidator.ValidateAndNormalize(
            new ReportQuery(new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 10), OperationsDriverId: -5)));
    }

    [Fact]
    public void BuildBuckets_GroupsMondayWeeksAndClampsPartialEdges()
    {
        // 2026-12-23 is Wednesday; week bucket key must be Monday 2026-12-21.
        var buckets = ReportFilterValidator.BuildBuckets(
            new DateOnly(2026, 12, 23),
            new DateOnly(2026, 12, 30),
            ReportFilterConstants.GroupByWeek);

        Assert.Equal(2, buckets.Count);
        Assert.Equal(new DateOnly(2026, 12, 21), buckets[0].BucketKey);
        Assert.Equal(new DateOnly(2026, 12, 23), buckets[0].BucketStart);
        Assert.Equal(new DateOnly(2026, 12, 27), buckets[0].BucketEnd);

        Assert.Equal(new DateOnly(2026, 12, 28), buckets[1].BucketKey);
        Assert.Equal(new DateOnly(2026, 12, 28), buckets[1].BucketStart);
        Assert.Equal(new DateOnly(2026, 12, 30), buckets[1].BucketEnd);
    }

    [Fact]
    public void BuildBuckets_HandlesLeapDayAndMonths()
    {
        var dayBuckets = ReportFilterValidator.BuildBuckets(
            new DateOnly(2024, 2, 28),
            new DateOnly(2024, 3, 1),
            ReportFilterConstants.GroupByDay);
        Assert.Equal(3, dayBuckets.Count);
        Assert.Equal(new DateOnly(2024, 2, 29), dayBuckets[1].BucketStart);

        var monthBuckets = ReportFilterValidator.BuildBuckets(
            new DateOnly(2024, 1, 15),
            new DateOnly(2024, 3, 10),
            ReportFilterConstants.GroupByMonth);
        Assert.Equal(3, monthBuckets.Count);
        Assert.Equal("01/2024", monthBuckets[0].Label);
        Assert.Equal(new DateOnly(2024, 1, 15), monthBuckets[0].BucketStart);
        Assert.Equal(new DateOnly(2024, 3, 10), monthBuckets[2].BucketEnd);
    }

    [Fact]
    public void ResolvePreset_UsesVietnamUtcPlus7Date()
    {
        // 2026-12-31 18:00 UTC is already 2027-01-01 01:00 in UTC+7.
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 31, 18, 0, 0, TimeSpan.Zero));

        var lastMonth = ReportFilterValidator.ResolvePreset(ReportFilterConstants.PresetLastMonth, clock);
        Assert.Equal((new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31)), lastMonth);

        var thisMonth = ReportFilterValidator.ResolvePreset(ReportFilterConstants.PresetThisMonth, clock);
        Assert.Equal((new DateOnly(2027, 1, 1), new DateOnly(2027, 1, 1)), thisMonth);

        var thisQuarter = ReportFilterValidator.ResolvePreset(ReportFilterConstants.PresetThisQuarter, clock);
        Assert.Equal((new DateOnly(2027, 1, 1), new DateOnly(2027, 1, 1)), thisQuarter);

        var last7Days = ReportFilterValidator.ResolvePreset(ReportFilterConstants.PresetLast7Days, clock);
        Assert.Equal((new DateOnly(2026, 12, 26), new DateOnly(2027, 1, 1)), last7Days);
    }

    [Fact]
    public void NormalizeAndBuildBuckets_NormalizeCaseAndRejectUnknownExportFormat()
    {
        var normalized = ReportFilterValidator.ValidateAndNormalize(
            new ReportQuery(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31), " month ", " regular ", 5));

        Assert.Equal(ReportFilterConstants.GroupByMonth, normalized.GroupBy);
        Assert.Equal(ReportFilterConstants.ChannelRegular, normalized.OrderChannel);
        Assert.Equal(5, normalized.OperationsDriverId);
        Assert.True(normalized.IsWholeCalendarMonthRange);

        Assert.Equal(ReportFilterConstants.FormatExcel, ReportFilterValidator.NormalizeExportFormat("excel"));
        Assert.Equal(ReportFilterConstants.FormatExcel, ReportFilterValidator.NormalizeExportFormat("xlsx"));
        Assert.Throws<BadRequestException>(() => ReportFilterValidator.NormalizeExportFormat("docx"));
    }
}
