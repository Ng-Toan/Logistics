using System.Security.Cryptography;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Trips;

internal sealed partial class TripPlanningService
{
    private async Task RequireAdminAsync(long actor, CancellationToken ct)
    {
        if (!await db.Accounts.AsNoTracking().AnyAsync(a => a.Id == actor && a.Role == AccountRole.Admin
            && a.Status == AccountStatus.Active && !a.MustChangePassword, ct))
            throw new ForbiddenException("Chỉ Admin đang hoạt động được đổi kế hoạch.");
    }

    private async Task<TripAssignment> UnstartedAssignmentAsync(Trip trip, CancellationToken ct)
    {
        var a = await db.TripAssignments.AsNoTracking().SingleOrDefaultAsync(a => a.TripId == trip.Id && a.IsCurrent, ct);
        if (trip.Status != TripStatus.Assigned || trip.ActualStartAt != null || trip.WorkCompletedAt != null || trip.CompletedAt != null || trip.CustomerCompletedAt != null
            || a is null || trip.CurrentDriverId != a.DriverId || a.StartedAt != null || a.EndedAt != null
            || await db.TripStops.AnyAsync(s => s.TripId == trip.Id && (s.Status != TripStopStatus.Pending
                || s.ArrivedAt != null || s.ServiceStartedAt != null || s.CompletedAt != null), ct)
            || await db.StopCargoResults.AnyAsync(r => r.TripStop.TripId == trip.Id
                && (r.ResultStatus != StopCargoResultStatus.Pending || r.ActualQuantity != null || r.ActualWeightKg != null), ct)
            || await db.ReturnHandovers.AnyAsync(h => h.TripId == trip.Id, ct))
            throw new ConflictException("Chỉ đổi kế hoạch chuyến đã phân công, chưa khởi hành và chưa có tác nghiệp thực tế.");
        return a;
    }

    private static void SetPlan(Trip trip, PlanningResult plan)
    {
        trip.ExecutionStartAt = plan.StartAt; trip.ExecutionCompletionAt = plan.CompletionAt;
        trip.OccupiedUntil = plan.OccupiedUntil; trip.PlanningBasis = plan.Basis;
        trip.PlanningSnapshot = JsonSerializer.Serialize(plan);
        trip.PlanningPolicyVersion = plan.PolicyVersion;
    }

