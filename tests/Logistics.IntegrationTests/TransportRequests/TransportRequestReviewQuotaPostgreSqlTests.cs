using System.Data;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.TransportRequests;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.IntegrationTests.TransportRequests;

public sealed partial class TransportRequestPostgreSqlTests
{
    private sealed class QuotaFixture : IAsyncDisposable
    {
        public LogisticsDbContext Setup {get;}=Db();
        public long Actor,Source,Origin,Child,Lot;public string Kind="";
        public NpgsqlConnection Connection=>(NpgsqlConnection)Setup.Database.GetDbConnection();
        public async Task<long> Scalar(string sql,params NpgsqlParameter[] parameters)
        {await using var cmd=new NpgsqlCommand(sql,Connection);cmd.Parameters.AddRange(parameters);return Convert.ToInt64(await cmd.ExecuteScalarAsync());}
        public Task<long> NewChild(string suffix)=>Scalar("SELECT pg_temp.make_request(@code,@source)",new NpgsqlParameter("code","R-"+suffix+Guid.NewGuid().ToString("N")[..10]),new NpgsqlParameter("source",Source));
        public async Task<TransportRequestDetailResponse> Detail()
        {await using var db=Db();return await new Logistics.Infrastructure.TransportRequests.TransportRequestReadService(db).GetByIdAsync(Child);}
        public Task<long> ActiveTotal()=>Scalar("SELECT COALESCE(sum(c.quantity),0)::bigint FROM public.cargo_lots c JOIN public.transport_requests r ON r.request_id=c.request_id AND r.deleted_at IS NULL WHERE c.origin_cargo_lot_id=@origin AND c.supplement_source=@kind",new NpgsqlParameter("origin",Origin),new NpgsqlParameter("kind",Kind));
        public ValueTask DisposeAsync()=>Setup.DisposeAsync();
    }

