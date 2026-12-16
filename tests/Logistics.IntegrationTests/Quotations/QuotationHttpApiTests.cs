using Logistics.Application.Authentication.Abstractions;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Quotations;
using Logistics.Application.Staff;
using Logistics.Contracts.Contracts;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net;
using System.Text.Json;

namespace Logistics.IntegrationTests.Quotations;

// GeoFactory replaces Npgsql with InMemory and replaces email/providers with fakes.
// These tests verify HTTP/auth/query behavior, not PostgreSQL constraints/transactions.
public class QuotationReadApiTests
{
    [Theory][InlineData("123")][InlineData("١٢٣")][InlineData("---")][InlineData("")][InlineData(" \t")]
    public async Task Invalid_description_is_rejected_at_its_row_for_create_and_update(string description)
    {
        using var factory=new GeoApiTests.GeoFactory();using var client=factory.CreateClient();
        client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Admin));
        foreach(var create in new[]{true,false})
        {
            var body=new{RequestId=1,RowVersion=0,Items=new[]{new{ClientKey=Guid.NewGuid(),ChargeType="ADJUSTMENT",
                Description=description,Quantity=1,UnitPrice=100,SequenceNumber=1}}};
            using var response=create?await client.PostAsJsonAsync("/api/quotations",body):await client.PutAsJsonAsync("/api/quotations/1",body);
            Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);
            using var json=System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True(json.RootElement.GetProperty("errors").TryGetProperty("Items[0].Description",out _));
        }
    }
    [Theory]
    [InlineData("1,25")]
    [InlineData("1,250")]
    [InlineData("1.250,00")]
    public async Task Comma_input_is_rejected_instead_of_silently_becoming_a_different_number(string quantity)
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Admin));
        using var result = await client.PostAsJsonAsync("/api/quotations", new
        {
            RequestId = 1, Items = new[] { new
            { ClientKey = Guid.NewGuid(), ChargeType = "ADJUSTMENT", Description = "Phí", Quantity = quantity, UnitPrice = "100", SequenceNumber = 1 } }
        });
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
    }
    [Theory] [InlineData("100.01")] [InlineData("1,25")] [InlineData("999999999999999999999")]
    public async Task Direct_api_rejects_fractional_comma_or_overflow_unit_price(string price)
    {
        using var factory=new GeoApiTests.GeoFactory();using var client=factory.CreateClient();
        client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Admin));
        using var response=await client.PostAsJsonAsync("/api/quotations",new { RequestId=1,Items=new[] { new {
          ClientKey=Guid.NewGuid(),ChargeType="ADJUSTMENT",Description="Test",Quantity="0.125",UnitPrice=price,SequenceNumber=1 } } });
        Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);
    }
    [Fact]
    public async Task Create_and_eligible_list_require_admin()
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/quotations", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/quotations/eligible-requests")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Driver));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/quotations", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/quotations/eligible-requests")).StatusCode);
    }
    [Fact]
    public async Task Eligible_list_excludes_wrong_type_state_deleted_or_child_requests()
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Admin));
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            var customer = new Customer { Id = 101, CustomerName = "Eligible fixture", IsActive=true, EmailVerifiedAt=DateTimeOffset.Parse("2030-01-01T00:00:00Z") };
            db.Customers.Add(customer);
            for (var i = 1; i <= 5; i++) db.TransportRequests.Add(new()
            {
                Id = i, RequestCode = "REQ-" + i, Customer = customer, CustomerId = customer.Id,
                Status = i == 2 ? TransportRequestStatus.Draft : TransportRequestStatus.Approved,
                RequestType = i == 3 ? TransportRequestType.Redelivery : TransportRequestType.Normal,
                DeletedAt = i == 4 ? DateTimeOffset.UtcNow : null, ParentRequestId = i == 5 ? 1 : null
            });
            await db.SaveChangesAsync();
        }
        var result = await client.GetFromJsonAsync<QuotationEligibleRequestPage>("/api/quotations/eligible-requests");
        Assert.Equal(1L, result!.TotalCount); Assert.Equal(1L, Assert.Single(result.Items).Id);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/quotations/eligible-requests?page=0")).StatusCode);
    }

    [Theory]
    [InlineData(ContractStatus.Active,false,false,false)]
    [InlineData(ContractStatus.PendingConfirmation,true,false,false)]
    [InlineData(ContractStatus.Superseded,true,false,false)]
    [InlineData(ContractStatus.ExpiredUnpaidDeposit,true,false,false)]
    [InlineData(ContractStatus.PendingConfirmation,false,true,false)]
    [InlineData(ContractStatus.Superseded,false,true,false)]
    [InlineData(ContractStatus.Draft,false,false,true)]
    [InlineData(ContractStatus.PendingConfirmation,false,false,true)]
    [InlineData(ContractStatus.Superseded,false,false,true)]
    [InlineData(ContractStatus.Rejected,false,false,true)]
    public async Task Eligible_list_checks_all_contract_history_and_preserves_unsigned_requests(
        ContractStatus status,bool accepted,bool signingRecord,bool eligible)
    {
        using var factory=new GeoApiTests.GeoFactory();using var client=factory.CreateClient();
        client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Admin));
        using var scope=factory.Services.CreateScope();var db=scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        SeedEligibleRequests(db,2);
        db.Contracts.Add(new Contract{Id=601,RequestId=1,QuotationId=501,VersionNumber=1,Status=status,
            AcceptedAt=accepted?DateTimeOffset.UtcNow:null,CustomerSnapshot=JsonDocument.Parse("{}")});
        // A newer unsigned draft must not hide an older active/signed version from the exclusion.
        db.Contracts.Add(new Contract{Id=602,RequestId=1,QuotationId=502,VersionNumber=2,Status=ContractStatus.Draft,CustomerSnapshot=JsonDocument.Parse("{}")});
        if(signingRecord)db.ContractSigningRecordRecords.Add(new ContractSigningRecord{Id=701,ContractId=601,
            EvidenceSetId=801,RecordedBy=factory.Admin.Id,RecordedAt=DateTimeOffset.UtcNow,CompletedSigningAt=DateTimeOffset.UtcNow});
        await db.SaveChangesAsync();
        var result=await client.GetFromJsonAsync<QuotationEligibleRequestPage>("/api/quotations/eligible-requests");
        Assert.Equal(eligible?2:1,result!.TotalCount);
        Assert.Equal(eligible,result.Items.Any(r=>r.Id==1));Assert.Contains(result.Items,r=>r.Id==2);
        var searched=await client.GetFromJsonAsync<QuotationEligibleRequestPage>("/api/quotations/eligible-requests?search=ELIGIBLE-1");
        Assert.Equal(eligible?1:0,searched!.TotalCount);Assert.Equal(eligible?1:0,searched.Items.Count);
        var stored=await db.Contracts.AsNoTracking().SingleAsync(c=>c.Id==601);
        Assert.Equal(status,stored.Status);Assert.Equal(accepted,stored.AcceptedAt.HasValue);
        Assert.Equal(signingRecord?1:0,await db.ContractSigningRecordRecords.CountAsync());
    }

    [Fact]
    public async Task Eligible_contract_filter_applies_before_count_paging_and_customer_search()
    {
        using var factory=new GeoApiTests.GeoFactory();using var client=factory.CreateClient();
        client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Token(factory.Admin));
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();SeedEligibleRequests(db,60);
            for(var id=31;id<=60;id++)db.Contracts.Add(new Contract{Id=600+id,RequestId=id,QuotationId=500+id,
                Status=ContractStatus.Active,CustomerSnapshot=JsonDocument.Parse("{}")});
            await db.SaveChangesAsync();
        }
        var first=await client.GetFromJsonAsync<QuotationEligibleRequestPage>("/api/quotations/eligible-requests");
        var second=await client.GetFromJsonAsync<QuotationEligibleRequestPage>("/api/quotations/eligible-requests?page=2");
        Assert.Equal(30,first!.TotalCount);Assert.Equal(30,second!.TotalCount);
        Assert.Equal(25,first.Items.Count);Assert.Equal(5,second.Items.Count);
        var ids=first.Items.Concat(second.Items).Select(r=>r.Id).ToArray();
        Assert.Equal(Enumerable.Range(1,30).Reverse().Select(id=>(long)id),ids);Assert.Equal(30,ids.Distinct().Count());
        var customer=await client.GetFromJsonAsync<QuotationEligibleRequestPage>("/api/quotations/eligible-requests?search=Eligibility%20fixture");
        Assert.Equal(30,customer!.TotalCount);Assert.All(customer.Items,r=>Assert.InRange(r.Id,1,30));
        var third=await client.GetFromJsonAsync<QuotationEligibleRequestPage>("/api/quotations/eligible-requests?page=3");
        Assert.Equal(30,third!.TotalCount);Assert.Empty(third.Items);
        var blocked=await client.GetFromJsonAsync<QuotationEligibleRequestPage>("/api/quotations/eligible-requests?search=ELIGIBLE-60");
        Assert.Equal(0,blocked!.TotalCount);Assert.Empty(blocked.Items);
    }

    private static void SeedEligibleRequests(LogisticsDbContext db,int count)
    {
        var customer=new Customer{Id=901,CustomerName="Eligibility fixture",IsActive=true,EmailVerifiedAt=DateTimeOffset.UtcNow};
        db.Customers.Add(customer);
        for(var id=1;id<=count;id++)db.TransportRequests.Add(new TransportRequest{Id=id,RequestCode=$"ELIGIBLE-{id}",
            CustomerId=customer.Id,Customer=customer,Status=TransportRequestStatus.Approved,RequestType=TransportRequestType.Normal});
    }
    [Fact]
    public async Task Create_rejects_excess_unit_price_precision_before_opening_transaction()
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Admin));
        using var result = await client.PostAsJsonAsync("/api/quotations", new
        {
            RequestId = 1, ValidUntil = "2030-01-01T00:00:00Z", Items = new[] { new
            { ClientKey = Guid.NewGuid(), ChargeType = "ADJUSTMENT", Description = "Phí", Quantity = "0.125", UnitPrice = "100.001", SequenceNumber = 1 } }
        });
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
    }
    [Fact]
    public async Task Update_requires_admin_before_any_database_write()
    {
        using var factory = new GeoApiTests.GeoFactory();
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PutAsJsonAsync("/api/quotations/1", new { })).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Driver));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync("/api/quotations/1", new { })).StatusCode);
    }

    [Theory]
    [InlineData("0", "10", "Items[0].Quantity")]
    [InlineData("1", "-1", "Items[0].UnitPrice")]
    public async Task Invalid_amounts_are_rejected_at_the_exact_row_before_opening_transaction(string quantity, string price, string field)
    {
        using var factory = new GeoApiTests.GeoFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Admin));
        using var response = await client.PutAsJsonAsync("/api/quotations/1", new
        {
            RequestId = 1, RowVersion = 0, ValidUntil = "2030-01-01T00:00:00Z",
            Items = new[] { new { ClientKey = Guid.NewGuid(), ChargeType = "WEIGHT", Description = "Phí",
                Quantity = quantity, UnitPrice = price, SequenceNumber = 1 } }
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(body.RootElement.GetProperty("errors").TryGetProperty(field, out _));
    }

    [Fact]
    public async Task Update_requires_row_version()
    {
        using var factory = new GeoApiTests.GeoFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Admin));
        using var response = await client.PutAsJsonAsync("/api/quotations/1", new
            { RequestId = 1, ValidUntil = "2030-01-01T00:00:00Z", Items = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
    [Theory]
    [InlineData("/api/quotations")]
    [InlineData("/api/quotations/1")]
    public async Task Both_read_endpoints_require_an_admin(string path)
    {
        using var factory = new GeoApiTests.GeoFactory();
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Driver));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Detail_supports_manual_and_referenced_pricing_rules(bool withPricing)
    {
        using var factory = new GeoApiTests.GeoFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(factory.Admin));
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            var customer = new Customer { Id = 101, CustomerName = "Quotation customer", Email = "quote@example.invalid", Phone = "0901234567" };
            var request = new TransportRequest { Id = 102, Customer = customer, CustomerId = customer.Id, RequestCode = "REQ-fixture", Status = TransportRequestStatus.Approved };
            var quote = new Quotation { Id = 103, Request = request, RequestId = request.Id,
                QuotationNumber = "Q-fixture", VersionNumber = 1, ValidUntil = DateTimeOffset.MaxValue };
            if (withPricing)
            {
                quote.PricingRule = new PricingRule { Id = 104, RuleCode = "RULE-fixture" };
                quote.PricingRuleId = 104;
            }
            db.Quotations.Add(quote);
            await db.SaveChangesAsync();
        }
        var detail = await client.GetFromJsonAsync<QuotationDetailResponse>("/api/quotations/103");
        Assert.NotNull(detail);
        Assert.Equal(withPricing ? 104L : (long?)null, detail.PricingRuleId);
        Assert.Equal(withPricing ? "RULE-fixture" : null, detail.PricingRuleCode);
        Assert.Equal("0901234567", detail.CustomerPhone);
        var page = await client.GetFromJsonAsync<QuotationPageResponse>("/api/quotations?search=Quotation%20customer");
        Assert.Single(page!.Items);
        Assert.Equal(1L, page.TotalCount);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/quotations/99999")).StatusCode);
    }

    [Theory]
    [InlineData("page=0")]
    [InlineData("pageSize=101")]
    [InlineData("status=InvalidStatus")]
    [InlineData("requestId=0")]
    public async Task Invalid_query_is_a_bad_request(string query)
    {
        using var factory = new GeoApiTests.GeoFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Admin));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/quotations?" + query)).StatusCode);
    }
}

