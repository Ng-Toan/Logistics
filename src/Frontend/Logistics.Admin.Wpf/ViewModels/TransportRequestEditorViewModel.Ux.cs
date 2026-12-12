using System.Collections.ObjectModel;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed record RequestValidationIssue(string Message,int TabIndex,RequestEditorRow? Row,string Field,
    string Severity = "Error", bool FromImport = false);
public sealed record RequestValidationGroup(string Label, RequestValidationIssue FirstIssue);

public sealed partial class TransportRequestEditorViewModel
{
    private string? _cleanSnapshot;
    private readonly HashSet<RequestEditorRow> _observedRows = [];
    public ObservableCollection<RequestValidationIssue> ValidationIssues { get; } = [];
    private const string MissingPickupMessage = "Điểm lấy: cần ít nhất một điểm lấy để gửi duyệt.";
    private const string MissingDeliveryMessage = "Điểm giao: cần ít nhất một điểm giao để gửi duyệt.";
    private const string MissingCargoMessage = "Lô hàng: cần ít nhất một lô để gửi duyệt.";
    public bool HasValidationIssues => ValidationIssues.Count > 0;
    public bool HasValidationErrors => ValidationIssues.Any(i => i.Severity == "Error");
    public string ValidationSummaryTitle => $"Cần kiểm tra thông tin · {ValidationIssues.Count} mục";
    public string ValidationDetailsLabel => $"Xem chi tiết ({ValidationIssues.Count})";
    public IReadOnlyList<RequestValidationGroup> ValidationGroups => ValidationIssues.GroupBy(i => i.TabIndex).OrderBy(g => g.Key)
        .Select(g => new RequestValidationGroup($"{(g.Key == 1 ? "Điểm lấy/giao" : g.Key == 2 ? "Lô hàng" : "Thông tin chung")} · {g.Count()} mục", g.First())).ToArray();
    public string CustomerError { get; private set; } = "";
    public bool HasUnsavedChanges => _initialized && _cleanSnapshot is not null && Snapshot() != _cleanSnapshot;
    public string SaveStateText => HasUnsavedChanges ? "● Có thay đổi chưa lưu" : _requestId.HasValue
        ? "Đang xem dữ liệu đã lưu" : "Yêu cầu mới • chưa lưu";
    public string SelectedStopHeading => SelectedStop is null ? "Chọn một điểm để chỉnh sửa"
        : $"{(SelectedStop.StopType == "PICKUP" ? "Điểm lấy" : "Điểm giao")} {SelectedStop.SequenceNumber:00} · {(string.IsNullOrWhiteSpace(SelectedStop.ContactName) ? "Chưa có liên hệ" : SelectedStop.ContactName)}";
    public string SelectedLotHeading => SelectedLot is null ? "Chọn một lô để chỉnh sửa"
        : $"Lô {CargoLots.IndexOf(SelectedLot)+1} — {(string.IsNullOrWhiteSpace(SelectedLot.CargoName) ? "Chưa đặt tên hàng" : SelectedLot.CargoName)}";
    public string TotalsText
    {
        get
        {
            decimal weight = 0;
            try
            {
                foreach(var lot in CargoLots)
                {
                    if (!ExactDecimalInput.TryParse(lot.WeightKgText,3,out var w) || w <= 0)
                        return $"{Stops.Count} điểm · {CargoLots.Count} lô · Kiểm tra khối lượng trước khi tính tổng";
                    weight = checked(weight+w);
                }
                return string.Create(CultureInfo.InvariantCulture,$"{Stops.Count} điểm · {CargoLots.Count} lô · Tổng {weight:0.###} kg");
            }
            catch(OverflowException) { return "Tổng vượt phạm vi số; kiểm tra dữ liệu từng lô."; }
        }
    }
    private void InitializeUx()
    {
        ValidationIssues.CollectionChanged += (_, _) =>
        {
            foreach (var name in new[] { nameof(HasValidationIssues), nameof(HasValidationErrors), nameof(ValidationSummaryTitle), nameof(ValidationDetailsLabel), nameof(ValidationGroups) })
                OnPropertyChanged(name);
        };
        Customers.CollectionChanged += (_,_) => NotifyLayout();
        Stops.CollectionChanged += (_,_) => ObserveRows(); CargoLots.CollectionChanged += (_,_) => ObserveRows();
        PropertyChanged += (_,e) =>
        {
            if (e.PropertyName is nameof(SelectedCustomerId) or nameof(RequestedPickupText) or nameof(RequestedDeliveryText))
            {
                var field=e.PropertyName==nameof(SelectedCustomerId)?"CustomerId":e.PropertyName==nameof(RequestedPickupText)?"RequestedPickupAt":"RequestedDeliveryAt";
                RemoveIssues(null,field); NotifyUx();
            }
            if (e.PropertyName == nameof(SelectedCustomerId)) { CustomerError = ""; OnPropertyChanged(nameof(CustomerError)); }
            if (e.PropertyName is nameof(SelectedCustomerId) or nameof(RequestedPickupText) or nameof(RequestedDeliveryText)) RefreshExcelIssues();
            if (e.PropertyName == nameof(SelectedStop)) OnPropertyChanged(nameof(SelectedStopHeading));
            if (e.PropertyName == nameof(SelectedLot)) OnPropertyChanged(nameof(SelectedLotHeading));
            if (e.PropertyName is nameof(SelectedCustomerId) or nameof(SelectedStop) or nameof(SelectedLot) or nameof(CanChooseCustomer)) NotifyLayout();
        };
    }
    private void ObserveRows()
    {
        if (_applyingExcelImport) return;
        var current = Stops.Cast<RequestEditorRow>().Concat(CargoLots).ToHashSet();
        foreach(var row in _observedRows.Except(current).ToArray()) { row.PropertyChanged -= RowEdited; _observedRows.Remove(row); }
        foreach(var row in current.Except(_observedRows)) { row.PropertyChanged += RowEdited; _observedRows.Add(row); }
        RemoveResolvedRequirements();
        NotifyUx();
        RefreshExcelIssues();
    }
    private void RowEdited(object? sender,PropertyChangedEventArgs e)
    {
        if (_refreshingExcelIssues || _applyingExcelImport) return;
        if(sender is RequestEditorRow row && e.PropertyName is { } field) RemoveIssues(row,field);
        if (e.PropertyName is nameof(TransportRequestStopEditorItem.StopType) or nameof(TransportRequestStopEditorItem.StopTypeText))
        { PickupStops.Refresh(); DeliveryStops.Refresh(); }
        if (e.PropertyName != nameof(RequestEditorRow.HasErrors)) RefreshExcelIssues();
        RemoveResolvedRequirements();
        NotifyUx();
    }
    private void RemoveResolvedRequirements()
    {
        foreach (var issue in ValidationIssues.Where(i => !i.FromImport && i.Row is null &&
            (i.Message == MissingPickupMessage && PickupCount > 0
             || i.Message == MissingDeliveryMessage && DeliveryCount > 0
             || i.Message == MissingCargoMessage && HasCargos)).ToArray())
        {
            ValidationIssues.Remove(issue);
            if (!ValidationIssues.Any(i => i.Message == issue.Message)) ValidationMessages.Remove(issue.Message);
        }
    }
    private void RemoveIssues(RequestEditorRow? row,string field)
    {
        foreach(var issue in ValidationIssues.Where(i=>ReferenceEquals(i.Row,row)&&i.Field==field).ToArray())
        {
            ValidationIssues.Remove(issue);
            if(!ValidationIssues.Any(i=>i.Message==issue.Message)) ValidationMessages.Remove(issue.Message);
        }
    }
    private void NotifyUx()
    {
        NotifyLayout();
        foreach(var name in new[] { nameof(HasUnsavedChanges),nameof(SaveStateText),nameof(TotalsText),nameof(SelectedStopHeading),nameof(SelectedLotHeading) }) OnPropertyChanged(name);
    }
    private string Snapshot() => JsonSerializer.Serialize(new
    {
        SourceType,SelectedCustomerId,RequestedPickupText,RequestedDeliveryText,ImportTemplateVersionText,
        Stops = Stops.Select(s => new { s.ClientKey,s.Id,s.SequenceNumber,s.SequenceText,s.ImportCode,s.StopType,s.ContactName,s.ContactPhone,s.Address,
            s.LatitudeText,s.LongitudeText,s.WindowStartText,s.WindowEndText,s.Note,s.LocationConfirmationToken,s.LocationConfirmedAt }).ToArray(),
        Lots = CargoLots.Select(l => new { l.ClientKey,l.Id,l.ImportCode,l.CargoName,l.CargoCode,l.QuantityText,l.Unit,l.WeightKgText,
            l.DeclaredValueText,l.PickupStopKey,l.DeliveryStopKey,l.HandlingNote }).ToArray()
    });
    private void MarkClean() { _cleanSnapshot = Snapshot(); NotifyUx(); }
    public void NavigateIssue(RequestValidationIssue issue)
    {
        SelectedTabIndex = issue.TabIndex;
        if (issue.Row is TransportRequestStopEditorItem stop && Stops.Contains(stop)) SelectedStop = stop;
        if (issue.Row is TransportRequestCargoEditorItem lot && CargoLots.Contains(lot)) SelectedLot = lot;
    }
    private void ClearValidation()
    {
        ValidationMessages.Clear(); ValidationIssues.Clear(); CustomerError = ""; OnPropertyChanged(nameof(CustomerError));
        RequestedPickupError = RequestedDeliveryError = "";
        foreach(var row in _observedRows) row.ClearErrors();
    }
    private static string EditorField(string field) => field.ToLowerInvariant() switch
    {
        "latitude" => "LatitudeText", "longitude" => "LongitudeText", "windowstartat" => "WindowStartText", "windowendat" => "WindowEndText",
        "quantity" => "QuantityText", "weightkg" => "WeightKgText", "declaredvalue" => "DeclaredValueText",
        "locationconfirmedat" => "Address", "stops" => "PickupStopKey", "contactphone" => "ContactPhone", "contactname" => "ContactName",
        "address" => "Address", "cargoname" => "CargoName", "unit" => "Unit", "pickupstopkey" => "PickupStopKey", "deliverystopkey" => "DeliveryStopKey", _ => field
    };
    private void RecordIssue(string message,string? path = null)
    {
        path = (path ?? "").TrimStart('$','.'); if(path.StartsWith("request.",StringComparison.OrdinalIgnoreCase)) path=path[8..];
        var tab = message.StartsWith("Điểm") || path.StartsWith("Stops",StringComparison.OrdinalIgnoreCase) ? 1
            : message.StartsWith("Lô") || path.StartsWith("CargoLots",StringComparison.OrdinalIgnoreCase) ? 2 : 0;
        RequestEditorRow? row = null; var field = path;
        var match = System.Text.RegularExpressions.Regex.Match(path,@"^(StopsById|CargoLotsById|Stops|CargoLots)\[(\d+)\](?:\.(.*))?$",System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if(match.Success && long.TryParse(match.Groups[2].Value,out var key))
        {
            var byId = match.Groups[1].Value.EndsWith("ById",StringComparison.OrdinalIgnoreCase);
            var index = key <= int.MaxValue ? (int)key : -1;
            row = tab == 1 ? byId ? Stops.FirstOrDefault(s=>s.Id==key) : Stops.ElementAtOrDefault(index)
                : byId ? CargoLots.FirstOrDefault(l=>l.Id==key) : CargoLots.ElementAtOrDefault(index);
            field = EditorField(match.Groups[3].Value);
            row?.AddError(field,message);
        }
        if(path.Equals("CustomerId",StringComparison.OrdinalIgnoreCase)) { CustomerError=message; OnPropertyChanged(nameof(CustomerError)); }
        if(path.Equals("RequestedPickupAt",StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(RequestedPickupError)) RequestedPickupError=message;
        if(path.Equals("RequestedDeliveryAt",StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(RequestedDeliveryError)) RequestedDeliveryError=message;
        if(!ValidationIssues.Any(i=>i.Message==message && ReferenceEquals(i.Row,row) && i.Field==field)) ValidationIssues.Add(new(message,tab,row,field));
        if(ValidationMessages.Count==0) NavigateIssue(ValidationIssues.Last());
    }
    private static string? EditorNameError(string? value, bool contact)
    {
        var text = value?.Trim() ?? "";
        if (text.Length == 0) return contact ? "Vui lòng nhập người liên hệ." : "Vui lòng nhập tên hàng.";
        if (new StringInfo(text).LengthInTextElements < 2 || !text.Any(char.IsLetter))
            return contact ? "Người liên hệ phải có ít nhất 2 ký tự và chứa chữ cái." : "Tên hàng phải có ít nhất 2 ký tự và chứa chữ cái.";
        return null;
    }
    // Form-only rules, shared by blur, save/submit and the Excel preview.
    private static IEnumerable<ValidationResult> EditorNameResults(object input)
    {
        var (field, value, contact) = input switch
        {
            RequestStopInput stop => (nameof(stop.ContactName), stop.ContactName, true),
            CargoLotInput lot => (nameof(lot.CargoName), lot.CargoName, false),
            _ => (null, null, false)
        };
        // Required errors already come from the DTO validators.
        if (field is not null && !string.IsNullOrWhiteSpace(value) && EditorNameError(value, contact) is { } error)
            yield return new ValidationResult(error, [field]);
    }
    // Validate only the field being left; a new form starts without errors.
    public void ValidateField(RequestEditorRow row,string field)
    {
        var nameError = row switch
        {
            TransportRequestStopEditorItem s when field == nameof(s.ContactName) => EditorNameError(s.ContactName, true),
            TransportRequestCargoEditorItem l when field == nameof(l.CargoName) => EditorNameError(l.CargoName, false),
            _ => null
        };
        if (nameError is not null) row.AddError(field, nameError);
        if(row is TransportRequestStopEditorItem stop && field==nameof(stop.ContactPhone)
            && !string.IsNullOrWhiteSpace(stop.ContactPhone) && !VietnamContactPhone.IsValid(stop.ContactPhone))
            stop.AddError(field,VietnamContactPhone.Message);
    }
    private void ValidateForSubmission()
    {
        if(!Stops.Any(s=>s.StopType=="PICKUP")) AddValidationMessage(MissingPickupMessage,"Stops");
        if(!Stops.Any(s=>s.StopType=="DELIVERY")) AddValidationMessage(MissingDeliveryMessage,"Stops.Delivery");
        if(CargoLots.Count==0) AddValidationMessage(MissingCargoMessage,"CargoLots");
        for(var i=0;i<Stops.Count;i++)
            if(string.IsNullOrWhiteSpace(Stops[i].LocationConfirmationToken) && !Stops[i].LocationConfirmedAt.HasValue)
                AddValidationMessage($"Điểm {Stops[i].SequenceNumber}: mở bản đồ và xác nhận vị trí trước khi gửi duyệt.",$"Stops[{i}].LocationConfirmedAt");
    }
}
