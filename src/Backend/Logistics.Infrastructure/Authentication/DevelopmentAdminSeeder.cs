using Logistics.Application.Authentication.Abstractions;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Logistics.Infrastructure.Authentication;

public sealed class DevelopmentAdminSeeder(
    LogisticsDbContext dbContext,
    IPasswordHasher passwordHasher,
    IConfiguration configuration,
    TimeProvider timeProvider,
    ILogger<DevelopmentAdminSeeder> logger)
{
    public async Task SeedAsync(CancellationToken cancellationToken = default)
    {
        var username = configuration["DevelopmentAdmin:Username"]?.Trim();
        var temporaryPassword = configuration["DevelopmentAdmin:TemporaryPassword"];

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(temporaryPassword))
        {
            logger.LogInformation("Development Admin seed skipped because its credentials are not configured.");
            return;
        }

        if (temporaryPassword.Length < 8)
        {
            throw new InvalidOperationException("DevelopmentAdmin:TemporaryPassword must contain at least 8 characters.");
        }

        if (await dbContext.Accounts.AnyAsync(account => account.Role == AccountRole.Admin, cancellationToken))
        {
            logger.LogInformation("Development Admin seed skipped because an Admin account already exists.");
            return;
        }

        var now = timeProvider.GetUtcNow();
        var account = new Account
        {
            Username = username,
            Role = AccountRole.Admin,
            Status = AccountStatus.Active,
            MustChangePassword = true,
            TemporaryPasswordExpiresAt = now.AddDays(7),
            CreatedAt = now,
            UpdatedAt = now
        };
        account.PasswordHash = passwordHasher.HashPassword(account, temporaryPassword);
        dbContext.Accounts.Add(account);
        await dbContext.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Development Admin account was created and must change its password at first login.");
    }
}
