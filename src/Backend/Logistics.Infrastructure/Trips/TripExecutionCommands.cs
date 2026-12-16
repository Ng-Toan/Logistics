using System.Security.Cryptography;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Trips;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Fulfillment = Logistics.Infrastructure.TransportRequests.RequestFulfillmentService;

namespace Logistics.Infrastructure.Trips;

internal sealed partial class TripExecutionService
{
    public Task<ExecutionProgress> CommandAsync(long actor, long trip, string action, long? stop, object input, CancellationToken ct)
        => PlanningConcurrency.ExecuteAsync(() => CommandCoreAsync(actor, trip, action, stop, input, ct));

    private async Task<ExecutionProgress> CommandCoreAsync(long actor, long id, string action, long? stopId, object input, CancellationToken ct)
    {
        if (action is "depot-return-start" or "depot-return-confirm")
            return await DepotReturnCommandAsync(actor, id, action, input, ct);
        var account = await ActorAsync(actor, ct);
        var requestedAction=action;
        var adminRecording=action is "admin-company-arrive" or "admin-handover";
        if (action == "confirm-handover"||adminRecording ? account.Role != AccountRole.Admin : account.Role != AccountRole.Driver)
            throw new ForbiddenException("Không có quyền thực hiện thao tác này.");
        var (version, commandId) = input switch
        {
            ExecutionCommand x => (x.RowVersion, x.CommandId),
            StopResultInput x => (x.RowVersion, x.CommandId),
            HandoverInput x => (x.RowVersion, x.CommandId),
            AdminHandoverInput x=>(x.RowVersion,x.CommandId),
            _ => throw new BadRequestException("Lệnh không hợp lệ.")
        };
        if (commandId == Guid.Empty || version < 0) throw new BadRequestException("Cần mã thao tác và phiên bản hiện hành.");
        await AccessAsync(actor, id, false, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Fulfillment.LockTripAsync(db,id,ct);
        await LockAsync(id, actor, ct);
        db.ChangeTracker.Clear();
        var path = $"/api/trip-execution/{id}/{action}/{stopId}";
        var key = commandId.ToString("N");
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input, input.GetType())));
        var previous = await db.IdempotencyRequests.SingleOrDefaultAsync(i => i.AccountId == actor && i.HttpMethod == IdempotencyHttpMethod.Post
            && i.RequestPath == path && i.IdempotencyKey == key, ct);
        if (previous is not null)
        {
            if (previous.RequestHash != hash || previous.ProcessingStatus != IdempotencyProcessingStatus.Completed)
                throw new ConflictException("Mã thao tác đã dùng với nội dung khác hoặc chưa rõ kết quả.");
            await tx.CommitAsync(ct);
            return await ReadAsync(actor, id, ct);
        }
        var t = await AccessAsync(actor, id, false, ct);
        account=await ActorAsync(actor,ct);
        if(action=="confirm-handover"||adminRecording?account.Role!=AccountRole.Admin:account.Role!=AccountRole.Driver)
            throw new ForbiddenException("Quyền tác nghiệp đã thay đổi.");
        if(adminRecording)
        {
            if(account.Role!=AccountRole.Admin)throw new ForbiddenException("Chỉ Admin được ghi nhận thay tài xế.");
            if(t.Status!=TripStatus.Failed)throw new ConflictException("Chỉ ghi nhận thay cho chuyến Giao thất bại.");
            if(input is not AdminHandoverInput adminInput||string.IsNullOrWhiteSpace(adminInput.Reason)||adminInput.Reason.Trim().Length>2000)
                throw new BadRequestException("Cần lý do ghi thay, tối đa 2.000 ký tự.");
            action=action=="admin-company-arrive"?"company-arrive":"handover";
        }
        var failureHandover=t.Status==TripStatus.Failed&&action is "company-arrive" or "handover";
        if(action!="confirm-handover"&&!failureHandover) t=await AccessAsync(actor,id,true,ct);
        if(failureHandover&&!adminRecording&&!await FailurePerformerAsync(id,actor,ct))
            throw new ForbiddenException("Chỉ tài xế đã thực hiện chuyến được bàn giao hàng còn giữ.");
        if (t.RowVersion != version) throw new ConflictException("Tiến trình đã thay đổi. Tải lại trước khi tiếp tục.");
        var now = clock.GetUtcNow();
        var stops = await db.TripStops.Where(s => s.TripId == id).OrderBy(s => s.PlannedSequence).ToListAsync(ct);
        var lots = await db.CargoLots.Where(l => l.RequestId == t.RequestId).OrderBy(l => l.Id).ToListAsync(ct);
        var expectedIds = await db.RequestStops.Where(s => s.RequestId == t.RequestId).Select(s => s.Id).ToListAsync(ct);
        if (stops.Count == 0 || !stops.Select(s => s.RequestStopId).Order().SequenceEqual(expectedIds.Order()))
            throw new ConflictException("Manifest điểm thiếu hoặc không khớp yêu cầu.");
        var performer=adminRecording?await db.Database.SqlQuery<long>($"SELECT a.driver_id AS \"Value\" FROM public.trip_assignments a JOIN public.trips t USING(trip_id) WHERE a.trip_id={id} AND a.started_at IS NOT NULL AND a.ended_at=t.failed_at").SingleAsync(ct):0;
        var assignment = action == "confirm-handover" ? null : failureHandover
            ? await db.TripAssignments.Where(a=>a.TripId==id&&(adminRecording?a.DriverId==performer:a.Driver.AccountId==actor)&&a.StartedAt!=null&&a.EndedAt!=null).OrderByDescending(a=>a.EndedAt).FirstAsync(ct)
            : await db.TripAssignments.SingleAsync(a => a.TripId == id && a.IsCurrent, ct);
        var h = await db.ReturnHandovers.SingleOrDefaultAsync(h => h.TripId == id && h.CompanyAddress != null, ct);
        if (action == "start")
        {
            if(await db.TripAssignments.AnyAsync(a=>a.DriverId==assignment!.DriverId&&a.Trip.Status==TripStatus.Failed,ct))
            {
                if(!await db.Database.SqlQuery<bool>($"SELECT public.log39_driver_departure_ready({assignment!.DriverId},{id}) AS \"Value\"").SingleAsync(ct))
                    throw new ConflictException("Chuyến thất bại chưa có vị trí thực tế. Mở chuyến thất bại: bàn giao nếu còn hàng; nếu không còn hàng, chỉ xác nhận Đã về Kho khi thực tế đã tới. Sau đó kiểm lại nối chuyến.");
                if(routing is null)throw new ConflictException("Chưa có dịch vụ tuyến để kiểm tra nối chuyến sau sự cố.");
                var driver=await db.Drivers.AsNoTracking().SingleAsync(d=>d.Id==assignment!.DriverId,ct);
                var evaluated=await new TripPlanningService(db,routing,clock,company).EvaluateDepartureAsync(t,driver,ct);
                if(evaluated.Outcome!="Eligible")throw new ConflictException(string.Join("; ",evaluated.Issues.Select(i=>i.Message)));
            }
            if(!await db.TransportRequests.AnyAsync(r=>r.Id==t.RequestId&&(r.Status==TransportRequestStatus.Dispatched||r.Status==TransportRequestStatus.ReadyForDispatch)&&r.DeletedAt==null,ct))
                throw new ConflictException("Hồ sơ của chuyến chưa sẵn sàng điều phối hoặc đã thay đổi; cần tải lại trước khi khởi hành.");
            if (await db.TripAssignments.AnyAsync(a => a.DriverId == assignment!.DriverId && a.TripId != id
                && a.Trip.DepotReturnStartedAt != null && a.Trip.DepotReturnedAt == null, ct))
                throw new ConflictException("Cần xác nhận đã về Kho trước khi khởi hành nhiệm vụ tiếp theo.");
            if (t.Status != TripStatus.Assigned || t.ActualStartAt is not null || t.WorkCompletedAt is not null)
                throw new ConflictException("Chuyến không còn ở bước chờ khởi hành.");
            if (await db.TripAssignments.AnyAsync(a => a.DriverId == assignment!.DriverId && a.TripId != id && a.IsCurrent
                && a.Trip.WorkCompletedAt == null && (a.Trip.ActualStartAt != null
                    || (a.Trip.Status == TripStatus.Assigned && (a.Trip.ExecutionStartAt ?? a.Trip.PlannedStartAt) < (t.ExecutionStartAt ?? t.PlannedStartAt))), ct))
                throw new ConflictException("Cần kết thúc công việc đang thực hiện trước khi khởi hành chuyến khác.");
            t.ActualStartAt = now; t.Status = TripStatus.InProgress; assignment!.StartedAt = now;
        }
        else if (action == "confirm-handover")
        {
            await RemainingAsync(stops, lots, ct);
            if (h is null || h.Status != ReturnHandoverStatus.HandedOver || (t.WorkCompletedAt == null&&t.Status!=TripStatus.Failed))
                throw new ConflictException("Chưa có bàn giao công ty chờ xác nhận.");
            var rows = (input as HandoverInput)?.Items ?? throw new BadRequestException("Thiếu lượng kho thực nhận.");
            var saved = await db.ReturnHandoverItems.Where(i => i.ReturnHandoverId == h.Id).ToListAsync(ct);
            if (rows.Count != saved.Count || rows.Select(r => r.CargoLotId).Distinct().Count() != rows.Count
                || saved.Any(i => !rows.Any(r => r.CargoLotId == i.CargoLotId && r.Quantity == i.Quantity)))
                throw new BadRequestException("Lượng thực nhận khác bàn giao; đối soát ngoài hệ thống trước khi xác nhận, không tự sửa số liệu.");
            h.Status = ReturnHandoverStatus.Confirmed; h.ConfirmedAt = now;
        }
        else
        {
            if ((!failureHandover&&t.Status != TripStatus.InProgress) || t.ActualStartAt is null || t.WorkCompletedAt != null)
                throw new ConflictException("Công việc không ở trạng thái thực hiện.");
            if (action is "arrive" or "service" or "result")
            {
                var s = stops.SingleOrDefault(s => s.Id == stopId) ?? throw new NotFoundException("Điểm không thuộc chuyến.");
                var next = stops.Where(s => !Terminal(s)).OrderBy(s => s.StopType).ThenBy(s => s.PlannedSequence).FirstOrDefault();
                if (next?.Id != s.Id) throw new ConflictException("Phải xử lý đúng điểm tiếp theo; hết điểm lấy mới được giao.");
                if (action == "arrive")
                {
                    if (s.ArrivedAt != null) throw new ConflictException("Điểm đã ghi đến nơi. Tải lại trạng thái.");
                    s.ArrivedAt = now; s.Status = TripStopStatus.Arrived;
                    s.ActualSequence = (stops.Max(s => s.ActualSequence) ?? 0) + 1;
                }
                else if (action == "service")
                {
                    if (s.Status != TripStopStatus.Arrived) throw new ConflictException("Cần đến nơi trước khi bắt đầu bốc/dỡ.");
                    s.ServiceStartedAt = now; s.Status = TripStopStatus.InService;
                }
                else await ResultAsync(s, stops, lots, (StopResultInput)input, now, ct);
                await db.SaveChangesAsync(ct);
                if (stops.All(Terminal))
                {
                    t.CustomerCompletedAt = stops.Where(s => s.ArrivedAt != null && !s.SkippedNoCargo).Max(s => s.CompletedAt);
                    // Completing the last actual delivery also completes the Driver's task.
                    // A failed/zero pickup keeps the explicit finish path; cargo still held
                    // must go through the existing company handover instead.
                    if (action == "result" && s.StopType == StopType.Delivery && !s.SkippedNoCargo
                        && (await RemainingAsync(stops, lots, ct)).Count == 0)
                    {
                        SetStopWorkEnd(t, stops);
                        await CompleteWorkAsync(t, assignment!, now, ct);
                    }
                }
            }
            else if (action is "company-arrive" or "handover" or "finish")
            {
                if (!failureHandover&&!stops.All(Terminal)) throw new ConflictException("Cần xử lý hết các điểm trước khi kết thúc/bàn giao.");
                var remaining = await RemainingAsync(stops, lots, ct);
                if (action == "company-arrive")
                {
                    if (await db.ReturnHandovers.AnyAsync(x => x.TripId == id && x.CompanyAddress == null, ct))
                        throw new ConflictException("Chuyến đã có bàn giao lịch sử thiếu căn cứ địa điểm; cần đối soát trước khi tiếp tục.");
                    var driverTakingOver=h is {Status:ReturnHandoverStatus.Pending}&&!adminRecording&&failureHandover&&(await RecordingAsync(h.Id,ct)).Source=="ADMIN";
                    if (remaining.Count == 0 || h is not null&&(h.Status!=ReturnHandoverStatus.Pending||(!adminRecording&&!driverTakingOver))) throw new ConflictException("Không có hàng cần bàn giao hoặc đã ghi đến công ty.");
                    if(h is null){
                    h = new ReturnHandover { TripId = id, DriverId = assignment!.DriverId, ArrivedAt = now,
                        CompanyAddress = CompanyHandoverOptions.Address, Status = ReturnHandoverStatus.Pending,
                        CompanyLatitude = company.Value.Verified ? company.Value.Latitude : null,
                        CompanyLongitude = company.Value.Verified ? company.Value.Longitude : null,
                        LocationSource = company.Value.Verified ? company.Value.VerificationSource : null, CreatedAt = now };
                    db.ReturnHandovers.Add(h);
                    await db.SaveChangesAsync(ct);
                    }
                    if(adminRecording)await RecordHandoverActorAsync(h.Id,actor,((AdminHandoverInput)input).Reason,now,ct);
                    else if(driverTakingOver)await RecordHandoverActorAsync(h.Id,null,null,now,ct);
                }
                else
                {
                    if (action == "handover")
                    {
                        if (remaining.Count == 0 || h is null || h.Status != ReturnHandoverStatus.Pending || h.ArrivedAt == null)
                            throw new ConflictException("Cần đến công ty và còn hàng để bàn giao.");
                        if(!adminRecording&&(await RecordingAsync(h.Id,ct)).Source=="ADMIN")
                            throw new ConflictException("Hồ sơ do Admin chuẩn bị không xác nhận tài xế đã về Kho. Chỉ khi thực tế đã đến Kho, tài xế chủ động báo đến để tự bàn giao.");
                        var rows = adminRecording?((AdminHandoverInput)input).Items:((HandoverInput)input).Items;
                        if (rows is null || rows.Count != remaining.Count || rows.Select(r => r.CargoLotId).Distinct().Count() != rows.Count
                            || remaining.Any(r => !rows.Any(x => x.CargoLotId == r.CargoLotId && x.Quantity == r.Quantity && !string.IsNullOrWhiteSpace(x.Reason))))
                            throw new BadRequestException("Nhập đúng toàn bộ lượng còn giữ và lý do bàn giao từng lô; chênh lệch xử lý ngoài hệ thống.");
                        if (!await db.Attachments.AnyAsync(a => a.EntityType == AttachmentEntityType.ReturnHandover && a.EntityId == h.Id, ct))
                            throw new BadRequestException("Bàn giao cần ít nhất một ảnh bằng chứng.");
                        foreach (var r in rows)
                        {
                            db.ReturnHandoverItems.Add(new() { ReturnHandoverId = h.Id,
                                CargoLotId = r.CargoLotId, Quantity = r.Quantity, WeightKg = remaining.Single(x=>x.CargoLotId==r.CargoLotId).WeightKg, Reason = r.Reason!.Trim() });
                        }
                        await db.SaveChangesAsync(ct);
                        await RecordHandoverActorAsync(h.Id,adminRecording?actor:null,adminRecording?((AdminHandoverInput)input).Reason:null,now,ct);
                        h.Status = ReturnHandoverStatus.HandedOver; h.HandedOverAt = now;
                        await db.SaveChangesAsync(ct);
                        if(!failureHandover){t.WorkEndAddress = h.CompanyAddress; t.WorkEndLatitude = h.CompanyLatitude;
                        t.WorkEndLongitude = h.CompanyLongitude; t.WorkEndSource = h.LocationSource is null ? null : "Company:" + h.LocationSource;}
                    }
                    else
                    {
                        if (remaining.Count != 0) throw new ConflictException("Còn hàng đã nhận cần bàn giao công ty trước khi kết thúc.");
                        SetStopWorkEnd(t, stops);
                    }
                    if(!failureHandover)await CompleteWorkAsync(t, assignment!, now, ct);
                }
            }
            else throw new BadRequestException("Thao tác không được hỗ trợ.");
        }
        Audit(actor, account.Role, id, requestedAction, new { StopId = stopId, HandoverId = h?.Id,
            Status = t.Status.ToString(), t.WorkCompletedAt, t.CustomerCompletedAt,RecordingReason=adminRecording?((AdminHandoverInput)input).Reason.Trim():null });
        // Force aggregate version advancement even when the command only changes a child.
        db.Entry(t).Property(x => x.Status).IsModified = true;
        db.IdempotencyRequests.Add(new() { AccountId = actor, IdempotencyKey = key, RequestPath = path,
            HttpMethod = IdempotencyHttpMethod.Post, RequestHash = hash, ProcessingStatus = IdempotencyProcessingStatus.Completed,
            ResponseStatusCode = 200, ResponseBody = JsonDocument.Parse("{\"saved\":true}"),
            CreatedAt = now, UpdatedAt = now, CompletedAt = now, ExpiresAt = now.AddDays(30) });
        await db.SaveChangesAsync(ct);
        await Fulfillment.SyncTripAsync(db,id,actor,"Tác nghiệp: "+action,ct);
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return await ReadAsync(actor, id, ct);
    }

    private static void SetStopWorkEnd(Trip t, List<TripStop> stops)
    {
        var last = stops.Where(s => s.ArrivedAt != null && !s.SkippedNoCargo).OrderByDescending(s => s.ActualSequence).FirstOrDefault()
            ?? throw new ConflictException("Thiếu căn cứ điểm thực tế cuối cùng.");
        t.WorkEndAddress = last.Address; t.WorkEndLatitude = last.Latitude; t.WorkEndLongitude = last.Longitude;
        t.WorkEndSource = "TripStop:" + last.Id;
    }

    private async Task CompleteWorkAsync(Trip t, TripAssignment assignment, DateTimeOffset now, CancellationToken ct)
    {
        t.WorkCompletedAt = now; t.Status = TripStatus.AwaitingReconciliation;
        await db.SaveChangesAsync(ct);
        assignment.EndedAt = now; assignment.IsCurrent = false;
        await db.SaveChangesAsync(ct);
        await db.Entry(t).ReloadAsync(ct);
    }

    private async Task ResultAsync(TripStop s, List<TripStop> stops, List<CargoLot> lots, StopResultInput input, DateTimeOffset now, CancellationToken ct)
    {
        var relevant = lots.Where(l => s.StopType == StopType.Pickup ? l.PickupStopId == s.RequestStopId : l.DeliveryStopId == s.RequestStopId).ToList();
        if (input.Items is null || relevant.Count == 0 || input.Items.Count != relevant.Count
            || input.Items.Select(r => r.CargoLotId).Distinct().Count() != input.Items.Count)
            throw new BadRequestException("Phải ghi kết quả đúng từng lô của điểm.");
        var pickupIds = stops.Where(p => p.StopType == StopType.Pickup).Select(p => p.Id).ToArray();
        var pickups = await db.StopCargoResults.Where(r => pickupIds.Contains(r.TripStopId)).ToListAsync(ct);
        var noCargo = s.StopType == StopType.Delivery && relevant.All(l =>
            pickups.SingleOrDefault(r => r.CargoLotId == l.Id) is { ActualQuantity: 0, ActualWeightKg: 0 });
        if (input.NoCargo && !noCargo) throw new BadRequestException("Vẫn còn hàng cần giao; không được bỏ qua đến điểm.");
        if (!input.NoCargo && (s.Status != TripStopStatus.InService || s.ArrivedAt == null || s.ServiceStartedAt == null))
            throw new ConflictException("Cần ghi Đã đến và Bắt đầu bốc/dỡ trước kết quả.");
        if (input.NoCargo && s.ArrivedAt is not null) throw new BadRequestException("Điểm đã ghé không dùng nhánh bỏ qua.");
        var any = false; var full = true;
        foreach (var l in relevant)
        {
            var row = input.Items.SingleOrDefault(r => r.CargoLotId == l.Id) ?? throw new BadRequestException("Sai lô hàng.");
            var pickup = pickups.SingleOrDefault(p => p.CargoLotId == l.Id);
            var maxQ = s.StopType == StopType.Pickup ? l.Quantity : pickup?.ActualQuantity ?? 0;
            var maxW = s.StopType == StopType.Pickup ? l.WeightKg : pickup?.ActualWeightKg ?? 0;
            if (s.StopType == StopType.Delivery && maxQ == 0 && string.IsNullOrWhiteSpace(row.Reason))
                row = row with { Reason = "Không có hàng để giao. Kết quả lấy: " + pickup?.Id + " · " + pickup?.Note };
            var message = ExecutionRules.ValidateActual(row, l.Quantity, l.WeightKg, maxQ, maxW);
            if (message != null) throw new BadRequestException($"{l.CargoCode}: {message}");
            if (s.StopType == StopType.Delivery && !ExecutionRules.IsConsistentRemainder(maxQ - row.Quantity, maxW - row.WeightKg))
                throw new BadRequestException(ExecutionRules.RemainderIssue(l.CargoCode, maxQ - row.Quantity, maxW - row.WeightKg));
            if (input.NoCargo && (row.Quantity != 0 || row.WeightKg != 0)) throw new BadRequestException("Không có hàng chỉ ghi lượng 0.");
            var isFull = row.Quantity == l.Quantity && row.WeightKg == l.WeightKg;
            full &= isFull; any |= row.Quantity > 0;
            var existing = await db.StopCargoResults.SingleOrDefaultAsync(r => r.TripStopId == s.Id && r.CargoLotId == l.Id, ct);
            if (existing is not null && existing.ResultStatus != StopCargoResultStatus.Pending) throw new ConflictException("Kết quả đã xử lý không được mở lại.");
            var result = existing ?? new StopCargoResult { TripStopId = s.Id, CargoLotId = l.Id, ExpectedQuantity = l.Quantity, ExpectedWeightKg = l.WeightKg };
            result.ActualQuantity = row.Quantity; result.ActualWeightKg = row.WeightKg; result.Note = row.Reason?.Trim();
            result.ResultStatus = isFull ? StopCargoResultStatus.Full : row.Quantity > 0 ? StopCargoResultStatus.Partial : StopCargoResultStatus.Missing;
            if (existing is null) db.StopCargoResults.Add(result);
        }
        if (any && !await db.Attachments.AnyAsync(a => a.EntityType == AttachmentEntityType.TripStop && a.EntityId == s.Id, ct))
            throw new BadRequestException("Có lấy/giao hàng cần ít nhất một ảnh bằng chứng.");
        await db.SaveChangesAsync(ct);
        s.SkippedNoCargo = input.NoCargo; s.CompletedAt = now;
        s.Status = full ? TripStopStatus.Completed : any ? TripStopStatus.Partial : TripStopStatus.Failed;
        s.FailureReason = full ? null : string.Join("; ", await db.StopCargoResults.Where(r => r.TripStopId == s.Id)
            .Select(r => r.Note).ToListAsync(ct));
    }

    private async Task<List<CargoActual>> RemainingAsync(List<TripStop> stops, List<CargoLot> lots, CancellationToken ct)
    {
        var ids = stops.Select(s => s.Id).ToArray();
        var results = await db.StopCargoResults.Where(r => ids.Contains(r.TripStopId)).ToListAsync(ct);
        var remaining = lots.Select(l => new CargoActual(l.Id,
            results.Where(r => r.CargoLotId == l.Id).Sum(r => stops.Single(s => s.Id == r.TripStopId).StopType == StopType.Pickup ? r.ActualQuantity ?? 0 : -(r.ActualQuantity ?? 0)),
            results.Where(r => r.CargoLotId == l.Id).Sum(r => stops.Single(s => s.Id == r.TripStopId).StopType == StopType.Pickup ? r.ActualWeightKg ?? 0 : -(r.ActualWeightKg ?? 0)), null)).ToList();
        foreach (var row in remaining.Where(r => !ExecutionRules.IsConsistentRemainder(r.Quantity, r.WeightKg)))
            throw new ConflictException(ExecutionRules.RemainderIssue(lots.Single(l => l.Id == row.CargoLotId).CargoCode, row.Quantity, row.WeightKg));
        return remaining.Where(r => r.Quantity > 0).ToList();
    }
}
