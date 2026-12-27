using System.Net;
using System.Text;
using Logistics.Application.Contracts;
using Logistics.Domain.Enums;
using Logistics.Infrastructure;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Persistence.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Logistics.UnitTests.Contracts;

public sealed class DepositProtocolTests
{
    private static readonly VnPayOptions Settings = new()
    {
        TmnCode = "TESTCODE", HashSecret = "unit-test-secret-is-not-a-merchant-secret",
        PaymentUrl = "https://example.invalid/pay", QueryUrl = "https://example.invalid/query",
        ReturnUrl = "https://example.invalid/deposit/return", QueryIpAddress = "127.0.0.1"
    };

    [Fact]
    public void Payment_url_uses_stored_whole_vnd_and_valid_signature()
    {
        var start = new DateTimeOffset(2026, 11, 1, 2, 0, 0, TimeSpan.Zero);
        var url = VnPayProtocol.PaymentUrl(Settings, "reference123", 250000m, start,
            start.AddMinutes(15), "127.0.0.1");
        var values = new Uri(url).Query.TrimStart('?').Split('&').Select(x => x.Split('=', 2))
            .ToDictionary(x => WebUtility.UrlDecode(x[0]), x => WebUtility.UrlDecode(x[1]));
        Assert.Equal("25000000", values["vnp_Amount"]);
        Assert.Equal("reference123", values["vnp_TxnRef"]);
        Assert.True(VnPayProtocol.Verify(values, Settings.HashSecret));
        Assert.True(VnPayProtocol.MatchesStoredPaymentUrl(url, Settings, "reference123", 250000m,
            start, start.AddMinutes(15)));
        Assert.False(VnPayProtocol.MatchesStoredPaymentUrl(url, Settings, "other", 250000m,
            start, start.AddMinutes(15)));
        values["vnp_Amount"] = "25000001";
        Assert.False(VnPayProtocol.Verify(values, Settings.HashSecret));
    }

    [Fact]
    public void Callback_signature_and_merchant_amount_are_both_required()
    {
        var values = new Dictionary<string, string>
        {
            ["vnp_TmnCode"] = Settings.TmnCode, ["vnp_TxnRef"] = "reference123",
            ["vnp_Amount"] = "25000000", ["vnp_ResponseCode"] = "00",
            ["vnp_TransactionStatus"] = "00"
        };
        values["vnp_SecureHash"] = VnPayProtocol.Sign(VnPayProtocol.Canonical(values), Settings.HashSecret);
        Assert.True(VnPayProtocol.MatchesPayment(values, Settings, "reference123", 250000m));
        Assert.False(VnPayProtocol.MatchesPayment(values, Settings, "other", 250000m));
        Assert.False(VnPayProtocol.MatchesPayment(values, Settings, "reference123", 250001m));
        values["vnp_TmnCode"] = "OTHER";
        Assert.False(VnPayProtocol.MatchesPayment(values, Settings, "reference123", 250000m));
    }

