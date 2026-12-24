using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Reports;

namespace Logistics.Application.Reports;

public sealed record NormalizedReportQuery(
    DateOnly FromDate,
    DateOnly ToDate,
    DateTimeOffset StartUtc,
    DateTimeOffset EndExclusiveUtc,
    string GroupBy,
    string OrderChannel,
    long? OperationsDriverId)
{
    public ReportQuery ToReportQuery() => new(
        FromDate,
        ToDate,
        GroupBy,
        OrderChannel,
        OperationsDriverId);

    public bool IsWholeCalendarMonthRange =>
        FromDate.Day == 1
        && ToDate == new DateOnly(ToDate.Year, ToDate.Month, DateTime.DaysInMonth(ToDate.Year, ToDate.Month));
}

public static class ReportFilterValidator
{
    public static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    private static readonly HashSet<string> AllowedGroupBy = new(StringComparer.Ordinal)
    {
        ReportFilterConstants.GroupByDay,
        ReportFilterConstants.GroupByWeek,
        ReportFilterConstants.GroupByMonth
    };

    private static readonly HashSet<string> AllowedChannels = new(StringComparer.Ordinal)
    {
        ReportFilterConstants.ChannelAll,
        ReportFilterConstants.ChannelStandard,
        ReportFilterConstants.ChannelRegular
    };

    public static NormalizedReportQuery ValidateAndNormalize(ReportQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);

        ValidateDate(query.FromDate, "Từ ngày");
        ValidateDate(query.ToDate, "Đến ngày");

        if (query.FromDate > query.ToDate)
        {
            throw new BadRequestException("Từ ngày phải nhỏ hơn hoặc bằng Đến ngày.");
        }

        var inclusiveDays = query.ToDate.DayNumber - query.FromDate.DayNumber + 1;
        if (inclusiveDays > ReportFilterConstants.MaxInclusiveDays)
        {
            throw new BadRequestException(
                $"Khoảng thời gian báo cáo tối đa là {ReportFilterConstants.MaxInclusiveDays} ngày (bao gồm cả hai đầu).");
        }

        var groupBy = (query.GroupBy ?? string.Empty).Trim().ToUpperInvariant();
        if (!AllowedGroupBy.Contains(groupBy))
        {
            throw new BadRequestException(
                "Nhóm thời gian không hợp lệ. Chỉ chấp nhận DAY, WEEK hoặc MONTH.");
        }

        var orderChannel = (query.OrderChannel ?? string.Empty).Trim().ToUpperInvariant();
        if (!AllowedChannels.Contains(orderChannel))
        {
            throw new BadRequestException(
                "Kênh đơn hàng không hợp lệ. Chỉ chấp nhận ALL, STANDARD hoặc REGULAR.");
        }

        if (query.OperationsDriverId is <= 0)
        {
            throw new BadRequestException("Mã tài xế lọc vận hành phải lớn hơn 0.");
        }

        var startUtc = ToVietnamStartUtc(query.FromDate);
        var endExclusiveUtc = ToVietnamStartUtc(query.ToDate.AddDays(1));

