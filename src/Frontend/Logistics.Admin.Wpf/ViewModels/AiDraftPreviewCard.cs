using System.Globalization;
using Logistics.Contracts.AiAssistant;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed record AiPreviewPoint(string Heading, string Address, string Contact, string Position, string Technical,
    IReadOnlyList<string> Issues, bool ShowAddress = false);
public sealed record AiPreviewCargo(string Heading, string Quantity, string Weight, string Journey, IReadOnlyList<string> Issues);

// Presentation only. Readiness and stable point/lot identity come from the backend.
public sealed class AiDraftPreviewCard(AiProposalResponse proposal)
{
    private static string Time(DateTimeOffset? at) => at?.ToOffset(TimeSpan.FromHours(7))
        .ToString("dd/MM/yyyy HH:mm 'UTC+7'", CultureInfo.InvariantCulture) ?? "Chưa có";
    private string Point(Guid key) => proposal.Payload.Stops.SingleOrDefault(s => s.ClientKey == key) is { } s
        ? $"{(s.StopType == "PICKUP" ? "Lấy" : "Giao")} {s.SequenceNumber} · {s.Address}" : "Chưa liên kết điểm";
    private IReadOnlyList<string> Issues(string prefix) => proposal.Validation.Issues.Where(i =>
        i.Field.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase) || i.Field.Equals(prefix, StringComparison.OrdinalIgnoreCase))
        .Select(i => AiDraftIssuePresentation.Describe(i, proposal.Payload)).Distinct().ToArray();
    public string Pickup => "Giờ lấy mong muốn: " + Time(proposal.Payload.RequestedPickupAt);
    public string Delivery => "Giờ giao mong muốn: " + Time(proposal.Payload.RequestedDeliveryAt);
    public string Weight => proposal.Payload.CargoLots.Count > 0 && proposal.Payload.CargoLots.All(l => l.WeightKg > 0)
        ? $"Tổng khối lượng: {proposal.Payload.CargoLots.Sum(l => l.WeightKg):0.###} kg" : "Tổng kg chưa đầy đủ · cần bổ sung khối lượng từng lô";
    public string Readiness => proposal.Validation.CanCreateDraft ? "Đủ dữ kiện tạo nháp. Chưa gửi duyệt, chưa phân công." :
        $"Cần bổ sung {proposal.Validation.Issues.Select(i => (i.Field, i.Message)).Distinct().Count()} mục trước khi tạo nháp.";
    public IReadOnlyList<AiPreviewPoint> Points => proposal.Payload.Stops.Select((s, i) => new AiPreviewPoint(
        $"{(s.StopType == "PICKUP" ? "Lấy" : "Giao")} {s.SequenceNumber} · {s.Address.Split(',')[0]}", s.Address,
        $"{s.ContactName} · {s.ContactPhone} · {Logistics.Contracts.Quotations.HandlingProviderLabels.Describe(s.HandlingProvider)}", string.IsNullOrEmpty(s.LocationConfirmationToken) ? "Chưa xác nhận vị trí" : "Đã xác nhận vị trí",
        $"Tọa độ: {s.Latitude}, {s.Longitude}" + (string.IsNullOrWhiteSpace(s.Note) ? "" : "\n" + s.Note), Issues($"Stops[{i}]"), true)).ToArray();
    public IReadOnlyList<AiPreviewCargo> Cargo => proposal.Payload.CargoLots.Select((l, i) => new AiPreviewCargo(
        l.CargoName, $"{l.Quantity} {l.Unit}", l.WeightKg is > 0 ? $"Tổng {l.WeightKg:0.###} kg" : "Chưa có tổng kg",
        Point(l.PickupStopKey) + " → " + Point(l.DeliveryStopKey), Issues($"CargoLots[{i}]"))).ToArray();
    public IReadOnlyList<string> OtherIssues => proposal.Validation.Issues.Where(i => !i.Field.StartsWith("Stops[", StringComparison.OrdinalIgnoreCase)
        && !i.Field.StartsWith("CargoLots[", StringComparison.OrdinalIgnoreCase)).Select(i => AiDraftIssuePresentation.Describe(i, proposal.Payload))
        .Concat(proposal.Validation.Warnings).Distinct().ToArray();
}
