using Logistics.Application.Authentication.Abstractions;
using Logistics.Application.Authentication.Models;
using Logistics.Domain.Entities;
using Microsoft.AspNetCore.Identity;

namespace Logistics.Infrastructure.Authentication;

internal sealed class AspNetPasswordHasher : IPasswordHasher
{
    private readonly PasswordHasher<Account> _passwordHasher = new();

    public string HashPassword(
        Account account,
        string password)
    {
        return _passwordHasher.HashPassword(account, password);
    }

    public PasswordVerificationOutcome VerifyPassword(
        Account account,
        string passwordHash,
        string providedPassword)
    {
        var result = _passwordHasher.VerifyHashedPassword(
            account,
            passwordHash,
            providedPassword);

        return result switch
        {
            PasswordVerificationResult.Success =>
                PasswordVerificationOutcome.Success,

            PasswordVerificationResult.SuccessRehashNeeded =>
                PasswordVerificationOutcome.SuccessRehashNeeded,

            _ => PasswordVerificationOutcome.Failed
        };
    }
}