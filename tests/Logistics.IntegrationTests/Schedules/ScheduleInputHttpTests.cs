using System.Net;
using System.Net.Http.Json;
using Logistics.Application.Abstractions.Schedules;
using Logistics.Application.Authentication.Abstractions;
using Logistics.Contracts.Schedules;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Logistics.IntegrationTests.Schedules;

// HTTP contract validation only; no database writes or schedule publication.
public sealed class ScheduleInputHttpTests
{
    private static readonly DateOnly Monday=new(2099,1,5);
    private static WorkScheduleEntryInput Entry()=>new(1,"SHIFT","MORNING",DateTimeOffset.MinValue,DateTimeOffset.MaxValue,null);
    private sealed class Writer : IWorkScheduleWriteService
    {
        public int Writes;
        private Task<WorkScheduleWeekResponse> Saved(){Writes++;return Task.FromResult(new WorkScheduleWeekResponse(Monday,Monday.AddDays(6),new(1,"SCH1","DRAFT",null,1),[]));}
        public Task<WorkScheduleWeekResponse> CreateAsync(CreateWorkScheduleRequest r,long actor,CancellationToken ct=default)=>Saved();
        public Task<WorkScheduleWeekResponse> AddEntryAsync(long id,AddWorkScheduleEntryRequest r,long actor,CancellationToken ct=default)=>Saved();
        public Task<WorkScheduleWeekResponse> UpdateEntryAsync(long id,long entry,UpdateWorkScheduleEntryRequest r,long actor,CancellationToken ct=default)=>Saved();
        public Task<WorkScheduleWeekResponse> DeleteEntryAsync(long id,long entry,DeleteWorkScheduleEntryRequest r,long actor,CancellationToken ct=default)=>Saved();
        public Task<WorkScheduleWeekResponse> PublishAsync(long id,PublishWorkScheduleRequest r,long actor,CancellationToken ct=default)=>Saved();
        public Task<CreateScheduleDayOffResponse> CreateDayOffAsync(CreateScheduleDayOffRequest r,long actor,CancellationToken ct=default)
        {Writes++;return Task.FromResult(new CreateScheduleDayOffResponse(1,[Monday]));}
    }
    [Theory][InlineData("123123",false)][InlineData("---",false)][InlineData("Điều chỉnh ca 2",true)][InlineData(null,true)]
    public async Task All_schedule_mutations_validate_supplied_reason_before_service(string? reason,bool valid)
    {
        using var root=new GeoApiTests.GeoFactory();var writer=new Writer();
        using var factory=root.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>{s.RemoveAll<IWorkScheduleWriteService>();s.AddSingleton<IWorkScheduleWriteService>(writer);}));
        using var client=factory.CreateClient();client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(root.Admin).Token);
        using var add=await client.PostAsJsonAsync("/api/work-schedules/1/entries",new AddWorkScheduleEntryRequest(Entry(),reason));
        using var update=await client.PutAsJsonAsync("/api/work-schedules/1/entries/1",new UpdateWorkScheduleEntryRequest(1,Entry(),reason));
        using var request=new HttpRequestMessage(HttpMethod.Delete,"/api/work-schedules/1/entries/1"){Content=JsonContent.Create(new DeleteWorkScheduleEntryRequest(1,reason))};
        using var delete=await client.SendAsync(request);
        using var holiday=await client.PostAsJsonAsync("/api/work-schedules/day-offs",new CreateScheduleDayOffRequest(Monday,Monday,1,false,"Nghỉ lễ",reason));
        foreach(var response in new[]{add,update,delete,holiday})
        {
            Assert.Equal(valid?HttpStatusCode.OK:HttpStatusCode.BadRequest,response.StatusCode);
            if(!valid)Assert.Contains("Reason",await response.Content.ReadAsStringAsync());
        }
        Assert.Equal(valid?4:0,writer.Writes);
    }
    [Theory][InlineData("123123")][InlineData("")]
    public async Task Holiday_name_requires_letters_before_service(string name)
    {
        using var root=new GeoApiTests.GeoFactory();var writer=new Writer();
        using var factory=root.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>{s.RemoveAll<IWorkScheduleWriteService>();s.AddSingleton<IWorkScheduleWriteService>(writer);}));
        using var client=factory.CreateClient();client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(root.Admin).Token);
        using var response=await client.PostAsJsonAsync("/api/work-schedules/day-offs",new CreateScheduleDayOffRequest(Monday,Monday,1,false,name));
        Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);Assert.Equal(0,writer.Writes);Assert.Contains("HolidayName",await response.Content.ReadAsStringAsync());
    }
}
