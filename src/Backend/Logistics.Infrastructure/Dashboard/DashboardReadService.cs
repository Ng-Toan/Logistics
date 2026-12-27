using System.Data;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Dashboard;
using Logistics.Contracts.Dashboard;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Dashboard;

public sealed class DashboardReadService(
    LogisticsDbContext db,
    TimeProvider clock,
    DashboardInsightsReader? insights = null) : IDashboardReadService
{
    public const int TripLimit = 20;

    public Task<DashboardOperationsResponse> ReadAsync(CancellationToken cancellationToken = default) =>
        ReadAsync(7, cancellationToken);

    public async Task<DashboardOperationsResponse> ReadAsync(
        int trendDays,
        CancellationToken cancellationToken = default)
    {
        if (trendDays is not (7 or 14 or 30))
        {
            throw new BadRequestException("Khoảng xu hướng chỉ hỗ trợ 7, 14 hoặc 30 ngày.");
        }

        var now = clock.GetUtcNow();
        var date = DateOnly.FromDateTime(now.ToOffset(TimeSpan.FromHours(7)).DateTime);
        var start = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7)).ToUniversalTime();
        var end = start.AddDays(1);

        // One read snapshot keeps the totals, aggregates, pending work, and limited list consistent.
        await using var transaction = db.Database.IsRelational() && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken)
            : null;
        if (transaction is not null && db.Database.IsNpgsql())
        {
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", cancellationToken);
        }

        var visibleTrips = db.Trips.AsNoTracking().Where(t => t.Request.DeletedAt == null);
        var tripsToday = await visibleTrips.CountAsync(t =>
            (t.ExecutionStartAt ?? t.PlannedStartAt) >= start
            && (t.ExecutionStartAt ?? t.PlannedStartAt) < end, cancellationToken);

        // WorkCompletedAt, not reconciliation, ends the live operations view. Include overnight work.
        var operating = visibleTrips.Where(t =>
            t.ActualStartAt != null
            && t.WorkCompletedAt == null
            && (t.Status == TripStatus.InProgress || t.Status == TripStatus.Paused));

        var drivers = db.Drivers.AsNoTracking().Where(d =>
            d.EmploymentStatus == DriverEmploymentStatus.Active
            && d.Account.Status == AccountStatus.Active
            && d.Account.Role == AccountRole.Driver);

        var activeDrivers = await drivers.CountAsync(cancellationToken);
        var workingDrivers = await drivers.CountAsync(d => db.TripAssignments.Any(a =>
            a.DriverId == d.Id
            && a.IsCurrent
            && a.EndedAt == null
            && a.UnassignedAt == null
            && a.Trip.CurrentDriverId == d.Id
            && a.Trip.Request.DeletedAt == null
            && a.Trip.ActualStartAt != null
            && a.Trip.WorkCompletedAt == null
            && (a.Trip.Status == TripStatus.InProgress || a.Trip.Status == TripStatus.Paused)), cancellationToken);

        var operatingCount = await operating.CountAsync(cancellationToken);
        var trips = await operating
            .OrderByDescending(t => t.ActualStartAt)
            .ThenByDescending(t => t.Id)
            .Take(TripLimit)
            .Select(t => new DashboardTripResponse(
                t.Id,
                t.TripCode,
                t.Request.Customer.CustomerName,
                t.CurrentDriver == null ? null : t.CurrentDriver.FullName,
                t.Status.ToString(),
                db.TripStops.Count(s =>
                    s.TripId == t.Id
                    && (s.Status == TripStopStatus.Completed
                        || s.Status == TripStopStatus.Partial
                        || s.Status == TripStopStatus.Failed
                        || s.SkippedNoCargo)),
                db.TripStops.Count(s => s.TripId == t.Id),
                db.TripStops.Count(s => s.TripId == t.Id && s.SkippedNoCargo)))
            .ToListAsync(cancellationToken);

        var details = await (insights ?? new DashboardInsightsReader(db)).ReadAsync(
            now,
            date,
            trips.Select(t => t.Id).ToArray(),
            cancellationToken,
            trendDays);

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return new(date, now, tripsToday, workingDrivers, activeDrivers, operatingCount, trips, details);
    }
}