        return new NormalizedReportQuery(
            query.FromDate,
            query.ToDate,
            startUtc,
            endExclusiveUtc,
            groupBy,
            orderChannel,
            query.OperationsDriverId);
    }

    public static DateTimeOffset ToVietnamStartUtc(DateOnly localDate)
    {
        ValidateDate(localDate, "Ngày báo cáo", allowExclusiveUpperBound: true);
        return new DateTimeOffset(localDate.ToDateTime(TimeOnly.MinValue), VietnamOffset).ToUniversalTime();
    }

    public static DateOnly ToVietnamDate(DateTimeOffset timestamp) =>
        DateOnly.FromDateTime(timestamp.ToOffset(VietnamOffset).DateTime);

    public static DateOnly GetMonday(DateOnly date)
    {
        ValidateDate(date, "Ngày báo cáo");
        var offsetFromMonday = ((int)date.DayOfWeek + 6) % 7;
        return date.AddDays(-offsetFromMonday);
    }

    public static DateOnly GetBucketKey(DateOnly date, string groupBy)
    {
        ValidateDate(date, "Ngày báo cáo");
        return groupBy switch
        {
            ReportFilterConstants.GroupByDay => date,
            ReportFilterConstants.GroupByWeek => GetMonday(date),
            ReportFilterConstants.GroupByMonth => new DateOnly(date.Year, date.Month, 1),
            _ => throw new BadRequestException(
                "Nhóm thời gian không hợp lệ. Chỉ chấp nhận DAY, WEEK hoặc MONTH.")
        };
    }

    public static IReadOnlyList<ReportBucket> BuildBuckets(DateOnly fromDate, DateOnly toDate, string groupBy)
    {
        var normalized = ValidateAndNormalize(new ReportQuery(fromDate, toDate, groupBy));
        var buckets = new List<ReportBucket>();

        var currentKey = GetBucketKey(normalized.FromDate, normalized.GroupBy);
        while (currentKey <= normalized.ToDate)
        {
            var rawEnd = normalized.GroupBy switch
            {
                ReportFilterConstants.GroupByDay => currentKey,
                ReportFilterConstants.GroupByWeek => currentKey.AddDays(6),
                ReportFilterConstants.GroupByMonth =>
                    new DateOnly(currentKey.Year, currentKey.Month, DateTime.DaysInMonth(currentKey.Year, currentKey.Month)),
                _ => throw new InvalidOperationException($"Unsupported GroupBy: {normalized.GroupBy}")
            };

            var displayStart = currentKey < normalized.FromDate ? normalized.FromDate : currentKey;
            var displayEnd = rawEnd > normalized.ToDate ? normalized.ToDate : rawEnd;

            var label = normalized.GroupBy switch
            {
                ReportFilterConstants.GroupByDay => displayStart.ToString("dd/MM"),
                ReportFilterConstants.GroupByWeek => $"{displayStart:dd/MM}-{displayEnd:dd/MM}",
                ReportFilterConstants.GroupByMonth => $"{currentKey:MM/yyyy}",
                _ => displayStart.ToString("dd/MM/yyyy")
            };

            buckets.Add(new ReportBucket(currentKey, displayStart, displayEnd, label));

            currentKey = normalized.GroupBy switch
            {
                ReportFilterConstants.GroupByDay => currentKey.AddDays(1),
                ReportFilterConstants.GroupByWeek => currentKey.AddDays(7),
                ReportFilterConstants.GroupByMonth => currentKey.AddMonths(1),
                _ => throw new InvalidOperationException($"Unsupported GroupBy: {normalized.GroupBy}")
            };
        }

        return buckets;
    }

    public static (DateOnly FromDate, DateOnly ToDate) ResolvePreset(string preset, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        var today = ToVietnamDate(clock.GetUtcNow());
        var normalizedPreset = (preset ?? string.Empty).Trim().ToUpperInvariant();

        var (from, to) = normalizedPreset switch
        {
            ReportFilterConstants.PresetLast7Days => (today.AddDays(-6), today),
            ReportFilterConstants.PresetThisMonth => (new DateOnly(today.Year, today.Month, 1), today),
            ReportFilterConstants.PresetLastMonth => GetLastMonthRange(today),
            ReportFilterConstants.PresetThisQuarter => (GetQuarterStart(today), today),
            ReportFilterConstants.PresetThisYear => (new DateOnly(today.Year, 1, 1), today),
            _ => throw new BadRequestException("Khoảng thời gian chọn nhanh không hợp lệ.")
        };

        ValidateDate(from, "Từ ngày");
        ValidateDate(to, "Đến ngày");
        return (from, to);
    }

    public static string NormalizeExportFormat(string format)
    {
        var normalized = (format ?? string.Empty).Trim().ToUpperInvariant();
        return normalized switch
        {
            "EXCEL" or ReportFilterConstants.FormatExcel => ReportFilterConstants.FormatExcel,
            ReportFilterConstants.FormatCsv => ReportFilterConstants.FormatCsv,
            ReportFilterConstants.FormatPdf => ReportFilterConstants.FormatPdf,
            _ => throw new BadRequestException("Định dạng xuất không hợp lệ. Chỉ chấp nhận XLSX, CSV hoặc PDF.")
        };
    }

    private static (DateOnly From, DateOnly To) GetLastMonthRange(DateOnly today)
    {
        var firstOfThisMonth = new DateOnly(today.Year, today.Month, 1);
        var lastMonthStart = firstOfThisMonth.AddMonths(-1);
        var lastMonthEnd = firstOfThisMonth.AddDays(-1);
        return (lastMonthStart, lastMonthEnd);
    }

    private static DateOnly GetQuarterStart(DateOnly today)
    {
        var quarterStartMonth = ((today.Month - 1) / 3) * 3 + 1;
        return new DateOnly(today.Year, quarterStartMonth, 1);
    }

    private static void ValidateDate(DateOnly value, string label, bool allowExclusiveUpperBound = false)
    {
        var max = allowExclusiveUpperBound
            ? ReportFilterConstants.MaxSupportedDate.AddDays(1)
            : ReportFilterConstants.MaxSupportedDate;

        if (value < ReportFilterConstants.MinSupportedDate || value > max)
        {
            throw new BadRequestException(
                $"{label} phải nằm trong khoảng từ {ReportFilterConstants.MinSupportedDate:yyyy-MM-dd} đến {ReportFilterConstants.MaxSupportedDate:yyyy-MM-dd}.");
        }
    }
}
