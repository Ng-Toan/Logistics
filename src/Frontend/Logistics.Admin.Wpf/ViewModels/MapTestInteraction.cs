using Logistics.Admin.Wpf.Services.Maps;
namespace Logistics.Admin.Wpf.ViewModels;

public sealed partial class MapTestViewModel
{
    private long _draftRevision, _draftEditSequence, _popupRevision;
    private string? _draftKind;
    private string _draftError = "", _pointError = "", _popupMode = "view";
    private Guid? _popupPointId, _errorPointId, _completedActionId;
    private readonly HashSet<Guid> _handledActions = [];
    private readonly Queue<Guid> _actionOrder = [];
    public string PickupTitle => $"Điểm lấy ({Pickups.Count})";
    public string DeliveryTitle => $"Điểm giao ({Deliveries.Count})";
    public bool HasPickups => Pickups.Count > 0;
    public bool HasDeliveries => Deliveries.Count > 0;
    public void CancelSearchRequest() { if (_disposed) return; CancelSearch(); SearchMessage = "Đã hủy tìm kiếm."; }
    public void OpenPoint(Guid id, string mode = "view", bool focus = true)
    {
        var point = Points.FirstOrDefault(p => p.Id == id);
        if (_disposed || point is null) return;
        CancelPreview(); SelectedPoint = point; _popupPointId = id; _errorPointId = null; _pointError = "";
        _popupMode = mode is "rename" or "delete" or "details" ? mode : "view"; _popupRevision++;
        if (focus) FocusPoint(id); else OnPropertyChanged(nameof(MapSnapshot));
    }
    public async Task HandleMapActionAsync(MapUiAction action)
    {
        if (_disposed || !_handledActions.Add(action.ActionId)) return;
        _actionOrder.Enqueue(action.ActionId);
        if (_actionOrder.Count > 512) _handledActions.Remove(_actionOrder.Dequeue());
        if (action.Action == "toggle-pick") { if (MapPickEnabled) CancelPreview(); else MapPickEnabled = true; return; }
        if (action.Action == "escape") { CancelPreview(); return; }
        if (action.Action.StartsWith("draft-", StringComparison.Ordinal))
        {
            if (Preview?.Id != action.Id || action.Revision != _draftRevision) return;
            if (action.Action == "draft-cancel") { CancelPreview(); return; }
            if (action.Action == "draft-update")
            {
                if (action.Sequence <= _draftEditSequence || action.Name is null || action.Name.Length > 1000 || action.Kind is not (null or "Pickup" or "Delivery")) return;
                _draftEditSequence = action.Sequence; _draftKind = action.Kind; _draftError = ""; PreviewName = action.Name;
            }
            else if (action.Action == "draft-add")
            {
                if (string.IsNullOrWhiteSpace(action.Name) || action.Name.Length > 1000 || action.Kind is not ("Pickup" or "Delivery"))
                    _draftError = "Nhập tên địa điểm và chọn Điểm lấy hoặc Điểm giao.";
                else
                {
                    PreviewName = action.Name; AddPoint(action.Kind == "Pickup" ? MapPointKind.Pickup : MapPointKind.Delivery);
                    if (SelectedPoint is { } added) { ClearPreview(); MapPickEnabled = false; _popupPointId = added.Id; _popupRevision++; _popupMode = "view"; }
                }
            }
        }
        else
        {
            var point = Points.FirstOrDefault(p => p.Id == action.Id);
            if (point is null) return;
            _errorPointId = point.Id; _pointError = "";
            switch (action.Action)
            {
                case "point-open": OpenPoint(point.Id, focus: false); break;
                case "rename":
                    if (string.IsNullOrWhiteSpace(action.Name) || action.Name.Length > 1000) _pointError = "Tên địa điểm không được để trống, tối đa 1000 ký tự.";
                    else point.Name = action.Name.Trim();
                    break;
                case "delete": DeletePoint(point.Id); break;
                case "retry-area": await RetryPointAreaAsync(point.Id); break;
                case "move-up": SelectedPoint = point; MoveSelected(-1); break;
                case "move-down": SelectedPoint = point; MoveSelected(1); break;
                default: return;
            }
        }
        _completedActionId = action.ActionId; OnPropertyChanged(nameof(MapSnapshot));
    }
}
