namespace Logistics.Api.Realtime;

internal static class RealtimeGroups
{
    public static string TripAdmin(long tripId) => $"trip:{tripId}:admin";
    public static string TripDriver(long tripId, long accountId) => $"trip:{tripId}:driver:{accountId}";
    public static string DriverAccount(long accountId) => $"driver-account:{accountId}";
}
