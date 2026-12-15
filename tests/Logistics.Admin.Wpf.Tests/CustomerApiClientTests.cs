using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Customers;

namespace Logistics.Admin.Wpf.Tests;

// Tests the actual WPF API client with a fake HTTP transport; no UI or SMTP.
public sealed class CustomerApiClientTests
{
    private static CustomerResponse Customer(bool active = true) => new(42, "CUS000042", "Test customer",
        "INDIVIDUAL", null, "0901234567", "customer@example.invalid", null, active, 7,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static ICustomerApiClient Client(HttpMessageHandler handler, bool authenticated = true)
    {
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.example.invalid/") };
        var type = typeof(ICustomerApiClient).Assembly.GetType("Logistics.Admin.Wpf.Services.CustomerApiClient", throwOnError: true)!;
        return (ICustomerApiClient)Activator.CreateInstance(type, http, new TestSession(authenticated))!;
    }

    [Fact]
    public async Task GetList_UsesSessionToken_AndReadsVerificationAndActivity()
    {
        var handler = new Handler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/customers", request.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.Equal("test-only-access-token", request.Headers.Authorization.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new[] { Customer(false) })
            });
        });
        var customers = await Client(handler).GetListAsync();
        var customer = Assert.Single(customers);
        Assert.False(customer.IsActive);
        Assert.False(customer.IsEmailVerified);
    }

    [Fact]
    public async Task Create_ReadsCustomerAndEmailDeliveryResult()
    {
        var handler = new Handler(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/customers", request.RequestUri!.AbsolutePath);
            var body = await request.Content!.ReadFromJsonAsync<CreateCustomerRequest>();
            Assert.Equal("INDIVIDUAL", body!.CustomerType);
            return new(HttpStatusCode.Created)
            {
                Content = JsonContent.Create(new CreateCustomerResponse(Customer(), false, "Email not sent"))
            };
        });
        var result = await Client(handler).CreateAsync(new()
        {
            CustomerName = "Test customer", CustomerType = "INDIVIDUAL", Phone = "0901234567",
            Email = "customer@example.invalid"
        });
        Assert.Equal(42, result.Customer.Id);
        Assert.False(result.VerificationEmailSent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Update_SendsRowVersionAndSelectedActivityState(bool active)
    {
        var handler = new Handler(async request =>
        {
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal("/api/customers/42", request.RequestUri!.AbsolutePath);
            var body = await request.Content!.ReadFromJsonAsync<UpdateCustomerRequest>();
            Assert.Equal(7, body!.RowVersion);
            Assert.Equal(active, body.IsActive);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(Customer(active)) };
        });
        var result = await Client(handler).UpdateAsync(42, new() { RowVersion = 7, IsActive = active });
        Assert.Equal(active, result.IsActive);
    }

    [Fact]
    public async Task Resend_PostsToSelectedCustomer()
    {
        var handler = new Handler(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/customers/42/verification-email", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        await Client(handler).SendVerificationEmailAsync(42);
    }

    [Fact]
    public async Task Deactivate_SendsVersionInQuery_AndAcceptsNoContent()
    {
        var handler = new Handler(request =>
        {
            Assert.Equal(HttpMethod.Delete, request.Method);
            Assert.Equal("/api/customers/42?rowVersion=7", request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        await Client(handler).DeactivateAsync(42, 7);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("resend")]
    [InlineData("deactivate")]
    public async Task MissingSession_DoesNotCallApi(string operation)
    {
        var handler = new Handler(_ => throw new InvalidOperationException("Must not call HTTP without a token."));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Call(Client(handler, false), operation));
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("resend")]
    [InlineData("deactivate")]
    public async Task Unauthorized_IsReportedToUser(string operation)
    {
        var client = Client(new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = JsonContent.Create(new { title = "Unauthorized" })
        })));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Call(client, operation));
        Assert.Contains("đăng nhập lại", error.Message);
    }

    [Fact]
    public async Task UpdateConflict_DisplaysBackendDetail()
    {
        var client = Client(new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = JsonContent.Create(new { detail = "Hồ sơ đã thay đổi." })
        })));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.UpdateAsync(42, new() { RowVersion = 7 }));
        Assert.Equal("Hồ sơ đã thay đổi.", error.Message);
    }

    [Fact]
    public async Task CreateConflictPreservesDuplicateEmailDetailForInlineFeedback()
    {
        var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = JsonContent.Create(new { detail = "Email đã được sử dụng." })
        }));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Client(handler).CreateAsync(new()
        {
            CustomerName = "Test customer", CustomerType = "INDIVIDUAL", Phone = "0901234567", Email = "existing@gmail.com"
        }));
        Assert.Equal("Email đã được sử dụng.", error.Message);
        Assert.Equal(1, handler.Calls);
    }

    private static Task Call(ICustomerApiClient client, string operation) => operation switch
    {
        "list" => client.GetListAsync(),
        "create" => client.CreateAsync(new()),
        "update" => client.UpdateAsync(42, new() { RowVersion = 7 }),
        "resend" => client.SendVerificationEmailAsync(42),
        "deactivate" => client.DeactivateAsync(42, 7),
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return respond(request);
        }
    }

    private sealed class TestSession(bool authenticated) : IAuthenticationSession
    {
        public long? AccountId => 42;
        public string? Username => "test-admin";
        public string? Role => "ADMIN";
        public string? AccessToken => authenticated ? "test-only-access-token" : null;
        public DateTimeOffset? AccessTokenExpiresAt => null;
        public string? RefreshToken => null;
        public DateTimeOffset? RefreshTokenExpiresAt => null;
        public bool IsAuthenticated => authenticated;
        public void Set(LoginResponse response) => throw new NotSupportedException();
        public void Update(CurrentUserResponse user) => throw new NotSupportedException();
        public void Clear() => throw new NotSupportedException();
    }
}
