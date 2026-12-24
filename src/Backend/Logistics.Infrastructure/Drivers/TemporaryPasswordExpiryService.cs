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
            .FromSqlInterpolated($"""
                SELECT * FROM accounts
                WHERE role IN ('DRIVER', 'STAFF') AND must_change_password = true
                    AND temporary_password_expires_at <= {now} AND status = 'ACTIVE'
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(cancellationToken);
        var expiredAccountIds = expiredAccounts.Select(account => account.Id).ToArray();
        var driversByAccountId = await db.Drivers
            .Where(driver => expiredAccountIds.Contains(driver.AccountId))
            .ToDictionaryAsync(driver => driver.AccountId, cancellationToken);
        foreach (var account in expiredAccounts)
        {
            account.Status = AccountStatus.Locked;
            account.UpdatedAt = now;
            var isStaff = account.Role == AccountRole.Staff;
            if (driversByAccountId.TryGetValue(account.Id, out var driver))
            {
                driver.UpdatedAt = now;
            }

            await db.RefreshTokens
                .Where(token => token.AccountId == account.Id && token.RevokedAt == null)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(token => token.RevokedAt, now)
                    .SetProperty(token => token.RevokeReason, "Mật khẩu tạm đã hết hạn."), cancellationToken);

            db.AuditLogs.Add(new AuditLog
            {
                ActorType = AuditActorType.System,
                Action = isStaff ? "STAFF_TEMP_PASSWORD_EXPIRED" : "DRIVER_TEMP_PASSWORD_EXPIRED",
                EntityType = isStaff ? "ACCOUNT" : "DRIVER",
                EntityId = isStaff ? account.Id : driver?.Id,
                Description = isStaff
                    ? "Tài khoản nhân viên bị khóa vì chưa đổi mật khẩu tạm trước thời hạn."
                    : "Account bị khóa vì Driver chưa đổi mật khẩu tạm trước thời hạn.",
                CreatedAt = now
            });
        }

        if (expiredAccounts.Count > 0)
            await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return expiredAccounts.Count;
    }
}
