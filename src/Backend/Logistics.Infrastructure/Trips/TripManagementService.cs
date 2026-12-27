using System.Data;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Staff;
using Logistics.Infrastructure.Staff;
using Logistics.Application.Trips;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Fulfillment = Logistics.Infrastructure.TransportRequests.RequestFulfillmentService;

namespace Logistics.Infrastructure.Trips;

public sealed class TripManagementService(LogisticsDbContext db, TimeProvider clock, IStaffWorkflowActor? actor = null) : ITripManagementService
{
    private sealed record EligibleCandidateRow(
        long Id,
        string RequestCode,
        long CustomerId,
        string CustomerName,
        long? ParentRequestId,
        TransportRequestType RequestType,
        DateTimeOffset? RequestedPickupAt,
        DateTimeOffset? RequestedDeliveryAt,
        decimal TotalWeightKg,
        decimal TotalVolumeM3);

    private sealed record AncestorNode(
        long Id,
        long? ParentRequestId,
        long CustomerId,
        TransportRequestType RequestType,
        DateTimeOffset? DeletedAt,
        TransportRequestStatus Status);

    private sealed record WarehouseReadyRow(long Id, bool Ready);

    private async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?> BeginReadOnlySnapshotAsync(CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null || !db.Database.IsNpgsql())
        {
            return null;
        }

