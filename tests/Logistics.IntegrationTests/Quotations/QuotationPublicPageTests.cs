using System.Net;
using System.Text.RegularExpressions;
using Logistics.Api.Controllers;
using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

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
        Assert.Contains("CÔNG TY LOGISTICS", html);
        Assert.Contains("451 Lê Văn Việt", html);
        Assert.Contains("Kính gửi:", html);
        Assert.DoesNotContain("REQ-TEST-001", html);
        Assert.Contains("TỔNG CỘNG (VND)", html);
        Assert.Contains("alt=\"Logo UTC2\"", html);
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
    [InlineData("REJECTED", "   ", 400, 0)]
    [InlineData("REVISION_REQUESTED", "Cần sửa", 200, 1)]
    [InlineData("REJECTED", "Không đồng ý", 200, 1)]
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
