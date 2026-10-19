namespace Logistics.Infrastructure.Drivers;

public sealed class DriverAccountOptions
{
    public const string SectionName = "DriverAccounts";

    public int TemporaryPasswordHours { get; init; } = 24;
}
