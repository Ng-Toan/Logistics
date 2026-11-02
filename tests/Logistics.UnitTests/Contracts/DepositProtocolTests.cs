using System.Net;
using Logistics.Application.Contracts;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Persistence.Migrations;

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
}
