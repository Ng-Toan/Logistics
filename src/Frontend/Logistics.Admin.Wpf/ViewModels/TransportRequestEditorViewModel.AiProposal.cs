using System.Globalization;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed partial class TransportRequestEditorViewModel
{
    private bool _proposalCapture;
    private bool _proposalParseFailed;
    private CreateTransportRequestDraftRequest? _proposalSource;
    public async Task InitializeProposalAsync(CreateTransportRequestDraftRequest p, CancellationToken ct)
    {
        await InitializeAsync(cancellationToken: ct);
        if (!_initialized || ct.IsCancellationRequested) return;
        _proposalSource = p;
        SelectedCustomerId = p.CustomerId;
        RequestedPickupText = FormatEditorTime(p.RequestedPickupAt);
        RequestedDeliveryText = FormatEditorTime(p.RequestedDeliveryAt);
        Stops.Clear();
        foreach (var s in p.Stops)
        {
            var item = new TransportRequestStopEditorItem { ClientKey = s.ClientKey, StopType = s.StopType,
                SequenceNumber = s.SequenceNumber, HandlingProvider = s.HandlingProvider, ContactName = s.ContactName, ContactPhone = s.ContactPhone,
                Address = s.Address, LatitudeText = Number(s.Latitude), LongitudeText = Number(s.Longitude), Note = s.Note ?? "" };
            if (s.LocationConfirmationToken is { } receipt) item.SetLocationReceipt(receipt);
            Stops.Add(item);
        }
        CargoLots.Clear();
        foreach (var l in p.CargoLots)
            CargoLots.Add(new TransportRequestCargoEditorItem { ClientKey = l.ClientKey, CargoName = l.CargoName, Unit = l.Unit,
                QuantityText = Number(l.Quantity), WeightKgText = Number(l.WeightKg),
                DeclaredValueText = Number(l.DeclaredValue), HandlingNote = l.HandlingNote ?? "",
                PickupStopKey = l.PickupStopKey, DeliveryStopKey = l.DeliveryStopKey });
        SelectedStop = Stops.FirstOrDefault(); SelectedLot = CargoLots.FirstOrDefault();
        ObserveRows(); MarkClean(); NotifyEditorStateChanged(); NotifyUx();
        StatusMessage = "Đề xuất AI chưa lưu thành yêu cầu. Lưu thay đổi để quay lại bản xem trước và xác nhận.";
    }
    private static string Number(decimal? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";
    public CreateTransportRequestDraftRequest? CaptureProposal()
    {
        ClearValidation();
        _proposalCapture = true; _proposalParseFailed = false;
        try
        {
            var input = BuildDraftInput(allowIncompleteProposal: true) as CreateTransportRequestDraftRequest;
            if (_proposalParseFailed || Stops.Any(s => !string.IsNullOrWhiteSpace(s.SequenceText) && !int.TryParse(s.SequenceText, out _)))
            { StatusMessage = "Sửa giá trị số/ngày giờ không đọc được trước khi cập nhật; các dòng còn thiếu vẫn được giữ."; return null; }
            return input;
        }
        finally { _proposalCapture = false; }
    }
}
