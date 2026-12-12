using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Authentication.Abstractions;
using Logistics.Application.Quotations;
using Logistics.Application.Staff;
using Logistics.Contracts.Contracts;
using Logistics.Contracts.Quotations;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Logistics.IntegrationTests.Quotations;

// HTTP validation/auth only: neither the command runner nor the review service writes a database.
public sealed class QuotationReturnReviewApiTests
{
    private sealed class Commands : IQuotationCommandRunner
    {
        public int Calls;
        public Task<T> RunAsync<T>(long actor,string method,string path,string? key,object input,Func<long,Task<T>> execute,CancellationToken ct)
        {Calls++;return execute(1);}
    }
    private sealed class Review : IInternalReviewService
    {
        public int Calls;public string? Reason;
        public Task<QuotationDetailResponse> ReviewQuotationAsync(long id,long version,InternalReviewAction action,string? reason,CancellationToken ct)
        {Calls++;Reason=reason;throw new ConflictException("Fixture conflict; no database write.");}
        public Task<ContractDetail> ReviewContractAsync(long id,long version,InternalReviewAction action,string? reason,CancellationToken ct)
            =>throw new NotSupportedException();
    }
    [Theory][InlineData(null,false)][InlineData("",false)][InlineData(" \t\n",false)]
    [InlineData("123456",false)][InlineData("١٢٣٤٥٦",false)][InlineData("--- !!!",false)][InlineData("😀😀",false)]
    [InlineData("  Sai đơn giá 10%  ",true)][InlineData("Thiếu\nphí bốc xếp",true)][InlineData("Á",true)]
    public async Task DirectRequestsRequireLettersBeforeExecutingACommand(string? reason,bool valid)
        =>await Check(reason,valid);
    [Theory][InlineData(4000,true)][InlineData(4001,false)]
    public async Task ExistingLengthLimitIsPreserved(int length,bool valid)=>await Check(new string('Á',length),valid);
    private static async Task Check(string? reason,bool valid)
    {
        using var root=new GeoApiTests.GeoFactory();var commands=new Commands();var review=new Review();
        using var factory=root.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>
        {
            s.RemoveAll<IQuotationCommandRunner>();s.AddSingleton<IQuotationCommandRunner>(commands);
            s.RemoveAll<IInternalReviewService>();s.AddSingleton<IInternalReviewService>(review);
        }));
        using var client=factory.CreateClient();client.DefaultRequestHeaders.Authorization=new("Bearer",
            factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(root.Admin).Token);
        client.DefaultRequestHeaders.Add("Idempotency-Key",Guid.NewGuid().ToString("N"));
        using var response=await client.PostAsJsonAsync("/api/quotations/1/internal-review/return",new{rowVersion=8,reason});
        Assert.Equal(valid?HttpStatusCode.Conflict:HttpStatusCode.BadRequest,response.StatusCode);
        Assert.Equal(valid?1:0,commands.Calls);Assert.Equal(valid?1:0,review.Calls);
        if(valid)Assert.Equal(reason!.Trim(),review.Reason);
        else
        {
            using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True(json.RootElement.GetProperty("errors").TryGetProperty("Reason",out _));
        }
    }
    [Fact]public async Task RouteStillRequiresAdmin()
    {
        using var root=new GeoApiTests.GeoFactory();using var client=root.CreateClient();
        const string path="/api/quotations/1/internal-review/return";
        using var anonymous=await client.PostAsJsonAsync(path,new{rowVersion=8,reason="Kiểm tra giá"});
        Assert.Equal(HttpStatusCode.Unauthorized,anonymous.StatusCode);
        client.DefaultRequestHeaders.Authorization=new("Bearer",root.Token(root.Driver));
        using var driver=await client.PostAsJsonAsync(path,new{rowVersion=8,reason="Kiểm tra giá"});
        Assert.Equal(HttpStatusCode.Forbidden,driver.StatusCode);
    }
}
