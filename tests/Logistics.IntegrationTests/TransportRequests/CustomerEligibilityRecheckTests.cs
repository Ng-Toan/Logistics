using Logistics.Application.Common.Exceptions;
using Logistics.Application.Customers;
using Logistics.Domain.Entities;
using Logistics.IntegrationTests.Geospatial;
using Logistics.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.IntegrationTests.TransportRequests;

// Exercises the actual shared guard against isolated InMemory data, not PostgreSQL locking.
public sealed class CustomerEligibilityRecheckTests
{
    [Fact]
    public async Task Guard_ReadsCurrentCustomerStateInsteadOfEarlierUiSnapshot()
    {
        using var factory = new GeoApiTests.GeoFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<ICustomerService>();
        var customer = new Customer { Id = 991, CustomerCode = "Fixture", CustomerName = "Fixture",
            Email = "fixture@example.invalid", Phone = "0901234567", IsActive = true, EmailVerifiedAt = DateTimeOffset.UtcNow };
        db.Customers.Add(customer); await db.SaveChangesAsync();
        await service.EnsureEligibleForRequestAsync(customer.Id);
        customer.IsActive = false; await db.SaveChangesAsync();
        await Assert.ThrowsAsync<BadRequestException>(() => service.EnsureEligibleForRequestAsync(customer.Id));
        customer.IsActive = true; customer.EmailVerifiedAt = null; await db.SaveChangesAsync();
        await Assert.ThrowsAsync<BadRequestException>(() => service.EnsureEligibleForRequestAsync(customer.Id));
        await Assert.ThrowsAsync<NotFoundException>(() => service.EnsureEligibleForRequestAsync(999999));
    }
}
