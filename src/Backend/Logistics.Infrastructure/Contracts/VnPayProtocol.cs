using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Logistics.Infrastructure.Contracts;

public static class VnPayProtocol
{
    private static readonly TimeZoneInfo Vietnam = TimeZoneInfo.FindSystemTimeZoneById("SE Asia Standard Time");
    public static string GatewayTime(DateTimeOffset time) => TimeZoneInfo.ConvertTime(time, Vietnam)
        .ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);

    // VNPAY v2.1.0 signs ordered vnp_ fields excluding SecureHash/HashType.
    public static string Canonical(IReadOnlyDictionary<string, string> fields) => string.Join("&", fields
        .Where(p => p.Key.StartsWith("vnp_", StringComparison.Ordinal)
            && p.Key is not ("vnp_SecureHash" or "vnp_SecureHashType") && !string.IsNullOrEmpty(p.Value))
        .OrderBy(p => p.Key, StringComparer.Ordinal)
        .Select(p => WebUtility.UrlEncode(p.Key) + "=" + WebUtility.UrlEncode(p.Value)));

    public static string Sign(string data, string secret)
    {
        var bytes = HMACSHA512.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(data));
        return Convert.ToHexStringLower(bytes);
    }

    public static bool Verify(IReadOnlyDictionary<string, string> fields, string secret)
    {
        if (!fields.TryGetValue("vnp_SecureHash", out var supplied) || supplied is null || supplied.Length != 128)
            return false;
        byte[] actual;
        try { actual = Convert.FromHexString(supplied); }
        catch (FormatException) { return false; }
        var expected = Convert.FromHexString(Sign(Canonical(fields), secret));
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    public static string PaymentUrl(VnPayOptions options, string reference, decimal amount,
        DateTimeOffset created, DateTimeOffset expires, string ip)
    {
        if (!options.IsReady || amount <= 0 || amount != decimal.Truncate(amount))
            throw new InvalidOperationException("VNPay chưa cấu hình hoặc số tiền không hợp lệ.");
        var minor = checked((long)(amount * 100));
        Dictionary<string, string> fields = new(StringComparer.Ordinal)
        {
            ["vnp_Version"] = "2.1.0", ["vnp_Command"] = "pay", ["vnp_TmnCode"] = options.TmnCode,
            ["vnp_Amount"] = minor.ToString(CultureInfo.InvariantCulture), ["vnp_CurrCode"] = "VND",
            ["vnp_TxnRef"] = reference, ["vnp_OrderInfo"] = (reference.StartsWith("F34", StringComparison.Ordinal) ? "Thanh toan phan con lai " : "Dat coc hop dong ") + reference,
            ["vnp_OrderType"] = "other", ["vnp_Locale"] = "vn", ["vnp_ReturnUrl"] = options.ReturnUrl,
            ["vnp_IpAddr"] = ip, ["vnp_CreateDate"] = GatewayTime(created), ["vnp_ExpireDate"] = GatewayTime(expires)
        };
        var query = Canonical(fields);
        var separator = options.PaymentUrl.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        return options.PaymentUrl + separator + query + "&vnp_SecureHash=" + Sign(query, options.HashSecret);
    }

    public static bool MatchesPayment(IReadOnlyDictionary<string, string> fields, VnPayOptions options,
        string reference, decimal expectedAmount)
    {
        if (!options.IsReady || !Verify(fields, options.HashSecret)
            || !fields.TryGetValue("vnp_TmnCode", out var merchant) || merchant != options.TmnCode
            || !fields.TryGetValue("vnp_TxnRef", out var actual) || actual != reference
            || !fields.TryGetValue("vnp_Amount", out var amount)
            || !long.TryParse(amount, NumberStyles.None, CultureInfo.InvariantCulture, out var minor)) return false;
        return expectedAmount == decimal.Truncate(expectedAmount) && minor == expectedAmount * 100;
    }

    public static bool MatchesStoredPaymentUrl(string url, VnPayOptions options, string reference,
        decimal expectedAmount, DateTimeOffset createdAt, DateTimeOffset expiresAt)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var stored)
            || !Uri.TryCreate(options.PaymentUrl, UriKind.Absolute, out var configured)
            || stored.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(stored.UserInfo)
            || !string.IsNullOrEmpty(stored.Fragment)
            || !string.Equals(stored.GetLeftPart(UriPartial.Path), configured.GetLeftPart(UriPartial.Path), StringComparison.OrdinalIgnoreCase))
            return false;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in stored.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length != 2 || !fields.TryAdd(WebUtility.UrlDecode(parts[0]) ?? "",
                WebUtility.UrlDecode(parts[1]) ?? ""))
                return false;
        }
        return fields.GetValueOrDefault("vnp_Command") == "pay"
            && fields.GetValueOrDefault("vnp_CreateDate") == GatewayTime(createdAt)
            && fields.GetValueOrDefault("vnp_ExpireDate") == GatewayTime(expiresAt)
            && fields.GetValueOrDefault("vnp_ReturnUrl") == options.ReturnUrl
            && MatchesPayment(fields, options, reference, expectedAmount);
    }

    private static string Field(IReadOnlyDictionary<string, string> fields, string key)
        => fields.TryGetValue(key, out var value) ? value : "";

    public static Dictionary<string, string> QueryRequest(VnPayOptions options, string reference,
        DateTimeOffset transactionDate, DateTimeOffset now, string ip)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["vnp_RequestId"] = Guid.NewGuid().ToString("N"), ["vnp_Version"] = "2.1.0",
            ["vnp_Command"] = "querydr", ["vnp_TmnCode"] = options.TmnCode,
            ["vnp_TxnRef"] = reference, ["vnp_TransactionDate"] = GatewayTime(transactionDate),
            ["vnp_CreateDate"] = GatewayTime(now), ["vnp_IpAddr"] = ip,
            ["vnp_OrderInfo"] = (reference.StartsWith("F34", StringComparison.Ordinal) ? "Kiem tra phan con lai " : "Kiem tra coc hop dong ") + reference
        };
        var signed = string.Join("|", new[] { "vnp_RequestId", "vnp_Version", "vnp_Command",
            "vnp_TmnCode", "vnp_TxnRef", "vnp_TransactionDate", "vnp_CreateDate",
            "vnp_IpAddr", "vnp_OrderInfo" }.Select(key => Field(fields, key)));
        fields["vnp_SecureHash"] = Sign(signed, options.HashSecret);
        return fields;
    }

    internal static bool IsQueryPaymentResponse(IReadOnlyDictionary<string, string> fields) =>
        (fields.GetValueOrDefault("vnp_Command") is null or "" or "querydr")
        && fields.GetValueOrDefault("vnp_TransactionType") == "01";

    public static bool VerifyQueryResponse(IReadOnlyDictionary<string, string> fields, string secret)
    {
        if (!fields.TryGetValue("vnp_ResponseId", out var responseId) || string.IsNullOrWhiteSpace(responseId)
            || !fields.TryGetValue("vnp_ResponseCode", out var responseCode) || string.IsNullOrWhiteSpace(responseCode))
            return false;
        if (!fields.TryGetValue("vnp_SecureHash", out var hash) || hash.Length != 128) return false;
        byte[] actual;
        try { actual = Convert.FromHexString(hash); }
        catch (FormatException) { return false; }
        var signed = string.Join("|", new[] { "vnp_ResponseId", "vnp_Command", "vnp_ResponseCode",
            "vnp_Message", "vnp_TmnCode", "vnp_TxnRef", "vnp_Amount", "vnp_BankCode",
            "vnp_PayDate", "vnp_TransactionNo", "vnp_TransactionType", "vnp_TransactionStatus",
            "vnp_OrderInfo", "vnp_PromotionCode", "vnp_PromotionAmount" }
            .Select(key => Field(fields, key)));
        return CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(Sign(signed, secret)), actual);
    }
}
