namespace Logistics.Api;

public static class AuthorizationPolicies
{
    public const string AdminOnly = nameof(AdminOnly);
    public const string AdminOrStaff = nameof(AdminOrStaff);
    public const string DriverOnly = nameof(DriverOnly);
    public const string PasswordChangeOnly = nameof(PasswordChangeOnly);
    public const string AccessTokenOnly = nameof(AccessTokenOnly);
}
