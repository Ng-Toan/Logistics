using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class Supplier
{
    // 1. supplier_id
    public long Id { get; set; }

    // 2. supplier_code
    public string SupplierCode { get; set; } = string.Empty;

    // 3. supplier_name
    public string SupplierName { get; set; } = string.Empty;

    // 4. contact_name
    public string? ContactName { get; set; }

    // 5. phone
    public string Phone { get; set; } = string.Empty;

    // 6. email
    public string? Email { get; set; }

    // 7. address
    public string Address { get; set; } = string.Empty;

    // 8. status
    public SupplierStatus Status { get; set; } = SupplierStatus.Active;

    // 9. row_version
    public long RowVersion { get; set; }

    // 10. created_at
    public DateTimeOffset CreatedAt { get; set; }

    // 11. updated_at
    public DateTimeOffset UpdatedAt { get; set; }

    // Navigation property
    public ICollection<RequestStop> RequestStops { get; set; }
        = new List<RequestStop>();
}