public sealed class QuotationDispatchHttpTests
{
    // Only replaces command transaction boundary for missing-config HTTP test. No fake
    // successful persistence result; it invokes real publisher validation and returns503.
    private sealed class NoDatabaseCommands : IQuotationCommandRunner
    {
        public Task<T> RunAsync<T>(long actor, string method, string path, string? key, object input, Func<long, Task<T>> execute, CancellationToken ct)
            => execute(1);
    }
    [Theory]
    [InlineData("send")]
    [InlineData("resend")]
    public async Task Dispatch_requires_admin_and_valid_version_before_any_write(string action)
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = factory.CreateClient();
        var path = "/api/quotations/1/" + action;
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(path, new { RowVersion = 1 })).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Driver));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path, new { RowVersion = 1 })).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Admin));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path, new { RowVersion = 1 })).StatusCode); // missing key, before transaction
    }
    [Fact]
    public async Task Missing_explicit_delivery_setup_is_503_not_success_or_fake_queue()
    {
        using var root = new GeoApiTests.GeoFactory();
        using var factory = root.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        { services.RemoveAll<IQuotationCommandRunner>(); services.AddScoped<IQuotationCommandRunner, NoDatabaseCommands>(); }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Services.GetRequiredService<Logistics.Application.Authentication.Abstractions.IJwtTokenService>()
            .CreateAccessToken(root.Admin, false).Token);
        client.DefaultRequestHeaders.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        using var response = await client.PostAsJsonAsync("/api/quotations/1/send", new { RowVersion = 1 });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("QuotationDelivery", await response.Content.ReadAsStringAsync());
    }
}

