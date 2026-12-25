using System.Data;
using System.Globalization;
using Logistics.Application.Abstractions.AuditLogs;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.AuditLogs;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.AuditLogs;

internal sealed class AuditLogReadService(
    LogisticsDbContext db,
    TimeProvider clock) : IAuditLogReadService
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    public async Task<AuditLogPageResponse> GetPageAsync(
        AuditLogQuery query,
        CancellationToken cancellationToken = default)
    {
        var normalized = ValidateAndNormalize(query, clock.GetUtcNow());

        if (db.Database.IsRelational())
        {
            await using var transaction = await db.Database
                .BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
            try
            {
                if (db.Database.IsNpgsql())
                {
                    await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", cancellationToken);
                }

                return await ExecutePageQueryAsync(normalized, cancellationToken);
            }
            catch
            {
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                catch
                {
                    // Disposal cleans up broken connections.
                }

                throw;
            }
        }

        return await ExecutePageQueryAsync(normalized, cancellationToken);
    }

    public async Task<AuditLogDetailResponse?> GetByIdAsync(
        long id,
        CancellationToken cancellationToken = default)
    {
        if (id <= 0)
        {
            throw new BadRequestException("Mã nhật ký không hợp lệ.");
        }

        var row = await db.AuditLogs
            .AsNoTracking()
            .Where(x => x.Id == id)
            .Select(x => new
            {
                x.Id,
                x.CreatedAt,
                x.ActorType,
                x.ActorAccountId,
                ActorUsername = x.ActorAccount != null ? x.ActorAccount.Username : null,
                x.Action,
                x.EntityType,
                x.EntityId,
                x.Description,
                x.Reason,
                HasMetadata = x.Metadata != null,
                x.CorrelationId,
                x.IpAddress,
                x.UserAgent,
                x.Metadata
            })
            .SingleOrDefaultAsync(cancellationToken);

        if (row is null)
        {
            return null;
        }

        string? redactedMetadata;
        if (db.Database.IsNpgsql())
        {
            using var metadata = row.Metadata;
            redactedMetadata = AuditMetadataRedactor.RedactToPrettyJson(metadata);
        }
        else
        {
            redactedMetadata = AuditMetadataRedactor.RedactToPrettyJson(row.Metadata);
        }

        return new AuditLogDetailResponse(
            row.Id,
            row.CreatedAt,
            ToActorTypeCode(row.ActorType),
            row.ActorAccountId,
            row.ActorUsername,
            row.Action,
            row.EntityType,
            row.EntityId,
            row.Description,
            row.Reason,
            row.HasMetadata,
            row.CorrelationId,
            row.IpAddress?.ToString(),
            row.UserAgent,
            redactedMetadata);
    }

    private async Task<AuditLogPageResponse> ExecutePageQueryAsync(
        NormalizedQuery normalized,
        CancellationToken cancellationToken)
    {
        var windowQuery = db.AuditLogs
            .AsNoTracking()
            .Where(x => x.CreatedAt >= normalized.FromStartUtc
                && x.CreatedAt < normalized.ToExclusiveEndUtc);

        var availableActions = await windowQuery
            .Select(x => x.Action)
            .Distinct()
            .OrderBy(x => x)
            .Take(AuditLogQueryConstants.MaxFilterOptions)
            .ToArrayAsync(cancellationToken);

        var availableEntityTypes = await windowQuery
            .Select(x => x.EntityType)
            .Distinct()
            .OrderBy(x => x)
            .Take(AuditLogQueryConstants.MaxFilterOptions)
            .ToArrayAsync(cancellationToken);

        var filtered = ApplyFilters(windowQuery, normalized);

        var total = await filtered.CountAsync(cancellationToken);
        if (total == 0)
        {
            return new AuditLogPageResponse(
                [],
                Page: 1,
                normalized.PageSize,
                Total: 0,
                TotalPages: 1,
                normalized.FromDate,
                normalized.ToDate,
                availableActions,
                availableEntityTypes);
        }

        var totalPages = (int)Math.Ceiling(total / (double)normalized.PageSize);
        var effectivePage = Math.Min(normalized.Page, totalPages);

        var items = await filtered
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Skip((effectivePage - 1) * normalized.PageSize)
            .Take(normalized.PageSize)
            .Select(x => new AuditLogSummaryItem(
                x.Id,
                x.CreatedAt,
                ToActorTypeCode(x.ActorType),
                x.ActorAccountId,
                x.ActorAccount != null ? x.ActorAccount.Username : null,
                x.Action,
                x.EntityType,
                x.EntityId,
                x.Description,
                x.Reason,
                x.Metadata != null))
            .ToArrayAsync(cancellationToken);

        return new AuditLogPageResponse(
            items,
            effectivePage,
            normalized.PageSize,
            total,
            totalPages,
            normalized.FromDate,
            normalized.ToDate,
            availableActions,
            availableEntityTypes);
    }

    private IQueryable<AuditLog> ApplyFilters(IQueryable<AuditLog> query, NormalizedQuery normalized)
    {
        if (normalized.ActorType.HasValue)
        {
            var actorType = normalized.ActorType.Value;
            query = query.Where(x => x.ActorType == actorType);
        }

        if (normalized.ActionUpper is not null)
        {
            var actionUpper = normalized.ActionUpper;
            query = query.Where(x => x.Action.ToUpper() == actionUpper);
        }

        if (normalized.EntityTypeUpper is not null)
        {
            var entityTypeUpper = normalized.EntityTypeUpper;
            query = query.Where(x => x.EntityType.ToUpper() == entityTypeUpper);
        }

        if (normalized.Search is not null)
        {
            var term = normalized.Search;
            var hasId = normalized.SearchId.HasValue;
            var searchId = normalized.SearchId ?? 0;

            if (db.Database.IsNpgsql())
            {
                var pattern = $"%{EscapeLikePattern(term)}%";
                query = query.Where(x =>
                    EF.Functions.ILike(x.Description, pattern, "\\")
                    || EF.Functions.ILike(x.Action, pattern, "\\")
                    || EF.Functions.ILike(x.EntityType, pattern, "\\")
                    || (x.Reason != null && EF.Functions.ILike(x.Reason, pattern, "\\"))
                    || (x.CorrelationId != null && EF.Functions.ILike(x.CorrelationId, pattern, "\\"))
                    || (x.ActorAccount != null && EF.Functions.ILike(x.ActorAccount.Username, pattern, "\\"))
                    || (hasId && (x.Id == searchId || x.EntityId == searchId)));
            }
            else
            {
                query = query.Where(x =>
                    x.Description.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || x.Action.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || x.EntityType.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || (x.Reason != null && x.Reason.Contains(term, StringComparison.OrdinalIgnoreCase))
                    || (x.CorrelationId != null && x.CorrelationId.Contains(term, StringComparison.OrdinalIgnoreCase))
                    || (x.ActorAccount != null && x.ActorAccount.Username.Contains(term, StringComparison.OrdinalIgnoreCase))
                    || (hasId && (x.Id == searchId || x.EntityId == searchId)));
            }
        }

        return query;
    }

    private static NormalizedQuery ValidateAndNormalize(AuditLogQuery query, DateTimeOffset utcNow)
    {
        if (query.Page is < AuditLogQueryConstants.MinPage or > AuditLogQueryConstants.MaxPage)
        {
            throw new BadRequestException(
                $"Số trang phải nằm trong khoảng {AuditLogQueryConstants.MinPage} đến {AuditLogQueryConstants.MaxPage}.");
        }

        if (query.PageSize is < AuditLogQueryConstants.MinPageSize or > AuditLogQueryConstants.MaxPageSize)
        {
            throw new BadRequestException(
                $"Kích thước trang phải nằm trong khoảng {AuditLogQueryConstants.MinPageSize} đến {AuditLogQueryConstants.MaxPageSize}.");
        }

        DateOnly fromDate;
        DateOnly toDate;
        if (!query.FromDate.HasValue && !query.ToDate.HasValue)
        {
            var todayVn = DateOnly.FromDateTime(utcNow.ToOffset(VietnamOffset).DateTime);
            toDate = todayVn;
            fromDate = todayVn.AddDays(-(AuditLogQueryConstants.DefaultWindowDays - 1));
        }
        else if (!query.FromDate.HasValue || !query.ToDate.HasValue)
        {
            throw new BadRequestException("Vui lòng chọn cả ngày bắt đầu và ngày kết thúc.");
        }
        else
        {
            fromDate = query.FromDate.Value;
            toDate = query.ToDate.Value;
        }

        if (fromDate > toDate)
        {
            throw new BadRequestException("Ngày bắt đầu không được sau ngày kết thúc.");
        }

        if (toDate.Year > 9998)
        {
            throw new BadRequestException("Ngày kết thúc không hợp lệ.");
        }

        var inclusiveDays = toDate.DayNumber - fromDate.DayNumber + 1;
        if (inclusiveDays > AuditLogQueryConstants.MaxWindowDays)
        {
            throw new BadRequestException(
                $"Khoảng thời gian tra cứu tối đa {AuditLogQueryConstants.MaxWindowDays} ngày.");
        }

        AuditActorType? actorType = null;
        if (!string.IsNullOrWhiteSpace(query.ActorType))
        {
            var rawActor = query.ActorType.Trim();
            if (!TryParseActorType(rawActor, out var parsedActor))
            {
                throw new BadRequestException("Loại tác nhân lọc không hợp lệ.");
            }

            actorType = parsedActor;
        }

        string? actionUpper = null;
        if (!string.IsNullOrWhiteSpace(query.Action))
        {
            var trimmedAction = query.Action.Trim();
            if (trimmedAction.Length > AuditLogQueryConstants.MaxActionLength)
            {
                throw new BadRequestException(
                    $"Mã hành động tối đa {AuditLogQueryConstants.MaxActionLength} ký tự.");
            }

            actionUpper = trimmedAction.ToUpperInvariant();
        }

        string? entityTypeUpper = null;
        if (!string.IsNullOrWhiteSpace(query.EntityType))
        {
            var trimmedEntityType = query.EntityType.Trim();
            if (trimmedEntityType.Length > AuditLogQueryConstants.MaxEntityTypeLength)
            {
                throw new BadRequestException(
                    $"Loại đối tượng tối đa {AuditLogQueryConstants.MaxEntityTypeLength} ký tự.");
            }

            entityTypeUpper = trimmedEntityType.ToUpperInvariant();
        }

        string? search = null;
        long? searchId = null;
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var trimmedSearch = query.Search.Trim();
            if (trimmedSearch.Length > AuditLogQueryConstants.MaxSearchLength)
            {
                throw new BadRequestException(
                    $"Từ khóa tìm kiếm tối đa {AuditLogQueryConstants.MaxSearchLength} ký tự.");
            }

            search = trimmedSearch;
            if (long.TryParse(trimmedSearch, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedId)
                && parsedId > 0)
            {
                searchId = parsedId;
            }
        }

        var fromStartUtc = new DateTimeOffset(fromDate.ToDateTime(TimeOnly.MinValue), VietnamOffset)
            .ToUniversalTime();
        var toExclusiveEndUtc = new DateTimeOffset(toDate.AddDays(1).ToDateTime(TimeOnly.MinValue), VietnamOffset)
            .ToUniversalTime();

        return new NormalizedQuery(
            fromDate,
            toDate,
            fromStartUtc,
            toExclusiveEndUtc,
            actorType,
            actionUpper,
            entityTypeUpper,
            search,
            searchId,
            query.Page,
            query.PageSize);
    }

    private static string EscapeLikePattern(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private static bool TryParseActorType(string value, out AuditActorType actorType)
    {
        switch (value.ToUpperInvariant())
        {
            case "ADMIN":
                actorType = AuditActorType.Admin;
                return true;
            case "STAFF":
                actorType = AuditActorType.Staff;
                return true;
            case "DRIVER":
                actorType = AuditActorType.Driver;
                return true;
            case "SYSTEM":
                actorType = AuditActorType.System;
                return true;
            case "CUSTOMER_EMAIL":
                actorType = AuditActorType.CustomerEmail;
                return true;
            default:
                actorType = default;
                return false;
        }
    }

    private static string ToActorTypeCode(AuditActorType actorType) => actorType switch
    {
        AuditActorType.Admin => "ADMIN",
        AuditActorType.Staff => "STAFF",
        AuditActorType.Driver => "DRIVER",
        AuditActorType.System => "SYSTEM",
        AuditActorType.CustomerEmail => "CUSTOMER_EMAIL",
        _ => actorType.ToString().ToUpperInvariant()
    };

    private sealed record NormalizedQuery(
        DateOnly FromDate,
        DateOnly ToDate,
        DateTimeOffset FromStartUtc,
        DateTimeOffset ToExclusiveEndUtc,
        AuditActorType? ActorType,
        string? ActionUpper,
        string? EntityTypeUpper,
        string? Search,
        long? SearchId,
        int Page,
        int PageSize);
}
