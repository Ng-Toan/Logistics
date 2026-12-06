using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.Infrastructure.TransportRequests;

public sealed class RequestFulfillmentMaintenanceService(LogisticsDbContext db,TimeProvider? clock=null):IRequestFulfillmentMaintenance
{
    private sealed record Family(FulfillmentMaintenanceFamily Entry,IReadOnlyDictionary<long,RequestFulfillment> Values);
    private async Task RequireAdmin(long actor,CancellationToken ct,bool locked=false)
    {
        if(locked)await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.accounts WHERE account_id={actor} FOR SHARE",ct);
        if(actor<=0||!await db.Accounts.AsNoTracking().AnyAsync(a=>a.Id==actor&&a.Role==AccountRole.Admin&&a.Status==AccountStatus.Active&&!a.MustChangePassword,ct))
            throw new ForbiddenException("Bước nâng cấp yêu cầu đúng tài khoản Admin đang hoạt động, đã đổi mật khẩu.");
    }
    private async Task Preflight(long actor,CancellationToken ct)
    {
        if(!db.Database.IsNpgsql())throw new InvalidOperationException("Maintenance requires PostgreSQL evidence.");
        await RequireAdmin(actor,ct);
        if(!await db.Database.SqlQuery<bool>($"SELECT to_regprocedure('public.log33_fulfillment_expected_status(jsonb,boolean)') IS NOT NULL AS \"Value\"").SingleAsync(ct))
            throw new ConflictException("Chưa áp migration phục vụ nâng cấp trạng thái. Kiểm tra catalog bằng runner trước khi preview/apply.");
    }
    public async Task<FulfillmentMaintenancePage> PreviewAsync(long actor,long afterId=0,int pageSize=100,CancellationToken ct=default)
    {
        if(afterId<0||pageSize is <1 or >100)throw new BadRequestException("Trang preview phải hợp lệ, tối đa 100 family.");
        if(db.Database.CurrentTransaction!=null)throw new InvalidOperationException("Maintenance preview owns its read-only snapshot.");
        await Preflight(actor,ct);
        await using var snapshot=await RequestFulfillmentService.ReadSnapshotAsync(db,ct);
        var ids=await db.Database.SqlQuery<long>($"""
            WITH roots AS (SELECT DISTINCT COALESCE(public.log33_service_root(request_id),request_id) AS id
             FROM public.transport_requests WHERE deleted_at IS NULL)
            SELECT id AS "Value" FROM roots WHERE id>{afterId} ORDER BY id LIMIT {pageSize+1}
            """).ToArrayAsync(ct);
        var result=new List<FulfillmentMaintenanceFamily>();
        foreach(var id in ids.Take(pageSize))result.Add((await Evaluate(id,ct)).Entry);
        return new(result,ids.Length>pageSize?ids[pageSize-1]:null);
    }
    private async Task<Family> Evaluate(long key,CancellationToken ct)
    {
        var selected=(await RequestFulfillmentService.LoadAsync(db,[key],null,ct)).GetValueOrDefault(key)
            ??throw new NotFoundException("Family không còn tồn tại.");
        var ids=selected.Executions.Select(e=>e.RequestId).Append(key).Distinct().Order().ToArray();
        var values=await RequestFulfillmentService.LoadAsync(db,ids,null,ct);
        var reasons=values.Values.SelectMany(p=>p.Issues).Distinct().ToList();
        if(selected.RootRequestId!=key)reasons.Add("InvalidRootFamilyKey");
        if(await db.TransportRequests.AnyAsync(r=>r.Id==key&&r.DeletedAt!=null,ct))reasons.Add("DeletedRoot");
        foreach(var p in values.Values.Where(p=>p.ExpectedStatus==null))reasons.Add($"MissingLifecycleEvidence:#{p.RequestId}:{p.RequestStatus}");
        var changes=values.Values.Where(p=>p.ExpectedStatus!=null&&p.ExpectedStatus!=p.RequestStatus)
            .OrderBy(p=>p.RequestId).Select(p=>new FulfillmentStateChange(p.RequestId,p.Executions.FirstOrDefault(e=>e.RequestId==p.RequestId)?.RequestCode??$"#{p.RequestId}",p.RequestStatus,p.ExpectedStatus!,p.RequestRowVersion)).ToArray();
        var group=reasons.Count>0?"C":changes.Length>0?"B":"A";
        if(group=="C")changes=[];
        if(group=="B")reasons.AddRange(changes.Select(c=>$"#{c.RequestId}: "+(c.After switch
        {
            "DISPATCHED"=>"Có phân công hiện hành hợp lệ, chưa khởi hành.",
            "IN_PROGRESS"=>"Đã bắt đầu; nghĩa vụ hoặc tác nghiệp chưa hoàn tất.",
            "COMPLETED"=>"Đã đủ nghĩa vụ vận chuyển và căn cứ hoàn tất tác nghiệp.",
            "READY_FOR_DISPATCH"=>"Chưa khởi hành và không còn phân công hiện hành hợp lệ.",
            _=>"Trạng thái theo căn cứ vận chuyển hiện hành."
        })));
        return new(new(key,selected.RootRequestCode??selected.Executions.FirstOrDefault(e=>e.RequestId==key)?.RequestCode??$"#{key}",group,selected.Basis,selected.RootRowVersion,changes,reasons.Distinct().ToArray()),values);
    }
    public async Task<FulfillmentMaintenanceReport> ApplyAsync(FulfillmentMaintenancePlan plan,long actor,string reason,CancellationToken ct=default)
    {
        if(db.Database.CurrentTransaction!=null)throw new InvalidOperationException("Each maintenance family owns its transaction.");
        await Preflight(actor,ct);
        if(plan is null||plan.FormatVersion!=1||plan.PlanId==Guid.Empty||plan.ActorId!=actor||string.IsNullOrWhiteSpace(reason)||reason.Trim().Length>1000
            ||plan.Families==null||plan.Families.Any(f=>f is null||f.RequestId<=0||f.Group is not ("A" or "B" or "C")||f.Changes==null||f.Reasons==null||f.Changes.Any(c=>c is null))
            ||plan.Families.Select(f=>f.RequestId).Distinct().Count()!=plan.Families.Count)
            throw new BadRequestException("Plan preview, danh tính hoặc lý do nâng cấp không hợp lệ.");
        var database=await db.Database.SqlQuery<string>($"SELECT current_database() AS \"Value\"").SingleAsync(ct);
        if(!string.Equals(plan.Database,database,StringComparison.Ordinal))throw new BadRequestException("Plan preview thuộc database khác.");
        var results=new List<FulfillmentMaintenanceResult>();
        foreach(var item in plan.Families)
        {
            ct.ThrowIfCancellationRequested();
            if(item.Group!="B")
            {
                results.Add(new(item.RequestId,item.Group=="A"?"Unchanged":"Blocked",[],string.Join(", ",item.Reasons)));
                continue;
            }
            try{results.Add(await ApplyOne(plan.PlanId,item,actor,reason.Trim(),ct));}
            catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
            catch(ForbiddenException){results.Add(new(item.RequestId,"Forbidden",[],"Tài khoản Admin không còn đủ quyền; family không được ghi."));}
            catch(Exception e) when(e is ConflictException or NotFoundException||Concurrency(e))
            {results.Add(new(item.RequestId,"Conflict",[],"Căn cứ/phiên bản đã thay đổi hoặc family đang được xử lý. Preview lại trước khi xác nhận."));}
            catch(Exception e)
            {
                // Disposal rolls back uncommitted work. A lost commit acknowledgement still needs read-back.
                var code=SqlState(e);results.Add(new(item.RequestId,"Failed",[],$"Không xác nhận được kết quả family ({code??e.GetType().Name}). Transaction đã kết thúc; preview và kiểm tra audit trước khi xác nhận lại, không tự retry thao tác ghi."));
            }
            finally{db.ChangeTracker.Clear();}
        }
        return new(plan.PlanId,(clock??TimeProvider.System).GetUtcNow(),results);
    }
    private async Task<FulfillmentMaintenanceResult> ApplyOne(Guid planId,FulfillmentMaintenanceFamily expected,long actor,string reason,CancellationToken ct)
    {
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        await RequestFulfillmentService.LockAsync(db,expected.RequestId,ct);
        await RequireAdmin(actor,ct,locked:true);
        var fresh=await Evaluate(expected.RequestId,ct);
        bool Matches(IReadOnlyDictionary<long,RequestFulfillment> values)=>expected.Changes.Count>0&&expected.Changes.All(c=>values.TryGetValue(c.RequestId,out var value)&&value.RequestStatus==c.After);
        if(fresh.Entry.Group=="C")return new(expected.RequestId,"Blocked",[],string.Join(", ",fresh.Entry.Reasons));
        if(fresh.Entry.Group=="A"&&Matches(fresh.Values))return new(expected.RequestId,"AlreadyApplied",[],"Trạng thái đã đúng; không tăng version hoặc ghi audit lần nữa.");
        if(fresh.Entry.Group!="B"||fresh.Entry.Basis!=expected.Basis||fresh.Entry.RootRowVersion!=expected.RootRowVersion
            ||!fresh.Entry.Changes.SequenceEqual(expected.Changes))throw new ConflictException("Preview đã thay đổi.");
        await RequestFulfillmentService.SyncAsync(db,expected.RequestId,actor,reason,ct);
        var after=await Evaluate(expected.RequestId,ct);
        if(after.Entry.Group!="A"||!Matches(after.Values))throw new ConflictException("Chưa đồng bộ đầy đủ family; rollback để kiểm tra lại.");
        db.AuditLogs.Add(new(){ActorAccountId=actor,ActorType=AuditActorType.Admin,Action="REQUEST_FULFILLMENT_UPGRADED",EntityType="TRANSPORT_REQUEST",EntityId=expected.RequestId,
            Description="Nâng cấp trạng thái lịch sử theo family đã đủ chứng cứ",Reason=reason,CreatedAt=(clock??TimeProvider.System).GetUtcNow(),
            Metadata=JsonSerializer.SerializeToDocument(new{planId,beforeBasis=fresh.Entry.Basis,afterBasis=after.Entry.Basis,changes=fresh.Entry.Changes})});
        await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
        return new(expected.RequestId,"Applied",fresh.Entry.Changes,"Đã đồng bộ family trong một transaction.");
    }
    private static string? SqlState(Exception e)
    {for(Exception? current=e;current!=null;current=current.InnerException)if(current is PostgresException p)return p.SqlState;return null;}
    private static bool Concurrency(Exception e)=>SqlState(e) is "55P03" or "40P01" or "40001" or "P1240";
}
