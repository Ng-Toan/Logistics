using Logistics.Contracts.Staff;

namespace Logistics.Application.Staff;

public interface IStaffCustomerLookup
{
    Task<IReadOnlyList<CustomerLookupItem>> SearchAsync(string? search, CancellationToken ct);
}
