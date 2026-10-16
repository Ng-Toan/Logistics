using System.Windows;

namespace Logistics.Admin.Wpf.Services.Maps;

/// <summary>
/// Integration boundary for the existing Map component. A null result means Cancel.
/// Implementations must return only after the Admin explicitly confirms a location.
/// </summary>
public interface IRequestStopLocationPicker
{
    Task<RequestStopLocationSelection?> PickAsync(
        RequestStopLocationRequest request,
        Window owner,
        CancellationToken cancellationToken = default);
}

// Text snapshots also allow a new stop whose coordinates have not been entered.
public sealed record RequestStopLocationRequest(
    Guid ClientKey, string StopType, string Address,
    string LatitudeText, string LongitudeText)
{
    public IReadOnlyList<RequestMapStop> Stops { get; init; } = [];
    public IReadOnlyList<RequestMapCargoLink> CargoLinks { get; init; } = [];
    public string ContextVersion { get; init; } = "";
}

public sealed record RequestMapStop(Guid ClientKey, long? PersistedId, string StopType,
    int SequenceNumber, string Address, string LatitudeText, string LongitudeText);
public sealed record RequestMapCargoLink(string CargoName, Guid? PickupStopKey, Guid? DeliveryStopKey,
    Guid? ClientKey = null);

// Coordinates must already fit PostgreSQL numeric(9,6); do not silently round here.
public sealed record RequestStopLocationSelection(
    Guid ClientKey, string Address, decimal Latitude, decimal Longitude,
    string? ContextVersion = null);
