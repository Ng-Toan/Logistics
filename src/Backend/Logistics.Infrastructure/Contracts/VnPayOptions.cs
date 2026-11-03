namespace Logistics.Infrastructure.Contracts;

public sealed class VnPayOptions
{
    public const string Section = "VnPay";
    public string TmnCode { get; set; } = "";
    public string HashSecret { get; set; } = "";
    public string PaymentUrl { get; set; } = "";
    public string QueryUrl { get; set; } = "";
    public string ReturnUrl { get; set; } = "";
    public string QueryIpAddress { get; set; } = "";
    public bool IsReady => !string.IsNullOrWhiteSpace(TmnCode) && HashSecret.Length >= 16
        && Secure(PaymentUrl) && new Uri(PaymentUrl).Query.Length == 0
        && Secure(QueryUrl) && Secure(ReturnUrl)
        && System.Net.IPAddress.TryParse(QueryIpAddress, out _) && QueryIpAddress.Length is >= 7 and <= 45;
    private static bool Secure(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo)
        && string.IsNullOrEmpty(uri.Fragment);
}
