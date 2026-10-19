using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Logistics.Application.Abstractions.Drivers;
using Logistics.Application.Authentication.Abstractions;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Drivers;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure.Drivers;

internal sealed class DriverManagementService : IDriverManagementService
{
    private static readonly Regex PhonePattern = new(@"^\+?[0-9]{9,15}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private readonly LogisticsDbContext _db;
    private readonly IPasswordHasher _passwordHasher;
    private readonly TimeProvider _timeProvider;
    private readonly DriverAccountOptions _accountOptions;

    public DriverManagementService(LogisticsDbContext db, IPasswordHasher passwordHasher, TimeProvider timeProvider,
        IOptions<DriverAccountOptions> accountOptions)
    {
        _db = db;
        _passwordHasher = passwordHasher;
        _timeProvider = timeProvider;
        _accountOptions = accountOptions.Value;
    }

    public async Task<IReadOnlyList<DriverListItemResponse>> GetDriversAsync(
        string? search,
        string? accountStatus,
        string? employmentStatus,
        string? readiness,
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
        if (TryParseReadiness(readiness, out var parsedReadiness))
            query = query.Where(driver => driver.Readiness == parsedReadiness);
        if (vehicleTypeId is not null)
            query = query.Where(driver => driver.VehicleTypeId == vehicleTypeId);

        var rows = await query.OrderBy(driver => driver.DriverCode).ToListAsync(cancellationToken);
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
            ToCode(driver.Readiness),
            driver.VehicleTypeId,
            driver.VehicleType?.Code,
            driver.VehicleType?.Name,
            driver.Account.Username,
            ToCode(driver.Account.Status),
            driver.Account.MustChangePassword,
            driver.Account.TemporaryPasswordExpiresAt,
            assigned.Contains(driver.Id))).ToArray();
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
            ToCode(driver.Readiness),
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
                TemporaryPasswordExpiresAt = now.AddHours(_accountOptions.TemporaryPasswordHours),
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
                Phone = request.Phone.Trim(),
                Email = request.Email.Trim(),
                LicenseNumber = request.LicenseNumber.Trim(),
                LicenseExpiresAt = request.LicenseExpiresAt,
                EmploymentStatus = DriverEmploymentStatus.Active,
                Readiness = DriverReadinessStatus.NotReady,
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
        await ValidateVehicleTypeAsync(request.VehicleTypeId, cancellationToken);
        if (!TryParseEmploymentStatus(request.EmploymentStatus, out var employmentStatus))
            throw FieldValidation(nameof(request.EmploymentStatus), "Trạng thái việc làm không hợp lệ.");

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var driver = await LockDriverAsync(driverId, cancellationToken);
            var account = await LockAccountAsync(driver.AccountId, cancellationToken);
            var hasUnfinishedTrip = await HasUnfinishedTripAsync(driver.Id, cancellationToken);
            var operationalChange = driver.VehicleTypeId != request.VehicleTypeId
                || driver.EmploymentStatus != employmentStatus;
            if (hasUnfinishedTrip && operationalChange)
                throw new BusinessRuleException("Không thể đổi loại xe hoặc trạng thái việc làm khi Driver còn chuyến chưa xử lý xong.");
            if (driver.EmploymentStatus == DriverEmploymentStatus.Terminated
                && employmentStatus != DriverEmploymentStatus.Terminated)
                throw new BusinessRuleException("Không thể chuyển Driver đã TERMINATED trở lại trạng thái làm việc.");

