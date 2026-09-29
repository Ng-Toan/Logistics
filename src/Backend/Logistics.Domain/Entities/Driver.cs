using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class Driver
{
    public long Id { get; set; }

    public long AccountId { get; set; }

    public long? VehicleTypeId { get; set; }

    public string DriverCode { get; set; } = string.Empty;

    public string FullName { get; set; } = string.Empty;

    public string Phone { get; set; } = string.Empty;

    public string? Email { get; set; }

    public string LicenseNumber { get; set; } = string.Empty;

    public DateOnly LicenseExpiresAt { get; set; }

    public DriverEmploymentStatus EmploymentStatus { get; set; }
        = DriverEmploymentStatus.Active;

    public DriverReadinessStatus Readiness { get; set; }
        = DriverReadinessStatus.NotReady;

    public DateOnly? HiredAt { get; set; }

    public DateOnly? TerminatedAt { get; set; }

    public long RowVersion { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    // Navigation properties
    public Account Account { get; set; } = null!;

    public VehicleType? VehicleType { get; set; }
}