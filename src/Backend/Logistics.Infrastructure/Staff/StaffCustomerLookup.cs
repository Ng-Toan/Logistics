using Logistics.Application.Common.Exceptions;
using Logistics.Application.Staff;
using Logistics.Contracts.Staff;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Staff;

internal sealed class StaffCustomerLookup(LogisticsDbContext db, TimeProvider clock) : IStaffCustomerLookup
{
    public async Task<IReadOnlyList<CustomerLookupItem>> SearchAsync(string? search, CancellationToken ct)
    {
        var term = search?.Trim().ToLowerInvariant();
        if (term?.Length > 250) throw new BadRequestException("Từ khóa quá dài.");
        var now = clock.GetUtcNow();
        var query = db.Customers.AsNoTracking();
        if (!string.IsNullOrEmpty(term))
            query = query.Where(c => c.CustomerCode.ToLower().Contains(term) || c.CustomerName.ToLower().Contains(term)
                || c.Phone.Contains(term) || c.Email.ToLower().Contains(term));

        var customers = await query.OrderByDescending(c => c.IsActive && c.EmailVerifiedAt != null)
            .ThenBy(c => c.CustomerCode).Take(50)
            .Select(c => new
            {
                c.Id,
                c.CustomerCode,
                c.CustomerName,
                EligibleForRequest = c.IsActive && c.EmailVerifiedAt != null,
                c.Phone,
                c.Email,
                c.IsRegular
            })
            .ToArrayAsync(ct);

        var regularIds = customers.Where(c => c.IsRegular).Select(c => c.Id).ToArray();
        var activeAgreements = regularIds.Length == 0
            ? []
            : await db.CustomerFrameworkAgreements.AsNoTracking()
                .Where(a => regularIds.Contains(a.CustomerId)
                    && a.Status == FrameworkAgreementStatus.Active
                    && a.EffectiveFrom <= now
                    && now < a.EffectiveTo)
                .Select(a => new { a.CustomerId, a.Id, a.AgreementNumber, a.EffectiveTo })
                .ToArrayAsync(ct);

        var byCustomer = activeAgreements
            .GroupBy(a => a.CustomerId)
            .ToDictionary(g => g.Key, g => g.First());

        return customers.Select(c =>
        {
            byCustomer.TryGetValue(c.Id, out var agreement);
            return new CustomerLookupItem(
                c.Id,
                c.CustomerCode,
                c.CustomerName,
                c.EligibleForRequest,
                c.Phone,
                c.Email,
                c.IsRegular,
                agreement?.Id,
                agreement?.AgreementNumber,
                agreement?.EffectiveTo);
        }).ToArray();
    }
}