            var wasTerminated = driver.EmploymentStatus == DriverEmploymentStatus.Terminated;
            driver.FullName = request.FullName.Trim();
            driver.Phone = request.Phone.Trim();
            driver.Email = request.Email.Trim();
            driver.LicenseNumber = request.LicenseNumber.Trim();
            driver.LicenseExpiresAt = request.LicenseExpiresAt;
            driver.VehicleTypeId = request.VehicleTypeId;
            driver.EmploymentStatus = employmentStatus;
            driver.HiredAt = request.HiredAt;
            if (employmentStatus != DriverEmploymentStatus.Active)
                driver.Readiness = DriverReadinessStatus.NotReady;
            if (employmentStatus == DriverEmploymentStatus.Terminated && !wasTerminated)
                driver.TerminatedAt = LocalDate(_timeProvider.GetUtcNow());
            else if (employmentStatus != DriverEmploymentStatus.Terminated)
                driver.TerminatedAt = null;
            if (driver.VehicleTypeId is null || account.Status == AccountStatus.Locked)
                driver.Readiness = DriverReadinessStatus.NotReady;
            if (employmentStatus == DriverEmploymentStatus.Terminated && driver.HiredAt is null)
                throw FieldValidation(nameof(request.HiredAt), "Cần ngày tuyển dụng trước khi chuyển Driver sang TERMINATED.");
            if (employmentStatus == DriverEmploymentStatus.Terminated
                && driver.TerminatedAt is { } terminatedAt
                && driver.HiredAt is { } hiredAt
                && terminatedAt < hiredAt)
                throw FieldValidation(nameof(request.HiredAt), "Ngày tuyển dụng không được sau ngày chấm dứt.");
            driver.UpdatedAt = _timeProvider.GetUtcNow();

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
        driver.Readiness = DriverReadinessStatus.NotReady;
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
        account.TemporaryPasswordExpiresAt = now.AddHours(_accountOptions.TemporaryPasswordHours);
        account.PasswordChangedAt = now;
        account.FailedLoginCount = 0;
        account.LockoutEndAt = null;

