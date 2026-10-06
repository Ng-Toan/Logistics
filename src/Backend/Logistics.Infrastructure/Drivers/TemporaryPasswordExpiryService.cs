using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Drivers;

internal sealed class TemporaryPasswordExpiryService(LogisticsDbContext db, TimeProvider timeProvider)
{
    public async Task<int> LockExpiredAccountsAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var expiredAccounts = await db.Accounts
            .FromSqlInterpolated($"SELECT * FROM accounts WHERE role = 'DRIVER' AND must_change_password = true AND temporary_password_expires_at <= {now} AND status = 'ACTIVE' FOR UPDATE SKIP LOCKED")
            .ToListAsync(cancellationToken);
        var expiredAccountIds = expiredAccounts.Select(account => account.Id).ToArray();
        var driversByAccountId = await db.Drivers
            .Where(driver => expiredAccountIds.Contains(driver.AccountId))
            .ToDictionaryAsync(driver => driver.AccountId, cancellationToken);
        foreach (var account in expiredAccounts)
        {
            account.Status = AccountStatus.Locked;
            account.UpdatedAt = now;
            if (driversByAccountId.TryGetValue(account.Id, out var driver))
            {
                driver.Readiness = DriverReadinessStatus.NotReady;
                driver.UpdatedAt = now;
            }

            await db.RefreshTokens
                .Where(token => token.AccountId == account.Id && token.RevokedAt == null)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(token => token.RevokedAt, now)
                    .SetProperty(token => token.RevokeReason, "Mật khẩu tạm hết hạn sau 24 giờ."), cancellationToken);

            db.AuditLogs.Add(new AuditLog
            {
                ActorType = AuditActorType.System,
                Action = "DRIVER_TEMP_PASSWORD_EXPIRED",
                EntityType = "DRIVER",
                EntityId = driversByAccountId.TryGetValue(account.Id, out var associatedDriver) ? associatedDriver.Id : null,
                Description = "Account bị khóa vì Driver chưa đổi mật khẩu tạm trong vòng 24 giờ.",
                CreatedAt = now
            });
        }

        if (expiredAccounts.Count > 0)
            await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return expiredAccounts.Count;
    }
}
