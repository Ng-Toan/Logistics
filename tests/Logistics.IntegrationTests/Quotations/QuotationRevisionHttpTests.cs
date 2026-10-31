using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.IntegrationTests.Quotations;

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
