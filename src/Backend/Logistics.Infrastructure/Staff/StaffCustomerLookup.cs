using Logistics.Application.Common.Exceptions;
using Logistics.Application.Staff;
using Logistics.Contracts.Staff;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Staff;

internal sealed class StaffCustomerLookup(LogisticsDbContext db) : IStaffCustomerLookup
{
    public async Task<IReadOnlyList<CustomerLookupItem>> SearchAsync(string? search, CancellationToken ct)
    {
        var term = search?.Trim().ToLowerInvariant();
        if (term?.Length > 250) throw new BadRequestException("Từ khóa quá dài.");
        var query = db.Customers.AsNoTracking();
        if (!string.IsNullOrEmpty(term))
            query = query.Where(c => c.CustomerCode.ToLower().Contains(term) || c.CustomerName.ToLower().Contains(term)
                || c.Phone.Contains(term) || c.Email.ToLower().Contains(term));
        return await query.OrderByDescending(c => c.IsActive && c.EmailVerifiedAt != null)
            .ThenBy(c => c.CustomerCode).Take(50)
            .Select(c => new CustomerLookupItem(c.Id, c.CustomerCode, c.CustomerName,
                c.IsActive && c.EmailVerifiedAt != null, c.Phone, c.Email))
            .ToArrayAsync(ct);
    }
}
