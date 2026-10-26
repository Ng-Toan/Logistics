using Logistics.Application.Common.Exceptions;
using Logistics.Application.Customers;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.TransportRequests;

public sealed class TransportRequestExcelImportService(TransportRequestExcelParser parser,
    LogisticsDbContext db, ICustomerService customers) : ITransportRequestExcelImportService
{
    public async Task<TransportRequestImportResult> ImportAsync(Stream file, CancellationToken cancellationToken = default)
    {
        var result = await parser.ParseAsync(file, cancellationToken);
        if (result.CustomerCode is not { } code) return result;
        // Same case-sensitive code identity as PostgreSQL's existing customer_code unique key.
        var customer = await db.Customers.AsNoTracking().Where(c => c.CustomerCode == code)
            .Select(c => new ImportCustomer(c.Id, c.CustomerCode, c.CustomerName)).SingleOrDefaultAsync(cancellationToken);
        string? problem = null;
        if (customer is null) problem = "Không tìm thấy mã khách hàng. Admin cần chọn lại khách hàng.";
        else
        {
            try { await customers.EnsureEligibleForRequestAsync(customer.Id, cancellationToken); }
            catch (BadRequestException) { problem = "Khách hàng ngừng sử dụng hoặc email chưa xác minh. Admin cần chọn lại khách hàng."; }
            catch (NotFoundException) { problem = "Khách hàng không còn tồn tại. Admin cần chọn lại khách hàng."; }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (problem is null) result.Customer = customer;
        else result.Issues.Add(new("CustomerNotEligible", "Error", problem, ExcelTemplateV1.RequestSheet,
            result.RequestRow, "Mã khách hàng", "CustomerCode"));
        return result;
    }
}
