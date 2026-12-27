using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Notifications;
using Logistics.Application.Trips;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Notifications;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Fulfillment = Logistics.Infrastructure.TransportRequests.RequestFulfillmentService;

namespace Logistics.Infrastructure.Trips;

public sealed partial class TripOperationsService(
    LogisticsDbContext db,
    TimeProvider clock,
    IOptions<CompanyHandoverOptions> depot,
    INotificationWriter? notifications = null) : ITripOperationsService
{
    private sealed record SourceWeightRow(long Id, decimal? WeightKg);
    private sealed record RequestAncestorNode(
        long Id,
        string RequestCode,
        long CustomerId,
        TransportRequestType RequestType,
        long? ParentRequestId);

    public async Task<IReadOnlyList<RedeliveryRecord>> RecordsAsync(CancellationToken ct)
    {
        await using var snapshot = await Fulfillment.ReadSnapshotAsync(db, ct);
        var requests = await db.TransportRequests.AsNoTracking()
            .Where(r => r.RequestType == TransportRequestType.Redelivery && r.DeletedAt == null)
            .OrderByDescending(r => r.CreatedAt)
            .ThenByDescending(r => r.Id)
            .Select(r => new
            {
                r.Id,
                r.RequestCode,
                r.Customer.CustomerName,
                r.Status,
                r.ParentRequestId
            })
            .ToArrayAsync(ct);
        if (requests.Length == 0)
        {
            return [];
        }

        var ids = requests.Select(r => r.Id).ToArray();
        var parentIds = requests
            .Where(x => x.ParentRequestId.HasValue)
            .Select(x => x.ParentRequestId!.Value)
            .Distinct()
            .ToArray();
        var parentsById = parentIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.TransportRequests.AsNoTracking()
                .Where(r => parentIds.Contains(r.Id))
                .Select(r => new { r.Id, r.RequestCode })
                .ToDictionaryAsync(r => r.Id, r => r.RequestCode, ct);
        var allIds = ids.Concat(parentIds).Distinct().ToArray();
        var tripsByRequestId = await db.Trips.AsNoTracking()
            .Where(t => allIds.Contains(t.RequestId))
            .Select(t => new { t.Id, t.RequestId, t.TripCode, t.Status })
            .ToDictionaryAsync(t => t.RequestId, ct);
        var progress = await Fulfillment.LoadAsync(db, ids, null, ct);
        return requests.Select(r =>
        {
            var p = progress.GetValueOrDefault(r.Id);
            var trip = tripsByRequestId.GetValueOrDefault(r.Id);
            var parentCode = r.ParentRequestId is { } parentId
                ? parentsById.GetValueOrDefault(parentId)
                : null;
            var sourceTrip = r.ParentRequestId is { } sourceParentId
                ? tripsByRequestId.GetValueOrDefault(sourceParentId)
                : null;
            return new RedeliveryRecord(
                r.Id,
                r.RequestCode,
                r.CustomerName,
                r.Status.ToString(),
                r.ParentRequestId,
                parentCode,
                p?.RootRequestId,
                p?.RootRequestCode,
                trip?.Id,
                trip?.TripCode,
                trip?.Status.ToString())
            {
                SourceTripId = sourceTrip?.Id,
                SourceTripCode = sourceTrip?.TripCode
            };
        }).ToArray();
    }
    private static async Task<T> Guard<T>(Func<Task<T>> work)
    {
        try{return await work();}
        catch(Exception e) when(e is DbUpdateConcurrencyException || e is Npgsql.PostgresException{SqlState:"P0001" or "P1240" or "23505" or "55P03" or "40P01" or "40001"} || e.InnerException is Npgsql.PostgresException{SqlState:"P0001" or "P1240" or "23505" or "55P03" or "40P01" or "40001"})
        {throw new ConflictException("Nguồn hàng hoặc hồ sơ đã thay đổi/không còn đủ điều kiện. Tải lại để kiểm tra lượng, kg, phân công và trạng thái.",e);}
    }
    private static void ValidateLine(RedeliveryLine line)
    {
        const decimal max=99999999999.999m;
        if(line.Quantity<=0||line.WeightKg<=0||line.Quantity>max||line.WeightKg>max||decimal.Round(line.Quantity,3)!=line.Quantity||decimal.Round(line.WeightKg,3)!=line.WeightKg)throw new BadRequestException("Lượng/kg phải dương, tối đa 3 chữ số thập phân và trong giới hạn dữ liệu.");
    }
    public Task<RedeliverySaved> ReadAsync(long id,CancellationToken ct)=>Saved(id,ct);
    public async Task MeasureAsync(long item,WarehouseWeightMeasurement input,long actor,CancellationToken ct)
    {
        await using var tx=await db.Database.BeginTransactionAsync(ct);db.ChangeTracker.Clear();await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout='5s'",ct);await Admin(actor,ct);
        var source=await db.ReturnHandoverItems.Include(i=>i.ReturnHandover).SingleOrDefaultAsync(i=>i.Id==item,ct)??throw new NotFoundException("Không tìm thấy dòng Kho.");
        var requestId=await db.CargoLots.Where(c=>c.Id==source.CargoLotId).Select(c=>c.RequestId).SingleAsync(ct);
        await Fulfillment.LockAsync(db,requestId,ct);
        await db.CargoLots.FromSqlInterpolated($"SELECT * FROM cargo_lots WHERE cargo_lot_id={source.CargoLotId} FOR UPDATE").ToListAsync(ct);
        var path=$"warehouse-measure/{item}";var replay=await Replay(actor,path,input.CommandId,input,ct);
        if(replay==null){
            if(input.WeightKg<=0||input.WeightKg>99999999999.999m||decimal.Round(input.WeightKg,3)!=input.WeightKg||string.IsNullOrWhiteSpace(input.Basis))throw new BadRequestException("Cần kg cân thực tế hợp lệ (tối đa 3 chữ số thập phân) và căn cứ đo.");
            if(source.ReturnHandover.Status!=ReturnHandoverStatus.Confirmed||source.ReturnHandover.RowVersion!=input.SourceVersion||await SourceWeight(item,ct)!=null)throw new ConflictException("Chỉ bổ sung căn cứ còn thiếu cho nguồn đã xác nhận; không sửa số liệu gốc.");
            var reserved=await db.CargoLots.Where(c=>c.OriginCargoLotId==source.CargoLotId&&c.SupplementSource==SupplementSource.WarehouseReturn&&c.Request.DeletedAt==null&&c.Request.Status!=TransportRequestStatus.Cancelled).SumAsync(c=>c.WeightKg,ct);
            if(reserved>input.WeightKg)throw new ConflictException("Kg cân ít hơn kg đã giữ; cần đối chiếu trước khi bổ sung.");
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO warehouse_source_measurements(return_handover_item_id,weight_kg,basis,measured_by_account_id,measured_at) VALUES ({item},{input.WeightKg},{input.Basis.Trim()},{actor},{clock.GetUtcNow()})",ct);
            SaveCommand(actor,path,input.CommandId,input,item,"WAREHOUSE_SOURCE_MEASURED");await db.SaveChangesAsync(ct);
            await Fulfillment.SyncAsync(db,requestId,actor,"Bổ sung căn cứ cân Kho",ct);
        }
        await tx.CommitAsync(ct);
    }
    private Task<decimal?> SourceWeight(long id,CancellationToken ct)=>db.Database.SqlQuery<decimal?>($"SELECT public.log33_source_weight({id}) AS \"Value\"").SingleAsync(ct);
    // Caller holds the origin cargo lock until commit. Exclude the persisted old line on resize.
    private async Task ValidateReservation(ReturnHandoverItem source,RedeliveryLine line,long? excludedLot,CancellationToken ct)
    {
        var active=db.CargoLots.Where(c=>c.OriginCargoLotId==source.CargoLotId&&c.SupplementSource==SupplementSource.WarehouseReturn&&c.Request.DeletedAt==null&&c.Request.Status!=TransportRequestStatus.Cancelled&&c.Id!=excludedLot);
        var reservedQuantity=await active.SumAsync(c=>c.Quantity,ct);
        var reservedWeight=await active.SumAsync(c=>c.WeightKg,ct);
        var sourceWeight=await SourceWeight(source.Id,ct);
        var remainingQuantity=source.Quantity-reservedQuantity-line.Quantity;
        var remainingWeight=sourceWeight-reservedWeight-line.WeightKg;
        if(remainingWeight is null||!WarehouseRedeliveryRules.ValidBalance(remainingQuantity,remainingWeight.Value))
            throw new ConflictException($"Lô #{source.CargoLotId}: nguồn {source.Quantity} {source.CargoLot.Unit} / {sourceWeight} kg; đang giữ (không gồm dòng đang sửa) {reservedQuantity} / {reservedWeight} kg; chọn {line.Quantity} / {line.WeightKg} kg; số dư {remainingQuantity} / {remainingWeight} kg. {WarehouseRedeliveryRules.BalanceMessage}");
    }
    public async Task<TripCompletionCheck> CheckAsync(long id,CancellationToken ct)
    {
        var summary=await ReadSummaryAsync(id,ct);
        if(await db.Trips.AnyAsync(t=>t.Id==id&&t.Status==TripStatus.Failed,ct))
            return summary with{Issues=["Chuyến đã kết thúc Giao thất bại do sự cố. Không dùng thao tác hoàn tất thông thường; kiểm tra bàn giao hàng còn giữ và giao bổ sung."]};
        var issues=await db.Database.SqlQuery<string>($"SELECT unnest(public.log33_trip_issues({id}) || public.log33_remainder_issues({id})) AS \"Value\"").ToListAsync(ct);
        var status=await db.Trips.Where(t=>t.Id==id).Select(t=>t.Status).SingleAsync(ct);
        var completedBy=await db.Database.SqlQuery<long?>($"SELECT completed_by_account_id AS \"Value\" FROM trips WHERE trip_id={id}").SingleAsync(ct);
        if(status is not (TripStatus.AwaitingReconciliation or TripStatus.Completed))issues.Add("Chuyến chưa ở bước Chờ đối soát.");
        var completedName=completedBy==null?null:await db.Accounts.AsNoTracking().Where(a=>a.Id==completedBy).Select(a=>a.Username).SingleOrDefaultAsync(ct);
        return summary with{Issues=issues,CompletedByAccountId=completedBy,CompletedByName=completedName};
    }
    internal async Task<TripCompletionCheck> ReadSummaryAsync(long id,CancellationToken ct)
    {
        var t=await db.Trips.AsNoTracking().SingleOrDefaultAsync(t=>t.Id==id,ct)??throw new NotFoundException("Không tìm thấy chuyến.");
        var lookup = await TripSummaryFacts.LoadAsync(db, [id], [t.RequestId], ct);
        var facts = lookup(id, t.RequestId, t.ActualStartAt, t.WorkCompletedAt);
        return new(id, t.RowVersion, facts.Outcome, facts.PerformedDriverName, t.WorkCompletedAt, t.CompletedAt, null, []);
    }
    public Task<TripCompletionCheck> CompleteAsync(long id,ExecutionCommand input,long actor,CancellationToken ct)=>Guard(()=>CompleteCore(id,input,actor,ct));
    private async Task<TripCompletionCheck> CompleteCore(long id,ExecutionCommand input,long actor,CancellationToken ct)
    {
        await using var tx=await db.Database.BeginTransactionAsync(ct);db.ChangeTracker.Clear();await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout='5s'",ct);await Admin(actor,ct);
        await Fulfillment.LockTripAsync(db,id,ct);
        var t=(await db.Trips.FromSqlInterpolated($"SELECT * FROM trips WHERE trip_id={id} FOR UPDATE").ToListAsync(ct)).SingleOrDefault()??throw new NotFoundException("Không tìm thấy chuyến.");
        var replay=await Replay(actor,$"trip-close/{id}",input.CommandId,input,ct);
        if(replay==null){
            if(t.RowVersion!=input.RowVersion||t.Status!=TripStatus.AwaitingReconciliation)throw new ConflictException("Chuyến đã thay đổi. Tải lại trước khi hoàn tất.");
            var check=await CheckAsync(id,ct);if(check.Issues.Count>0)throw new ConflictException(string.Join(" ",check.Issues));
            // Aggregate write includes actor atomically; reads of older execution schemas do not select this new administrative field.
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE trips SET status='COMPLETED',completed_at={clock.GetUtcNow()},completed_by_account_id={actor} WHERE trip_id={id}",ct);
            db.Entry(t).State=EntityState.Detached;
            SaveCommand(actor,$"trip-close/{id}",input.CommandId,input,id,"TRIP_OPERATIONALLY_COMPLETED");await db.SaveChangesAsync(ct);
            await Fulfillment.SyncTripAsync(db,id,actor,"Admin hoàn tất vận hành",ct);
        }
        await tx.CommitAsync(ct);return await CheckAsync(id,ct);
    }
    public async Task<IReadOnlyList<WarehouseSource>> SourcesAsync(CancellationToken ct)
    {
        await using var snapshot = await Fulfillment.ReadSnapshotAsync(db, ct);
        var items = await db.ReturnHandoverItems.AsNoTracking()
            .Include(i => i.CargoLot)
            .ThenInclude(c => c.DeliveryStop)
            .Include(i => i.CargoLot)
            .ThenInclude(c => c.Request)
            .ThenInclude(r => r.Customer)
            .Include(i => i.ReturnHandover)
            .ThenInclude(h => h.Trip)
            .Where(i => i.ReturnHandover.HandedOverAt != null)
            .OrderBy(i => i.Id)
            .ToListAsync(ct);
        if (items.Count == 0)
        {
            return await UncollectedSourcesAsync(ct);
        }

        var origins = items.Select(i => i.CargoLotId).Distinct().ToArray();
        var children = await db.CargoLots.AsNoTracking()
            .Include(c => c.Request)
            .Where(c => c.OriginCargoLotId != null
                && origins.Contains(c.OriginCargoLotId.Value)
                && c.SupplementSource == SupplementSource.WarehouseReturn)
            .ToListAsync(ct);
        var childrenByOrigin = children.ToLookup(c => c.OriginCargoLotId!.Value);
        var requestIds = children.Select(c => c.RequestId).Distinct().ToArray();
        var tripsByRequestId = requestIds.Length == 0
            ? new Dictionary<long, Trip>()
            : await db.Trips.AsNoTracking()
                .Where(t => requestIds.Contains(t.RequestId))
                .ToDictionaryAsync(t => t.RequestId, ct);

        var itemIds = items.Select(i => i.Id).ToArray();
        var weights = await db.Database.SqlQuery<SourceWeightRow>($"""
            SELECT id AS "Id", public.log33_source_weight(id) AS "WeightKg"
            FROM unnest({itemIds}) AS u(id)
            """).ToDictionaryAsync(x => x.Id, x => x.WeightKg, ct);
        foreach (var item in items)
        {
            item.WeightKg = weights.GetValueOrDefault(item.Id);
        }

        var rows = items.Select(i =>
        {
            var all = childrenByOrigin[i.CargoLotId].ToArray();
            var active = all
                .Where(c => c.Request.DeletedAt == null && c.Request.Status != TransportRequestStatus.Cancelled)
                .ToArray();
            var links = all.Select(c =>
            {
                var childTrip = tripsByRequestId.GetValueOrDefault(c.RequestId);
                return new RedeliveryLink(
                    c.RequestId,
                    c.Request.RequestCode,
                    c.Request.Status.ToString(),
                    childTrip?.Id,
                    c.Quantity,
                    c.WeightKg,
                    childTrip?.TripCode,
                    childTrip?.Status.ToString());
            }).ToArray();
            return new WarehouseSource(
                i.Id,
                i.ReturnHandover.RowVersion,
                i.ReturnHandover.TripId,
                i.ReturnHandover.Trip.TripCode,
                i.CargoLot.RequestId,
                i.CargoLot.Request.RequestCode,
                i.CargoLot.Request.Customer.CustomerName,
                i.CargoLot.CargoCode,
                i.CargoLot.CargoName,
                i.CargoLot.Unit,
                i.Quantity,
                i.WeightKg,
                active.Sum(c => c.Quantity),
                active.Sum(c => c.WeightKg),
                i.ReturnHandover.Status.ToString(),
                i.CargoLot.DeliveryStop.Address,
                links);
        }).ToArray();

        var nodes = new Dictionary<long, RequestAncestorNode>();
        foreach (var item in items)
        {
            var req = item.CargoLot.Request;
            nodes.TryAdd(req.Id, new RequestAncestorNode(
                req.Id,
                req.RequestCode,
                req.CustomerId,
                req.RequestType,
                req.ParentRequestId));
        }

        var frontier = nodes.Values
            .Where(n => n.ParentRequestId.HasValue && !nodes.ContainsKey(n.ParentRequestId.Value))
            .Select(n => n.ParentRequestId!.Value)
            .Distinct()
            .ToArray();
        while (frontier.Length > 0)
        {
            var batch = await db.TransportRequests.AsNoTracking()
                .Where(r => frontier.Contains(r.Id))
                .Select(r => new RequestAncestorNode(
                    r.Id,
                    r.RequestCode,
                    r.CustomerId,
                    r.RequestType,
                    r.ParentRequestId))
                .ToArrayAsync(ct);
            if (batch.Length == 0)
            {
                break;
            }

            foreach (var node in batch)
            {
                nodes[node.Id] = node;
            }

            frontier = batch
                .Where(n => n.ParentRequestId.HasValue && !nodes.ContainsKey(n.ParentRequestId.Value))
                .Select(n => n.ParentRequestId!.Value)
                .Distinct()
                .ToArray();
        }

        var resolvedRoots = new RequestAncestorNode?[rows.Length];
        for (var index = 0; index < rows.Length; index++)
        {
            var current = nodes[items[index].CargoLot.RequestId];
            var seen = new HashSet<long>();
            while (current.ParentRequestId is { } parent && seen.Add(current.Id))
            {
                if (!nodes.TryGetValue(parent, out var next) || next.CustomerId != current.CustomerId)
                {
                    break;
                }

                current = next;
            }

            if (current.RequestType == TransportRequestType.Normal && current.ParentRequestId == null)
            {
                resolvedRoots[index] = current;
            }
        }

        var resolvedRootIds = resolvedRoots
            .Where(r => r != null)
            .Select(r => r!.Id)
            .Distinct()
            .ToArray();
        var contractsByRootId = resolvedRootIds.Length == 0
            ? new Dictionary<long, (long ContractId, string ContractCode)>()
            : (await (
                from active in db.CurrentContractRecords.AsNoTracking()
                join c in db.Contracts.AsNoTracking() on active.ContractId equals c.Id
                where resolvedRootIds.Contains(active.RequestId)
                select new { active.RequestId, ContractId = c.Id, ContractCode = c.ContractNumber })
                .ToListAsync(ct))
                .ToDictionary(x => x.RequestId, x => (x.ContractId, x.ContractCode));

        for (var index = 0; index < rows.Length; index++)
        {
            if (resolvedRoots[index] is { } root)
            {
                var hasContract = contractsByRootId.TryGetValue(root.Id, out var contract);
                rows[index] = rows[index] with
                {
                    RootRequestId = root.Id,
                    RootRequestCode = root.RequestCode,
                    RootContractId = hasContract ? contract.ContractId : null,
                    RootContractCode = hasContract ? contract.ContractCode : null
                };
            }
        }

        return rows.Concat(await UncollectedSourcesAsync(ct)).ToArray();
    }
    public Task<RedeliverySaved> CreateAsync(CreateRedelivery input,long actor,CancellationToken ct)=>Guard(()=>CreateCore(input,actor,ct));
    private async Task<RedeliverySaved> CreateCore(CreateRedelivery input,long actor,CancellationToken ct)
    {
        if(input.Items.Count==0||input.Items.Select(i=>(i.SourceKind,i.SourceItemId)).Distinct().Count()!=input.Items.Count
            ||input.Items.Select(i=>i.SourceKind).Distinct().Count()!=1||input.Items.Any(i=>i.SourceKind is not ("WarehouseReturn" or "Uncollected")))throw new BadRequestException("Chọn nguồn không trùng, cùng loại và điểm lấy.");
        var uncollected=input.Items[0].SourceKind=="Uncollected";
        if(uncollected&&!input.ConfirmOriginalStock)throw new BadRequestException("Admin cần xác minh hàng chưa lấy còn tại nguồn gốc trước khi lập giao bổ sung.");
        foreach(var line in input.Items)ValidateLine(line);
        if(!WarehouseRedeliveryRules.ValidContactName(input.PickupContactName))throw new ValidationException(new Dictionary<string,string[]>{{nameof(input.PickupContactName),[WarehouseRedeliveryRules.ContactNameMessage]}});
        if(!Logistics.Contracts.TransportRequests.VietnamContactPhone.IsValid(input.PickupContactPhone))throw new ValidationException(new Dictionary<string,string[]>{{nameof(input.PickupContactPhone),[Logistics.Contracts.TransportRequests.VietnamContactPhone.Message]}});
        await using var tx=await db.Database.BeginTransactionAsync(ct);db.ChangeTracker.Clear();await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout='5s'",ct);await Admin(actor,ct);
        // All creators lock the same parent before locking its cargo sources in stable order.
        await Fulfillment.LockAsync(db,input.ParentRequestId,ct);
        var parent=(await db.TransportRequests.FromSqlInterpolated($"SELECT * FROM transport_requests WHERE request_id={input.ParentRequestId} FOR UPDATE").ToListAsync(ct)).SingleOrDefault()??throw new NotFoundException("Không tìm thấy yêu cầu nguồn.");
        var previous=await Replay(actor,"redelivery-create",input.CommandId,input,ct);
        if(previous is {} previousId){await tx.CommitAsync(ct);return await Saved(previousId,ct);}
        if(!uncollected&&!depot.Value.Verified)throw new ConflictException("Cần địa điểm/tọa độ Kho đã xác minh trước khi tạo hồ sơ.");
        if(parent.DeletedAt!=null||parent.Status==TransportRequestStatus.Cancelled)throw new ConflictException("Nguồn đã hủy/xóa.");
        if(!await db.Customers.AnyAsync(c=>c.Id==parent.CustomerId&&c.IsActive&&c.EmailVerifiedAt!=null,ct))throw new ConflictException("Khách hàng nguồn không còn đủ điều kiện.");
        var request=new TransportRequest{RequestCode="TMP-"+Guid.NewGuid().ToString("N")[..20],CustomerId=parent.CustomerId,ParentRequestId=parent.Id,RequestType=TransportRequestType.Redelivery,SourceType=TransportRequestSourceType.Manual,Status=TransportRequestStatus.Draft,CreatedByAccountId=actor,RequestedDeliveryAt=input.RequestedDeliveryAt?.ToUniversalTime()};
        db.TransportRequests.Add(request);await db.SaveChangesAsync(ct);request.RequestCode=$"REQ-{request.Id:000000}";
        var sequence=1;
        var sources=new List<(RedeliveryLine Line,CargoLot Lot)>();
        foreach(var line in input.Items.OrderBy(i=>i.SourceItemId)){
            if(uncollected)
            {
                var lot=await db.CargoLots.Include(c=>c.PickupStop).Include(c=>c.DeliveryStop).SingleOrDefaultAsync(c=>c.Id==line.SourceItemId,ct)
                    ??throw new NotFoundException("Không tìm thấy lô chưa lấy.");
                await db.CargoLots.FromSqlInterpolated($"SELECT * FROM cargo_lots WHERE cargo_lot_id={lot.Id} FOR UPDATE").ToListAsync(ct);
                await ValidateUncollectedAsync(lot,line,parent.Id,null,ct);
                sources.Add((line,lot));continue;
            }
            var source=await db.ReturnHandoverItems.Include(i=>i.ReturnHandover).Include(i=>i.CargoLot).ThenInclude(c=>c.DeliveryStop).SingleOrDefaultAsync(i=>i.Id==line.SourceItemId,ct)??throw new NotFoundException("Không tìm thấy dòng Kho.");
            await db.CargoLots.FromSqlInterpolated($"SELECT * FROM cargo_lots WHERE cargo_lot_id={source.CargoLotId} FOR UPDATE").ToListAsync(ct);
            if(source.CargoLot.RequestId!=parent.Id||source.ReturnHandover.Status!=ReturnHandoverStatus.Confirmed||source.ReturnHandover.ConfirmedAt==null||source.ReturnHandover.RowVersion!=line.SourceVersion||await SourceWeight(source.Id,ct)==null)throw new ConflictException("Nguồn Kho thay đổi/chưa xác nhận hoặc chưa có căn cứ kg.");
            if(line.Quantity<=0||line.WeightKg<=0)throw new BadRequestException("Lượng/kg phải dương.");
            await ValidateReservation(source,line,null,ct);
            sources.Add((line,source.CargoLot));
        }
        RequestStop pickup;
        if(uncollected)
        {
            if(sources.Select(s=>s.Lot.PickupStopId).Distinct().Count()!=1)throw new BadRequestException("Chỉ chọn các lô cùng điểm lấy gốc.");
            var origin=sources[0].Lot.PickupStop;
            if(string.IsNullOrWhiteSpace(origin.Address)||origin.LocationConfirmedAt is null
                ||origin.Latitude is <-90 or >90||origin.Longitude is <-180 or >180
                ||(origin.Latitude==0&&origin.Longitude==0)
                ||!WarehouseRedeliveryRules.ValidContactName(origin.ContactName)
                ||!Logistics.Contracts.TransportRequests.VietnamContactPhone.IsValid(origin.ContactPhone))
                throw new ConflictException("Điểm lấy gốc thiếu địa chỉ, liên hệ hoặc vị trí đã xác minh. Cần đối chiếu nguồn gốc trước khi tạo hồ sơ.");
            pickup=new RequestStop{RequestId=request.Id,StopType=StopType.Pickup,SequenceNumber=sequence++,
                Address=origin.Address,Latitude=origin.Latitude,Longitude=origin.Longitude,
                ContactName=origin.ContactName,ContactPhone=origin.ContactPhone,LocationConfirmedAt=origin.LocationConfirmedAt};
        }
        else pickup=new RequestStop{RequestId=request.Id,StopType=StopType.Pickup,SequenceNumber=sequence++,Address=CompanyHandoverOptions.Address,Latitude=depot.Value.Latitude!.Value,Longitude=depot.Value.Longitude!.Value,ContactName=input.PickupContactName!.Trim(),ContactPhone=Logistics.Contracts.TransportRequests.VietnamContactPhone.Normalize(input.PickupContactPhone),LocationConfirmedAt=clock.GetUtcNow()};
        db.RequestStops.Add(pickup);await db.SaveChangesAsync(ct);
        foreach(var group in sources.GroupBy(s=>s.Lot.DeliveryStopId)){
            var origin=group.First().Lot.DeliveryStop;var delivery=new RequestStop{RequestId=request.Id,StopType=StopType.Delivery,SequenceNumber=sequence++,Address=origin.Address,Latitude=origin.Latitude,Longitude=origin.Longitude,LocationConfirmedAt=origin.LocationConfirmedAt,ContactName=origin.ContactName,ContactPhone=origin.ContactPhone};db.RequestStops.Add(delivery);await db.SaveChangesAsync(ct);
            foreach(var (line,lot) in group)db.CargoLots.Add(new CargoLot{RequestId=request.Id,PickupStopId=pickup.Id,DeliveryStopId=delivery.Id,OriginCargoLotId=lot.Id,SupplementSource=uncollected?SupplementSource.Uncollected:SupplementSource.WarehouseReturn,SupplierStockConfirmedAt=uncollected?clock.GetUtcNow():null,CargoCode=lot.CargoCode,CargoName=lot.CargoName,Unit=lot.Unit,Quantity=line.Quantity,WeightKg=line.WeightKg});
        }
        request.TotalWeightKg=input.Items.Sum(i=>i.WeightKg);
        await db.SaveChangesAsync(ct);SaveCommand(actor,"redelivery-create",input.CommandId,input,request.Id,"REDELIVERY_CREATED");await db.SaveChangesAsync(ct);
        await Fulfillment.SyncAsync(db,input.ParentRequestId,actor,"Tạo hồ sơ giao bổ sung",ct);
        await tx.CommitAsync(ct);return await Saved(request.Id,ct);
    }
    public Task<RedeliverySaved> ReadyAsync(long id,RedeliveryAction input,long actor,CancellationToken ct)=>Guard(()=>Change(id,input,actor,false,ct));
    public Task<RedeliverySaved> CancelAsync(long id,RedeliveryAction input,long actor,CancellationToken ct)=>Guard(()=>Change(id,input,actor,true,ct));
    public Task<RedeliverySaved> ResizeAsync(long id,ResizeRedelivery input,long actor,CancellationToken ct)=>Guard(()=>ResizeCore(id,input,actor,ct));
    private async Task<RedeliverySaved> ResizeCore(long id,ResizeRedelivery input,long actor,CancellationToken ct)
    {
        await using var tx=await db.Database.BeginTransactionAsync(ct);db.ChangeTracker.Clear();await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout='5s'",ct);await Admin(actor,ct);
        await Fulfillment.LockAsync(db,id,ct);
        var r=(await db.TransportRequests.FromSqlInterpolated($"SELECT * FROM transport_requests WHERE request_id={id} FOR UPDATE").ToListAsync(ct)).SingleOrDefault()??throw new NotFoundException("Không tìm thấy hồ sơ.");
        var path=$"redelivery/{id}/resize";var replay=await Replay(actor,path,input.CommandId,input,ct);
        if(replay==null){
            if(r.RowVersion!=input.RowVersion||r.RequestType!=TransportRequestType.Redelivery||r.Status!=TransportRequestStatus.Draft||r.DeletedAt!=null||await db.Trips.AnyAsync(t=>t.RequestId==id,ct))throw new ConflictException("Chỉ sửa hồ sơ nháp chưa có chuyến; tải lại căn cứ.");
            var lots=await db.CargoLots.Where(c=>c.RequestId==id).OrderBy(c=>c.OriginCargoLotId).ToListAsync(ct);
            if(input.Items.Count!=lots.Count||input.Items.Select(l=>l.SourceItemId).Distinct().Count()!=lots.Count)throw new BadRequestException("Cần giữ đúng các dòng nguồn đã lưu.");
            foreach(var lot in lots){await db.CargoLots.FromSqlInterpolated($"SELECT * FROM cargo_lots WHERE cargo_lot_id={lot.OriginCargoLotId} FOR UPDATE").ToListAsync(ct);
                if(lot.SupplementSource==SupplementSource.Uncollected)
                {
                    var origin=await db.CargoLots.SingleAsync(c=>c.Id==lot.OriginCargoLotId,ct);
                    var selected=input.Items.SingleOrDefault(i=>i.SourceKind=="Uncollected"&&i.SourceItemId==origin.Id)??throw new BadRequestException("Không được đổi nguồn chưa lấy.");
                    ValidateLine(selected);await ValidateUncollectedAsync(origin,selected,r.ParentRequestId!.Value,lot.Id,ct);
                    if(lot.Quantity!=selected.Quantity||lot.WeightKg!=selected.WeightKg)lot.SupplierStockConfirmedAt=null;
                    lot.Quantity=selected.Quantity;lot.WeightKg=selected.WeightKg;continue;
                }
                var source=await db.ReturnHandoverItems.Include(i=>i.ReturnHandover).Include(i=>i.CargoLot).SingleAsync(i=>i.CargoLotId==lot.OriginCargoLotId,ct);
                var line=input.Items.SingleOrDefault(i=>i.SourceItemId==source.Id)??throw new BadRequestException("Không được đổi lô nguồn.");
                ValidateLine(line);if(source.ReturnHandover.RowVersion!=line.SourceVersion)throw new ConflictException("Nguồn thay đổi; tải lại.");
                await ValidateReservation(source,line,lot.Id,ct);
                lot.Quantity=line.Quantity;lot.WeightKg=line.WeightKg;
            }
            r.TotalWeightKg=lots.Sum(c=>c.WeightKg);db.Entry(r).Property(x=>x.TotalWeightKg).IsModified=true;SaveCommand(actor,path,input.CommandId,input,id,"REDELIVERY_RESIZED");await db.SaveChangesAsync(ct);
            await Fulfillment.SyncAsync(db,id,actor,"Sửa lượng nháp bổ sung",ct);
        }
        await tx.CommitAsync(ct);return await Saved(id,ct);
    }
    private async Task<RedeliverySaved> Change(long id,RedeliveryAction input,long actor,bool cancel,CancellationToken ct)
    {
        await using var tx=await db.Database.BeginTransactionAsync(ct);db.ChangeTracker.Clear();await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout='5s'",ct);await Admin(actor,ct);
        await Fulfillment.LockAsync(db,id,ct);
        var r=(await db.TransportRequests.FromSqlInterpolated($"SELECT * FROM transport_requests WHERE request_id={id} FOR UPDATE").ToListAsync(ct)).SingleOrDefault()??throw new NotFoundException("Không tìm thấy hồ sơ.");
        var path=$"redelivery/{id}/{(cancel?"cancel":"ready")}";var replay=await Replay(actor,path,input.CommandId,input,ct);
        if(replay==null){
            if(r.RequestType!=TransportRequestType.Redelivery||r.RowVersion!=input.RowVersion||r.DeletedAt!=null||r.Status==TransportRequestStatus.Cancelled)throw new ConflictException("Hồ sơ đã thay đổi. Tải lại.");
            if(cancel){
                if(string.IsNullOrWhiteSpace(input.Reason))throw new BadRequestException("Cần lý do hủy.");
                if(await db.Trips.AnyAsync(t=>t.RequestId==id&&(t.ActualStartAt!=null||db.TripAssignments.Any(a=>a.TripId==t.Id&&(a.IsCurrent||a.StartedAt!=null))),ct))throw new ConflictException("Cần xử lý phân công chưa khởi hành trước khi hủy; công việc đã bắt đầu không được giải phóng nguồn.");
                r.Status=TransportRequestStatus.Cancelled;r.CancelledAt=clock.GetUtcNow();r.CancellationReason=input.Reason.Trim();
            }else{
                if(r.Status!=TransportRequestStatus.Draft)throw new ConflictException("Chỉ xác nhận hồ sơ nháp.");
                var stops=await db.RequestStops.Where(s=>s.RequestId==id).ToListAsync(ct);var lots=await db.CargoLots.Where(c=>c.RequestId==id).ToListAsync(ct);
                if(!await db.Customers.AnyAsync(c=>c.Id==r.CustomerId&&c.IsActive&&c.EmailVerifiedAt!=null,ct))throw new ConflictException("Khách hàng không còn đủ điều kiện.");
                if(stops.Any(s=>s.LocationConfirmedAt==null)||lots.Count==0||lots.Any(l=>l.WeightKg<=0))throw new ConflictException("Bổ sung địa điểm xác minh và kg trước khi sẵn sàng.");
                var unconfirmed=lots.Where(l=>l.SupplementSource==SupplementSource.Uncollected&&l.SupplierStockConfirmedAt==null).ToArray();
                if(unconfirmed.Length>0)
                {
                    if(!input.ConfirmOriginalStock)throw new ConflictException("Lượng nháp đã thay đổi; Admin cần xác nhận lại tồn tại nguồn gốc cho lượng/kg hiện tại trước khi sẵn sàng.");
                    foreach(var lot in unconfirmed)lot.SupplierStockConfirmedAt=clock.GetUtcNow();
                    await db.SaveChangesAsync(ct);
                }
                var errors=Logistics.Application.TransportRequests.TransportRequestReviewRules.ValidateApproval(r);if(errors.Count>0)throw new ValidationException(errors);
                if(!await TripManagementService.WarehouseManifestReadyAsync(db,id,ct))throw new ConflictException("Nguồn Kho, điểm giao hoặc số dư lượng/kg giữ chỗ không còn hợp lệ. Cần đối chiếu; sửa nháp hoặc hủy hợp lệ trước khi tiếp tục.");
                r.Status=TransportRequestStatus.ReadyForDispatch;r.ApprovedAt=clock.GetUtcNow();r.ApprovedByAccountId=actor;await db.SaveChangesAsync(ct);await new TripDepositGuard(db,clock).EnsureEligibleAsync(id,ct);
            }
            SaveCommand(actor,path,input.CommandId,input,id,cancel?"REDELIVERY_CANCELLED":"REDELIVERY_READY");await db.SaveChangesAsync(ct);
            await Fulfillment.SyncAsync(db,id,actor,cancel?"Hủy bổ sung hợp lệ":"Sẵn sàng giao bổ sung",ct);
        }
        await tx.CommitAsync(ct);return await Saved(id,ct);
    }
    private async Task Admin(long actor,CancellationToken ct){if(!await db.Accounts.AnyAsync(a=>a.Id==actor&&a.Role==AccountRole.Admin&&a.Status==AccountStatus.Active&&!a.MustChangePassword,ct))throw new ForbiddenException("Chỉ Admin được thực hiện.");}
    private async Task<RedeliverySaved> Saved(long id, CancellationToken ct)
    {
        await using var snapshot = await Fulfillment.ReadSnapshotAsync(db, ct);
        var r = await db.TransportRequests.AsNoTracking().SingleAsync(r => r.Id == id, ct);
        var lots = await db.CargoLots.AsNoTracking().Where(c => c.RequestId == id).ToListAsync(ct);
        var linkedLots = lots.Where(c => c.OriginCargoLotId != null).ToArray();
        var warehouseOriginIds = linkedLots
            .Where(c => c.SupplementSource != SupplementSource.Uncollected)
            .Select(c => c.OriginCargoLotId!.Value)
            .Distinct()
            .ToArray();
        var sourcesByLotId = warehouseOriginIds.Length == 0
            ? new Dictionary<long, ReturnHandoverItem>()
            : await db.ReturnHandoverItems.AsNoTracking()
                .Include(i => i.ReturnHandover)
                .Where(i => warehouseOriginIds.Contains(i.CargoLotId))
                .ToDictionaryAsync(i => i.CargoLotId, ct);
        long? originTripRowVersion = linkedLots.Any(c => c.SupplementSource == SupplementSource.Uncollected)
            ? await db.Trips.AsNoTracking()
                .Where(t => t.RequestId == r.ParentRequestId)
                .Select(t => t.RowVersion)
                .SingleAsync(ct)
            : null;
        var items = linkedLots.Select(c =>
        {
            if (c.SupplementSource == SupplementSource.Uncollected)
            {
                return new RedeliveryLine(
                    c.OriginCargoLotId!.Value,
                    originTripRowVersion!.Value,
                    c.Quantity,
                    c.WeightKg,
                    c.VolumeM3,
                    "Uncollected");
            }

            var source = sourcesByLotId[c.OriginCargoLotId!.Value];
            return new RedeliveryLine(
                source.Id,
                source.ReturnHandover.RowVersion,
                c.Quantity,
                c.WeightKg,
                c.VolumeM3);
        }).ToArray();
        return new(r.Id, r.RequestCode, r.Status.ToString(), r.RowVersion, items)
        {
            OriginalStockConfirmed = lots.All(c =>
                c.SupplementSource != SupplementSource.Uncollected || c.SupplierStockConfirmedAt != null)
        };
    }
    private static string Hash(object input)
    {
        // Keep the released warehouse-command hash when the additive LOG-39
        // options have their legacy defaults, including retries across deployment.
        var node=JsonSerializer.SerializeToNode(input,input.GetType())!;
        void LegacyDefaults(JsonNode? value)
        {
            if(value is JsonObject obj)
            {
                if(obj["SourceKind"]?.GetValue<string>()=="WarehouseReturn")obj.Remove("SourceKind");
                if(obj["ConfirmOriginalStock"] is JsonValue flag&&flag.TryGetValue<bool>(out var confirmed)&&!confirmed)obj.Remove("ConfirmOriginalStock");
                foreach(var property in obj.ToArray())LegacyDefaults(property.Value);
            }
            else if(value is JsonArray array)foreach(var item in array)LegacyDefaults(item);
        }
        LegacyDefaults(node);
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(node)));
    }
    private async Task<long?> Replay(long actor,string path,Guid command,object input,CancellationToken ct){if(command==Guid.Empty)throw new BadRequestException("Thiếu mã thao tác.");path="/api/trip-operations/"+path;var key=command.ToString("N");var method=path.EndsWith("/resize",StringComparison.Ordinal)?IdempotencyHttpMethod.Put:IdempotencyHttpMethod.Post;var row=await db.IdempotencyRequests.SingleOrDefaultAsync(i=>i.AccountId==actor&&i.RequestPath==path&&i.HttpMethod==method&&i.IdempotencyKey==key,ct);if(row==null)return null;if(row.RequestHash!=Hash(input)||row.ProcessingStatus!=IdempotencyProcessingStatus.Completed)throw new ConflictException("Mã thao tác đã dùng với nội dung khác.");return row.ResponseBody!.RootElement.GetProperty("id").GetInt64();}
    private void SaveCommand(long actor,string path,Guid command,object input,long id,string action){var now=clock.GetUtcNow();db.IdempotencyRequests.Add(new(){AccountId=actor,RequestPath="/api/trip-operations/"+path,HttpMethod=path.EndsWith("/resize",StringComparison.Ordinal)?IdempotencyHttpMethod.Put:IdempotencyHttpMethod.Post,IdempotencyKey=command.ToString("N"),RequestHash=Hash(input),ProcessingStatus=IdempotencyProcessingStatus.Completed,ResponseStatusCode=200,ResponseBody=JsonSerializer.SerializeToDocument(new{id}),CreatedAt=now,UpdatedAt=now,CompletedAt=now,ExpiresAt=now.AddDays(30)});db.AuditLogs.Add(new(){ActorAccountId=actor,ActorType=AuditActorType.Admin,Action=action,EntityType=path.StartsWith("trip-")?"TRIP":path.StartsWith("warehouse-")?"WAREHOUSE_SOURCE":"TRANSPORT_REQUEST",EntityId=id,Description=action,Reason=(input as RedeliveryAction)?.Reason,CreatedAt=now});}
}
