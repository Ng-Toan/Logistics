using Logistics.Api.Controllers;
using Logistics.Application.Customers;
using Logistics.Contracts.Customers;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using System.Net;

namespace Logistics.IntegrationTests.Customers;

// Controller-level tests, not an HTTP server or browser test.
public sealed class VerificationPageTests
{
    private readonly StubCustomerService _service = new();
    private readonly StubAntiforgery _antiforgery = new();

    private CustomerEmailVerificationController Controller() => new(_service, _antiforgery)
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
    };

    [Fact]
    public async Task PublicHttpRoute_TokenOnly_ReturnsConfirmation_WithoutChangingCustomer()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<ICustomerService>(_service);
        builder.Services.AddAntiforgery();
        builder.Services.AddControllers().AddApplicationPart(typeof(CustomerEmailVerificationController).Assembly);
        await using var app = builder.Build();
        app.MapControllers();
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            using var response = await client.GetAsync("/customer/verify-email?token=" + new string('A', 43));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("method=\"post\"", await response.Content.ReadAsStringAsync());
            Assert.Equal(0, _service.ProcessCalls);

            var html = await response.Content.ReadAsStringAsync();
            var csrf = System.Text.RegularExpressions.Regex.Match(html,
                "name=\"__RequestVerificationToken\"\\s+value=\"([^\"]+)\"").Groups[1].Value;
            Assert.NotEmpty(csrf);
            foreach (var (result, message) in new[]
            {
                (CustomerEmailVerificationResult.Verified, "Email đã được xác minh thành công."),
                (CustomerEmailVerificationResult.InvalidToken, "Liên kết không hợp lệ"),
                (CustomerEmailVerificationResult.ExpiredToken, "Liên kết đã hết hạn."),
                (CustomerEmailVerificationResult.AlreadyVerified, "Email đã được xác minh trước đó.")
            })
            {
                _service.Result = result;
                using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["Token"] = new string('A', 43), ["Decision"] = "ACCEPT",
                    ["__RequestVerificationToken"] = WebUtility.HtmlDecode(csrf)
                });
                using var post = await client.PostAsync("/customer/verify-email", form);
                Assert.Equal(HttpStatusCode.OK, post.StatusCode);
                Assert.Contains(message, WebUtility.HtmlDecode(await post.Content.ReadAsStringAsync()));
            }
            using var forgedForm = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Token"] = new string('A', 43), ["Decision"] = "ACCEPT"
            });
            using var forged = await client.PostAsync("/customer/verify-email", forgedForm);
            Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
            Assert.Equal(4, _service.ProcessCalls);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public void Get_WithOnlyToken_ShowsAcceptForm_WithoutVerifying()
    {
        var controller = Controller();
        var content = Assert.IsType<ContentResult>(controller.ShowConfirmation(new string('A', 43), null));
        Assert.Contains("value=\"ACCEPT\"", content.Content);
        Assert.Contains("method=\"post\"", content.Content);
        Assert.Contains("csrf-test-token", content.Content);
        Assert.Equal(0, _service.ProcessCalls);
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
        Assert.Equal("no-referrer", controller.Response.Headers["Referrer-Policy"].ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("abc")]
    [InlineData("<script>alert(1)</script>")]
    public void Get_MalformedToken_ShowsHtmlError(string? token)
    {
        var content = Assert.IsType<ContentResult>(Controller().ShowConfirmation(token, null));
        Assert.Contains("Liên kết không hợp lệ", content.Content);
        Assert.DoesNotContain("<script>", content.Content);
        Assert.Equal("text/html; charset=utf-8", content.ContentType);
        Assert.Equal(0, _service.ProcessCalls);
    }

    [Fact]
    public void Get_Reject_ShowsRejectForm()
    {
        var content = Assert.IsType<ContentResult>(Controller().ShowConfirmation(new string('A', 43), "REJECT"));
        Assert.Contains("value=\"REJECT\"", content.Content);
        Assert.Contains("Xác nhận từ chối", content.Content);
        Assert.Equal(0, _service.ProcessCalls);
    }

    [Theory]
    [InlineData(CustomerEmailVerificationResult.Verified, "Email đã được xác minh thành công.")]
    [InlineData(CustomerEmailVerificationResult.InvalidToken, "Liên kết không hợp lệ")]
    [InlineData(CustomerEmailVerificationResult.ExpiredToken, "Liên kết đã hết hạn.")]
    [InlineData(CustomerEmailVerificationResult.AlreadyVerified, "Email đã được xác minh trước đó.")]
    [InlineData(CustomerEmailVerificationResult.AlreadyUsed, "không thể sử dụng lại.")]
    [InlineData(CustomerEmailVerificationResult.Declined, "Bạn đã từ chối xác minh.")]
    [InlineData(CustomerEmailVerificationResult.CustomerInactive, "Customer đã ngừng sử dụng.")]
    public async Task Post_DisplaysBusinessResult(CustomerEmailVerificationResult result, string expected)
    {
        _service.Result = result;
        var content = Assert.IsType<ContentResult>(await Controller().Process(
            new() { Token = new string('A', 43), Decision = "ACCEPT" }, default));
        var html = System.Net.WebUtility.HtmlDecode(content.Content);
        Assert.Contains(expected, html);
        Assert.Equal(1, _service.ProcessCalls);
        Assert.True(_antiforgery.Validated);
    }

    [Fact]
    public async Task Post_InvalidAntiforgery_Returns400_WithoutProcessingToken()
    {
        _antiforgery.Reject = true;
        Assert.IsType<BadRequestObjectResult>(await Controller().Process(
            new() { Token = new string('A', 43), Decision = "ACCEPT" }, default));
        Assert.Equal(0, _service.ProcessCalls);
    }

    private sealed class StubAntiforgery : IAntiforgery
    {
        public bool Reject { get; set; }
        public bool Validated { get; private set; }
        public AntiforgeryTokenSet GetAndStoreTokens(HttpContext context) => new("csrf-test-token", "cookie-test", "__RequestVerificationToken", "X-CSRF");
        public AntiforgeryTokenSet GetTokens(HttpContext context) => GetAndStoreTokens(context);
        public Task<bool> IsRequestValidAsync(HttpContext context) => Task.FromResult(!Reject);
        public Task ValidateRequestAsync(HttpContext context)
        {
            Validated = true;
            if (Reject) throw new AntiforgeryValidationException("Invalid test form token.");
            return Task.CompletedTask;
        }
        public void SetCookieTokenAndHeader(HttpContext context) { }
    }

    private sealed class StubCustomerService : ICustomerService
    {
        public CustomerEmailVerificationResult Result { get; set; }
        public int ProcessCalls { get; private set; }
        public Task<CustomerEmailVerificationResult> ProcessEmailVerificationAsync(CustomerEmailVerificationDecisionRequest request, CancellationToken cancellationToken = default)
        {
            ProcessCalls++;
            return Task.FromResult(Result);
        }
        public Task<IReadOnlyList<CustomerResponse>> GetListAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CustomerResponse> GetByIdAsync(long id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CustomerResponse> CreateAsync(CreateCustomerRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CustomerResponse> UpdateAsync(long id, UpdateCustomerRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeactivateAsync(long id, long rowVersion, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SendVerificationEmailAsync(long id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task EnsureEligibleForRequestAsync(long customerId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
