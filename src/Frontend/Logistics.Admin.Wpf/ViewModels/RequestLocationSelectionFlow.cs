using System.Security.Cryptography;
using System.Text.Json;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.ViewModels;

public enum LocationSelectionStatus { Cancelled, Stale, Applied }
public sealed record LocationSelectionOutcome(LocationSelectionStatus Status, bool? IsInServiceArea = null);

// Form integration only. Rendering, search and route previews belong to the supplied Map component.
public static class RequestLocationSelectionFlow
{
    private static RequestStopLocationRequest Capture(TransportRequestStopEditorItem target,
        IEnumerable<TransportRequestStopEditorItem> stops, IEnumerable<TransportRequestCargoEditorItem> lots)
    {
        var request = target.CaptureLocationRequest() with
        {
            Stops = stops.Select(s => new RequestMapStop(s.ClientKey, s.Id, s.StopType, s.SequenceNumber,
                s.Address, s.LatitudeText, s.LongitudeText)).ToArray(),
            CargoLinks = lots.Select(l => new RequestMapCargoLink(l.CargoName, l.PickupStopKey, l.DeliveryStopKey, l.ClientKey)).ToArray()
        };
        return request with { ContextVersion = Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { request.Stops, request.CargoLinks }))) };
    }

    public static async Task<LocationSelectionOutcome> RunAsync(TransportRequestStopEditorItem target,
        Func<IEnumerable<TransportRequestStopEditorItem>> stops,
        Func<IEnumerable<TransportRequestCargoEditorItem>> lots,
        Func<RequestStopLocationRequest, CancellationToken, Task<RequestStopLocationSelection?>> pick,
        Func<ConfirmRequestLocationRequest, CancellationToken, Task<RequestLocationConfirmationResponse>> confirm,
        CancellationToken cancellationToken = default)
    {
        var snapshot = target.CaptureLocationRequest();
        var context = Capture(target, stops(), lots());
        bool Current() => stops().Contains(target) && snapshot == target.CaptureLocationRequest()
            && context.ContextVersion == Capture(target, stops(), lots()).ContextVersion;
        var result = await pick(context, cancellationToken).WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (result is null) return new(LocationSelectionStatus.Cancelled);
        if (!Current() || result.ClientKey != target.ClientKey || result.ContextVersion != context.ContextVersion)
            return new(LocationSelectionStatus.Stale);
        var receipt = await confirm(new() { ClientKey = result.ClientKey, Address = result.Address,
            Latitude = result.Latitude, Longitude = result.Longitude }, cancellationToken).WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Current() || !target.TryApplyLocationSelection(snapshot, result))
            return new(LocationSelectionStatus.Stale);
        target.SetLocationReceipt(receipt.Token);
        return new(LocationSelectionStatus.Applied, receipt.IsInServiceArea);
    }
}
