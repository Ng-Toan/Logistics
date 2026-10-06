using System.Security.Cryptography;
using System.Text;

namespace Logistics.Application.Authentication;

public static class AccountCredentialStamp
{
    public const string ClaimType = "account_credential_stamp";

    public static string Compute(string passwordHash, string signingKey) =>
        Convert.ToHexString(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(signingKey),
            Encoding.UTF8.GetBytes(passwordHash)));
}
