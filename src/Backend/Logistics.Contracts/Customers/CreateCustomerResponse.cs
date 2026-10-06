namespace Logistics.Contracts.Customers;

public sealed record CreateCustomerResponse(
    CustomerResponse Customer,
    bool VerificationEmailSent,
    string Message);