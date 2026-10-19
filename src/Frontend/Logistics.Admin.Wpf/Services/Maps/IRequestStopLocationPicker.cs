using System.Windows;
using Logistics.Admin.Wpf.ViewModels;

namespace Logistics.Admin.Wpf.Services.Maps;

public interface IRequestStopLocationPicker
{
    // Keep the dialog open on API failure so the Admin can retry the same edits.
    Task<RequestLocationsSelection?> PickAsync(RequestStopLocationRequest request, Window owner,
        Func<RequestLocationsSelection, CancellationToken, Task<LocationSelectionOutcome>> apply,
        CancellationToken cancellationToken = default);
}
public sealed record RequestStopLocationRequest(IReadOnlyList<RequestMapStop> Stops,
    IReadOnlyList<RequestMapCargoLink> CargoLinks, string ContextVersion, Guid? SelectedClientKey = null);
public sealed record RequestMapStop(Guid ClientKey, long? PersistedId, string StopType,
    int SequenceNumber, string Address, string LatitudeText, string LongitudeText, bool HasCurrentConfirmation = false);
public sealed record RequestMapCargoLink(string CargoName, Guid? PickupStopKey, Guid? DeliveryStopKey, Guid? ClientKey = null);
public sealed record RequestStopLocationSnapshot(Guid ClientKey, string StopType, string Address, string LatitudeText, string LongitudeText);
public sealed record RequestStopLocationSelection(Guid ClientKey, string Address, decimal Latitude, decimal Longitude,
    string? ContextVersion = null, bool AdminConfirmed = false, bool? IsInServiceArea = null);
public sealed record RequestLocationsSelection(string ContextVersion, IReadOnlyList<RequestStopLocationSelection> Stops);
