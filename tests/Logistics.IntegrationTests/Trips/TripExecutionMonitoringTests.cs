using System.Net;
using System.Net.Http.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Trips;
using Logistics.Contracts.Realtime;
using Logistics.Infrastructure.Realtime;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.SignalR.Client;

namespace Logistics.IntegrationTests.Trips;
public sealed partial class TripExecutionPostgreSqlTests
{
    [Log31Fact]
    public async Task MonitoringGroupsThreeDriversFiltersSourceBeforeLatestAndDoesNotReuseHistoricalGps()
    {
        await using var f=await ReturnSourceFixture.CreateAsync(futurePlans:true);
        var flag=new SimulationSwitch();var monitor=new SimulationMonitoringService(f.Db,flag,SimService(f,flag),f.Clock);
        var fixtures=new List<ReturnSourceFixture>{f};
        for(var i=0;i<2;i++){
            var seed=await TripExecutionSeed.CreateAsync(f.Connection);
            var vehicle=await f.Db.Drivers.Where(d=>d.Id==f.Driver).Select(d=>d.VehicleTypeId).SingleAsync();
            var driver=await f.Id($"INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at) VALUES ({seed.DriverAccount},{vehicle},'{seed.Code}-monitor','Monitor fixture {i}','090123450{i}','{seed.Code}-license','2031-01-01') RETURNING driver_id");
            await f.Sql($"INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) SELECT work_schedule_id,{driver},entry_type,shift_type,start_at,end_at FROM work_schedule_entries WHERE driver_id={f.Driver}");
            fixtures.Add(new(){Connection=f.Connection,Db=f.Db,Clock=f.Clock,Routes=f.Routes,Day=f.Day,Admin=f.Admin,DriverAccount=seed.DriverAccount,Driver=driver,Schedule=f.Schedule});
        }
        var trips=new List<long>();
        f.Clock.Now=DateTimeOffset.UtcNow.AddHours(-1);
        foreach(var owner in fixtures)trips.Add(await owner.AssignAsync(f.Day.AddHours(2)));
        // Extra future assignment must not create an extra row or replace actual work.
        var next=await f.AssignAsync(f.Day.AddHours(4));
        foreach(var owner in fixtures){f.Clock.Now=DateTimeOffset.UtcNow.AddMinutes(-10);await owner.CommandAsync(trips[fixtures.IndexOf(owner)],"start");}
        var gps=new RealtimeTripService(f.Db,f.Clock,flag,TestDepot);
        for(var i=0;i<2;i++){
            var owner=fixtures[i];var journey=await SimService(owner,flag).ReadGpsJourneyAsync(owner.DriverAccount,trips[i],default);
            var sample=new DriverLocationRequest(trips[i],10+i*.01m,106+i*.01m,10,true,f.Clock.Now,Guid.NewGuid(),journey.Basis);
            await gps.RecordLocationAsync(owner.DriverAccount,sample,default);
        }
        f.Clock.Now+=TimeSpan.FromSeconds(31);
        await gps.RecordLocationAsync(f.DriverAccount,new(trips[0],11,107,10,false,f.Clock.Now,Guid.NewGuid()),default);
        var snapshot=await monitor.SnapshotAsync(f.Admin,default);
        Assert.Equal(3,snapshot.Drivers.Count);Assert.Equal(3,snapshot.Drivers.Select(d=>d.DriverId).Distinct().Count());
        var first=snapshot.Drivers.Single(d=>d.DriverId==f.Driver);
        Assert.Equal(trips[0],first.TripId);Assert.Equal(10,first.Position!.Latitude);Assert.Equal(2,first.AssignedTripIds.Count);
        Assert.Null(snapshot.Drivers.Single(d=>d.DriverId==fixtures[2].Driver).Position);
        var detail=await monitor.DetailAsync(f.Admin,f.Driver,default);Assert.Equal(trips[0],detail.Progress!.TripId);Assert.NotNull(detail.Segment);
        var other=await monitor.DetailAsync(f.Admin,fixtures[1].Driver,default);Assert.Equal(trips[1],other.Driver.TripId);
        // Real concurrent HTTP writes and SignalR/outbox dispatch, with synthetic JWTs
        // and routing. This is in-process transport, not three deployed browsers.
        using(var api=new TripExecutionApiFactory(planningRoutes:true))
        using(var enabled=api.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>s.Configure<GpsSimulationOptions>(o=>o.Enabled=true))))
        {
            using var adminHttp=enabled.CreateClient();
            await using var hub=new Microsoft.AspNetCore.SignalR.Client.HubConnectionBuilder().WithUrl("http://localhost/hubs/logistics",o=>{
                o.Transports=Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling;
                o.HttpMessageHandlerFactory=_=>enabled.Server.CreateHandler();o.AccessTokenProvider=async()=>await api.TokenAsync(f.Admin);
            }).Build();
            var received=new System.Collections.Concurrent.ConcurrentDictionary<long,DriverLocationUpdated>();
            hub.On<DriverLocationUpdated>(nameof(DriverLocationUpdated),e=>{if(e.IsSimulated)received[e.LocationId]=e;});
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));await hub.StartAsync(timeout.Token);
            foreach(var trip in trips)await hub.InvokeAsync<TripRealtimeSnapshot>("JoinTrip",trip,timeout.Token);
            var writes=await Task.WhenAll(fixtures.Select(async(owner,i)=>{
                using var client=enabled.CreateClient();client.DefaultRequestHeaders.Authorization=new("Bearer",await api.TokenAsync(owner.DriverAccount));
                var journey=(await client.GetFromJsonAsync<Logistics.Contracts.Trips.GpsJourney>($"/api/trip-execution/{trips[i]}/gps-journey"))!;
                using var response=await client.PostAsJsonAsync("/api/realtime/location",new DriverLocationRequest(trips[i],10.8m+i*.01m,106.7m,10,true,DateTimeOffset.UtcNow,Guid.NewGuid(),journey.Basis));
                Assert.Equal(HttpStatusCode.OK,response.StatusCode);return (await response.Content.ReadFromJsonAsync<DriverLocationUpdated>())!;
            }));
            var worker=new Logistics.Api.Realtime.GpsRealtimeOutboxWorker(enabled.Services.GetRequiredService<IServiceScopeFactory>(),TimeProvider.System,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<Logistics.Api.Realtime.GpsRealtimeOutboxWorker>.Instance);
            while(await worker.ProcessOneAsync(timeout.Token)){}
            for(var i=0;i<100&&!writes.All(w=>received.ContainsKey(w.LocationId));i++)await Task.Delay(25,timeout.Token);
            Assert.All(writes,w=>{Assert.True(received.ContainsKey(w.LocationId));Assert.Equal(w.DriverId,received[w.LocationId].DriverId);Assert.NotNull(received[w.LocationId].ReceivedAt);});
            var current=await monitor.SnapshotAsync(f.Admin,default);Assert.Equal(3,current.Drivers.Count(d=>d.Position!=null));
            output.WriteLine("Three concurrent Driver HTTP GPS writes -> PostgreSQL/outbox -> Admin SignalR subscriptions, real in-process ASP.NET transports; no browser/device simulation claim.");
        }
        flag.CurrentValue=new(){Enabled=false};Assert.False((await monitor.CapabilityAsync(f.Admin,default)).Enabled);
        await Assert.ThrowsAsync<ForbiddenException>(()=>monitor.SnapshotAsync(f.Admin,default));
        await Assert.ThrowsAsync<ForbiddenException>(()=>monitor.DetailAsync(f.Admin,f.Driver,default));
        await Assert.ThrowsAsync<ForbiddenException>(()=>monitor.EvidenceAsync(f.Admin,f.Driver,trips[0],1,default));
        flag.CurrentValue=new(){Enabled=true};
        await f.CompleteAsync(trips[0],started:true);
        var switched=(await monitor.SnapshotAsync(f.Admin,default)).Drivers.Single(d=>d.DriverId==f.Driver);
        Assert.Equal(next,switched.TripId);Assert.Null(switched.Position);Assert.Equal("Assigned",switched.Context);
        await Assert.ThrowsAsync<NotFoundException>(()=>monitor.EvidenceAsync(f.Admin,f.Driver,trips[0],1,default));
        output.WriteLine("Three Drivers, grouped assignments, distinct Simulated positions despite newer Real, no fake marker for missing GPS, no historical A location on future successor.");
    }

    [Log31Fact]
    public async Task MonitoringApiIsAdminOnlyFlagGatedAndIncludesSavedDepotReturn()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);
        await f.CompleteAsync(trip);await f.CommandAsync(trip,"depot-return-start");
        using var api=new TripExecutionApiFactory(planningRoutes:true);
        using var enabled=api.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>s.Configure<GpsSimulationOptions>(o=>o.Enabled=true)));
        using var http=enabled.CreateClient();
        var paths=new[]{"/api/simulation-monitoring","/api/simulation-monitoring/capability",$"/api/simulation-monitoring/drivers/{f.Driver}",$"/api/simulation-monitoring/drivers/{f.Driver}/trips/{trip}/evidence/1"};
        foreach(var path in paths)Assert.Equal(HttpStatusCode.Unauthorized,(await http.GetAsync(path)).StatusCode);
        http.DefaultRequestHeaders.Authorization=new("Bearer",await api.TokenAsync(f.DriverAccount));
        foreach(var path in paths)Assert.Equal(HttpStatusCode.Forbidden,(await http.GetAsync(path)).StatusCode);
        http.DefaultRequestHeaders.Authorization=new("Bearer",await api.TokenAsync(f.Admin));
        Assert.True((await http.GetFromJsonAsync<SimulationCapability>(paths[1]))!.Enabled);
        var snapshot=(await http.GetFromJsonAsync<SimulationSnapshot>(paths[0]))!;
        Assert.Equal("DepotReturn",Assert.Single(snapshot.Drivers).Context);
        var detail=(await http.GetFromJsonAsync<SimulationDetail>(paths[2]))!;Assert.Equal(trip,detail.Progress!.TripId);Assert.NotNull(detail.Progress.DepotReturn!.StartedAt);Assert.Null(detail.Progress.DepotReturn.ReturnedAt);
        using var disabledHttp=api.CreateClient();disabledHttp.DefaultRequestHeaders.Authorization=http.DefaultRequestHeaders.Authorization;
        Assert.False((await disabledHttp.GetFromJsonAsync<SimulationCapability>(paths[1]))!.Enabled);
        foreach(var path in paths.Where(p=>!p.EndsWith("capability")))Assert.Equal(HttpStatusCode.Forbidden,(await disabledHttp.GetAsync(path)).StatusCode);
        await f.CommandAsync(trip,"depot-return-confirm");Assert.Empty((await http.GetFromJsonAsync<SimulationSnapshot>(paths[0]))!.Drivers);
        await f.Sql($"UPDATE accounts SET status='LOCKED' WHERE account_id={f.Admin}");
        Assert.False((await http.GetAsync(paths[0])).IsSuccessStatusCode);
    }
}
