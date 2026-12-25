using System.Data;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Logistics.Application.Abstractions.Drivers;
using Logistics.Application.Authentication.Abstractions;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Drivers;
using Logistics.Contracts.Schedules;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure.Drivers;

internal sealed class DriverManagementService : IDriverManagementService
{
    private readonly LogisticsDbContext _db;
    private readonly IPasswordHasher _passwordHasher;
    private readonly TimeProvider _timeProvider;
    private readonly DriverAccountOptions _accountOptions;
    private readonly Logistics.Application.Settings.ISystemSettingsReader? _settings;

    public DriverManagementService(LogisticsDbContext db, IPasswordHasher passwordHasher, TimeProvider timeProvider,
        IOptions<DriverAccountOptions> accountOptions, Logistics.Application.Settings.ISystemSettingsReader? settings = null)
    {
        _db = db;
        _passwordHasher = passwordHasher;
        _timeProvider = timeProvider;
        _accountOptions = accountOptions.Value;
        _settings = settings;
    }

    public async Task<IReadOnlyList<DriverListItemResponse>> GetDriversAsync(
        string? search,
        string? accountStatus,
        string? employmentStatus,
        long? vehicleTypeId,
        CancellationToken cancellationToken = default)
    {
        var query = _db.Drivers.AsNoTracking()
            .Include(driver => driver.Account)
            .Include(driver => driver.VehicleType)
            .AsQueryable();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLowerInvariant();
            query = query.Where(driver =>
                driver.DriverCode.ToLower().Contains(term)
                || driver.FullName.ToLower().Contains(term)
                || driver.Phone.ToLower().Contains(term)
                || (driver.Email != null && driver.Email.ToLower().Contains(term))
                || driver.Account.Username.ToLower().Contains(term));
        }

        if (TryParseAccountStatus(accountStatus, out var parsedAccountStatus))
            query = query.Where(driver => driver.Account.Status == parsedAccountStatus);
        if (TryParseEmploymentStatus(employmentStatus, out var parsedEmploymentStatus))
            query = query.Where(driver => driver.EmploymentStatus == parsedEmploymentStatus);

        if (vehicleTypeId is not null)
            query = query.Where(driver => driver.VehicleTypeId == vehicleTypeId);

        var rows = await query.OrderByDescending(driver => driver.Id).ToListAsync(cancellationToken);
        var ids = rows.Select(driver => driver.Id).ToArray();
        var assignedIds = await GetDriversWithUnfinishedTripsAsync(ids, cancellationToken);
        var assigned = assignedIds.ToHashSet();

