namespace Logistics.Domain.Entities;

public class VehicleType   //Ánh xạ với bảng VehicleTypes trong database
{
    public long Id { get; set; }

    public string Code { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public decimal MaximumWeightKg { get; set; }

    // Required by the existing database schema; never used in current capacity decisions.
    public decimal MaximumVolumeM3 { get; set; }

    public string? Description { get; set; }

    public bool IsActive { get; set; } = true;

    public long RowVersion { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public ICollection<Driver> Drivers { get; set; } = new List<Driver>();  //Navigation property
}
