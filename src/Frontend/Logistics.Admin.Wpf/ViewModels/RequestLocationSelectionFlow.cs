using System.Security.Cryptography;
using System.Text.Json;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.ViewModels;

public enum LocationSelectionStatus { Cancelled, Stale, Applied }
public sealed record LocationSelectionOutcome(LocationSelectionStatus Status, bool? IsInServiceArea = null);

// Owns the form baseline. Receipts never enter the browser/session presentation data.
public sealed class RequestLocationSelectionFlow
{
    private readonly Func<IEnumerable<TransportRequestStopEditorItem>> _stops;
    private readonly Func<IEnumerable<TransportRequestCargoEditorItem>> _lots;
    private readonly Func<object?>? _context;
    private readonly TransportRequestStopEditorItem[] _members;
    private readonly string _baseline;
    private bool _busy, _applied;
    public RequestStopLocationRequest Request { get; }
    public RequestLocationSelectionFlow(Func<IEnumerable<TransportRequestStopEditorItem>> stops,
        Func<IEnumerable<TransportRequestCargoEditorItem>> lots, Guid? selected = null, Func<object?>? context = null)
    {
        _stops = stops; _lots = lots; _context = context; _members = stops().ToArray(); _baseline = Fingerprint();
        Request = new(_members.Select(s => new RequestMapStop(s.ClientKey, s.Id, s.StopType,
            s.SequenceNumber, s.Address, s.LatitudeText, s.LongitudeText,
            (!string.IsNullOrWhiteSpace(s.LocationConfirmationToken) || s.LocationConfirmedAt.HasValue)
            && RequestMapCoordinates.TryRead(s.LatitudeText, s.LongitudeText, out _, out _))).ToArray(),
            lots().Select(l => new RequestMapCargoLink(l.CargoName, l.PickupStopKey, l.DeliveryStopKey, l.ClientKey)).ToArray(),
            _baseline, selected);
    }
    private string Fingerprint() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        Context = _context?.Invoke(),
        Stops = _stops().Select(s => new { s.ClientKey, s.Id, s.SequenceNumber, s.StopType, s.Address,
            s.LatitudeText, s.LongitudeText, s.LocationConfirmationToken, s.LocationConfirmedAt,
            s.ContactName, s.ContactPhone, s.WindowStartText, s.WindowEndText, s.Note }).ToArray(),
        Lots = _lots().Select(l => new { l.ClientKey, l.Id, l.CargoName, l.PickupStopKey, l.DeliveryStopKey,
            l.QuantityText, l.WeightKgText, l.VolumeM3Text, l.DeclaredValueText, l.Unit, l.HandlingNote }).ToArray()
    })));
    private bool Current() => _members.SequenceEqual(_stops()) && _baseline == Fingerprint();
    public async Task<LocationSelectionOutcome> ConfirmAndApplyAsync(RequestLocationsSelection selection,
        Func<ConfirmRequestLocationRequest, CancellationToken, Task<RequestLocationConfirmationResponse>> confirm,
        CancellationToken cancellationToken = default)
    {
        if (_busy || _applied) return new(LocationSelectionStatus.Stale);
        _busy = true;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Current() || selection.ContextVersion != Request.ContextVersion || selection.Stops is null
                || _members.Length == 0 || selection.Stops.Count != _members.Length
                || selection.Stops.Any(s => s is null)
                || selection.Stops.Select(s => s.ClientKey).Distinct().Count() != _members.Length)
                return new(LocationSelectionStatus.Stale);
            var rows = selection.Stops.ToDictionary(s => s.ClientKey);
            if (_members.Any(s => !rows.ContainsKey(s.ClientKey))) return new(LocationSelectionStatus.Stale);
            bool Keep(TransportRequestStopEditorItem item, RequestStopLocationSelection row) =>
                Request.Stops.Single(s => s.ClientKey == item.ClientKey).HasCurrentConfirmation
                && row.Address?.Trim() == item.Address.Trim()
                && RequestMapCoordinates.TryRead(item.LatitudeText, item.LongitudeText, out var lat, out var lon)
                && lat == row.Latitude && lon == row.Longitude;
            foreach (var item in _members)
            {
                var row = rows[item.ClientKey];
                if (!TransportRequestStopEditorItem.IsValidLocation(row) || row.IsInServiceArea is null
                    || (!Keep(item, row) && !row.AdminConfirmed)) return new(LocationSelectionStatus.Stale);
            }
            var prepared = new List<(TransportRequestStopEditorItem Item, TransportRequestStopEditorItem.LocationState State)>();
            var outside = false;
            foreach (var item in _members)
            {
                var row = rows[item.ClientKey];
                if (Keep(item, row))
                {
                    prepared.Add((item, item.CaptureLocationState())); outside |= row.IsInServiceArea == false; continue;
                }
                var receipt = await confirm(new() { ClientKey = row.ClientKey, Address = row.Address,
                    Latitude = row.Latitude, Longitude = row.Longitude }, cancellationToken).WaitAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (!Current()) return new(LocationSelectionStatus.Stale);
                if (string.IsNullOrWhiteSpace(receipt.Token)) throw new InvalidOperationException("Thiếu xác nhận vị trí.");
                outside |= !receipt.IsInServiceArea;
                prepared.Add((item, new(row.Address.Trim(), row.Latitude.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    row.Longitude.ToString(System.Globalization.CultureInfo.InvariantCulture), receipt.Token, null)));
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!Current()) return new(LocationSelectionStatus.Stale);
            // No await or fallible row validation in the mutation phase; defer all notifications.
            var before = prepared.Select(p => (p.Item, State: p.Item.CaptureLocationState())).ToArray();
            try
            {
                foreach (var p in prepared) p.Item.SetLocationState(p.State);
                foreach (var p in prepared) p.Item.NotifyLocationState();
            }
            catch
            {
                foreach (var p in before) p.Item.SetLocationState(p.State);
                foreach (var p in before) { try { p.Item.NotifyLocationState(); } catch { } }
                throw;
            }
            _applied = true;
            return new(LocationSelectionStatus.Applied, !outside);
        }
        finally { _busy = false; }
    }
}
