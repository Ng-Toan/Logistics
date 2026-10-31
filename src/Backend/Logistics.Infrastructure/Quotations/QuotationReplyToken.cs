using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Logistics.Infrastructure.Quotations;

// Quotation-only namespace. Does not change LOG-20 verification token behavior.
public static partial class QuotationReplyToken
{
    public static (string Token, string Hash) Create()
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return (token, Hash(token)!);
    }

    public static string? Hash(string? token) => token is not null && Format().IsMatch(token)
        ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("LOG25.QuotationReply.v1:" + token))) : null;

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{43}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Format();
}
