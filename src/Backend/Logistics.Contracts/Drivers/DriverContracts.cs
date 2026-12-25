using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.Drivers;

public sealed class CreateDriverRequest : IValidatableObject
{
    public string TemporaryPassword { get; init; } = string.Empty;
    public string FullName { get; init; } = string.Empty;
    public string Phone { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;
    public string LicenseNumber { get; init; } = string.Empty;
    public DateOnly LicenseExpiresAt { get; init; }
    public long? VehicleTypeId { get; init; }
    public DateOnly? HiredAt { get; init; }
    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        foreach(var error in DriverProfileValidation.Results(DriverProfileValidation.Validate(FullName,Phone,Email,LicenseNumber,true)))yield return error;
        if(DriverProfileValidation.NewDriverVehicleError(VehicleTypeId) is {} vehicleError)
            yield return new ValidationResult(vehicleError,[nameof(VehicleTypeId)]);
        var clock=context.GetService(typeof(TimeProvider)) as TimeProvider??TimeProvider.System;
        if(DriverProfileValidation.ExpiryError(LicenseExpiresAt,DriverProfileValidation.Today(clock)) is {} message)
            yield return new ValidationResult(message,[nameof(LicenseExpiresAt)]);
    }
}

public sealed class UpdateDriverRequest : IValidatableObject
{
    public string FullName { get; init; } = string.Empty;
    public string Phone { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;
    public string LicenseNumber { get; init; } = string.Empty;
    public DateOnly LicenseExpiresAt { get; init; }
    public long? VehicleTypeId { get; init; }
    public string EmploymentStatus { get; init; } = "ACTIVE";
    public DateOnly? HiredAt { get; init; }
    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        foreach(var error in DriverProfileValidation.Results(DriverProfileValidation.Validate(FullName,Phone,Email,LicenseNumber,false)))yield return error;
        if(LicenseExpiresAt==default)yield return new ValidationResult("Vui lòng chọn ngày hết hạn giấy phép lái xe.",[nameof(LicenseExpiresAt)]);
    }
}

public sealed class UnlockDriverAccountRequest : IValidatableObject
{
    public string Reason { get; init; } = string.Empty;
    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if(DriverProfileValidation.ReasonError(Reason) is {} message)yield return new ValidationResult(message,[nameof(Reason)]);
    }
}

public sealed class LockDriverAccountRequest : IValidatableObject
{
    public string Reason { get; init; } = string.Empty;
    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if(DriverProfileValidation.ReasonError(Reason) is {} message)yield return new ValidationResult(message,[nameof(Reason)]);
    }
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
    long? VehicleTypeId,
    string? VehicleTypeCode,
    string? VehicleTypeName,
    string Username,
    string AccountStatus,
    bool MustChangePassword,
    DateTimeOffset? TemporaryPasswordExpiresAt,
    bool HasUnfinishedTrip)
{
    public decimal? VehicleTypeMaxWeightKg { get; init; }
}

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
    [property: System.Text.Json.Serialization.JsonIgnore] decimal MaximumVolumeM3 = 0);
