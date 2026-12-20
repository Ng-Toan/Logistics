using Logistics.Api.Controllers;
using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Quotations;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Text.RegularExpressions;

namespace Logistics.IntegrationTests.Quotations;

// HTTP page boundary only: stub persistence, actual antiforgery; no database or email.
public sealed class QuotationPublicPageTests
{
    private const string Token = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private sealed class Replies : IQuotationPublicReplyService
    {
        public int Writes; public string? Comment;
        public bool CanReply = true;
        public QuotationPublicReplyResult Result = QuotationPublicReplyResult.Recorded;
        public Task<QuotationPublicPage?> ReadAsync(string token, CancellationToken ct) => Task.FromResult<QuotationPublicPage?>(
            new("QUO-000001<script>", 1, DateTimeOffset.Parse("2030-01-02T00:00:00Z"), 13m,
                [new("<img src=x onerror=alert(1)>", .125m, 100m, 13m)], CanReply, "Chỉ xem chưa gửi phản hồi.")
                { CustomerName = "Khách kiểm thử <script>", RequestCode = "REQ-TEST-001" });
        public Task<QuotationPublicReplyResult> ReplyAsync(string token, QuotationReplyRequest input, CancellationToken ct)
        { Writes++; Comment = input.Comment; return Task.FromResult(Result); }
    }