    private static async Task<QuotaFixture> QuotaSetup(bool warehouse,decimal quantity=3)
    {
        var f=new QuotaFixture { Actor=await ReviewActor(),Kind=warehouse?"WAREHOUSE_RETURN":"UNCOLLECTED" };
        try
        {
            await f.Setup.Database.OpenConnectionAsync();await using var tx=await f.Setup.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            var sql=File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"TransportRequests","Sql","request_review_schema_fixture.sql"));
            sql=sql[sql.IndexOf("CREATE TEMP TABLE",StringComparison.Ordinal)..sql.IndexOf("DO $tests$",StringComparison.Ordinal)];
            // Literal fixture DDL contains JSON braces, not EF composite-format placeholders.
            await using(var fixtureCommand=new NpgsqlCommand(sql,f.Connection))
                await fixtureCommand.ExecuteNonQueryAsync();
            var customer=await Customer();var tag=Guid.NewGuid().ToString("N")[..14];
            await f.Setup.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO pg_temp.review_ids(name,id) VALUES('customer',{customer})");
            var account=await f.Scalar("INSERT INTO public.accounts(username,password_hash,role,must_change_password) VALUES(@code,repeat('x',60),'DRIVER',false) RETURNING account_id",new NpgsqlParameter("code","DR-"+tag));
            var driver=await f.Scalar("INSERT INTO public.drivers(account_id,driver_code,full_name,phone,license_number,license_expires_at) VALUES(@account,@code,'Synthetic Driver',@phone,@license,current_date+365) RETURNING driver_id",new NpgsqlParameter("account",account),new NpgsqlParameter("code","DR-"+tag),new NpgsqlParameter("phone","09"+account.ToString("D8")),new NpgsqlParameter("license","LIC-"+tag));
            await f.Setup.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO pg_temp.review_ids(name,id) VALUES('driver',{driver})");
            var pricing=await f.Scalar("INSERT INTO public.pricing_rules(rule_code,price_per_kg,effective_from) VALUES(@code,1,now()) RETURNING pricing_rule_id",new NpgsqlParameter("code","PR-"+tag));
            await f.Setup.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO pg_temp.review_ids(name,id) VALUES('pricing',{pricing})");
            await using(var command=new NpgsqlCommand("SELECT pg_temp.make_source(@code,true)::text",f.Connection))
            {
                command.Parameters.AddWithValue("code","S-"+tag);
                using var result=System.Text.Json.JsonDocument.Parse((string)(await command.ExecuteScalarAsync())!);
                f.Source=result.RootElement.GetProperty("request").GetInt64();f.Origin=result.RootElement.GetProperty("lot").GetInt64();
            }
            f.Child=await f.NewChild("DELETE");
            f.Lot=await f.Scalar("SELECT pg_temp.add_lot(@child,@origin,@kind,@qty)",new NpgsqlParameter("child",f.Child),new NpgsqlParameter("origin",f.Origin),new NpgsqlParameter("kind",f.Kind),new NpgsqlParameter("qty",quantity));
            await tx.CommitAsync();return f;
        }
        catch{await f.DisposeAsync();throw;}
    }

    private static async Task QuotaReleaseAndRollback(bool warehouse)
    {
        await using var f=await QuotaSetup(warehouse);var before=await f.Detail();
        await using(var failing=Intercepted(new FailAudit()))
            await Assert.ThrowsAsync<IOException>(()=>Reviewer(failing).DeleteDraftAsync(f.Child,new(){RowVersion=before.Request.RowVersion},f.Actor));
        Assert.Equal(3,await f.ActiveTotal());
        var unchanged=await f.Detail();Assert.Equal(before.Request.RowVersion,unchanged.Request.RowVersion);
        await using(var db=Db())await Reviewer(db).DeleteDraftAsync(f.Child,new(){RowVersion=before.Request.RowVersion},f.Actor);
        Assert.Equal(0,await f.ActiveTotal());
        await f.Scalar("SELECT pg_temp.add_lot(pg_temp.make_request(@code,@source),@origin,@kind,3)",new NpgsqlParameter("code","REPLACE-"+Guid.NewGuid().ToString("N")[..10]),new NpgsqlParameter("source",f.Source),new NpgsqlParameter("origin",f.Origin),new NpgsqlParameter("kind",f.Kind));
        Assert.Equal(3,await f.ActiveTotal());
        await using var check=Db();Assert.Equal(before.CargoLots.Single().Quantity,(await check.CargoLots.SingleAsync(c=>c.Id==f.Lot)).Quantity);
        Assert.Equal(2,await check.RequestStops.CountAsync(s=>s.RequestId==f.Child));
    }
    [Log21PostgreSqlFact] public Task BackendDelete_UncollectedReleaseAndAuditFailureRollback()=>QuotaReleaseAndRollback(false);
    [Log21PostgreSqlFact] public Task BackendDelete_WarehouseReleaseAndAuditFailureRollback()=>QuotaReleaseAndRollback(true);

    private static async Task InsertAllocation(LogisticsDbContext db,QuotaFixture f,long child)
    {
        await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        var code="ALLOC-"+child;
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO public.cargo_lots(request_id,pickup_stop_id,delivery_stop_id,origin_cargo_lot_id,cargo_code,cargo_name,quantity,unit,weight_kg,supplement_source) SELECT {child},p.request_stop_id,d.request_stop_id,{f.Origin},{code},'Synthetic concurrent allocation',3,'bag',30,{f.Kind} FROM public.request_stops p JOIN public.request_stops d ON p.request_id=d.request_id WHERE p.request_id={child} AND p.stop_type='PICKUP' AND d.stop_type='DELIVERY'");
        await tx.CommitAsync();
    }
    private static async Task DeleteVsAllocation(bool warehouse)
    {
        await using var f=await QuotaSetup(warehouse);var draft=await f.Detail();var replacement=await f.NewChild("ALLOC");
        await using var holder=await f.Setup.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await f.Setup.CargoLots.FromSqlInterpolated($"SELECT * FROM public.cargo_lots WHERE cargo_lot_id={f.Origin} FOR UPDATE").ToListAsync();
        await using var deleting=Db();await deleting.Database.OpenConnectionAsync();
        await using var allocating=Db();await allocating.Database.OpenConnectionAsync();
        var delete=Reviewer(deleting).DeleteDraftAsync(f.Child,new(){RowVersion=draft.Request.RowVersion},f.Actor);
        await WaitForBlocked(((NpgsqlConnection)deleting.Database.GetDbConnection()).ProcessID);
        var allocation=InsertAllocation(allocating,f,replacement);
        await WaitForBlocked(((NpgsqlConnection)allocating.Database.GetDbConnection()).ProcessID);
        await holder.CommitAsync();await delete;await allocation;
        Assert.Equal(3,await f.ActiveTotal());
        Assert.Equal(6,await f.Scalar("SELECT sum(quantity)::bigint FROM public.cargo_lots WHERE origin_cargo_lot_id=@origin AND supplement_source=@kind",new NpgsqlParameter("origin",f.Origin),new NpgsqlParameter("kind",f.Kind)));
    }
    [Log21PostgreSqlFact] public Task RealConnections_DeleteVsAllocationUncollected()=>DeleteVsAllocation(false);
    [Log21PostgreSqlFact] public Task RealConnections_DeleteVsAllocationWarehouse()=>DeleteVsAllocation(true);

    private static async Task DeleteVsDispatch(bool warehouse)
    {
        await using var f=await QuotaSetup(warehouse,1);var draft=await f.Detail();var dispatchRoot=await f.NewChild("DISPATCH");
        await f.Scalar("SELECT pg_temp.add_lot(@child,@origin,@kind,2,CASE WHEN @kind='UNCOLLECTED' THEN now() END)",new NpgsqlParameter("child",dispatchRoot),new NpgsqlParameter("origin",f.Origin),new NpgsqlParameter("kind",f.Kind));
        await f.Setup.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.transport_requests SET status='READY_FOR_DISPATCH',approved_at=now() WHERE request_id={dispatchRoot}");
        await using var holder=await f.Setup.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await f.Setup.CargoLots.FromSqlInterpolated($"SELECT * FROM public.cargo_lots WHERE cargo_lot_id={f.Origin} FOR UPDATE").ToListAsync();
        await using var deleting=Db();await deleting.Database.OpenConnectionAsync();
        await using var dispatching=Db();await dispatching.Database.OpenConnectionAsync();
        var delete=Reviewer(deleting).DeleteDraftAsync(f.Child,new(){RowVersion=draft.Request.RowVersion},f.Actor);
        await WaitForBlocked(((NpgsqlConnection)deleting.Database.GetDbConnection()).ProcessID);
        var code="T-RACE-"+dispatchRoot;
        var dispatch=dispatching.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO public.trips(trip_code,request_id,planned_start_at,planned_end_at) VALUES({code},{dispatchRoot},now()+interval '1 day',now()+interval '1 day 1 hour')");
        await WaitForBlocked(((NpgsqlConnection)dispatching.Database.GetDbConnection()).ProcessID);
        await holder.CommitAsync();await delete;Assert.Equal(1,await dispatch);Assert.Equal(2,await f.ActiveTotal());
    }
    [Log21PostgreSqlFact] public Task RealConnections_DeleteVsDispatchUncollected()=>DeleteVsDispatch(false);
    [Log21PostgreSqlFact] public Task RealConnections_DeleteVsDispatchWarehouse()=>DeleteVsDispatch(true);

    [Log21PostgreSqlFact]
    public async Task DeleteDependencyConflictDoesNotCascadeOrReleaseHistory()
    {
        await using var f=await QuotaSetup(false);
        await f.Setup.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.transport_requests SET status='DRAFT' WHERE request_id={f.Source}");
        await using var db=Db();var root=await db.TransportRequests.AsNoTracking().SingleAsync(r=>r.Id==f.Source);
        await Assert.ThrowsAsync<ConflictException>(()=>Reviewer(db).DeleteDraftAsync(root.Id,new(){RowVersion=root.RowVersion},f.Actor));
        Assert.Equal(3,await f.ActiveTotal());Assert.True(await db.Trips.AnyAsync(t=>t.RequestId==f.Source));
        Assert.Null((await db.TransportRequests.AsNoTracking().SingleAsync(r=>r.Id==f.Source)).DeletedAt);
    }
}
