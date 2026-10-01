using Logistics.Application.Authentication.Models;
using Logistics.Domain.Entities;

namespace Logistics.Application.Authentication.Abstractions;

public interface IPasswordHasher
{
    string HashPassword(
        Account account,
        string password);

    PasswordVerificationOutcome VerifyPassword(
        Account account,
        string passwordHash,
        string providedPassword);
}