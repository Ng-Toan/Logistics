using System.Security.Cryptography;
using Logistics.Application.Authentication.Abstractions;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Staff;
using Logistics.Contracts.Staff;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Drivers;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.Infrastructure.Staff;

internal sealed class StaffAccountService(LogisticsDbContext db, IPasswordHasher hasher, TimeProvider clock,
    IOptions<DriverAccountOptions> accountOptions, IOptions<StaffWorkflowOptions> workflow,
    IStaffWorkflowActor actor, Logistics.Application.Settings.ISystemSettingsReader? settings = null) : IStaffAccountService
{
    private IQueryable<Account> Staff => db.Accounts.Where(account => account.Role == AccountRole.Staff);

    public async Task<IReadOnlyList<StaffAccountResponse>> ListAsync(CancellationToken ct)
    {
        await EnsureAdmin(ct);
        var rows = await Staff.AsNoTracking().OrderBy(a => a.Username).ToArrayAsync(ct);
        var profiles = await db.StaffProfiles.AsNoTracking().ToDictionaryAsync(p => p.AccountId, ct);
        return rows.Select(a => Summary(a, profiles.GetValueOrDefault(a.Id))).ToArray();
    }

    public async Task<StaffAccountResponse> ReadAsync(long id, CancellationToken ct)
    {
        await EnsureAdmin(ct);
        var row = await Staff.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct)
            ?? throw new NotFoundException("Không tìm thấy tài khoản Staff.");
        return Summary(row, await db.StaffProfiles.AsNoTracking().SingleOrDefaultAsync(p => p.AccountId == id, ct));
    }

    public async Task<StaffAccountResponse> CreateAsync(CreateStaffRequest input, CancellationToken ct)
    {
        await EnsureAdmin(ct);
        if (StaffInputValidation.ValidateUsername(input.Username, out var username) is { } userError)
            throw new BadRequestException(userError);
        if (StaffInputValidation.ValidateTemporaryPassword(input.TemporaryPassword) is { } passwordError)
            throw new BadRequestException(passwordError);
        StaffProfileInput? validatedProfile = null;
        if (input.Profile is not null)
        {
            var profileCheck = StaffInputValidation.ValidateProfile(input.Profile);
            if (!profileCheck.IsValid)
                throw new BadRequestException(profileCheck.FirstError!);
            validatedProfile = profileCheck.NormalizedProfile;
        }
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = clock.GetUtcNow();
        var account = new Account { Username = username, Role = AccountRole.Staff, CreatedAt = now, UpdatedAt = now };
        await SetTemporaryPassword(account, input.TemporaryPassword, now,ct);
        db.Accounts.Add(account);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException error) when (error.InnerException is PostgresException { SqlState: "23505" })
        {
            throw new ConflictException("Tên đăng nhập đã được sử dụng.");
        }
        StaffProfile? profile = null;
        if (validatedProfile is not null)
        {
            profile = new StaffProfile { AccountId = account.Id, StaffCode = $"NV-{account.Id:D6}" };
            ApplyValidatedProfile(profile, validatedProfile, now);
            db.StaffProfiles.Add(profile);
        }
        StaffScope.Audit(db, actor, now, "ACCOUNT", account.Id, "STAFF_ACCOUNT_CREATED",
            new { afterStatus = "ACTIVE", afterVersion = account.RowVersion });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Summary(account, profile);
    }

    public async Task<StaffAccountResponse> UpdateAsync(long id, UpdateStaffProfileRequest input, CancellationToken ct)
    {
        await EnsureAdmin(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var account = await LockedStaff(id, ct);
        var profile = await db.StaffProfiles.SingleOrDefaultAsync(p => p.AccountId == id, ct);
        if ((profile?.RowVersion ?? 0) != input.RowVersion)
            throw new ConflictException("Hồ sơ đã thay đổi. Hãy tải lại trước khi sửa.");
        if (profile is null)
        {
            profile = new StaffProfile { AccountId = id, StaffCode = $"NV-{id:D6}" };
            db.StaffProfiles.Add(profile);
        }
        ApplyProfile(profile, input.Profile, clock.GetUtcNow());
        profile.RowVersion++;
        StaffScope.Audit(db, actor, clock.GetUtcNow(), "ACCOUNT", id, "STAFF_PROFILE_UPDATED",
            new { profile.StaffCode, profile.RowVersion });
        await db.SaveChangesAsync(ct);
        if (db.Database.IsNpgsql())
        {
            await db.Entry(profile).ReloadAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Summary(account, profile);
    }

    public async Task<StaffAccountUnlockResponse> ResetPasswordAsync(long id, ResetStaffPasswordRequest input, CancellationToken ct)
    {
        await EnsureAdmin(ct);
        if (input.CommandId == Guid.Empty) throw new BadRequestException("Thiếu mã thao tác.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var account = await LockedStaff(id, ct);
        var command = input.CommandId.ToString("N");
        if (await db.AuditLogs.AnyAsync(a => a.EntityType == "ACCOUNT" && a.EntityId == id
                && a.Action == "STAFF_PASSWORD_RESET" && a.Reason == command, ct))
            throw new ConflictException("Thao tác đã được xử lý. Tải lại tài khoản trước khi cấp lại mật khẩu.");
        if (account.Status != AccountStatus.Active || account.RowVersion != input.RowVersion)
            throw new ConflictException("Tài khoản đã thay đổi hoặc không hoạt động. Hãy tải lại.");
        var now = clock.GetUtcNow();
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(18)) + "a!";
        await SetTemporaryPassword(account, password, now, ct);
        await db.RefreshTokens.Where(t => t.AccountId == id && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now)
                .SetProperty(t => t.RevokeReason, "Admin cấp lại mật khẩu tạm."), ct);
        StaffScope.Audit(db, actor, now, "ACCOUNT", id, "STAFF_PASSWORD_RESET", reason: command);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(await ReadAsync(id, ct), password);
    }

    private async Task<Account> LockedStaff(long id, CancellationToken ct) =>
        await db.Accounts.FromSqlInterpolated($"SELECT * FROM public.accounts WHERE account_id={id} AND role='STAFF' FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("Không tìm thấy tài khoản Staff.");

    private static void ApplyProfile(StaffProfile profile, StaffProfileInput input, DateTimeOffset now)
    {
        var check = StaffInputValidation.ValidateProfile(input);
        if (!check.IsValid)
            throw new BadRequestException(check.FirstError!);
        ApplyValidatedProfile(profile, check.NormalizedProfile!, now);
    }

    private static void ApplyValidatedProfile(StaffProfile profile, StaffProfileInput input, DateTimeOffset now)
    {
        profile.FullName = input.FullName;
        profile.Phone = input.Phone;
        profile.Email = input.Email;
        profile.Department = input.Department;
        profile.JobTitle = input.JobTitle;
        profile.UpdatedAt = now;
    }

    public async Task<StaffAccountResponse> LockAsync(long id, StaffAccountChangeRequest input, CancellationToken ct)
        => (await ChangeStatus(id, input, AccountStatus.Locked, ct)).Account;

    public async Task<StaffAccountUnlockResponse> UnlockAsync(long id, StaffAccountChangeRequest input, CancellationToken ct)
    {
        var result = await ChangeStatus(id, input, AccountStatus.Active, ct);
        return new(result.Account, result.Password!);
    }

    private async Task<(StaffAccountResponse Account, string? Password)> ChangeStatus(
        long id, StaffAccountChangeRequest input, AccountStatus target, CancellationToken ct)
    {
        await EnsureAdmin(ct);
        var reason = input.Reason.Trim();
        if (reason.Length is < 1 or > 4000) throw new BadRequestException("Cần lý do hợp lệ.");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var account = await db.Accounts.FromSqlInterpolated(
                $"SELECT * FROM public.accounts WHERE account_id={id} AND role='STAFF' FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("Không tìm thấy tài khoản Staff.");
        if (account.Status == target) throw new ConflictException("Tài khoản đã ở trạng thái được yêu cầu.");
        var now = clock.GetUtcNow();
        var beforeStatus = account.Status.ToString().ToUpperInvariant();
        var beforeVersion = account.RowVersion;
        string? password = null;
        if (target == AccountStatus.Active)
        {
            password = Convert.ToHexString(RandomNumberGenerator.GetBytes(18)) + "a!";
            await SetTemporaryPassword(account, password, now,ct);
        }
        account.Status = target;
        await db.RefreshTokens.Where(t => t.AccountId == id && t.RevokedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.RevokedAt, now)
                .SetProperty(t => t.RevokeReason, "Trạng thái tài khoản Staff thay đổi."), ct);
        await db.SaveChangesAsync(ct);
        var response = Summary(account);
        StaffScope.Audit(db, actor, now, "ACCOUNT", id,
            target == AccountStatus.Locked ? "STAFF_ACCOUNT_LOCKED" : "STAFF_ACCOUNT_UNLOCKED",
            new { beforeStatus, beforeVersion, afterStatus = response.Status, afterVersion = response.RowVersion }, reason);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (response, password);
    }

    private async Task SetTemporaryPassword(Account account, string password, DateTimeOffset now,CancellationToken ct)
    {
        account.PasswordHash = hasher.HashPassword(account, password);
        account.PasswordChangedAt = now;
        account.MustChangePassword = true;
        account.TemporaryPasswordExpiresAt = now.AddHours(settings is null ? accountOptions.Value.TemporaryPasswordHours : (await settings.ReadAsync(ct)).TemporaryPasswordHours);
        account.FailedLoginCount = 0;
        account.LockoutEndAt = null;
    }

    private async Task EnsureAdmin(CancellationToken ct)
    {
        if (!workflow.Value.Enabled || actor.Role != AccountRole.Admin || actor.AccountId is not { } id
            || !await db.Accounts.AnyAsync(a => a.Id == id && a.Role == AccountRole.Admin
                && a.Status == AccountStatus.Active && !a.MustChangePassword, ct))
            throw new ForbiddenException("Cần Admin đang hoạt động và chức năng Staff đã bật.");
    }

    private static StaffAccountResponse Summary(Account account, StaffProfile? profile = null) => new(account.Id, account.Username,
        account.Status.ToString().ToUpperInvariant(), account.MustChangePassword,
        account.TemporaryPasswordExpiresAt, account.RowVersion, profile?.StaffCode, profile?.FullName,
        profile?.Phone, profile?.Email, profile?.Department, profile?.JobTitle, profile?.RowVersion ?? 0);
}