        return rows.Select(driver => new DriverListItemResponse(
            driver.Id,
            driver.DriverCode,
            driver.FullName,
            driver.Phone,
            driver.Email,
            driver.LicenseNumber,
            driver.LicenseExpiresAt,
            ToCode(driver.EmploymentStatus),
            driver.VehicleTypeId,
            driver.VehicleType?.Code,
            driver.VehicleType?.Name,
            driver.Account.Username,
            ToCode(driver.Account.Status),
            driver.Account.MustChangePassword,
            driver.Account.TemporaryPasswordExpiresAt,
            assigned.Contains(driver.Id))
        {
            VehicleTypeMaxWeightKg = driver.VehicleType?.MaximumWeightKg
        }).ToArray();
    }

    public async Task<DriverDetailResponse> GetDriverAsync(long driverId, CancellationToken cancellationToken = default)
    {
        var driver = await GetDriverEntityAsync(driverId, cancellationToken);
        var hasUnfinishedTrip = await HasUnfinishedTripAsync(driver.Id, cancellationToken);
        return MapDetail(driver, hasUnfinishedTrip);
    }

    public async Task<MyDriverProfileResponse> GetMyProfileAsync(long driverAccountId, CancellationToken cancellationToken = default)
    {
        var driver = await _db.Drivers.AsNoTracking()
            .Include(row => row.Account)
            .Include(row => row.VehicleType)
            .SingleOrDefaultAsync(row => row.AccountId == driverAccountId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy hồ sơ Driver của tài khoản đang đăng nhập.");

        return new MyDriverProfileResponse(
            driver.DriverCode,
            driver.Account.Username,
            driver.FullName,
            driver.Phone,
            driver.Email,
            driver.LicenseNumber,
            driver.LicenseExpiresAt,
            ToCode(driver.EmploymentStatus),
            driver.VehicleType?.Code,
            driver.VehicleType?.Name);
    }

    public async Task<DriverCreatedResponse> CreateDriverAsync(
        CreateDriverRequest request,
        long adminAccountId,
        CancellationToken cancellationToken = default)
    {
        ValidateCreateRequest(request);
        await ValidateVehicleTypeAsync(request.VehicleTypeId, cancellationToken);

        var now = _timeProvider.GetUtcNow();
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var account = new Account
            {
                Username = request.Email.Trim(),
                PasswordHash = string.Empty,
                Role = AccountRole.Driver,
                Status = AccountStatus.Active,
                MustChangePassword = true,
                TemporaryPasswordExpiresAt = now.AddHours(_settings is null ? _accountOptions.TemporaryPasswordHours : (await _settings.ReadAsync(cancellationToken)).TemporaryPasswordHours),
                CreatedAt = now,
                UpdatedAt = now
            };
            account.PasswordHash = _passwordHasher.HashPassword(account, request.TemporaryPassword);
            _db.Accounts.Add(account);
            await _db.SaveChangesAsync(cancellationToken);

            var driver = new Driver
            {
                AccountId = account.Id,
                VehicleTypeId = request.VehicleTypeId,
                DriverCode = $"TMP-{Guid.NewGuid():N}"[..24],
                FullName = request.FullName.Trim(),
                Phone = DriverProfileValidation.NormalizePhone(request.Phone),
                Email = request.Email.Trim(),
                LicenseNumber = request.LicenseNumber.Trim(),
                LicenseExpiresAt = request.LicenseExpiresAt,
                EmploymentStatus = DriverEmploymentStatus.Active,
                HiredAt = request.HiredAt,
                CreatedAt = now,
                UpdatedAt = now
            };
            _db.Drivers.Add(driver);
            await _db.SaveChangesAsync(cancellationToken);
            driver.DriverCode = $"DRV{driver.Id:D6}";
            await _db.SaveChangesAsync(cancellationToken);

            AddAudit(adminAccountId, "DRIVER_CREATED", driver.Id, "Tạo hồ sơ Driver và Account DRIVER.", now);
            await _db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            await _db.Entry(driver).Reference(row => row.VehicleType).LoadAsync(cancellationToken);
            await _db.Entry(driver).Reference(row => row.Account).LoadAsync(cancellationToken);
            return new DriverCreatedResponse(MapDetail(driver, false));
        }
        catch (DbUpdateException exception) when (TryGetPostgresException(exception, out var postgresException))
        {
            await transaction.RollbackAsync(cancellationToken);
            throw MapPostgresWriteError(postgresException);
        }
    }

    public async Task<DriverDetailResponse> UpdateDriverAsync(
        long driverId,
        UpdateDriverRequest request,
        long adminAccountId,
        CancellationToken cancellationToken = default)
    {
        ValidateUpdateRequest(request);
        if (!TryParseEmploymentStatus(request.EmploymentStatus, out var employmentStatus))
            throw FieldValidation(nameof(request.EmploymentStatus), "Trạng thái việc làm không hợp lệ.");

        await using var transaction = _db.Database.IsRelational()
            ? await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            : await _db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var driver = await LockDriverAsync(driverId, cancellationToken);
            if(DriverProfileValidation.ExpiryError(request.LicenseExpiresAt,DriverProfileValidation.Today(_timeProvider),driver.LicenseExpiresAt) is {} expiryError)
                throw FieldValidation(nameof(request.LicenseExpiresAt),expiryError);
            var account = await LockAccountAsync(driver.AccountId, cancellationToken);

            // Evaluate the target vehicle inside the transaction after acquiring the driver lock.
            var targetVehicle = request.VehicleTypeId.HasValue
                ? await _db.VehicleTypes.AsNoTracking()
                    .Where(type => type.Id == request.VehicleTypeId.Value && type.IsActive)
                    .Select(type => new { type.Id, type.Code, type.MaximumWeightKg })
                    .SingleOrDefaultAsync(cancellationToken)
                : null;
            if (request.VehicleTypeId.HasValue && targetVehicle is null)
                throw FieldValidation("VehicleTypeId", "Loại xe không tồn tại hoặc đã ngừng hoạt động.");

            var hasUnfinishedTrip = await HasUnfinishedTripAsync(driver.Id, cancellationToken);
            var operationalChange = driver.VehicleTypeId != request.VehicleTypeId
                || driver.EmploymentStatus != employmentStatus;
            if (hasUnfinishedTrip && operationalChange)
                throw new BusinessRuleException("Không thể đổi loại xe hoặc trạng thái việc làm khi Driver còn chuyến chưa xử lý xong.");
            if (driver.EmploymentStatus == DriverEmploymentStatus.Terminated
                && employmentStatus != DriverEmploymentStatus.Terminated)
                throw new BusinessRuleException("Không thể chuyển Driver đã TERMINATED trở lại trạng thái làm việc.");

            var postLockNow = _timeProvider.GetUtcNow();
            if (driver.VehicleTypeId != request.VehicleTypeId
                && targetVehicle is not null
                && WorkScheduleShiftRules.IsNightShiftOnlyVehicle(targetVehicle.Code, targetVehicle.MaximumWeightKg))
            {
                // Intentionally non-locking read under the driver FOR UPDATE lock to avoid
                // inverting the schedule -> driver lock order used by WorkScheduleWriteService.
                var hasConflictingDayShift = await _db.WorkScheduleEntries.AsNoTracking()
                    .AnyAsync(entry =>
                        entry.DriverId == driver.Id
                        && entry.EntryType == ScheduleEntryType.Shift
                        && entry.ShiftType != ShiftType.Night
                        && entry.EndAt > postLockNow
                        && (entry.WorkSchedule.Status == WorkScheduleStatus.Draft
                            || entry.WorkSchedule.Status == WorkScheduleStatus.Published),
                        cancellationToken);
                if (hasConflictingDayShift)
                    throw new ConflictException(
                        "Không thể đổi sang loại xe từ 2,5 tấn (2.500 kg) trở lên vì tài xế đang có hoặc sắp có ca sáng/ca chiều trong lịch nháp hoặc đã công bố. Hãy chuyển sang Ca tối (22:00–06:00) trước.");
            }

            var wasTerminated = driver.EmploymentStatus == DriverEmploymentStatus.Terminated;
            driver.FullName = request.FullName.Trim();
            driver.Phone = DriverProfileValidation.NormalizePhone(request.Phone);
            driver.Email = request.Email.Trim();
            driver.LicenseNumber = request.LicenseNumber.Trim();
            driver.LicenseExpiresAt = request.LicenseExpiresAt;
            driver.VehicleTypeId = request.VehicleTypeId;
            driver.EmploymentStatus = employmentStatus;
            driver.HiredAt = request.HiredAt;
            if (employmentStatus == DriverEmploymentStatus.Terminated && !wasTerminated)
                driver.TerminatedAt = LocalDate(postLockNow);
            else if (employmentStatus != DriverEmploymentStatus.Terminated)
                driver.TerminatedAt = null;
            if (employmentStatus == DriverEmploymentStatus.Terminated && driver.HiredAt is null)
                throw FieldValidation(nameof(request.HiredAt), "Cần ngày tuyển dụng trước khi chuyển Driver sang TERMINATED.");
            if (employmentStatus == DriverEmploymentStatus.Terminated
                && driver.TerminatedAt is { } terminatedAt
                && driver.HiredAt is { } hiredAt
                && terminatedAt < hiredAt)
                throw FieldValidation(nameof(request.HiredAt), "Ngày tuyển dụng không được sau ngày chấm dứt.");
            driver.UpdatedAt = postLockNow;

            AddAudit(adminAccountId, "DRIVER_UPDATED", driver.Id, "Cập nhật hồ sơ Driver.", driver.UpdatedAt);
            await _db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            await _db.Entry(driver).Reference(row => row.VehicleType).LoadAsync(cancellationToken);
            await _db.Entry(driver).Reference(row => row.Account).LoadAsync(cancellationToken);
            return MapDetail(driver, hasUnfinishedTrip);
        }
        catch (DbUpdateException exception) when (TryGetPostgresException(exception, out var postgresException))
        {
            await transaction.RollbackAsync(cancellationToken);
            throw MapPostgresWriteError(postgresException);
        }
    }

    public async Task<DriverAccountActionResponse> LockDriverAccountAsync(
        long driverId,
        LockDriverAccountRequest request,
        long adminAccountId,
        CancellationToken cancellationToken = default)
    {
        var reason = ValidateActionReason(request.Reason);
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        var driver = await LockDriverAsync(driverId, cancellationToken);
        var account = await LockAccountAsync(driver.AccountId, cancellationToken);
        if (await HasUnfinishedTripAsync(driver.Id, cancellationToken))
            throw new BusinessRuleException("Không thể khóa Account khi Driver còn chuyến chưa xử lý xong.");

        var now = _timeProvider.GetUtcNow();
        account.Status = AccountStatus.Locked;
        account.UpdatedAt = now;
        driver.UpdatedAt = now;
        await RevokeActiveRefreshTokensAsync(account.Id, now, "Tài khoản Driver bị Admin khóa.", cancellationToken);
        AddAudit(adminAccountId, "DRIVER_ACCOUNT_LOCKED", driver.Id, "Admin khóa Account của Driver.", now, reason);
        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await LoadDriverReferencesAsync(driver, cancellationToken);
        return new DriverAccountActionResponse(MapDetail(driver, false), null);
    }

    public async Task<DriverAccountActionResponse> UnlockDriverAccountAsync(
        long driverId,
        UnlockDriverAccountRequest request,
        long adminAccountId,
        CancellationToken cancellationToken = default)
    {
        var reason = ValidateActionReason(request.Reason);
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        var driver = await LockDriverAsync(driverId, cancellationToken);
        var account = await LockAccountAsync(driver.AccountId, cancellationToken);
        var now = _timeProvider.GetUtcNow();
        if (account.Status != AccountStatus.Locked)
            throw new BusinessRuleException("Chỉ có thể mở khóa Account đang bị khóa.");

        var issuedPassword = GenerateTemporaryPassword();
        account.PasswordHash = _passwordHasher.HashPassword(account, issuedPassword);
        account.MustChangePassword = true;
        account.TemporaryPasswordExpiresAt = now.AddHours(_settings is null ? _accountOptions.TemporaryPasswordHours : (await _settings.ReadAsync(cancellationToken)).TemporaryPasswordHours);
        account.PasswordChangedAt = now;
        account.FailedLoginCount = 0;
        account.LockoutEndAt = null;

        account.Status = AccountStatus.Active;
        account.UpdatedAt = now;
        driver.UpdatedAt = now;
        await RevokeActiveRefreshTokensAsync(account.Id, now, "Admin mở khóa Account Driver.", cancellationToken);
        AddAudit(adminAccountId, "DRIVER_ACCOUNT_UNLOCKED", driver.Id,
            "Admin mở khóa Account và cấp mật khẩu tạm mới.", now, reason);
        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await LoadDriverReferencesAsync(driver, cancellationToken);
        return new DriverAccountActionResponse(MapDetail(driver, await HasUnfinishedTripAsync(driver.Id, cancellationToken)), issuedPassword);
    }

    public async Task<IReadOnlyList<VehicleTypeOptionResponse>> GetVehicleTypeOptionsAsync(CancellationToken cancellationToken = default) =>
        await _db.VehicleTypes.AsNoTracking()
            .Where(type => type.IsActive)
            .OrderBy(type => type.Name)
            .Select(type => new VehicleTypeOptionResponse(type.Id, type.Code, type.Name, type.MaximumWeightKg))
            .ToListAsync(cancellationToken);

    private async Task<Driver> GetDriverEntityAsync(long driverId, CancellationToken cancellationToken) =>
        await _db.Drivers.AsNoTracking()
            .Include(driver => driver.Account)
            .Include(driver => driver.VehicleType)
            .SingleOrDefaultAsync(driver => driver.Id == driverId, cancellationToken)
        ?? throw new NotFoundException("Không tìm thấy Driver.");

    private async Task<Driver> LockDriverAsync(long driverId, CancellationToken cancellationToken) =>
        await _db.Drivers.FromSqlInterpolated($"SELECT * FROM drivers WHERE driver_id = {driverId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken)
        ?? throw new NotFoundException("Không tìm thấy Driver.");

    private async Task<Account> LockAccountAsync(long accountId, CancellationToken cancellationToken) =>
        await _db.Accounts.FromSqlInterpolated($"SELECT * FROM accounts WHERE account_id = {accountId} FOR UPDATE")
            .SingleAsync(cancellationToken);

    private async Task<bool> HasUnfinishedTripAsync(long driverId, CancellationToken cancellationToken) =>
        await _db.TripAssignments.AsNoTracking().AnyAsync(assignment =>
            assignment.DriverId == driverId
            && assignment.IsCurrent
            && assignment.Trip.Status != TripStatus.Completed,
            cancellationToken);

    private async Task<List<long>> GetDriversWithUnfinishedTripsAsync(long[] driverIds, CancellationToken cancellationToken)
    {
        if (driverIds.Length == 0)
            return [];
        return await _db.TripAssignments.AsNoTracking()
            .Where(assignment => driverIds.Contains(assignment.DriverId) && assignment.IsCurrent && assignment.Trip.Status != TripStatus.Completed)
            .Select(assignment => assignment.DriverId)
            .Distinct()
            .ToListAsync(cancellationToken);
    }

    private async Task ValidateVehicleTypeAsync(long? vehicleTypeId, CancellationToken cancellationToken)
    {
        if (vehicleTypeId is null)
            return;
        if (!await _db.VehicleTypes.AnyAsync(type => type.Id == vehicleTypeId && type.IsActive, cancellationToken))
            throw FieldValidation("VehicleTypeId", "Loại xe không tồn tại hoặc đã ngừng hoạt động.");
    }

    private void ValidateCreateRequest(CreateDriverRequest request)
    {
        var errors = DriverProfileValidation.Validate(request.FullName,request.Phone,request.Email,request.LicenseNumber,true).ToDictionary(p=>p.Key,p=>p.Value);
        if(DriverProfileValidation.NewDriverVehicleError(request.VehicleTypeId) is {} vehicleError)
            errors[nameof(request.VehicleTypeId)]=[vehicleError];
        AddStringError(errors, nameof(request.TemporaryPassword), request.TemporaryPassword, 12, 128, "Mật khẩu tạm phải có từ 12 đến 128 ký tự.");
        if(DriverProfileValidation.ExpiryError(request.LicenseExpiresAt,DriverProfileValidation.Today(_timeProvider)) is {} expiryError)
            errors[nameof(request.LicenseExpiresAt)]=[expiryError];
        if (errors.Count > 0)
            throw new ValidationException(errors);
    }

    private static void ValidateUpdateRequest(UpdateDriverRequest request)
    {
        var errors = DriverProfileValidation.Validate(request.FullName,request.Phone,request.Email,request.LicenseNumber,false).ToDictionary(p=>p.Key,p=>p.Value);
        if(request.LicenseExpiresAt==default)errors[nameof(request.LicenseExpiresAt)]=["Vui lòng chọn ngày hết hạn giấy phép lái xe."];
        if (errors.Count > 0)
            throw new ValidationException(errors);
    }

    private static void AddStringError(Dictionary<string, string[]> errors, string field, string? value, int min, int max, string message)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim().Length < min || value.Trim().Length > max)
            errors[field] = [message];
    }

    private static ValidationException FieldValidation(string field, string message) =>
        new(new Dictionary<string, string[]> { [field] = [message] });

    private void AddAudit(long actorAccountId, string action, long driverId, string description, DateTimeOffset now, string? reason = null, AuditActorType actorType = AuditActorType.Admin) =>
        _db.AuditLogs.Add(new AuditLog
        {
            ActorAccountId = actorAccountId,
            ActorType = actorType,
            Action = action,
            EntityType = "DRIVER",
            EntityId = driverId,
            Description = description,
            Reason = reason,
            CreatedAt = now
        });

    private static string ValidateActionReason(string? value)
    {
        var reason = value?.Trim();
        if (DriverProfileValidation.ReasonError(reason) is {} error)
            throw FieldValidation("Reason", error);
        return reason!;
    }

    private static string GenerateTemporaryPassword()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@$%";
        return string.Create(20, alphabet, static (buffer, characters) =>
        {
            for (var i = 0; i < buffer.Length; i++)
                buffer[i] = characters[RandomNumberGenerator.GetInt32(characters.Length)];
        });
    }

    private async Task RevokeActiveRefreshTokensAsync(long accountId, DateTimeOffset now, string reason, CancellationToken cancellationToken) =>
        await _db.RefreshTokens.Where(token => token.AccountId == accountId && token.RevokedAt == null)
            .ExecuteUpdateAsync(update => update
                .SetProperty(token => token.RevokedAt, now)
                .SetProperty(token => token.RevokeReason, reason), cancellationToken);

    private async Task LoadDriverReferencesAsync(Driver driver, CancellationToken cancellationToken)
    {
        await _db.Entry(driver).Reference(row => row.Account).LoadAsync(cancellationToken);
        await _db.Entry(driver).Reference(row => row.VehicleType).LoadAsync(cancellationToken);
    }

    private static DriverDetailResponse MapDetail(Driver driver, bool hasUnfinishedTrip) => new(
        driver.Id,
        driver.DriverCode,
        driver.AccountId,
        driver.Account.Username,
        ToCode(driver.Account.Status),
        driver.Account.MustChangePassword,
        driver.Account.TemporaryPasswordExpiresAt,
        driver.FullName,
        driver.Phone,
        driver.Email,
        driver.LicenseNumber,
        driver.LicenseExpiresAt,
        ToCode(driver.EmploymentStatus),
        driver.HiredAt,
        driver.TerminatedAt,
        driver.VehicleTypeId,
        driver.VehicleType?.Code,
        driver.VehicleType?.Name,
        hasUnfinishedTrip,
        driver.CreatedAt,
        driver.UpdatedAt);

    private static string ToCode<TEnum>(TEnum value) where TEnum : struct, Enum =>
        Regex.Replace(value.ToString(), "([a-z0-9])([A-Z])", "$1_$2").ToUpperInvariant();

    private static bool TryParseAccountStatus(string? value, out AccountStatus status) =>
        TryParseEnumCode(value, out status);

    private static bool TryParseEmploymentStatus(string? value, out DriverEmploymentStatus status) =>
        TryParseEnumCode(value, out status);


    private static bool TryParseEnumCode<TEnum>(string? value, out TEnum parsed)
        where TEnum : struct, Enum
    {
        var normalized = value?.Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal);
        return Enum.TryParse(normalized, true, out parsed) && Enum.IsDefined(parsed);
    }

    private static DateOnly LocalDate(DateTimeOffset now) =>
        DateOnly.FromDateTime(now.ToOffset(TimeSpan.FromHours(7)).DateTime);

    private static bool TryGetPostgresException(DbUpdateException exception, out PostgresException postgresException)
    {
        postgresException = (exception.GetBaseException() as PostgresException)!;
        return postgresException is not null;
    }

    private static Exception MapPostgresWriteError(PostgresException exception) => exception.ConstraintName switch
    {
        "ux_accounts_username" => new ConflictException("Email này đã được dùng làm username."),
        "drivers_phone_key" => new ConflictException("Số điện thoại đã được sử dụng."),
        "ux_drivers_email" => new ConflictException("Email liên lạc đã được sử dụng."),
        "ux_drivers_license" => new ConflictException("Số giấy phép lái xe đã được sử dụng."),
        "ux_drivers_code" => new ConflictException("Không thể cấp mã Driver duy nhất. Vui lòng thử lại."),
        _ => new ConflictException("Dữ liệu Driver vừa được thay đổi hoặc bị trùng. Vui lòng tải lại và thử lại.")
    };
}
