using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Quotations;
using Microsoft.EntityFrameworkCore;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.IntegrationTests.Quotations;

// Real read adapter with InMemory; intentionally does not exercise SQL locks/transactions.
public sealed class QuotationPublicReadServiceTests
{
    private static readonly DateTimeOffset Now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => Now; }
    private sealed class Fixture : IDisposable
    {
        private readonly GeoApiTests.GeoFactory _factory = new();
        private readonly IServiceScope _scope;
        public LogisticsDbContext Db { get; }
        public Fixture()
        {
            // Reuse existing InMemory model customization for JSON and fake dependencies.
            _scope = _factory.Services.CreateScope();
            Db = _scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        }
        public void Dispose() { _scope.Dispose(); _factory.Dispose(); }
        public HttpClient Client() => _factory.CreateClient();
        public IQuotationPublicReplyService ReplyService => _scope.ServiceProvider.GetRequiredService<IQuotationPublicReplyService>();
    }
    private static async Task<string> Seed(LogisticsDbContext db)
    {
        var pair = QuotationReplyToken.Create();
        var log = new EmailDeliveryLog { Id = 3, EmailType = EmailType.Quotation, RelatedEntityId = 7, RecipientEmail = "server@example.invalid" };
        db.EmailDeliveryLogs.Add(log);
        db.EmailActionTokens.Add(new() { Id = 2, EmailDeliveryLog = log, EmailDeliveryLogId = 3,
            Scope = EmailActionScope.Quotation, RelatedEntityId = 7, TokenHash = pair.Hash,
            RecipientEmail = "server@example.invalid", CreatedAt = Now, ExpiresAt = Now.AddDays(1) });
        db.Quotations.Add(new() { Id = 7, RequestId = 9, QuotationNumber = "QUO-000007", VersionNumber = 1,
            Status = QuotationStatus.Sent, ValidUntil = Now.AddDays(1), SubtotalAmount = 13m, TotalAmount = 13m });
        db.QuotationChargeItems.Add(new() { Id = 1, QuotationId = 7, SequenceNumber = 1,
            Description = "Phí", Quantity = .125m, UnitPrice = 100m, Amount = 13m });
        await db.SaveChangesAsync(); return pair.Token;
    }

    [Fact]
    public async Task Real_read_does_not_consume_token_and_draft_revision_does_not_supersede()
    {
        using var fixture = new Fixture(); var db = fixture.Db; var token = await Seed(db); var service = new QuotationPublicReplyService(db, new Clock());
        var page = await service.ReadAsync(token, default);
        Assert.True(page!.CanReply); Assert.Equal(13m, page.Total);
        db.Quotations.Add(new() { Id = 8, RequestId = 9, VersionNumber = 2, Status = QuotationStatus.Draft });
        await db.SaveChangesAsync();
        Assert.True((await service.ReadAsync(token, default))!.CanReply);
        Assert.Null((await db.EmailActionTokens.SingleAsync()).UsedAt);
        Assert.Empty(await db.QuotationResponses.ToArrayAsync());
        db.ChangeTracker.Clear();
        var newer = await db.Quotations.SingleAsync(q => q.Id == 8); newer.Status = QuotationStatus.Sent;
        await db.SaveChangesAsync();
        Assert.False((await service.ReadAsync(token, default))!.CanReply);
    }

    [Fact]
    public async Task Invalid_scope_log_or_hash_never_exposes_quotation()
    {
        using var fixture = new Fixture(); var db = fixture.Db; var token = await Seed(db); var service = new QuotationPublicReplyService(db, new Clock());
        Assert.Null(await service.ReadAsync("bad", default));
        Assert.Null(await service.ReadAsync(QuotationReplyToken.Create().Token, default));
        var log = await db.EmailDeliveryLogs.SingleAsync(); log.EmailType = EmailType.EmailVerification;
        await db.SaveChangesAsync(); Assert.Null(await service.ReadAsync(token, default));
        log.EmailType = EmailType.Quotation;
        var capability = await db.EmailActionTokens.SingleAsync(); capability.Scope = EmailActionScope.Contract;
        await db.SaveChangesAsync(); Assert.Null(await service.ReadAsync(token, default));
    }

    [Fact]
    public async Task Invalid_decision_or_token_never_opens_transaction_or_writes()
    {
        using var fixture = new Fixture(); var db = fixture.Db; var token = await Seed(db); var service = new QuotationPublicReplyService(db, new Clock());
        Assert.Equal(QuotationPublicReplyResult.Unavailable, await service.ReplyAsync(token,
            new QuotationReplyRequest { Decision = "REJECTED", Comment = " " }, default));
        Assert.Equal(QuotationPublicReplyResult.Unavailable, await service.ReplyAsync("bad",
            new QuotationReplyRequest { Decision = "ACCEPTED" }, default));
        Assert.Empty(await db.QuotationResponses.ToArrayAsync());
        Assert.Equal(QuotationStatus.Sent, (await db.Quotations.SingleAsync()).Status);
    }

    [Fact]
    public async Task Anonymous_http_get_resolves_real_adapter_and_never_consumes_token()
    {
        using var fixture = new Fixture(); var token = await Seed(fixture.Db);
        Assert.IsType<QuotationPublicReplyService>(fixture.ReplyService);
        using var client = fixture.Client();
        using var get = await client.GetAsync("/quotation-response?token=" + token);
        Assert.Equal(System.Net.HttpStatusCode.OK, get.StatusCode);
        Assert.Contains("QUO-000007", await get.Content.ReadAsStringAsync());
        fixture.Db.ChangeTracker.Clear();
        Assert.Null((await fixture.Db.EmailActionTokens.SingleAsync()).UsedAt);
        Assert.Empty(await fixture.Db.QuotationResponses.ToArrayAsync());
        using var invalid = await client.GetAsync("/quotation-response?token=" + QuotationReplyToken.Create().Token);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, invalid.StatusCode);
    }
    [Fact] public async Task Legacy_fractional_sent_amount_is_not_changed_or_newly_acceptable()
    {
        using var f=new Fixture();var token=await Seed(f.Db);
        var quote=await f.Db.Quotations.SingleAsync();quote.SubtotalAmount=quote.TotalAmount=12.50m;
        var line=await f.Db.QuotationChargeItems.SingleAsync();line.UnitPrice=100.01m;line.Amount=12.50m;
        await f.Db.SaveChangesAsync();
        var page=await new QuotationPublicReplyService(f.Db,new Clock()).ReadAsync(token,default);
        Assert.False(page!.CanReply);Assert.Equal(12.50m,page.Total);Assert.Equal(100.01m,page.Lines[0].UnitPrice);
        Assert.Empty(await f.Db.QuotationResponses.ToArrayAsync());
    }

}