// HTTP + InMemory boundaries only; SQL transaction evidence is in opt-in PG tests.
public sealed class QuotationRevisionHttpTests
{
    [Theory]
    [InlineData("signed")]
    [InlineData("other-active")]
    [InlineData("wrong-quotation")]
    public async Task Pending_price_revision_is_blocked_for_signing_or_conflicting_contract_context(string scenario)
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Admin));
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        db.Quotations.Add(new() {Id=10, RequestId=20, Status=QuotationStatus.Accepted, RowVersion=4});
        db.Contracts.Add(new() {Id=30, RequestId=20, QuotationId=scenario=="wrong-quotation"?11:10,
            Status=ContractStatus.PendingConfirmation, CustomerSnapshot=JsonDocument.Parse("{}")});
        db.CurrentContractRecords.Add(new() {RequestId=20,ContractId=30});
        if(scenario=="signed") db.ContractSigningRecordRecords.Add(new() {Id=40,ContractId=30});
        if(scenario=="other-active") db.Contracts.Add(new() {Id=31, RequestId=20, QuotationId=10,
            Status=ContractStatus.Active, CustomerSnapshot=JsonDocument.Parse("{}")});
        await db.SaveChangesAsync();
        var result=await client.GetFromJsonAsync<QuotationRevisionContext>("/api/quotations/10/revision-context");
        Assert.False(result!.CanRevise);Assert.Null(result.PendingContractId);
        Assert.Equal(ContractStatus.PendingConfirmation,(await db.Contracts.AsNoTracking().SingleAsync(c=>c.Id==30)).Status);
    }
    [Fact] public async Task Revision_requires_admin_version_and_command_key_before_writes()
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/quotations/1/revision-context")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Driver));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/quotations/1/revisions", new { })).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Admin));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/quotations/1/revisions", new { RequestId = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/quotations/1/revisions", new { RequestId = 1, SourceRowVersion = 0 })).StatusCode);
    }
    [Fact] public async Task Accepted_context_requires_current_unsigned_pending_contract_and_get_is_read_only()
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(factory.Admin));
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        db.Quotations.Add(new() { Id = 10, RequestId = 20, Status = QuotationStatus.Accepted, RowVersion = 4 });
        await db.SaveChangesAsync();
        Assert.False((await client.GetFromJsonAsync<QuotationRevisionContext>("/api/quotations/10/revision-context"))!.CanRevise);
        var contract = new Contract { Id = 30, RequestId = 20, QuotationId = 10, Status = ContractStatus.PendingConfirmation,
            RowVersion = 8, CustomerSnapshot = JsonDocument.Parse("{}") };
        db.Contracts.Add(contract); db.CurrentContractRecords.Add(new() { RequestId = 20, ContractId = 30 }); await db.SaveChangesAsync();
        var context = await client.GetFromJsonAsync<QuotationRevisionContext>("/api/quotations/10/revision-context");
        Assert.True(context!.CanRevise); Assert.Equal(30, context.PendingContractId); Assert.Equal(8, context.ContractRowVersion);
        Assert.Equal(ContractStatus.PendingConfirmation, (await db.Contracts.AsNoTracking().SingleAsync()).Status);
        contract.Status = ContractStatus.Active; contract.AcceptedAt = DateTimeOffset.UtcNow; await db.SaveChangesAsync();
        Assert.False((await client.GetFromJsonAsync<QuotationRevisionContext>("/api/quotations/10/revision-context"))!.CanRevise);
    }
}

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