    private static async Task<WebApplication> Start(Replies? service)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAntiforgery();
        builder.Services.AddControllers().AddApplicationPart(typeof(QuotationPublicReplyController).Assembly);
        if (service is not null) builder.Services.AddSingleton<IQuotationPublicReplyService>(service);
        var app = builder.Build(); app.MapControllers(); await app.StartAsync(); return app;
    }

    [Fact]
    public async Task Get_is_read_only_encoded_and_private_and_post_requires_csrf()
    {
        var service = new Replies(); await using var app = await Start(service);
        using var client = app.GetTestClient();
        using var get = await client.GetAsync("/quotation-response?token=" + Token + "&decision=ACCEPTED");
        var html = await get.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, get.StatusCode); Assert.Equal(0, service.Writes);
        Assert.Contains("&lt;script&gt;", html); Assert.DoesNotContain("<img src=x", html);
        Assert.Contains("Tổng tiền khách thanh toán (VND)", html);
        Assert.Contains("BẢNG BÁO GIÁ", html);
        Assert.Contains(System.Net.WebUtility.HtmlEncode("CÔNG TY LOGISTICS"), html);
        Assert.Contains(System.Net.WebUtility.HtmlEncode("451 Lê Văn Việt"), html);
        Assert.Contains("Kính gửi:", html);
        Assert.DoesNotContain("REQ-TEST-001", html);
        Assert.Contains("TỔNG CỘNG (VND)", html);
        Assert.Contains("alt=\"Logo công ty\"", html);
        Assert.Contains("data:image/png;base64,", html);
        Assert.Contains("img-src data:", get.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Contains("name=\"Decision\" value=\"REJECTED\"", html);
        Assert.True(get.Headers.CacheControl!.NoStore);
        Assert.Equal("no-referrer", get.Headers.GetValues("Referrer-Policy").Single());
        using var forged = await client.PostAsync("/quotation-response", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["token"] = Token, ["Decision"] = "ACCEPTED" }));
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode); Assert.Equal(0, service.Writes);
    }

    [Theory]
    [InlineData("ACCEPTED", "", 200, 1)]
    [InlineData("ACCEPTED", " \t\n", 200, 1)]
    [InlineData("ACCEPTED", "Cần sửa giá", 400, 0)]
    [InlineData("REJECTED", "   ", 400, 0)]
    [InlineData("REVISION_REQUESTED", "Cần sửa", 200, 1)]
    [InlineData("REJECTED", "Không đồng ý", 200, 1)]
    [InlineData("ACCEPTED", "123456", 400, 0)]
    [InlineData("REJECTED", "123456", 400, 0)]
    [InlineData("REVISION_REQUESTED", "123456", 400, 0)]
    [InlineData("REJECTED", "١٢٣٤٥٦", 400, 0)]
    [InlineData("REJECTED", "--- !!!", 400, 0)]
    [InlineData("REVISION_REQUESTED", "😀😀", 400, 0)]
    [InlineData("REJECTED", "Sai giá 10%", 200, 1)]
    [InlineData("REVISION_REQUESTED", "Cần sửa\nphí bốc xếp", 200, 1)]
    [InlineData("INVALID", "abc", 400, 0)]
    public async Task Post_validates_decision_reason_with_real_csrf(string decision, string comment, int status, int writes)
    {
        var service = new Replies(); await using var app = await Start(service); using var client = app.GetTestClient();
        using var get = await client.GetAsync("/quotation-response?token=" + Token);
        var html = await get.Content.ReadAsStringAsync();
        var csrf = WebUtility.HtmlDecode(Regex.Match(html, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value);
        Assert.NotEmpty(csrf);
        client.DefaultRequestHeaders.Add("Cookie", string.Join("; ", get.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0])));
        using var post = await client.PostAsync("/quotation-response", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["token"] = Token, ["Decision"] = decision, ["Comment"] = comment,
                ["__RequestVerificationToken"] = csrf, ["respondedEmail"] = "untrusted@example.invalid" }));
        Assert.Equal(status, (int)post.StatusCode); Assert.Equal(writes, service.Writes);
        if (status == 400)
        {
            var body = WebUtility.HtmlDecode(await post.Content.ReadAsStringAsync());
            Assert.Contains("<form method=\"post\"", body);
            Assert.Contains(">" + comment.Trim() + "</textarea>", body);
        }
    }

    [Fact]
    public async Task Response_form_has_compact_autogrowing_field_clear_actions_and_a_unique_authorized_script()
    {
        var service=new Replies();await using var app=await Start(service);using var client=app.GetTestClient();
        string? previousNonce=null;
        for(var i=0;i<2;i++)
        {
            using var response=await client.GetAsync("/quotation-response?token="+Token);
            var html=WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
            var csp=response.Headers.GetValues("Content-Security-Policy").Single();
            var nonce=Regex.Match(csp,"script-src 'nonce-([^']+)'").Groups[1].Value;
            Assert.NotEmpty(nonce);Assert.NotEqual(previousNonce,nonce);previousNonce=nonce;
            Assert.Contains("<script nonce=\""+nonce+"\">",html);
            var scriptPolicy=Regex.Match(csp,"script-src ([^;]+)").Groups[1].Value;
            Assert.DoesNotContain("unsafe-inline",scriptPolicy);Assert.DoesNotContain("unsafe-eval",scriptPolicy);
            Assert.Contains("form-action 'self'",csp);Assert.Contains("frame-ancestors 'none'",csp);
            Assert.Contains("rows=\"1\"",html);Assert.Contains("resize:none",html);
            Assert.Contains("field.scrollHeight",html);Assert.Contains("window.addEventListener('resize', grow)",html);
            Assert.Contains("aria-describedby=\"comment-help comment-error\"",html);
            Assert.Contains("Chấp nhận báo giá",html);Assert.Contains("Từ chối báo giá",html);Assert.Contains("Yêu cầu chỉnh sửa",html);
            Assert.DoesNotContain("Xác nhận chấp nhận",html);Assert.DoesNotContain("Xác nhận từ chối",html);
            Assert.Contains("class=\"reply-primary\"",html);Assert.Contains(".quotation-reply .reply-danger",html);
            Assert.Contains("1. Chọn cách phản hồi",html);Assert.Contains("2. Kiểm tra và gửi phản hồi",html);
            Assert.Equal(3,Regex.Matches(html,"type=\"radio\" name=\"Decision\"").Count);
            Assert.Single(Regex.Matches(html,"type=\"submit\""));
            Assert.Contains("id=\"reply-details\" class=\"reply-details\" hidden",html);
            Assert.Contains("id=\"reason-section\" hidden",html);
            Assert.Contains("id=\"reply-submit\" type=\"submit\" class=\"reply-primary\" disabled",html);
            Assert.DoesNotContain(" checked",html);
            Assert.Equal(0,service.Writes);
        }
    }

    [Theory][InlineData("REJECTED","")][InlineData("REVISION_REQUESTED","123456")][InlineData("ACCEPTED","Cần sửa phí")]
    public async Task Invalid_post_restores_relevant_step_without_accepting_or_discarding_reason(string decision,string comment)
    {
        var service=new Replies();await using var app=await Start(service);using var client=app.GetTestClient();
        using var get=await client.GetAsync("/quotation-response?token="+Token);
        var csrf=WebUtility.HtmlDecode(Regex.Match(await get.Content.ReadAsStringAsync(),"name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value);
        client.DefaultRequestHeaders.Add("Cookie",string.Join("; ",get.Headers.GetValues("Set-Cookie").Select(c=>c.Split(';')[0])));
        using var post=await client.PostAsync("/quotation-response",new FormUrlEncodedContent(new Dictionary<string,string>
        { ["token"]=Token,["Decision"]=decision,["Comment"]=comment,["__RequestVerificationToken"]=csrf }));
        Assert.Equal(HttpStatusCode.BadRequest,post.StatusCode);Assert.Equal(0,service.Writes);
        var html=WebUtility.HtmlDecode(await post.Content.ReadAsStringAsync());
        Assert.Contains(">"+comment+"</textarea>",html);
        Assert.DoesNotContain("id=\"reply-details\" class=\"reply-details\" hidden",html);
        Assert.DoesNotContain("id=\"reason-section\" hidden",html);
        if(decision=="ACCEPTED")
        {
            Assert.Contains("không kèm lý do",html);
            Assert.DoesNotContain("value=\"ACCEPTED\" checked",html);
        }
        else Assert.Contains("value=\""+decision+"\" checked",html);
    }

    [Fact]
    public async Task Invalid_reply_preserves_and_encodes_comment_without_creating_an_extra_script()
    {
        var service=new Replies();await using var app=await Start(service);using var client=app.GetTestClient();
        using var get=await client.GetAsync("/quotation-response?token="+Token);
        var html=await get.Content.ReadAsStringAsync();
        var csrf=WebUtility.HtmlDecode(Regex.Match(html,"name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value);
        client.DefaultRequestHeaders.Add("Cookie",string.Join("; ",get.Headers.GetValues("Set-Cookie").Select(c=>c.Split(';')[0])));
        const string comment="Cần sửa </textarea><script>alert(1)</script>";
        using var post=await client.PostAsync("/quotation-response",new FormUrlEncodedContent(new Dictionary<string,string>
        { ["token"]=Token,["Decision"]="INVALID",["Comment"]=comment,["__RequestVerificationToken"]=csrf }));
        var body=await post.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest,post.StatusCode);Assert.Equal(0,service.Writes);
        Assert.Contains(WebUtility.HtmlEncode(comment),body);Assert.DoesNotContain("<script>alert(1)",body);
        Assert.Single(Regex.Matches(body,"<script nonce="));
    }

    [Fact]
    public async Task Missing_adapter_is_503_not_fake_success()
    {
        await using var app = await Start(null); using var client = app.GetTestClient();
        using var response = await client.GetAsync("/quotation-response?token=" + Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("chưa được tích hợp", WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
        using var invalid = await client.GetAsync("/quotation-response?token=bad");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task Closed_quotation_remains_read_only_without_decision_form()
    {
        var service = new Replies { CanReply = false }; await using var app = await Start(service);
        using var client = app.GetTestClient(); using var get = await client.GetAsync("/quotation-response?token=" + Token);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.DoesNotContain("<form", await get.Content.ReadAsStringAsync());
        Assert.Equal(0, service.Writes);
    }

    [Theory]
    [InlineData(QuotationPublicReplyResult.Replayed, 200)]
    [InlineData(QuotationPublicReplyResult.Conflict, 409)]
    [InlineData(QuotationPublicReplyResult.Unavailable, 410)]
    public async Task Persistence_result_is_not_reported_as_new_success(QuotationPublicReplyResult result, int status)
    {
        var service = new Replies { Result = result }; await using var app = await Start(service);
        using var client = app.GetTestClient(); using var get = await client.GetAsync("/quotation-response?token=" + Token);
        var csrf = WebUtility.HtmlDecode(Regex.Match(await get.Content.ReadAsStringAsync(),
            "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value);
        client.DefaultRequestHeaders.Add("Cookie", string.Join("; ", get.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0])));
        using var post = await client.PostAsync("/quotation-response", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["token"] = Token, ["Decision"] = "ACCEPTED", ["__RequestVerificationToken"] = csrf }));
        Assert.Equal(status, (int)post.StatusCode);
        Assert.DoesNotContain("Đã ghi nhận phản hồi của bạn.", WebUtility.HtmlDecode(await post.Content.ReadAsStringAsync()));
    }
}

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
