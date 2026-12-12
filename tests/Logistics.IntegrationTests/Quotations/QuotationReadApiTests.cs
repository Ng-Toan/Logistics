using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;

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