        account.Status = AccountStatus.Active;
        account.UpdatedAt = now;
        driver.Readiness = DriverReadinessStatus.NotReady;
        driver.UpdatedAt = now;
        await RevokeActiveRefreshTokensAsync(account.Id, now, "Admin mở khóa Account Driver.", cancellationToken);
        AddAudit(adminAccountId, "DRIVER_ACCOUNT_UNLOCKED", driver.Id,
            "Admin mở khóa Account và cấp mật khẩu tạm mới.", now, reason);
        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await LoadDriverReferencesAsync(driver, cancellationToken);
        return new DriverAccountActionResponse(MapDetail(driver, await HasUnfinishedTripAsync(driver.Id, cancellationToken)), issuedPassword);
    }

    public async Task<DriverDetailResponse> SetDriverReadinessAsync(
        long driverId,
        bool isReady,
        long adminAccountId,
        CancellationToken cancellationToken = default) =>
        await SetReadinessCoreAsync(driverId, isReady, adminAccountId, AuditActorType.Admin, cancellationToken);

    public async Task<DriverDetailResponse> SetMyReadinessAsync(
        long driverAccountId,
        bool isReady,
        CancellationToken cancellationToken = default)
    {
        var driverId = await _db.Drivers.AsNoTracking()
            .Where(driver => driver.AccountId == driverAccountId)
            .Select(driver => driver.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (driverId == 0)
            throw new NotFoundException("Không tìm thấy hồ sơ Driver của tài khoản đang đăng nhập.");
        return await SetReadinessCoreAsync(driverId, isReady, driverAccountId, AuditActorType.Driver, cancellationToken);
    }

    private async Task<DriverDetailResponse> SetReadinessCoreAsync(
        long driverId,
        bool isReady,
        long actorAccountId,
        AuditActorType actorType,
        CancellationToken cancellationToken)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        var driver = await LockDriverAsync(driverId, cancellationToken);
        var account = await LockAccountAsync(driver.AccountId, cancellationToken);
        if (isReady)
        {
            if (driver.VehicleTypeId is null)
                throw new BusinessRuleException("Chưa thể chuyển READY vì Driver chưa được gán loại xe.");
            if (!await _db.VehicleTypes.AnyAsync(type => type.Id == driver.VehicleTypeId && type.IsActive, cancellationToken))
                throw new BusinessRuleException("Loại xe đã ngừng hoạt động nên Driver không thể chuyển READY.");
            if (driver.EmploymentStatus != DriverEmploymentStatus.Active)
                throw new BusinessRuleException("Chỉ Driver có trạng thái việc làm ACTIVE mới được chuyển READY.");
            if (account.Status != AccountStatus.Active)
                throw new BusinessRuleException("Account đang bị khóa nên Driver không thể chuyển READY.");
            if (account.MustChangePassword)
                throw new BusinessRuleException("Driver phải đổi mật khẩu tạm trước khi chuyển READY.");
            if (await HasUnfinishedTripAsync(driver.Id, cancellationToken))
                throw new BusinessRuleException("Driver còn chuyến chưa xử lý xong nên không thể chuyển READY.");
        }

        var now = _timeProvider.GetUtcNow();
        driver.Readiness = isReady ? DriverReadinessStatus.Ready : DriverReadinessStatus.NotReady;
        driver.UpdatedAt = now;
        AddAudit(actorAccountId, isReady ? "DRIVER_SET_READY" : "DRIVER_SET_NOT_READY", driver.Id,
            actorType == AuditActorType.Admin
                ? (isReady ? "Admin chuyển Driver sang READY." : "Admin chuyển Driver sang NOT_READY.")
                : (isReady ? "Driver chuyển sang READY." : "Driver chuyển sang NOT_READY."),
            now, actorType: actorType);
        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await LoadDriverReferencesAsync(driver, cancellationToken);
        return MapDetail(driver, await HasUnfinishedTripAsync(driver.Id, cancellationToken));
    }

    public async Task<IReadOnlyList<VehicleTypeOptionResponse>> GetVehicleTypeOptionsAsync(CancellationToken cancellationToken = default) =>
        await _db.VehicleTypes.AsNoTracking()
            .Where(type => type.IsActive)
            .OrderBy(type => type.Name)
            .Select(type => new VehicleTypeOptionResponse(type.Id, type.Code, type.Name, type.MaximumWeightKg, type.MaximumVolumeM3))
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

    private static void ValidateCreateRequest(CreateDriverRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        AddStringError(errors, nameof(request.TemporaryPassword), request.TemporaryPassword, 12, 128, "Mật khẩu tạm phải có từ 12 đến 128 ký tự.");
        ValidateProfileFields(request.FullName, request.Phone, request.Email, request.LicenseNumber, errors);
        if (request.Email?.Trim().Length > 100 && !errors.ContainsKey(nameof(Driver.Email)))
            errors[nameof(Driver.Email)] = ["Email dùng làm username khi tạo Driver nên tối đa 100 ký tự."];
        if (errors.Count > 0)
            throw new ValidationException(errors);
    }

    private static void ValidateUpdateRequest(UpdateDriverRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        ValidateProfileFields(request.FullName, request.Phone, request.Email, request.LicenseNumber, errors);
        if (errors.Count > 0)
            throw new ValidationException(errors);
    }

    private static void ValidateProfileFields(string fullName, string phone, string? email, string licenseNumber, Dictionary<string, string[]> errors)
    {
        AddStringError(errors, nameof(Driver.FullName), fullName, 2, 200, "Họ tên phải có từ 2 đến 200 ký tự.");
        var normalizedPhone = phone.Trim();
        if (!PhonePattern.IsMatch(normalizedPhone))
            errors[nameof(Driver.Phone)] = ["Số điện thoại phải có 9–15 chữ số và chỉ có thể bắt đầu bằng dấu +."];
        var normalizedEmail = email?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedEmail) || normalizedEmail.Length > 255
            || !MailAddress.TryCreate(normalizedEmail, out var address)
            || !string.Equals(address.Address, normalizedEmail, StringComparison.OrdinalIgnoreCase))
            errors[nameof(Driver.Email)] = ["Email liên lạc là bắt buộc, phải đúng định dạng và tối đa 255 ký tự."];
        if (string.IsNullOrWhiteSpace(licenseNumber) || licenseNumber.Trim().Length > 50)
            errors[nameof(Driver.LicenseNumber)] = ["Số giấy phép lái xe là bắt buộc và tối đa 50 ký tự."];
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
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 500)
            throw FieldValidation("Reason", "Vui lòng nhập lý do (tối đa 500 ký tự).");
        return reason;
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
        ToCode(driver.Readiness),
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

    private static bool TryParseReadiness(string? value, out DriverReadinessStatus status) =>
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
