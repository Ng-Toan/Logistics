namespace Logistics.Contracts.Staff;

public sealed record CustomerLookupItem(long Id, string Code, string Name, bool EligibleForRequest,
    string Phone = "", string Email = "");