        var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        try
        {
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    public async Task<IReadOnlyList<EligibleTripRequestResponse>> EligibleRequestsAsync(CancellationToken token)
    {
        await using var snapshot = await BeginReadOnlySnapshotAsync(token);

        var candidates = await db.TransportRequests.AsNoTracking()
            .Where(r => (r.RequestType == TransportRequestType.Normal && r.ParentRequestId == null
                    || r.RequestType == TransportRequestType.Redelivery && r.ParentRequestId != null)
                && r.Status == TransportRequestStatus.ReadyForDispatch
                && r.ApprovedAt != null
                && r.DeletedAt == null
                && !db.Trips.Any(t => t.RequestId == r.Id))
            .OrderByDescending(r => r.CreatedAt)
            .ThenByDescending(r => r.Id)
            .Select(r => new EligibleCandidateRow(
                r.Id,
                r.RequestCode,
                r.CustomerId,
                r.Customer.CustomerName,
                r.ParentRequestId,
                r.RequestType,
                r.RequestedPickupAt,
                r.RequestedDeliveryAt,
                r.TotalWeightKg,
                r.TotalVolumeM3))
            .ToListAsync(token);

        if (candidates.Count == 0)
        {
            if (snapshot is not null)
            {
                await snapshot.CommitAsync(token);
            }

            return [];
        }

        var nodesById = new Dictionary<long, AncestorNode>(candidates.Count);
        foreach (var candidate in candidates)
        {
            nodesById[candidate.Id] = new AncestorNode(
                candidate.Id,
                candidate.ParentRequestId,
                candidate.CustomerId,
                candidate.RequestType,
                null,
                TransportRequestStatus.ReadyForDispatch);
        }

        // Batch-load ancestor closure strictly for redelivery candidates without filtering out
        // IN_PROGRESS/DISPATCHED/COMPLETED/CLOSED parents or roots.
        var frontier = candidates
            .Where(c => c.RequestType == TransportRequestType.Redelivery && c.ParentRequestId.HasValue)
            .Select(c => c.ParentRequestId!.Value)
            .Where(id => !nodesById.ContainsKey(id))
            .Distinct()
            .ToArray();

        while (frontier.Length > 0)
        {
            var fetched = await db.TransportRequests.AsNoTracking()
                .Where(r => frontier.Contains(r.Id))
                .Select(r => new AncestorNode(
                    r.Id,
                    r.ParentRequestId,
                    r.CustomerId,
                    r.RequestType,
                    r.DeletedAt,
                    r.Status))
                .ToArrayAsync(token);

            foreach (var node in fetched)
            {
                nodesById[node.Id] = node;
            }

            frontier = fetched
                .Where(n => n.DeletedAt == null
                    && n.Status != TransportRequestStatus.Cancelled
                    && n.RequestType == TransportRequestType.Redelivery
                    && n.ParentRequestId.HasValue
                    && !nodesById.ContainsKey(n.ParentRequestId.Value))
                .Select(n => n.ParentRequestId!.Value)
                .Distinct()
                .ToArray();
        }

        var resolvedRoots = new Dictionary<long, long>(candidates.Count);
        foreach (var candidate in candidates)
        {
            if (candidate.RequestType == TransportRequestType.Normal && candidate.ParentRequestId is null)
            {
                resolvedRoots[candidate.Id] = candidate.Id;
                continue;
            }

            var current = nodesById[candidate.Id];
            var seen = new HashSet<long> { current.Id };
            var valid = true;
            while (current.RequestType == TransportRequestType.Redelivery)
            {
                if (current.ParentRequestId is not { } parentId
                    || !seen.Add(parentId)
                    || !nodesById.TryGetValue(parentId, out var ancestor)
                    || ancestor.DeletedAt != null
                    || ancestor.Status == TransportRequestStatus.Cancelled
                    || ancestor.CustomerId != candidate.CustomerId)
                {
                    valid = false;
                    break;
                }

                current = ancestor;
            }

            if (valid && current.RequestType == TransportRequestType.Normal && current.ParentRequestId is null)
            {
                resolvedRoots[candidate.Id] = current.Id;
            }
        }

        var (standardPaid, activeFramework, frozenFramework) = await TripDepositGuard.AuthorizedDispatchRootIdsAsync(
            db,
            resolvedRoots.Values.Distinct().ToArray(),
            clock.GetUtcNow(),
            token);

        var authorizedIds = new HashSet<long>();
        var pendingRedeliveryIds = new List<long>();
        foreach (var candidate in candidates)
        {
            if (!resolvedRoots.TryGetValue(candidate.Id, out var rootId))
            {
                continue;
            }

            if (candidate.RequestType == TransportRequestType.Normal)
            {
                if (standardPaid.Contains(rootId) || activeFramework.Contains(rootId))
                {
                    authorizedIds.Add(candidate.Id);
                }
            }
            else if (standardPaid.Contains(rootId) || frozenFramework.Contains(rootId))
            {
                pendingRedeliveryIds.Add(candidate.Id);
            }
        }

        if (pendingRedeliveryIds.Count > 0)
        {
            var readyRedeliveries = await WarehouseManifestReadyBatchAsync(pendingRedeliveryIds.ToArray(), token);
            authorizedIds.UnionWith(readyRedeliveries);
        }

        if (snapshot is not null)
        {
            await snapshot.CommitAsync(token);
        }

        return candidates
            .Where(c => authorizedIds.Contains(c.Id))
            .Select(c => new EligibleTripRequestResponse(
                c.Id,
                c.RequestCode,
                c.CustomerName,
                c.RequestedPickupAt,
                c.RequestedDeliveryAt,
                c.TotalWeightKg,
                c.TotalVolumeM3))
            .ToArray();
    }

    public async Task<TripCreatePreviewResponse> PreviewAsync(long requestId, CancellationToken token)
    {
        await using var snapshot = await BeginReadOnlySnapshotAsync(token);

        var request = await db.TransportRequests.AsNoTracking()
            .Include(r => r.Customer)
            .SingleOrDefaultAsync(r => r.Id == requestId
                && r.DeletedAt == null
                && (r.RequestType == TransportRequestType.Normal && r.ParentRequestId == null
                    || r.RequestType == TransportRequestType.Redelivery && r.ParentRequestId != null)
                && r.Status == TransportRequestStatus.ReadyForDispatch
                && r.ApprovedAt != null, token)
            ?? throw new NotFoundException("Yêu cầu không còn đủ điều kiện tạo chuyến.");

        var authorized = await TripDepositGuard.HasDispatchAuthorizationAsync(
            db,
            request.Id,
            requireActiveAgreement: request.RequestType == TransportRequestType.Normal,
            clock.GetUtcNow(),
            token);
        if (!authorized
            || (request.RequestType == TransportRequestType.Redelivery
                && !await WarehouseManifestReadyAsync(db, request.Id, token)))
        {
            throw new NotFoundException("Yêu cầu không còn đủ điều kiện tạo chuyến.");
        }

        if (await db.Trips.AnyAsync(t => t.RequestId == requestId, token))
        {
            throw new ConflictException("Yêu cầu này đã có chuyến.");
        }

        var stops = await db.RequestStops.AsNoTracking().Where(s => s.RequestId == requestId)
            .OrderBy(s => s.SequenceNumber).ThenBy(s => s.Id).ToListAsync(token);
        var lots = await db.CargoLots.AsNoTracking().Where(c => c.RequestId == requestId)
            .OrderBy(c => c.Id).ToListAsync(token);

        if (snapshot is not null)
        {
            await snapshot.CommitAsync(token);
        }

        return new TripCreatePreviewResponse(request.Id, request.RequestCode,
            request.Customer.CustomerName, request.RequestedPickupAt, request.RequestedDeliveryAt,
            request.TotalWeightKg, request.TotalVolumeM3,
            stops.Select(s => new TripStopResponse(0, s.Id, s.StopType.ToString(),
                s.SequenceNumber, s.Address, s.ContactName, s.ContactPhone,
                s.WindowStartAt, s.WindowEndAt, s.Note)).ToArray(),
            lots.Select(c => new TripCargoResponse(c.Id, c.CargoCode, c.CargoName,
                c.Quantity, c.Unit, c.WeightKg, c.VolumeM3, c.PickupStopId,
                c.DeliveryStopId)).ToArray());
    }

    public async Task<IReadOnlyList<TripSummaryResponse>> ListAsync(CancellationToken token)
    {
        var rows = await ScopedTrips().OrderByDescending(t => t.CreatedAt)
            .ThenByDescending(t => t.Id)
            .Select(t => new { t.ActualStartAt, t.WorkCompletedAt, Summary = new TripSummaryResponse(t.Id, t.TripCode, t.RequestId, t.Request.RequestCode,
                t.Request.Customer.CustomerName, t.Status.ToString(), t.PlannedStartAt,
                t.PlannedEndAt ?? t.PlannedStartAt, t.RowVersion,
                db.TripStops.Count(s => s.TripId == t.Id && s.StopType == StopType.Pickup),
                db.TripStops.Count(s => s.TripId == t.Id && s.StopType == StopType.Delivery),
                t.ExecutionStartAt, t.ExecutionCompletionAt, t.OccupiedUntil,
                t.CurrentDriverId, t.CurrentDriver == null ? null : t.CurrentDriver.FullName) })
            .ToListAsync(token);
        if (actor.IsStaff() || rows.Count == 0) return rows.Select(r => r.Summary).ToArray();
        var facts = await TripSummaryFacts.LoadAsync(db, rows.Select(r => r.Summary.Id).ToArray(),
            rows.Select(r => r.Summary.RequestId).Distinct().ToArray(), token);
        return rows.Select(r => ApplyFacts(r.Summary, r.WorkCompletedAt,
            facts(r.Summary.Id, r.Summary.RequestId, r.ActualStartAt, r.WorkCompletedAt))).ToArray();
    }

    public async Task<TripDetailResponse> GetAsync(long id, CancellationToken token)
    {
        var trip = await ScopedTrips().Include(t => t.CurrentDriver).Include(t => t.Request)
            .ThenInclude(r => r.Customer).SingleOrDefaultAsync(t => t.Id == id, token)
            ?? throw new NotFoundException("Không tìm thấy chuyến.");
        var fulfillment=(await Fulfillment.LoadAsync(db,[trip.RequestId],actor,token))[trip.RequestId];
        if (actor.IsStaff())
            return new TripDetailResponse(Summary(trip, trip.Request.RequestCode, trip.Request.Customer.CustomerName,
                await db.TripStops.CountAsync(s => s.TripId == id && s.StopType == StopType.Pickup, token),
                await db.TripStops.CountAsync(s => s.TripId == id && s.StopType == StopType.Delivery, token)),
                trip.Request.RequestedPickupAt, trip.Request.RequestedDeliveryAt, [], [], false){Fulfillment=fulfillment};
        var stops = await db.TripStops.AsNoTracking().Where(s => s.TripId == id)
            .Include(s => s.RequestStop).OrderBy(s => s.PlannedSequence).ToListAsync(token);
        var lots = await db.CargoLots.AsNoTracking().Where(c => c.RequestId == trip.RequestId)
            .OrderBy(c => c.Id).ToListAsync(token);
        var canEdit = trip.Status == TripStatus.WaitingAssignment && trip.CurrentDriverId is null
            && !await db.AssignmentOffers.AnyAsync(o => o.TripId == id, token)
            && !await db.TripAssignments.AnyAsync(a => a.TripId == id, token);
        return new TripDetailResponse(
            await EnrichAsync(Summary(trip, trip.Request.RequestCode, trip.Request.Customer.CustomerName,
                stops.Count(s => s.StopType == StopType.Pickup), stops.Count(s => s.StopType == StopType.Delivery)), token),
            trip.Request.RequestedPickupAt, trip.Request.RequestedDeliveryAt,
            stops.Select(s => new TripStopResponse(s.Id, s.RequestStopId, s.StopType.ToString(),
                s.PlannedSequence, s.Address, s.RequestStop.ContactName,
                s.RequestStop.ContactPhone, s.RequestStop.WindowStartAt,
                s.RequestStop.WindowEndAt, s.RequestStop.Note)).ToArray(),
            lots.Select(c => new TripCargoResponse(c.Id, c.CargoCode, c.CargoName,
                c.Quantity, c.Unit, c.WeightKg, c.VolumeM3, c.PickupStopId,
                c.DeliveryStopId)).ToArray(), canEdit)
        {
            Fulfillment = fulfillment,
            CancellationOption = await CancellationOptionAsync(trip, trip.Request, false, token)
        };
    }

    public async Task<TripDetailResponse> CreateAsync(CreateTripRequest input, long actorId, CancellationToken token)
    {
        ValidateTimes(input.PlannedStartAt, input.PlannedEndAt);
        if (input.RequestId <= 0) throw new BadRequestException("Yêu cầu vận chuyển không hợp lệ.");
        long createdId;
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout='5s'", token);
        try
        {
            await EnsureAdminAsync(actorId, token);
            await Fulfillment.LockAsync(db,input.RequestId,token);
            var request = (await db.TransportRequests.FromSqlInterpolated(
                $"SELECT * FROM public.transport_requests WHERE request_id={input.RequestId} FOR UPDATE")
                .ToListAsync(token)).SingleOrDefault()
                ?? throw new NotFoundException("Không tìm thấy yêu cầu vận chuyển.");
            if ((request.RequestType == TransportRequestType.Normal ? request.ParentRequestId is not null : request.RequestType != TransportRequestType.Redelivery || request.ParentRequestId is null)
                || request.Status != TransportRequestStatus.ReadyForDispatch
                || request.ApprovedAt is null || request.DeletedAt is not null)
                throw new ConflictException("Yêu cầu không còn đủ điều kiện tạo chuyến. Hãy tải lại.");
            if (await db.Trips.AnyAsync(t => t.RequestId == request.Id, token))
                throw new ConflictException("Yêu cầu này đã có chuyến.");
            var stops = await db.RequestStops.AsNoTracking().Where(s => s.RequestId == request.Id)
                .OrderBy(s => s.SequenceNumber).ThenBy(s => s.Id).ToListAsync(token);
            var lots = await db.CargoLots.AsNoTracking().Where(c => c.RequestId == request.Id).ToListAsync(token);
            ValidateManifest(stops, lots, request.RequestType);
            if(request.RequestType==TransportRequestType.Redelivery)
            {
                foreach(var origin in lots.Select(c=>c.OriginCargoLotId!.Value).Distinct().Order())
                    await db.CargoLots.FromSqlInterpolated($"SELECT * FROM public.cargo_lots WHERE cargo_lot_id={origin} FOR UPDATE").AsNoTracking().ToListAsync(token);
                if(!await WarehouseManifestReadyAsync(db,request.Id,token))
                    throw new ConflictException("Nguồn Kho hoặc số dư lượng/kg không nhất quán. Cần đối chiếu hồ sơ giao bổ sung trước khi tạo chuyến.");
            }
            await new TripDepositGuard(db, clock).EnsureEligibleAsync(request.Id, token);
            var oldTimePassed =
                request.RequestedPickupAt is { } pickup && pickup <= clock.GetUtcNow()
                || request.RequestedDeliveryAt is { } delivery && delivery <= clock.GetUtcNow();
            if (oldTimePassed && (!input.ConfirmedCustomerContact
                || string.IsNullOrWhiteSpace(input.CustomerContactNote)))
                throw new BadRequestException("Giờ khách mong muốn đã qua. Cần xác nhận đã trao đổi lại và ghi chú nội dung.");

            var trip = new Trip
            {
                TripCode = await db.Database.SqlQueryRaw<string>("SELECT public.next_trip_code() AS \"Value\"").SingleAsync(token),
                RequestId = request.Id, Status = TripStatus.WaitingAssignment,
                CreatedByAccountId = actorId,
                PlannedStartAt = input.PlannedStartAt.ToUniversalTime(),
                PlannedEndAt = input.PlannedEndAt.ToUniversalTime()
            };
            db.Trips.Add(trip);
            await db.SaveChangesAsync(token);
            foreach (var stop in stops)
                db.TripStops.Add(new TripStop
                {
                    TripId = trip.Id, RequestStopId = stop.Id, StopType = stop.StopType,
                    PlannedSequence = stop.SequenceNumber, Address = stop.Address,
                    Latitude = stop.Latitude, Longitude = stop.Longitude,
                    Status = TripStopStatus.Pending
                });
            db.AuditLogs.Add(new AuditLog
            {
                ActorAccountId = actorId, ActorType = AuditActorType.Admin,
                Action = "TRIP_CREATED", EntityType = "TRIP", EntityId = trip.Id,
                Description = "Tạo chuyến từ yêu cầu đã sẵn sàng điều phối.",
                Reason = oldTimePassed ? input.CustomerContactNote!.Trim() : null,
                Metadata = JsonSerializer.SerializeToDocument(new
                {
                    requestId = request.Id, plannedStartAt = trip.PlannedStartAt,
                    plannedEndAt = trip.PlannedEndAt, confirmedCustomerContact = oldTimePassed
                })
            });
            await db.SaveChangesAsync(token);
            createdId = trip.Id;
            await Fulfillment.SyncAsync(db,request.Id,actorId,"Tạo chuyến; chưa khởi hành",token);
            await transaction.CommitAsync(token);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg
            && pg.SqlState == PostgresErrorCodes.UniqueViolation)
        { throw new ConflictException("Yêu cầu đã có chuyến hoặc mã chuyến bị trùng. Hãy tải lại.", ex); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg
            && pg.SqlState == "P1051")
        { throw new ConflictException("Hợp đồng hoặc cọc không còn hợp lệ. Hãy tải lại và liên hệ nhóm phụ trách.", ex); }
        catch (Exception ex) when (IsDatabaseConcurrency(ex))
        { throw new ConflictException("Dữ liệu đang được xử lý đồng thời. Hãy tải lại và thử lại.", ex); }
        // A read failure here cannot undo the committed write. Do not classify it as a rolled-back conflict.
        return await GetAsync(createdId, token);
    }

    private async Task<FrameworkCancellation?> CancellationOptionAsync(Trip trip, TransportRequest request,
        bool forUpdate, CancellationToken token)
    {
        if (request.FrameworkAgreementId is not long agreementId || request.ParentRequestId != null ||
            request.RequestType != TransportRequestType.Normal || request.Status != TransportRequestStatus.ReadyForDispatch ||
            request.ApprovedAt == null || request.DeletedAt != null || request.AgreedTotalAmount is not decimal amount ||
            trip.Status != TripStatus.WaitingAssignment || trip.CurrentDriverId != null || trip.ActualStartAt != null)
            return null;

        var agreement = forUpdate
            ? (await db.CustomerFrameworkAgreements.FromSqlInterpolated(
                $"SELECT * FROM public.customer_framework_agreements WHERE agreement_id={agreementId} FOR SHARE")
                .AsNoTracking().ToListAsync(token)).SingleOrDefault()
            : await db.CustomerFrameworkAgreements.AsNoTracking().SingleOrDefaultAsync(a => a.Id == agreementId, token);
        if (agreement == null || agreement.CustomerId != request.CustomerId) return null;
        var status = agreement.Status switch
        {
            FrameworkAgreementStatus.Suspended => "Tạm ngưng",
            FrameworkAgreementStatus.Terminated => "Đã chấm dứt",
            FrameworkAgreementStatus.Expired => "Hết hạn",
            FrameworkAgreementStatus.Active when agreement.EffectiveTo <= clock.GetUtcNow() => "Hết hạn",
            _ => null
        };
        if (status == null || await db.TripAssignments.AnyAsync(a => a.TripId == trip.Id, token) ||
            await db.PaymentTransactions.AnyAsync(p => p.RequestId == request.Id && p.Status == PaymentStatus.Success, token) ||
            await db.TripStops.AnyAsync(s => s.TripId == trip.Id && (s.Status != TripStopStatus.Pending ||
                s.ArrivedAt != null || s.ServiceStartedAt != null || s.CompletedAt != null ||
                db.StopCargoResults.Any(v => v.TripStopId == s.Id && v.ResultStatus != StopCargoResultStatus.Pending)), token))
            return null;
        return new(request.RowVersion, agreement.AgreementNumber, status, amount);
    }

    public async Task<TripDetailResponse> CancelFrameworkAsync(long id, CancelFrameworkTripRequest input,
        long actorId, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(input.Reason)) throw new BadRequestException("Cần nhập lý do hủy.");
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout='5s'", token);
        try
        {
            await EnsureAdminAsync(actorId, token);
            await Fulfillment.LockTripAsync(db, id, token);
            var trip = (await db.Trips.FromSqlInterpolated(
                $"SELECT * FROM public.trips WHERE trip_id={id} FOR UPDATE").ToListAsync(token)).Single();
            var request = (await db.TransportRequests.FromSqlInterpolated(
                $"SELECT * FROM public.transport_requests WHERE request_id={trip.RequestId} FOR UPDATE").ToListAsync(token)).Single();
            if (trip.RowVersion != input.RowVersion || request.RowVersion != input.RequestVersion ||
                await CancellationOptionAsync(trip, request, true, token) is not { } option)
                throw new ConflictException("Chuyến hoặc hợp đồng đã thay đổi, không thể hủy. Hãy tải lại.");

            // The request guard must see the cancelled trip before the second update.
            trip.Status = TripStatus.Cancelled;
            await db.SaveChangesAsync(token);
            request.Status = TransportRequestStatus.Cancelled;
            request.CancelledAt = clock.GetUtcNow();
            request.CancellationReason = input.Reason.Trim();
            db.AuditLogs.Add(new AuditLog
            {
                ActorAccountId = actorId, ActorType = AuditActorType.Admin,
                Action = "FRAMEWORK_TRIP_CANCELLED", EntityType = "TRIP", EntityId = id,
                CreatedAt = request.CancelledAt.Value,
                Description = "Hủy chuyến chưa phân công và đơn theo hợp đồng nguyên tắc.",
                Metadata = JsonSerializer.SerializeToDocument(new { trip.RequestId, request.FrameworkAgreementId,
                    request.CancellationReason, option.AgreementNumber, option.Status, option.Amount })
            });
            await db.SaveChangesAsync(token);
            await tx.CommitAsync(token);
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException || IsDatabaseConcurrency(ex) ||
            ex.GetBaseException() is PostgresException { SqlState: "P1053" or "P1010" })
        {
            throw new ConflictException("Không thể hủy vì dữ liệu đã thay đổi. Hãy tải lại.", ex);
        }
        return await GetAsync(id, token);
    }

