namespace Logistics.Contracts.Drivers;

public sealed class CreateDriverRequest
{
    public string TemporaryPassword { get; init; } = string.Empty;
    public string FullName { get; init; } = string.Empty;
    public string Phone { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;
    public string LicenseNumber { get; init; } = string.Empty;
    public DateOnly LicenseExpiresAt { get; init; }
    public long? VehicleTypeId { get; init; }
    public DateOnly? HiredAt { get; init; }
}

public sealed class UpdateDriverRequest
{
    public string FullName { get; init; } = string.Empty;
    public string Phone { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;
    public string LicenseNumber { get; init; } = string.Empty;
    public DateOnly LicenseExpiresAt { get; init; }
    public long? VehicleTypeId { get; init; }
    public string EmploymentStatus { get; init; } = "ACTIVE";
    public DateOnly? HiredAt { get; init; }
}

public sealed class SetDriverReadinessRequest
{
    public bool IsReady { get; init; }
}

public sealed class UnlockDriverAccountRequest
{
    public string Reason { get; init; } = string.Empty;
}

public sealed class LockDriverAccountRequest
{
    public string Reason { get; init; } = string.Empty;
}

public sealed record DriverListItemResponse(
    long Id,
    string DriverCode,
    string FullName,
    string Phone,
    string? Email,
    string LicenseNumber,
    DateOnly LicenseExpiresAt,
    string EmploymentStatus,
    string Readiness,
    long? VehicleTypeId,
    string? VehicleTypeCode,
    string? VehicleTypeName,
    string Username,
    string AccountStatus,
    bool MustChangePassword,
    DateTimeOffset? TemporaryPasswordExpiresAt,
    bool HasUnfinishedTrip);

public sealed record DriverDetailResponse(
    long Id,
    string DriverCode,
    long AccountId,
    string Username,
    string AccountStatus,
    bool MustChangePassword,
    DateTimeOffset? TemporaryPasswordExpiresAt,
    string FullName,
    string Phone,
    string? Email,
    string LicenseNumber,
    DateOnly LicenseExpiresAt,
    string EmploymentStatus,
    DateOnly? HiredAt,
    DateOnly? TerminatedAt,
    string Readiness,
    long? VehicleTypeId,
    string? VehicleTypeCode,
    string? VehicleTypeName,
    bool HasUnfinishedTrip,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record DriverCreatedResponse(DriverDetailResponse Driver);

public sealed record MyDriverProfileResponse(
    string DriverCode,
    string Username,
    string FullName,
    string Phone,
    string? Email,
    string LicenseNumber,
    DateOnly LicenseExpiresAt,
    string EmploymentStatus,
    string Readiness,
    string? VehicleTypeCode,
    string? VehicleTypeName);

public sealed record DriverAccountActionResponse(
    DriverDetailResponse Driver,
    string? NewTemporaryPassword);

public sealed record VehicleTypeOptionResponse(
    long Id,
    string Code,
    string Name,
    decimal MaximumWeightKg,
    decimal MaximumVolumeM3);
