using Logistics.Infrastructure.TransportRequests;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Realtime;
using Logistics.Contracts.Realtime;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Realtime;

internal sealed class AssignmentOfferLifecycle(LogisticsDbContext db, TimeProvider clock) : IAssignmentOfferLifecycle
{
    // The response window is a product setting; the schema only constrains expires_at > offered_at.
    private static readonly TimeSpan ResponseWindow = TimeSpan.FromMinutes(5);

    public async Task<NewAssignmentReceived> CreateAsync(long tripId, long driverId, CancellationToken cancellationToken)
    {
        if (tripId <= 0 || driverId <= 0) throw new BadRequestException("TripId và DriverId phải lớn hơn 0.");
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        var trip = (await db.Trips.FromSqlInterpolated($"SELECT * FROM public.trips WHERE trip_id = {tripId} FOR UPDATE")
            .ToListAsync(cancellationToken)).SingleOrDefault()
            ?? throw new NotFoundException("Không tìm thấy chuyến.");
        var driver = (await db.Drivers.FromSqlInterpolated($"SELECT * FROM public.drivers WHERE driver_id = {driverId} FOR UPDATE")
            .ToListAsync(cancellationToken)).SingleOrDefault()
            ?? throw new NotFoundException("Không tìm thấy Driver.");
        await EnsureEligibleAsync(trip, driver, cancellationToken);
        if (trip.Status != TripStatus.WaitingAssignment || trip.CurrentDriverId is not null || trip.ActualStartAt is not null)
            throw new BadRequestException("Chuyến không ở trạng thái chờ phân công.");
        if (await db.AssignmentOffers.AnyAsync(o => o.Status == AssignmentOfferStatus.Pending &&
            (o.TripId == tripId || o.DriverId == driverId), cancellationToken))
            throw new BadRequestException("Chuyến hoặc Driver đã có đề nghị đang chờ.");

        var shift = await db.WorkScheduleEntries.AsNoTracking()
            .Where(e => e.DriverId == driverId && e.EntryType == ScheduleEntryType.Shift &&
                        e.WorkSchedule.Status == WorkScheduleStatus.Published &&
                        e.StartAt <= trip.PlannedStartAt && e.EndAt >= trip.PlannedEndAt)
            .OrderBy(e => e.StartAt).FirstAsync(cancellationToken);
        var now = clock.GetUtcNow();
        var offer = new AssignmentOffer
        {
            TripId = tripId, DriverId = driverId, Status = AssignmentOfferStatus.Pending,
            OfferedAt = now, ExpiresAt = now.Add(ResponseWindow),
            ScheduleSnapshot = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                shiftId = shift.Id, shiftStartAt = shift.StartAt, shiftEndAt = shift.EndAt,
                tripStartAt = trip.PlannedStartAt, tripEndAt = trip.PlannedEndAt
            }))
        };
        trip.Status = TripStatus.AwaitingDriverResponse;
        db.AssignmentOffers.Add(offer);
        await db.SaveChangesAsync(cancellationToken);
        db.OfferRealtimeOutbox.Add(new OfferRealtimeOutbox
        {
            AssignmentOfferId = offer.Id, EventKind = "NEW_ASSIGNMENT",
            CreatedAt = now, NextAttemptAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return new NewAssignmentReceived(offer.Id, tripId, driverId, offer.ExpiresAt);
    }

    public async Task AcceptAsync(long accountId, long offerId, CancellationToken cancellationToken)
    {
        if (offerId <= 0) throw new BadRequestException("OfferId phải lớn hơn 0.");
        var basis = await db.AssignmentOffers.AsNoTracking().Where(o => o.Id == offerId)
            .Select(o => new { o.TripId, o.DriverId }).SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy đề nghị.");
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        var trip = (await db.Trips.FromSqlInterpolated($"SELECT * FROM public.trips WHERE trip_id = {basis.TripId} FOR UPDATE")
            .ToListAsync(cancellationToken)).Single();
        var driver = (await db.Drivers.FromSqlInterpolated($"SELECT * FROM public.drivers WHERE driver_id = {basis.DriverId} FOR UPDATE")
            .ToListAsync(cancellationToken)).Single();
        var offer = (await db.AssignmentOffers.FromSqlInterpolated($"SELECT * FROM public.assignment_offers WHERE assignment_offer_id = {offerId} FOR UPDATE")
            .ToListAsync(cancellationToken)).Single();
        if (driver.AccountId != accountId) throw new ForbiddenException("Đề nghị không thuộc Driver này.");
        if (offer.Status != AssignmentOfferStatus.Pending || clock.GetUtcNow() >= offer.ExpiresAt ||
            trip.Status != TripStatus.AwaitingDriverResponse || trip.CurrentDriverId is not null)
            throw new BadRequestException("Đề nghị không còn hiệu lực.");
        await EnsureEligibleAsync(trip, driver, cancellationToken);
        offer.Status = AssignmentOfferStatus.Accepted;
        trip.Status = TripStatus.Assigned;
        await db.SaveChangesAsync(cancellationToken);
        db.TripAssignments.Add(new TripAssignment
        {
            TripId = trip.Id, DriverId = driver.Id, AssignmentOfferId = offer.Id,
            AssignedAt = clock.GetUtcNow(), IsCurrent = true
        });
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    public async Task<bool> ExpireOneAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var candidate = await db.AssignmentOffers.AsNoTracking()
            .Where(o => o.Status == AssignmentOfferStatus.Pending && o.ExpiresAt <= now)
            .OrderBy(o => o.ExpiresAt).Select(o => new { o.Id, o.TripId })
            .FirstOrDefaultAsync(cancellationToken);
        if (candidate is null) return false;
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        var trip = (await db.Trips.FromSqlInterpolated($"SELECT * FROM public.trips WHERE trip_id = {candidate.TripId} FOR UPDATE")
            .ToListAsync(cancellationToken)).Single();
        var offer = (await db.AssignmentOffers.FromSqlInterpolated($"SELECT * FROM public.assignment_offers WHERE assignment_offer_id = {candidate.Id} FOR UPDATE")
            .ToListAsync(cancellationToken)).Single();
        if (offer.Status != AssignmentOfferStatus.Pending || offer.ExpiresAt > clock.GetUtcNow()) return true;
        offer.Status = AssignmentOfferStatus.Expired;
        if (trip.Status == TripStatus.AwaitingDriverResponse && trip.CurrentDriverId is null)
            trip.Status = TripStatus.WaitingAssignment;
        await db.SaveChangesAsync(cancellationToken);
        db.OfferRealtimeOutbox.Add(new OfferRealtimeOutbox
        {
            AssignmentOfferId = offer.Id, EventKind = "ASSIGNMENT_EXPIRED",
            CreatedAt = clock.GetUtcNow(), NextAttemptAt = clock.GetUtcNow()
        });
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return true;
    }

    private async Task EnsureEligibleAsync(Trip trip, Driver driver, CancellationToken cancellationToken)
    {
        if (trip.PlannedEndAt is not DateTimeOffset end || end <= trip.PlannedStartAt)
            throw new BadRequestException("Chuyến cần khoảng thời gian dự kiến hợp lệ.");
        var request = await db.TransportRequests.Active().AsNoTracking().SingleOrDefaultAsync(r => r.Id == trip.RequestId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy yêu cầu vận chuyển.");
        if (request.Status != TransportRequestStatus.ReadyForDispatch || request.ApprovedAt is null)
            throw new BadRequestException("Yêu cầu chưa sẵn sàng điều phối.");
        var account = await db.Accounts.AsNoTracking().SingleAsync(a => a.Id == driver.AccountId, cancellationToken);
        if (account.Role != AccountRole.Driver || account.Status != AccountStatus.Active || account.MustChangePassword ||
            driver.EmploymentStatus != DriverEmploymentStatus.Active || driver.Readiness != DriverReadinessStatus.Ready ||
            driver.VehicleTypeId is null)
            throw new BadRequestException("Driver hoặc tài khoản không sẵn sàng.");
        var vehicle = await db.VehicleTypes.AsNoTracking().SingleAsync(v => v.Id == driver.VehicleTypeId, cancellationToken);
        var localEnd = TimeZoneInfo.ConvertTime(end, TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh"));
        if (!vehicle.IsActive || driver.LicenseExpiresAt < DateOnly.FromDateTime(localEnd.DateTime) ||
            vehicle.MaximumWeightKg < request.TotalWeightKg || vehicle.MaximumVolumeM3 < request.TotalVolumeM3)
            throw new BadRequestException("Loại xe, tải trọng hoặc giấy phép không phù hợp.");
        if (!await db.WorkScheduleEntries.AsNoTracking().AnyAsync(e => e.DriverId == driver.Id &&
            e.EntryType == ScheduleEntryType.Shift && e.WorkSchedule.Status == WorkScheduleStatus.Published &&
            e.StartAt <= trip.PlannedStartAt && e.EndAt >= end, cancellationToken))
            throw new BadRequestException("Chuyến không nằm trọn trong ca đã công bố.");
        if (await db.TripAssignments.AsNoTracking().AnyAsync(a => a.DriverId == driver.Id && a.IsCurrent &&
            a.Trip.Status != TripStatus.Completed && a.Trip.PlannedEndAt > trip.PlannedStartAt &&
            a.Trip.PlannedStartAt < end, cancellationToken))
            throw new BadRequestException("Driver đã có chuyến trùng thời gian.");
    }
}