    public async Task<TripDetailResponse> UpdateTimeAsync(long id, UpdateTripTimeRequest input,
        long actorId, CancellationToken token)
    {
        ValidateTimes(input.PlannedStartAt, input.PlannedEndAt);
        if (id <= 0 || input.RowVersion < 0) throw new BadRequestException("Dữ liệu chuyến không hợp lệ.");
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout='5s'", token);
        try
        {
            await EnsureAdminAsync(actorId, token);
            await Fulfillment.LockTripAsync(db,id,token);
            var trip = (await db.Trips.FromSqlInterpolated(
                $"SELECT * FROM public.trips WHERE trip_id={id} FOR UPDATE")
                .ToListAsync(token)).SingleOrDefault()
                ?? throw new NotFoundException("Không tìm thấy chuyến.");
            if (trip.RowVersion != input.RowVersion || trip.Status != TripStatus.WaitingAssignment
                || trip.CurrentDriverId is not null
                || await db.AssignmentOffers.AnyAsync(o => o.TripId == id, token)
                || await db.TripAssignments.AnyAsync(a => a.TripId == id, token))
                throw new ConflictException("Chuyến đã thay đổi hoặc có đề nghị/phân công. Hãy tải lại.");
            var beforeStart = trip.PlannedStartAt;
            var beforeEnd = trip.PlannedEndAt;
            trip.PlannedStartAt = input.PlannedStartAt.ToUniversalTime();
            trip.PlannedEndAt = input.PlannedEndAt.ToUniversalTime();
            // Legacy time edits invalidate explicit calculations, without interpreting the legacy end.
            trip.ExecutionStartAt = null;
            trip.ExecutionCompletionAt = null;
            trip.OccupiedUntil = null;
            trip.PlanningBasis = null;
            trip.PlanningSnapshot = null;
            trip.PlanningPolicyVersion = null;
            await db.SaveChangesAsync(token);
            db.AuditLogs.Add(new AuditLog
            {
                ActorAccountId = actorId, ActorType = AuditActorType.Admin,
                Action = "TRIP_PLANNED_TIME_UPDATED", EntityType = "TRIP", EntityId = id,
                Description = "Điều chỉnh giờ dự kiến trước phân công.",
                Metadata = JsonSerializer.SerializeToDocument(new
                {
                    beforeStart, beforeEnd, trip.PlannedStartAt, trip.PlannedEndAt
                })
            });
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
        }
        catch (DbUpdateConcurrencyException ex)
        { throw new ConflictException("Chuyến đã thay đổi. Hãy tải lại.", ex); }
        catch (Exception ex) when (IsDatabaseConcurrency(ex))
        { throw new ConflictException("Dữ liệu đang được xử lý đồng thời. Hãy tải lại và thử lại.", ex); }
        return await GetAsync(id, token);
    }