    public async Task<AssignedReplanPreview> PreviewAssignedAsync(long tripId, DateTimeOffset start, long actorId, CancellationToken token)
    {
        await RequireAdminAsync(actorId, token);
        var trip = await db.Trips.AsNoTracking().SingleOrDefaultAsync(t => t.Id == tripId, token)
            ?? throw new NotFoundException("Không tìm thấy chuyến.");
        var assignment = await UnstartedAssignmentAsync(trip, token);
        var manifest = await LoadAsync(trip.RequestId, trip.Id, token);
        var plan = await CalculateAsync(manifest, start.ToUniversalTime(), token);
        SetPlan(trip, plan);
        var driver = await db.Drivers.AsNoTracking().SingleAsync(d => d.Id == assignment.DriverId, token);
        var evaluation = await EvaluateAsync(trip, driver, manifest, token, replanAssigned: true);
        if(!await db.Trips.AsNoTracking().AnyAsync(t=>t.Id==tripId&&t.RowVersion==trip.RowVersion&&t.Status==TripStatus.Assigned
            &&t.CurrentDriverId==assignment.DriverId&&t.ActualStartAt==null&&t.WorkCompletedAt==null,token))
            throw new ConflictException("Chuyến đã thay đổi hoặc đã khởi hành trong lúc đánh giá; tải lại trước khi đổi kế hoạch.");
        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Plan = plan, assignment.Id, trip.RowVersion, evaluation.ChainBasis })));
        return new(trip.RowVersion, assignment.Id, plan, evaluation, fingerprint);
    }

    public Task<PlanningResult> ReplanAssignedAsync(long tripId, AssignedReplanInput input, long actorId, CancellationToken token)
        => PlanningConcurrency.ExecuteAsync(() => ReplanCoreAsync(tripId, input, actorId, token));

    private async Task<PlanningResult> ReplanCoreAsync(long id, AssignedReplanInput input, long actor, CancellationToken ct)
    {
        await RequireAdminAsync(actor, ct);
        if (input.CommandId == Guid.Empty) throw new BadRequestException("Cần mã thao tác.");
        // A replay is read only; the durable response is checked again under the trip lock below.
        var path = $"/api/trips/{id}/assigned-plan";
        var key = input.CommandId.ToString("N");
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input)));
        var replay = await db.IdempotencyRequests.AsNoTracking().SingleOrDefaultAsync(i => i.AccountId == actor
            && i.HttpMethod == IdempotencyHttpMethod.Put && i.RequestPath == path && i.IdempotencyKey == key, ct);
        PlanningResult Replay(IdempotencyRequest r) => r.RequestHash == hash && r.ProcessingStatus == IdempotencyProcessingStatus.Completed
            ? r.ResponseBody!.Deserialize<PlanningResult>()! : throw new ConflictException("Mã thao tác đã dùng với nội dung khác.");
        if (replay != null) return Replay(replay);
        var preview = await PreviewAssignedAsync(id, input.StartAt, actor, ct);
        if (preview.RowVersion != input.RowVersion || preview.AssignmentId != input.AssignmentId || preview.Plan.Basis != input.Basis || preview.PreviewBasis != input.PreviewBasis)
            throw new ConflictException("Chuyến, phân công hoặc căn cứ đã thay đổi. Xem trước lại.");
        if (preview.Plan.Outcome != "Calculated" || preview.Driver.Outcome != "Eligible")
            throw new BadRequestException(string.Join("; ", preview.Plan.Issues.Concat(preview.Driver.Issues).Select(i => i.Message)));
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Logistics.Infrastructure.TransportRequests.RequestFulfillmentService.LockTripAsync(db,id,ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout='5s'", ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.trips WHERE trip_id={id} FOR UPDATE", ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.drivers WHERE driver_id={preview.Driver.DriverId} FOR UPDATE", ct);
        db.ChangeTracker.Clear();
        var trip = await db.Trips.SingleAsync(t => t.Id == id, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.transport_requests WHERE request_id={trip.RequestId} FOR UPDATE", ct);
        var driver = await db.Drivers.AsNoTracking().SingleAsync(d => d.Id == preview.Driver.DriverId, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.accounts WHERE account_id={actor} OR account_id={driver.AccountId} ORDER BY account_id FOR SHARE", ct);
        if (driver.VehicleTypeId is { } vehicle)
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.vehicle_types WHERE vehicle_type_id={vehicle} FOR SHARE", ct);
        await RequireAdminAsync(actor, ct);
        replay = await db.IdempotencyRequests.AsNoTracking().SingleOrDefaultAsync(i => i.AccountId == actor
            && i.HttpMethod == IdempotencyHttpMethod.Put && i.RequestPath == path && i.IdempotencyKey == key, ct);
        if (replay != null) { await tx.CommitAsync(ct); return Replay(replay); }
        var assignment = await UnstartedAssignmentAsync(trip, ct);
        var manifest = await LoadAsync(trip.RequestId, id, ct);
        if (trip.RowVersion != input.RowVersion || assignment.Id != input.AssignmentId || assignment.DriverId != driver.Id || manifest.Basis != input.Basis)
            throw new ConflictException("Chuyến, phân công hoặc căn cứ đã thay đổi. Xem trước lại.");
        var before = JsonSerializer.Serialize(new { trip.PlannedStartAt, trip.PlannedEndAt, trip.PlanningSnapshot, assignment.Id, assignment.DriverId });
        SetPlan(trip, preview.Plan);
        var evaluation = await EvaluateAsync(trip, driver, manifest, ct, allowProvider: false, replanAssigned: true);
        if (evaluation.ChainBasis != preview.Driver.ChainBasis)
            throw new ConflictException("Căn cứ hành trình đã thay đổi. Xem trước lại.");
        if (evaluation.Outcome != "Eligible") throw new ConflictException(string.Join("; ", evaluation.Issues.Select(i => i.Message)));
        var trackedAssignment = await db.TripAssignments.SingleAsync(a => a.Id == assignment.Id, ct);
        SetConnection(trackedAssignment, evaluation);
        await UpdateFollowingConnectionAsync(id, driver.Id, evaluation, ct);
        trip.PlannedStartAt = preview.Plan.StartAt!.Value; trip.PlannedEndAt = preview.Plan.CompletionAt!.Value;
        var now = clock.GetUtcNow();
        db.AuditLogs.Add(new AuditLog { ActorAccountId = actor, ActorType = AuditActorType.Admin, Action = "TRIP_ASSIGNED_REPLANNED",
            EntityType = "TRIP", EntityId = id, Description = JsonSerializer.Serialize(new { Before = before, After = preview.Plan, AssignmentId = assignment.Id }), CreatedAt = now });
        db.IdempotencyRequests.Add(new IdempotencyRequest { AccountId = actor, HttpMethod = IdempotencyHttpMethod.Put,
            RequestPath = path, IdempotencyKey = key, RequestHash = hash, ProcessingStatus = IdempotencyProcessingStatus.Completed,
            ResponseStatusCode = 200, ResponseBody = JsonSerializer.SerializeToDocument(preview.Plan), CreatedAt = now, UpdatedAt = now,
            CompletedAt = now, ExpiresAt = now.AddDays(7) });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return preview.Plan;
    }
}
