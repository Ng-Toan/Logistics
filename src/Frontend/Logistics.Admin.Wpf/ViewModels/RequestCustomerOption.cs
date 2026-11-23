using Logistics.Contracts.Customers;
using Logistics.Contracts.Staff;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed record RequestCustomerOption(long Id, string CustomerCode, string CustomerName,
    bool Eligible, string Phone = "", string Email = "", bool? IsActive = null, bool? IsEmailVerified = null)
{
    public static RequestCustomerOption FromCustomer(CustomerResponse customer) =>
        new(customer.Id, customer.CustomerCode, customer.CustomerName,
            customer.IsActive && customer.IsEmailVerified, customer.Phone, customer.Email, customer.IsActive, customer.IsEmailVerified);

    public static RequestCustomerOption FromLookup(CustomerLookupItem customer) =>
        new(customer.Id, customer.Code, customer.Name, customer.EligibleForRequest, customer.Phone, customer.Email);
}