    private static bool IsDatabaseConcurrency(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is PostgresException { SqlState: "55P03" or "40P01" or "40001" })
                return true;
        return false;
    }

    private IQueryable<Trip> ScopedTrips()
    {
        var source = db.Trips.AsNoTracking();
        if (!actor.IsStaff()) return source;
        var requestIds = db.TransportRequests.ForStaff(actor).Select(r => r.Id);
        return source.Where(t => requestIds.Contains(t.RequestId));
    }

    private async Task EnsureAdminAsync(long id, CancellationToken token)
    {
        var account = await db.Accounts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, token);
        if (account is null || account.Role != AccountRole.Admin || account.Status != AccountStatus.Active)
            throw new ForbiddenException("Tài khoản không có quyền quản lý chuyến.");
    }

    private void ValidateTimes(DateTimeOffset start, DateTimeOffset end)
    {
        if (start == default || end == default || start <= clock.GetUtcNow() || end <= start)
            throw new BadRequestException("Giờ bắt đầu phải ở tương lai và giờ kết thúc phải sau giờ bắt đầu.");
    }

    private static void ValidateManifest(IReadOnlyList<RequestStop> stops, IReadOnlyList<CargoLot> lots, TransportRequestType requestType)
    {
        if (stops.Count < 2 || !stops.Any(s => s.StopType == StopType.Pickup)
            || !stops.Any(s => s.StopType == StopType.Delivery) || lots.Count == 0
            || stops.Any(s => s.SequenceNumber <= 0 || string.IsNullOrWhiteSpace(s.Address)))
            throw new BadRequestException("Yêu cầu thiếu điểm lấy/giao hoặc lô hàng hợp lệ.");
        var ids = stops.Select(s => s.Id).ToHashSet();
        if (stops.Select(s => s.SequenceNumber).Distinct().Count() != stops.Count
            || stops.Where(s => s.StopType == StopType.Pickup).Max(s => s.SequenceNumber)
                >= stops.Where(s => s.StopType == StopType.Delivery).Min(s => s.SequenceNumber)
            || lots.Any(l => (requestType == TransportRequestType.Normal ? l.OriginCargoLotId is not null || l.SupplementSource is not null : l.OriginCargoLotId is null || l.SupplementSource is not (SupplementSource.WarehouseReturn or SupplementSource.Uncollected))
                || l.Quantity <= 0 || l.WeightKg <= 0
                || !ids.Contains(l.PickupStopId) || !ids.Contains(l.DeliveryStopId)
                || stops.Single(s => s.Id == l.PickupStopId).StopType != StopType.Pickup
                || stops.Single(s => s.Id == l.DeliveryStopId).StopType != StopType.Delivery))
            throw new BadRequestException("Thứ tự điểm hoặc liên kết lô hàng không hợp lệ.");
    }

    private async Task<TripSummaryResponse> EnrichAsync(TripSummaryResponse summary, CancellationToken ct)
    {
        var times = await db.Trips.Where(t => t.Id == summary.Id)
            .Select(t => new { t.ActualStartAt, t.WorkCompletedAt }).SingleAsync(ct);
        var facts = await TripSummaryFacts.LoadAsync(db, [summary.Id], [summary.RequestId], ct);
        return ApplyFacts(summary, times.WorkCompletedAt,
            facts(summary.Id, summary.RequestId, times.ActualStartAt, times.WorkCompletedAt));
    }

    private static TripSummaryResponse ApplyFacts(TripSummaryResponse summary, DateTimeOffset? completed, TripSummaryFacts.Facts facts)
        => summary with { DeliveryOutcome = facts.Outcome, PerformedDriverName = facts.PerformedDriverName,
            WorkCompletedAt = completed, HasAssignmentHistory = facts.HasAssignmentHistory };

    private async Task<HashSet<long>> WarehouseManifestReadyBatchAsync(long[] redeliveryIds, CancellationToken ct)
    {
        if (redeliveryIds.Length == 0)
        {
            return new HashSet<long>();
        }

        if (db.Database.IsNpgsql())
        {
            var rows = await db.Database.SqlQuery<WarehouseReadyRow>($"""
                SELECT id AS "Id", public.log33_warehouse_manifest_ready(id) AS "Ready"
                FROM unnest({redeliveryIds}) AS id
                """).ToArrayAsync(ct);
            return rows.Where(r => r.Ready).Select(r => r.Id).ToHashSet();
        }

        var ready = new HashSet<long>();
        foreach (var id in redeliveryIds)
        {
            if (await WarehouseManifestReadyAsync(db, id, ct))
            {
                ready.Add(id);
            }
        }

        return ready;
    }

    internal static Task<bool> WarehouseManifestReadyAsync(LogisticsDbContext context,long request,CancellationToken ct)=>
        context.Database.SqlQuery<bool>($"SELECT public.log33_warehouse_manifest_ready({request}) AS \"Value\"").SingleAsync(ct);
    private static TripSummaryResponse Summary(Trip t, string code, string customer,
        int pickups, int deliveries, string? driverName = null) => new(t.Id, t.TripCode, t.RequestId, code,
        customer, t.Status.ToString(), t.PlannedStartAt,
        t.PlannedEndAt ?? t.PlannedStartAt, t.RowVersion, pickups, deliveries,
        t.ExecutionStartAt, t.ExecutionCompletionAt, t.OccupiedUntil, t.CurrentDriverId, driverName ?? t.CurrentDriver?.FullName);
}
