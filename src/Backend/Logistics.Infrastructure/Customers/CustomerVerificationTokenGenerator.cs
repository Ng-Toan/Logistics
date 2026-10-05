using System.Security.Cryptography;
using System.Text;

namespace Logistics.Infrastructure.Customers;

public sealed class CustomerVerificationTokenGenerator
{
    public (string Token, string TokenHash) Generate()
    {
        var randomBytes = RandomNumberGenerator.GetBytes(32);

        var token = Convert.ToBase64String(randomBytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

        return (token, ComputeHash(token));
    }

    public string ComputeHash(string token)
    {
        var tokenBytes = Encoding.UTF8.GetBytes(token);
        var hashBytes = SHA256.HashData(tokenBytes);

        return Convert.ToHexString(hashBytes);
    }
}