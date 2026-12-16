using Logistics.Application.Authentication.Models;
using Logistics.Contracts.Authentication;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Authentication;
using Microsoft.Extensions.Options;
using System.IdentityModel.Tokens.Jwt;

namespace Logistics.UnitTests.Authentication;

public sealed class AuthenticationPrimitiveTests
{
    [Fact]
    public void RefreshTokenGenerator_GeneratesUniqueTokens_AndStableSha256Hashes()
    {
        var generator = new RefreshTokenGenerator();

        var first = generator.GenerateToken();
        var second = generator.GenerateToken();

        Assert.NotEqual(first, second);
        Assert.Equal(64, generator.ComputeHash(first).Length);
        Assert.Equal(generator.ComputeHash(first), generator.ComputeHash(first));
        Assert.NotEqual(first, generator.ComputeHash(first));
    }

    [Fact]
    public void PasswordHasher_HashesAndVerifiesPassword()
    {
        var account = CreateAccount();
        var hasher = new AspNetPasswordHasher();

        var hash = hasher.HashPassword(account, "StrongPassword!123");

        Assert.NotEqual("StrongPassword!123", hash);
        Assert.NotEqual(PasswordVerificationOutcome.Failed, hasher.VerifyPassword(account, hash, "StrongPassword!123"));
        Assert.Equal(PasswordVerificationOutcome.Failed, hasher.VerifyPassword(account, hash, "WrongPassword!123"));
    }

    [Fact]
    public void JwtTokenService_CreatesAccessToken_WithExpectedRoleAndPurpose()
    {
        var service = CreateJwtService();

        var generated = service.CreateAccessToken(CreateAccount());
        var token = new JwtSecurityTokenHandler().ReadJwtToken(generated.Token);

        Assert.Contains(token.Claims, claim => claim.Type == "role" && claim.Value == "Admin");
        Assert.Contains(token.Claims, claim => claim.Type == "token_purpose" && claim.Value == "access");
        Assert.Contains(token.Claims, claim => claim.Type == "must_change_password" && claim.Value == "false");
    }

    [Fact]
    public void JwtTokenService_CreatesRestrictedPasswordChangeToken()
    {
        var service = CreateJwtService();
        var account = CreateAccount();
        account.MustChangePassword = true;

        var generated = service.CreateAccessToken(account, passwordChangeOnly: true);
        var token = new JwtSecurityTokenHandler().ReadJwtToken(generated.Token);

        Assert.Contains(token.Claims, claim => claim.Type == "token_purpose" && claim.Value == "password_change");
        Assert.Contains(token.Claims, claim => claim.Type == "must_change_password" && claim.Value == "true");
    }

    private static JwtTokenService CreateJwtService() => new(
        Options.Create(new JwtOptions
        {
            Issuer = "Logistics.UnitTests",
            Audience = "Logistics.UnitTests.Client",
            SigningKey = "unit-test-only-signing-key-with-at-least-32-characters",
            AccessTokenMinutes = 15,
            PasswordChangeTokenMinutes = 10
        }),
        TimeProvider.System);

    private static Account CreateAccount() => new()
    {
        Id = 42,
        Username = "admin.test",
        Role = AccountRole.Admin,
        Status = AccountStatus.Active,
        MustChangePassword = false
    };
}

public sealed class DriverPasswordPolicyTests
{
    [Theory]
    [InlineData("Abc123!", false)]
    [InlineData("abc123!x", false)]
    [InlineData("ABC123!X", false)]
    [InlineData("Abcdef!x", false)]
    [InlineData("Abcdef12", false)]
    [InlineData("Abc123!x", true)]
    public void RequiresLengthAndAllCharacterKinds(string password, bool expected) =>
        Assert.Equal(expected, DriverPasswordPolicy.IsValid(password));
}
