using Logistics.Application.Common.Exceptions;
using Logistics.Application.Realtime;
using Logistics.Contracts.Realtime;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Realtime;

internal sealed class RealtimeTripService(LogisticsDbContext db, TimeProvider clock) : IRealtimeTripService
{
    public async Task<AccountRole> GetRealtimeRoleAsync(long accountId, CancellationToken cancellationToken)
    {
        var account = await db.Accounts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == accountId, cancellationToken)
            ?? throw new ForbiddenException("Tài khoản không còn hợp lệ.");
        if (account.Status != AccountStatus.Active || account.MustChangePassword
            || account.Role is not (AccountRole.Admin or AccountRole.Driver))
            throw new ForbiddenException("Tài khoản không được phép theo dõi chuyến.");
        return account.Role;
    }

    public async Task EnsureCanViewTripAsync(long accountId, long tripId, CancellationToken cancellationToken)
    {
        if (tripId <= 0) throw new BadRequestException("TripId phải lớn hơn 0.");
        var role = await GetRealtimeRoleAsync(accountId, cancellationToken);
        var tripExists = await db.Trips.AsNoTracking().AnyAsync(t => t.Id == tripId, cancellationToken);
        if (!tripExists) throw new NotFoundException("Không tìm thấy chuyến.");
        if (role == AccountRole.Admin) return;
        if (role != AccountRole.Driver || !await db.TripAssignments.AsNoTracking()
                .AnyAsync(a => a.TripId == tripId && a.IsCurrent && a.Driver.AccountId == accountId, cancellationToken))
            throw new ForbiddenException("Driver không được theo dõi chuyến này.");
    }

    public async Task<TripRealtimeSnapshot> GetSnapshotAsync(long accountId, long tripId, CancellationToken cancellationToken)
    {
        await EnsureCanViewTripAsync(accountId, tripId, cancellationToken);
        var trip = await db.Trips.AsNoTracking().SingleAsync(t => t.Id == tripId, cancellationToken);
        var last = await db.GpsLocations.AsNoTracking()
            .Where(g => g.TripId == tripId)
            .OrderByDescending(g => g.RecordedAt).ThenByDescending(g => g.Id)
            .FirstOrDefaultAsync(cancellationToken);
        return new TripRealtimeSnapshot(trip.Id, trip.TripCode, trip.Status.ToString(), last is null ? null : ToEvent(last), trip.WorkCompletedAt);
    }

    public async Task<DriverLocationUpdated> RecordLocationAsync(long accountId, DriverLocationRequest request, CancellationToken cancellationToken)
    {
        if (request.TripId <= 0 || request.Latitude is < -90 or > 90 || request.Longitude is < -180 or > 180 || request.AccuracyMeters is < 0)
            throw new BadRequestException("Tọa độ hoặc độ chính xác không hợp lệ.");
        if (request.IsSimulated) throw new BadRequestException("Nguồn mô phỏng không được hỗ trợ trong đợt này.");
        var now = clock.GetUtcNow();
        if (request.CapturedAt is not { } captured || request.SampleId is null || request.SampleId == Guid.Empty
            || captured < now.AddSeconds(-60) || captured > now)
            throw new BadRequestException("Mẫu GPS thiếu định danh hoặc thời gian không còn mới.");
        // PostgreSQL stores microseconds. Compare the same precision that is persisted,
        // otherwise a repeat timestamp with sub-microsecond ticks can look newer.
        captured = new DateTimeOffset(captured.UtcTicks - captured.UtcTicks % 10, TimeSpan.Zero);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.trips WHERE trip_id={request.TripId} FOR UPDATE", cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.drivers WHERE account_id={accountId} FOR SHARE", cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.accounts WHERE account_id={accountId} FOR SHARE", cancellationToken);

        var driver = await db.Drivers.AsNoTracking()
            .Where(d => d.AccountId == accountId && d.Account.Role == AccountRole.Driver &&
                        d.Account.Status == AccountStatus.Active && !d.Account.MustChangePassword && d.EmploymentStatus == DriverEmploymentStatus.Active)
            .Select(d => new { d.Id })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new ForbiddenException("Tài khoản không phải Driver đang hoạt động.");

        var assigned = await db.TripAssignments.AsNoTracking()
            .AnyAsync(a => a.TripId == request.TripId && a.DriverId == driver.Id && a.IsCurrent &&
                           a.Trip.CurrentDriverId == driver.Id, cancellationToken);
        if (!assigned) throw new ForbiddenException("Driver không được gửi vị trí cho chuyến này.");

        var trip = await db.Trips.AsNoTracking().SingleAsync(t => t.Id == request.TripId, cancellationToken);
        if (trip.ActualStartAt is null || trip.WorkCompletedAt != null || trip.Status is not (TripStatus.InProgress or TripStatus.Paused))
            throw new ForbiddenException("Chỉ gửi GPS sau khởi hành và trước khi kết thúc công việc.");
        var duplicate = await db.GpsLocations.AsNoTracking().SingleOrDefaultAsync(i => i.DriverId == driver.Id
            && i.TripId == request.TripId && i.SampleId == request.SampleId, cancellationToken);
        if (duplicate is not null) throw new ConflictException("Mẫu GPS đã được nhận; không gửi lặp.");
        var last = await db.GpsLocations.Where(g => g.TripId == request.TripId && g.DriverId == driver.Id)
            .OrderByDescending(g => g.ReceivedAt).FirstOrDefaultAsync(cancellationToken);
        if (last is not null && (now - last.ReceivedAt < TimeSpan.FromSeconds(30) || captured <= last.RecordedAt))
            throw new ConflictException("GPS tối đa một mẫu mỗi 30 giây; mẫu cũ không được ghi đè mẫu mới.");
        var location = new GpsLocation
        {
            TripId = request.TripId,
            SampleId = request.SampleId,
            DriverId = driver.Id,
            Latitude = decimal.Round(request.Latitude, 6),
            Longitude = decimal.Round(request.Longitude, 6),
            AccuracyMeters = request.AccuracyMeters is decimal accuracy ? decimal.Round(accuracy, 2) : null,
            Source = request.IsSimulated ? GpsSource.Simulated : GpsSource.Real,
            RecordedAt = captured.ToUniversalTime(),
            ReceivedAt = now
        };
        // SaveChanges alone commits each statement. An explicit transaction makes the GPS
        // sample and its delivery record visible together, before the worker can publish.
        db.GpsLocations.Add(location);
        await db.SaveChangesAsync(cancellationToken);
        db.GpsRealtimeOutbox.Add(new GpsRealtimeOutbox
        {
            GpsLocationId = location.Id,
            CreatedAt = now,
            NextAttemptAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ToEvent(location);
    }

    private static DriverLocationUpdated ToEvent(GpsLocation location) => new(
        location.Id, location.TripId, location.DriverId, location.Latitude, location.Longitude,
        location.AccuracyMeters, location.RecordedAt, location.Source == GpsSource.Simulated);
}
