using Logistics.Application.Common.Exceptions;
using Logistics.Application.Notifications;
using Logistics.Application.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Notifications;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Fulfillment = Logistics.Infrastructure.TransportRequests.RequestFulfillmentService;

namespace Logistics.Infrastructure.Trips;

internal sealed class DirectAssignmentService(
    LogisticsDbContext db,
    TimeProvider clock,
    TripPlanningService planning,
    INotificationWriter? notifications = null) : IDirectAssignmentService
{
    public Task<long> AssignAsync(long tripId, long driverId, long actorId, CancellationToken cancellationToken)
        => throw new BadRequestException("Cần phiên bản chuyến và căn cứ kế hoạch hiện hành.");

    public Task<long> AssignAsync(long tripId, long driverId, long actorId, long rowVersion, string basis, CancellationToken cancellationToken)
        => PlanningConcurrency.ExecuteAsync(() => AssignCoreAsync(tripId, driverId, actorId, rowVersion, basis, cancellationToken));

    public Task<long> AssignAsync(long tripId,long driverId,long actorId,long rowVersion,string basis,string chainBasis,CancellationToken token)
        => PlanningConcurrency.ExecuteAsync(()=>AssignCoreAsync(tripId,driverId,actorId,rowVersion,basis,token,chainBasis));

    private async Task<long> AssignCoreAsync(long tripId, long driverId, long actorId, long rowVersion, string basis, CancellationToken cancellationToken, string? chainBasis = null)
    {
        if (tripId <= 0 || driverId <= 0) throw new BadRequestException("Chuyến và tài xế phải hợp lệ.");
        if (!await db.Accounts.AnyAsync(a => a.Id == actorId && a.Role == AccountRole.Admin
            && a.Status == AccountStatus.Active && !a.MustChangePassword, cancellationToken))
            throw new ForbiddenException("Chỉ quản trị viên đang hoạt động được phân công.");
        // Provider work finishes before any write locks. Recheck all authoritative data under locks below.
        var before = await db.Trips.AsNoTracking().SingleOrDefaultAsync(t => t.Id == tripId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy chuyến.");
        var beforeDriver = await db.Drivers.AsNoTracking().SingleOrDefaultAsync(d => d.Id == driverId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy tài xế.");
        var preflight = await planning.EvaluateAsync(before, beforeDriver, await planning.LoadAsync(before.RequestId, tripId, cancellationToken), cancellationToken);
        if (chainBasis is not null && chainBasis != preflight.ChainBasis)
            throw new ConflictException("Căn cứ hành trình đã thay đổi. Hãy tải lại đánh giá trước khi phân công.");
        if (preflight.Outcome != "Eligible") throw new BadRequestException(string.Join("; ", preflight.Issues.Select(i => i.Message)));
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        await Fulfillment.LockAsync(db,before.RequestId,cancellationToken);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout='5s'", cancellationToken);
        var trip = (await db.Trips.FromSqlInterpolated($"SELECT * FROM public.trips WHERE trip_id = {tripId} FOR UPDATE")
            .ToListAsync(cancellationToken)).SingleOrDefault() ?? throw new NotFoundException("Không tìm thấy chuyến.");
        var driver = (await db.Drivers.FromSqlInterpolated($"SELECT * FROM public.drivers WHERE driver_id = {driverId} FOR UPDATE")
            .ToListAsync(cancellationToken)).SingleOrDefault() ?? throw new NotFoundException("Không tìm thấy tài xế.");
        if (trip.RowVersion != rowVersion || trip.PlanningBasis != basis)
            throw new ConflictException("Chuyến hoặc kế hoạch đã thay đổi. Hãy tải lại.");
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.transport_requests WHERE request_id={trip.RequestId} FOR UPDATE", cancellationToken);
        var lockedRequest = await db.TransportRequests.AsNoTracking()
            .Where(r => r.Id == trip.RequestId)
            .Select(r => new { r.RequestType, r.FrameworkAgreementId })
            .SingleAsync(cancellationToken);
        if (lockedRequest.RequestType == TransportRequestType.Normal && lockedRequest.FrameworkAgreementId is { } faId)
        {
            // Canonical DAG: root -> trip -> request -> customer_framework_agreements (FOR SHARE) before sampling decisionNow.
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM public.customer_framework_agreements WHERE agreement_id={faId} FOR SHARE",
                cancellationToken);
        }
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.accounts WHERE account_id={driver.AccountId} OR account_id={actorId} ORDER BY account_id FOR SHARE", cancellationToken);
        if (driver.VehicleTypeId is { } vehicleId)
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.vehicle_types WHERE vehicle_type_id={vehicleId} FOR SHARE", cancellationToken);
        if (trip.Status != TripStatus.WaitingAssignment || trip.CurrentDriverId is not null || trip.ActualStartAt is not null)
            throw new BadRequestException("Chỉ phân công trực tiếp chuyến đang chờ và chưa khởi hành.");
        if (!await db.Accounts.AsNoTracking().AnyAsync(a => a.Id == actorId && a.Role == AccountRole.Admin && a.Status == AccountStatus.Active && !a.MustChangePassword, cancellationToken))
            throw new ForbiddenException("Tài khoản Admin không còn hoạt động.");
        var evaluation = await planning.EvaluateAsync(trip, driver, await planning.LoadAsync(trip.RequestId, tripId, cancellationToken), cancellationToken, allowProvider: false);
        if (evaluation.ChainBasis != preflight.ChainBasis)
            throw new ConflictException("Căn cứ hành trình đã thay đổi. Hãy đánh giá lại.");
        if (evaluation.Outcome != "Eligible") throw new ConflictException(string.Join("; ", evaluation.Issues.Select(i => i.Message)));
        var assignment = new TripAssignment { TripId = tripId, DriverId = driverId, AssignedAt = clock.GetUtcNow(), IsCurrent = true };
        TripPlanningService.SetConnection(assignment, evaluation);
        db.TripAssignments.Add(assignment);
        await db.SaveChangesAsync(cancellationToken);
        await planning.UpdateFollowingConnectionAsync(tripId, driverId, evaluation, cancellationToken);
        // The database synchronizes current_driver_id from the inserted assignment.
        await db.Entry(trip).ReloadAsync(cancellationToken);
        trip.Status = TripStatus.Assigned;
        db.AuditLogs.Add(new AuditLog
        {
            ActorAccountId = actorId,
            ActorType = AuditActorType.Admin,
            Action = "TRIP_ASSIGNED",
            EntityType = "TRIP",
            EntityId = tripId,
            Description = $"Phân công trực tiếp tài xế {driverId}.",
            CreatedAt = clock.GetUtcNow()
        });
        var writer = notifications ?? new NotificationWriter(db, clock);
        await writer.AddForAccountAsync(
            driver.AccountId,
            NotificationType.Assignment,
            $"Phân công chuyến mới: {trip.TripCode}",
            $"Bạn đã được phân công thực hiện chuyến {trip.TripCode}.",
            "TRIP",
            tripId,
            cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO public.direct_assignment_outbox(assignment_id,driver_account_id)
            VALUES ({assignment.Id},{driver.AccountId})
            """, cancellationToken);
        await Fulfillment.SyncAsync(db,trip.RequestId,actorId,"Phân công tài xế thành công",cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return assignment.Id;
    }
}