    [Fact]
    public void Query_signature_uses_pipe_fields_and_rejects_modified_response()
    {
        var query = VnPayProtocol.QueryRequest(Settings, "reference123",
            new DateTimeOffset(2026, 11, 1, 2, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 11, 1, 2, 3, 0, TimeSpan.Zero), "127.0.0.1");
        Assert.Equal("querydr", query["vnp_Command"]);
        Assert.Equal("20261101090000", query["vnp_TransactionDate"]);
        Assert.Equal(128, query["vnp_SecureHash"].Length);
        var response = new Dictionary<string, string>
        {
            ["vnp_ResponseId"] = "r1", ["vnp_Command"] = "querydr",
            ["vnp_ResponseCode"] = "00", ["vnp_Message"] = "Success",
            ["vnp_TmnCode"] = Settings.TmnCode, ["vnp_TxnRef"] = "reference123",
            ["vnp_Amount"] = "25000000", ["vnp_BankCode"] = "NCB",
            ["vnp_PayDate"] = "20261101090500", ["vnp_TransactionNo"] = "12345",
            ["vnp_TransactionType"] = "01", ["vnp_TransactionStatus"] = "00",
            ["vnp_OrderInfo"] = "Deposit"
        };
        var ordered = new[] { "vnp_ResponseId", "vnp_Command", "vnp_ResponseCode", "vnp_Message",
            "vnp_TmnCode", "vnp_TxnRef", "vnp_Amount", "vnp_BankCode", "vnp_PayDate",
            "vnp_TransactionNo", "vnp_TransactionType", "vnp_TransactionStatus", "vnp_OrderInfo",
            "vnp_PromotionCode", "vnp_PromotionAmount" };
        response["vnp_SecureHash"] = VnPayProtocol.Sign(string.Join("|", ordered.Select(k => response.GetValueOrDefault(k, ""))), Settings.HashSecret);
        Assert.True(VnPayProtocol.VerifyQueryResponse(response, Settings.HashSecret));
        response["vnp_Amount"] = "1";
        Assert.False(VnPayProtocol.VerifyQueryResponse(response, Settings.HashSecret));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Query_can_verify_spec_vector_with_optional_command_and_promotion_fields_empty(bool includeNulls)
    {
        // Fixed HMAC independently calculated over the QueryDR spec field order, using the test key.
        const string checksum = "0afc429efbe6911c2c8ecf132cf4b5bc3bc5fd463e01df795c4ca7fed73f1718df589310aa61ae7ace235a0e42e1e6be0291e049c22b3f97e984cd02a486c7e4";
        var optional = includeNulls ? """, "vnp_Command": null, "vnp_PromotionCode": null, "vnp_PromotionAmount": "" """ : "";
        var body = $$"""
            {
              "vnp_ResponseId": "query-01", "vnp_ResponseCode": "00", "vnp_Message": "Query Success",
              "vnp_TmnCode": "TESTCODE", "vnp_TxnRef": "reference123", "vnp_Amount": 7000000,
              "vnp_BankCode": "NCB", "vnp_PayDate": 20261209100000, "vnp_TransactionNo": 12345,
              "vnp_TransactionType": "01", "vnp_TransactionStatus": "00", "vnp_OrderInfo": "Final payment",
              "vnp_SecureHash": "{{checksum}}"{{optional}}
            }
            """;
        using var http = new HttpClient(new QueryResponseHandler(body));
        var result = await new VnPayQueryClient(http, Options.Create(Settings), TimeProvider.System)
            .QueryAsync("reference123", DateTimeOffset.UtcNow, default);

        Assert.True(VnPayProtocol.VerifyQueryResponse(result, Settings.HashSecret));
        Assert.True(VnPayProtocol.IsQueryPaymentResponse(result));
        Assert.Equal("7000000", result["vnp_Amount"]);
        var modified = new Dictionary<string, string>(result) { ["vnp_Amount"] = "1" };
        Assert.False(VnPayProtocol.VerifyQueryResponse(modified, Settings.HashSecret));
        modified["vnp_Command"] = "refund";
        Assert.False(VnPayProtocol.IsQueryPaymentResponse(modified));
    }

    [Theory]
    [InlineData("""{"vnp_ResponseCode":"99","vnp_Message":"private-detail"}""", "mã phản hồi 99")]
    [InlineData("""{"vnp_ResponseCode":"00","vnp_ResponseCode":"99","vnp_Message":"private-detail"}""", "không hợp lệ")]
    [InlineData("""{"vnp_ResponseCode":"00","vnp_TxnRef":["private-detail"]}""", "không hợp lệ")]
    public async Task Query_rejects_business_errors_and_ambiguous_envelopes_without_leaking_payload(string body, string reason)
    {
        using var http = new HttpClient(new QueryResponseHandler(body));
        var client = new VnPayQueryClient(http, Options.Create(Settings), TimeProvider.System);

        var error = await Assert.ThrowsAsync<ContractUnavailableException>(
            () => client.QueryAsync("reference123", DateTimeOffset.UtcNow, default));

        Assert.Contains(reason, error.Message);
        Assert.DoesNotContain("private-detail", error.Message);
    }

    [Fact]
    public async Task Registered_query_client_identifies_itself_and_requires_a_verified_result()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=unused.invalid;Database=unused;Username=unused",
            ["VnPay:TmnCode"] = Settings.TmnCode,
            ["VnPay:HashSecret"] = Settings.HashSecret,
            ["VnPay:PaymentUrl"] = Settings.PaymentUrl,
            ["VnPay:QueryUrl"] = Settings.QueryUrl,
            ["VnPay:ReturnUrl"] = Settings.ReturnUrl,
            ["VnPay:QueryIpAddress"] = Settings.QueryIpAddress
        }).Build();
        var services = new ServiceCollection().AddLogging().AddInfrastructure(configuration);
        services.AddHttpClient<VnPayQueryClient>().ConfigurePrimaryHttpMessageHandler(() =>
            new QueryResponseHandler("""{"vnp_ResponseCode":"99"}""", request =>
            {
                Assert.Equal(new Uri(Settings.QueryUrl), request.RequestUri);
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("LogisticsQueryDr/1.0", request.Headers.UserAgent.ToString());
            }));
        using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<VnPayQueryClient>();

        var error = await Assert.ThrowsAsync<ContractUnavailableException>(() =>
            client.QueryAsync("reference123", DateTimeOffset.UtcNow, default));
        Assert.Contains("mã phản hồi 99", error.Message);
    }

    private sealed class QueryResponseHandler(string body, Action<HttpRequestMessage>? inspect = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            inspect?.Invoke(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    public void Expired_signed_contract_stays_current_but_requires_reconciliation()
    {
        var expired = new ContractIdentity(4, ContractStatus.ExpiredUnpaidDeposit, DateTimeOffset.UtcNow);
        Assert.Equal(CurrentContractState.Resolved, ContractFoundationRules.Resolve(4, [expired]).State);
        Assert.False(ContractFoundationRules.Resolve(null, [expired]).CanProceed);
        Assert.False(ContractFoundationRules.Resolve(5, [expired, new(5, ContractStatus.Draft)]).CanProceed);
    }

    [Fact]
    public void LOG26_migration_is_packaged_and_catalogued_without_database()
    {
        var catalog = new MigrationCatalog();
        Assert.Contains(catalog.Scripts, s => s.Name == MigrationCatalog.Log26Name && s.Sha256 == MigrationCatalog.Log26Sha256);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(29)]
    [InlineData(3601)]
    public void DepositExpiryOptions_ValidateOnStart_rejects_invalid_PollSeconds(int pollSeconds)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=unused.invalid;Database=unused;Username=unused",
            ["DepositExpiry:Enabled"] = "true",
            ["DepositExpiry:PollSeconds"] = pollSeconds.ToString()
        }).Build();

        var services = new ServiceCollection().AddLogging().AddInfrastructure(configuration);
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<DepositExpiryOptions>>();

        Assert.Throws<OptionsValidationException>(() => options.Value);
    }
}
