using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.RegularExpressions;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed partial class TransportRequestEditorViewModel
{
    private TransportRequestImportResult? _excelImport;
    private bool _applyingExcelImport;
    private bool _refreshingExcelIssues;
    private readonly List<(TransportRequestImportIssue Issue, RequestEditorRow? Row, string Field, string Original)> _sourceIssues = [];
    public bool HasExcelImport => _excelImport is not null;
    public bool ShowImportTemplateVersion => HasExcelImport && ImportTemplateVersionText.Trim() != "1";
    public string ImportTemplateVersionError => ValidationIssues.FirstOrDefault(i => i.FromImport && i.Field == nameof(ImportTemplateVersionText))?.Message ?? "";
    public string ImportCustomerCode => _excelImport?.CustomerCode
        ?? _excelImport?.RawValues.GetValueOrDefault("Mã khách hàng") ?? "";
    public string ImportTemplateVersionText
    {
        get => field;
        set { if (SetProperty(ref field, value)) { RefreshExcelIssues(); OnPropertyChanged(nameof(ShowImportTemplateVersion)); NotifyUx(); } }
    } = "";

    public async Task<bool> InitializeFromExcelAsync(TransportRequestImportResult import, CancellationToken cancellationToken = default)
    {
        if (_initialized || _requestId.HasValue || !import.CanPopulateForm || import.Source != "Excel") return false;
        await InitializeAsync(cancellationToken: cancellationToken);
        if (!_initialized || cancellationToken.IsCancellationRequested) return false;
        try
        {
            // Build and validate the whole graph before touching the live editor collections.
            var stopItems = import.Stops.Select(s => new TransportRequestStopEditorItem
            {
                ClientKey = s.ClientKey, ImportOrigin = $"Excel · Điểm · dòng {s.Row}",
                ImportCode = s.Code ?? Raw(s.RawValues, "Mã điểm"),
                SequenceText = s.SequenceNumber?.ToString(CultureInfo.InvariantCulture) ?? Raw(s.RawValues, "Thứ tự"),
                StopType = s.StopType ?? Raw(s.RawValues, "Loại điểm"),
                ContactName = s.ContactName ?? Raw(s.RawValues, "Người liên hệ"),
                ContactPhone = s.ContactPhone ?? Raw(s.RawValues, "Số điện thoại"),
                Address = s.Address ?? Raw(s.RawValues, "Địa chỉ"), Note = s.Note ?? Raw(s.RawValues, "Ghi chú"),
                WindowStartText = ImportTime(s.WindowStartAt, s.RawValues, "Bắt đầu khung giờ"),
                WindowEndText = ImportTime(s.WindowEndAt, s.RawValues, "Kết thúc khung giờ")
            }).ToArray();
            var keys = stopItems.Select(s => s.ClientKey).ToHashSet();
            var lotItems = import.CargoLots.Select(l => new TransportRequestCargoEditorItem
            {
                ClientKey = l.ClientKey, ImportOrigin = $"Excel · Lô hàng · dòng {l.Row}",
                ImportCode = l.Code ?? Raw(l.RawValues, "Mã lô"), CargoName = l.CargoName ?? Raw(l.RawValues, "Tên hàng"),
                Unit = l.Unit ?? Raw(l.RawValues, "Đơn vị"), QuantityText = ImportNumber(l.Quantity, l.RawValues, "Số lượng"),
                WeightKgText = ImportNumber(l.WeightKg, l.RawValues, "Tổng khối lượng (kg)"),
                VolumeM3Text = ImportNumber(l.VolumeM3, l.RawValues, "Tổng thể tích (m³)"),
                DeclaredValueText = ImportNumber(l.DeclaredValue, l.RawValues, "Giá trị khai báo"),
                HandlingNote = l.HandlingNote ?? Raw(l.RawValues, "Lưu ý xử lý"),
                PickupStopKey = l.PickupStopKey.HasValue && keys.Contains(l.PickupStopKey.Value) ? l.PickupStopKey : null,
                DeliveryStopKey = l.DeliveryStopKey.HasValue && keys.Contains(l.DeliveryStopKey.Value) ? l.DeliveryStopKey : null,
                ImportReferenceText = $"Trong file: lấy {l.PickupStopCode ?? Raw(l.RawValues, "Mã điểm lấy")} → giao {l.DeliveryStopCode ?? Raw(l.RawValues, "Mã điểm giao")}. Chọn lại bên dưới nếu chưa liên kết."
            }).ToArray();
            if (keys.Contains(Guid.Empty) || keys.Count != stopItems.Length || lotItems.Any(l => l.ClientKey == Guid.Empty)
                || lotItems.Select(l => l.ClientKey).Distinct().Count() != lotItems.Length)
                throw new AuthenticationApiException("Kết quả Excel có khóa nhận diện không hợp lệ. Vui lòng nhập lại file.");

            _applyingExcelImport = true;
            _excelImport = import;
            _sourceType = "Excel";
            ImportTemplateVersionText = import.TemplateVersion?.ToString(CultureInfo.InvariantCulture) ?? Raw(import.RawValues, "Phiên bản mẫu");
            if (IsStaff && import.Customer is { } imported && Customers.All(c => c.Id != imported.Id))
                Customers.Add(new(imported.Id, imported.Code, imported.Name, true));
            SelectedCustomerId = import.Customer is { } customer && Customers.Any(c => c.Id == customer.Id && c.Eligible)
                ? customer.Id : null;
            RequestedPickupText = ImportTime(import.RequestedPickupAt, import.RawValues, "Thời gian lấy dự kiến");
            RequestedDeliveryText = ImportTime(import.RequestedDeliveryAt, import.RawValues, "Thời gian giao dự kiến");
            Stops.Clear(); foreach (var stop in stopItems) Stops.Add(stop);
            CargoLots.Clear(); foreach (var lot in lotItems) CargoLots.Add(lot);
            SelectedStop = Stops.FirstOrDefault(); SelectedLot = CargoLots.FirstOrDefault();
            _sourceIssues.Clear();
            foreach (var issue in import.Issues.Where(i => i.Code is "FormulaNotAllowed" or "TextRequired" or "ExcelCellError" or "IgnoredColumn" || i.FieldPath.Contains("RawValues.")))
            {
                var (row, field) = FindImportField(issue.FieldPath);
                _sourceIssues.Add((issue, row, field, FieldValue(row, field)));
            }
        }
        catch (AuthenticationApiException error) { StatusMessage = error.Message; return false; }
        finally { _applyingExcelImport = false; }
        ObserveRows();
        foreach (var name in new[] { nameof(HasExcelImport), nameof(ShowImportTemplateVersion), nameof(SourceType), nameof(ImportCustomerCode) }) OnPropertyChanged(name);
        NotifyEditorStateChanged(); NotifyUx();
        var errors = ValidationIssues.Count(i => i.FromImport && i.Severity == "Error");
        var warnings = ValidationIssues.Count(i => i.FromImport && i.Severity == "Warning");
        StatusMessage = "Đã điền từ Excel, chưa lưu. Kiểm tra dữ liệu và chọn/xác nhận vị trí trên bản đồ.";
        if (errors > 0 || import.Issues.Any(i => i.Severity == "Warning" && i.Code != "MapConfirmationRequired"))
            WarningRequested?.Invoke($"Excel có {errors} lỗi và {warnings} cảnh báo cần kiểm tra.\nChi tiết ở các trường và danh sách lỗi phía dưới. Bấm vào lỗi để tới trường cần sửa.\nDữ liệu chưa được lưu.");
        return true;
    }

    private static string Raw(IReadOnlyDictionary<string, string> values, string header) => values.GetValueOrDefault(header) ?? "";
    private static string ImportNumber(decimal? value, IReadOnlyDictionary<string, string> raw, string header)
        => value?.ToString(CultureInfo.InvariantCulture) ?? Raw(raw, header);
    private static string ImportTime(DateTimeOffset? value, IReadOnlyDictionary<string, string> raw, string header)
        => value.HasValue ? FormatEditorTime(value) : Raw(raw, header);

    private (RequestEditorRow? Row, string Field) FindImportField(string path)
    {
        var match = Regex.Match(path, @"^(Stops|CargoLots)\[(\d+)\]\.(.*)$");
        if (!match.Success || !int.TryParse(match.Groups[2].Value, out var index))
            return (null, path == "CustomerCode" ? "CustomerId" : ImportField(path));
        RequestEditorRow? row = match.Groups[1].Value == "Stops" ? Stops.ElementAtOrDefault(index) : CargoLots.ElementAtOrDefault(index);
        return (row, ImportField(match.Groups[3].Value));
    }
    private static string ImportField(string field) => field switch
    {
        "Code" => "ImportCode", "SequenceNumber" => "SequenceText", "StopType" => "StopTypeText",
        "TemplateVersion" => "ImportTemplateVersionText", _ => EditorField(field)
    };
    private string FieldValue(RequestEditorRow? row, string field) => row is null ? field switch
    {
        "CustomerId" => SelectedCustomerId?.ToString() ?? "", "RequestedPickupAt" => RequestedPickupText,
        "RequestedDeliveryAt" => RequestedDeliveryText, "ImportTemplateVersionText" => ImportTemplateVersionText, _ => ""
    } : field switch
    {
        "ImportCode" => row.ImportCode,
        _ when row is TransportRequestStopEditorItem s => field switch
        {
            "StopTypeText" => s.StopTypeText, "SequenceText" => s.SequenceText, "ContactName" => s.ContactName,
            "ContactPhone" => s.ContactPhone, "Address" => s.Address, "WindowStartText" => s.WindowStartText,
            "WindowEndText" => s.WindowEndText, "Note" => s.Note, _ => ""
        },
        _ when row is TransportRequestCargoEditorItem l => field switch
        {
            "CargoName" => l.CargoName, "Unit" => l.Unit, "QuantityText" => l.QuantityText, "WeightKgText" => l.WeightKgText,
            "VolumeM3Text" => l.VolumeM3Text, "DeclaredValueText" => l.DeclaredValueText, "HandlingNote" => l.HandlingNote, _ => ""
        },
        _ => ""
    };

    private void RefreshExcelIssues()
    {
        if (_excelImport is null || _applyingExcelImport || _refreshingExcelIssues) return;
        _refreshingExcelIssues = true;
        try
        {
            foreach (var issue in ValidationIssues.Where(i => i.FromImport).ToArray())
            { ValidationIssues.Remove(issue); if (!ValidationIssues.Any(i => i.Message == issue.Message)) ValidationMessages.Remove(issue.Message); }
            foreach (var row in _observedRows) row.ClearErrors();
            CustomerError = RequestedPickupError = RequestedDeliveryError = "";
            foreach (var issue in ValidationIssues)
            {
                issue.Row?.AddError(issue.Field, issue.Message);
                if (issue.Row is not null) continue;
                if (issue.Field == "CustomerId") CustomerError = issue.Message;
                if (issue.Field == "RequestedPickupAt") RequestedPickupError = issue.Message;
                if (issue.Field == "RequestedDeliveryAt") RequestedDeliveryError = issue.Message;
            }
            OnPropertyChanged(nameof(CustomerError));

            void Add(string path, string message, string severity = "Error", string? exactMessage = null)
            {
                var (row, field) = FindImportField(path);
                field = ImportField(field);
                var tab = row is TransportRequestStopEditorItem || path.StartsWith("Stops") ? 1
                    : row is TransportRequestCargoEditorItem || path.StartsWith("CargoLots") || path.StartsWith("Total") ? 2 : 0;
                var text = exactMessage ?? (row is null ? message : $"{row.ImportOrigin} · {FieldLabel(field)}: {message}");
                if (ValidationIssues.Any(i => i.FromImport && i.Row == row && i.Field == field && i.Message == text)) return;
                ValidationIssues.Add(new(text, tab, row, field, severity, true));
                if (severity != "Error" || path.Contains("RawValues.")) return;
                if (!ValidationMessages.Contains(text)) ValidationMessages.Add(text);
                row?.AddError(field, text);
                if (field == "CustomerId") { CustomerError = text; OnPropertyChanged(nameof(CustomerError)); }
                if (field == "RequestedPickupAt") RequestedPickupError = text;
                if (field == "RequestedDeliveryAt") RequestedDeliveryError = text;
            }
            decimal? Number(string value, bool required, int scale, string path)
            {
                if (string.IsNullOrWhiteSpace(value) && !required) return null;
                if (ExactDecimalInput.TryParse(value.Trim(), scale, out var number)) return number;
                Add(path, $"Nhập số hợp lệ, dùng dấu chấm, tối đa {scale} số thập phân."); return null;
            }
            DateTimeOffset? Time(string value, string path, DateTimeOffset? original)
            {
                if (string.IsNullOrWhiteSpace(value)) return null;
                if (original.HasValue && value == FormatEditorTime(original)) return original;
                if (DateTime.TryParseExact(value, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    try { return new DateTimeOffset(date, TimeSpan.FromHours(7)).ToUniversalTime(); } catch (ArgumentException) { }
                Add(path, "Giữ nguyên nội dung lỗi để đối chiếu. Sửa thành yyyy-MM-dd HH:mm hoặc chọn lại ngày/giờ Việt Nam."); return null;
            }
            void Validate(object input, string prefix)
            {
                var results = new List<ValidationResult>();
                Validator.TryValidateObject(input, new(input), results, true);
                if (input is IValidatableObject custom) results.AddRange(custom.Validate(new(input)));
                foreach (var result in results)
                    foreach (var member in result.MemberNames.DefaultIfEmpty(""))
                    {
                        if (member is "Latitude" or "Longitude") continue;
                        Add(prefix + member, result.ErrorMessage ?? "Dữ liệu không hợp lệ.");
                    }
            }
            var stops = Stops.Select((s, i) =>
            {
                var path = $"Stops[{i}].";
                var original = _excelImport.Stops.FirstOrDefault(o => o.ClientKey == s.ClientKey);
                if (!int.TryParse(s.SequenceText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence) || sequence <= 0)
                    Add(path + "SequenceNumber", "Thứ tự phải là số nguyên dương.");
                var input = new RequestStopInput { ClientKey = s.ClientKey, StopType = s.StopType, SequenceNumber = sequence,
                    ContactName = s.ContactName, ContactPhone = s.ContactPhone, Address = s.Address,
                    WindowStartAt = Time(s.WindowStartText, path + "WindowStartAt", original?.WindowStartAt),
                    WindowEndAt = Time(s.WindowEndText, path + "WindowEndAt", original?.WindowEndAt) };
                Validate(input, path); return input;
            }).ToList();
            var lots = CargoLots.Select((l, i) =>
            {
                var path = $"CargoLots[{i}].";
                var input = new CargoLotInput { ClientKey = l.ClientKey, CargoName = l.CargoName, Unit = l.Unit,
                    Quantity = Number(l.QuantityText, true, 3, path + "Quantity"), WeightKg = Number(l.WeightKgText, true, 3, path + "WeightKg"),
                    VolumeM3 = Number(l.VolumeM3Text, false, 3, path + "VolumeM3"), DeclaredValue = Number(l.DeclaredValueText, false, 2, path + "DeclaredValue"),
                    PickupStopKey = l.PickupStopKey ?? Guid.Empty, DeliveryStopKey = l.DeliveryStopKey ?? Guid.Empty };
                Validate(input, path); return input;
            }).ToList();
            var input = new CreateTransportRequestDraftRequest { SourceType = "Excel", CustomerId = SelectedCustomerId,
                RequestedPickupAt = Time(RequestedPickupText, "RequestedPickupAt", _excelImport.RequestedPickupAt),
                RequestedDeliveryAt = Time(RequestedDeliveryText, "RequestedDeliveryAt", _excelImport.RequestedDeliveryAt), Stops = stops, CargoLots = lots };
            Validate(input, "");
            foreach (var group in stops.Select((s, i) => (Stop: s, Index: i)).Where(x => x.Stop.SequenceNumber > 0)
                         .GroupBy(x => x.Stop.SequenceNumber).Where(g => g.Count() > 1))
                foreach (var item in group) Add($"Stops[{item.Index}].SequenceNumber", "Thứ tự điểm bị trùng.");
            if (!Customers.Any(c => c.Id == SelectedCustomerId && c.Eligible))
                Add("CustomerId", $"Chọn khách hàng hoạt động, đã xác minh email. Mã trong file: {ImportCustomerCode}.");
            foreach (var (path, messages) in TransportRequestTimeRules.Validate(input, _clock))
                foreach (var message in messages) Add(path, message);
            if (!stops.Any(s => s.StopType == "PICKUP")) Add("Stops", "Cần ít nhất một điểm Lấy.");
            if (!stops.Any(s => s.StopType == "DELIVERY")) Add("Stops.Delivery", "Cần ít nhất một điểm Giao.");
            if (lots.Count == 0) Add("CargoLots", "Cần ít nhất một lô hàng.");
            if (ImportTemplateVersionText.Trim() != "1") Add("ImportTemplateVersionText", "Phiên bản mẫu phải là 1.");
            var codes = Stops.Cast<RequestEditorRow>().Concat(CargoLots).Where(r => r.ImportOrigin.Length > 0).ToArray();
            foreach (var row in codes)
                if (!Regex.IsMatch(row.ImportCode.Trim(), @"\A[A-Za-z0-9_-]{1,30}\z"))
                    Add(RowPath(row) + ".Code", "Mã gồm chữ Latin không dấu, số, _ hoặc -, tối đa 30 ký tự.");
            foreach (var group in codes.GroupBy(r => (r.GetType(), r.ImportCode.Trim().ToUpperInvariant())).Where(g => g.Count() > 1))
                foreach (var row in group) Add(RowPath(row) + ".Code", "Mã trong file bị trùng. Sửa mã để phân biệt các dòng.");
            try
            {
                if (lots.Sum(l => l.WeightKg ?? 0) > 99999999999.999m) Add("TotalWeightKg", "Tổng khối lượng vượt numeric(14,3).");
                if (lots.Sum(l => l.VolumeM3 ?? 0) > 99999999999.999m) Add("TotalVolumeM3", "Tổng thể tích vượt numeric(14,3).");
            }
            catch (OverflowException) { Add("CargoLots", "Tổng số vượt phạm vi."); }
            foreach (var pending in _sourceIssues)
            {
                if (pending.Row is not null && !_observedRows.Contains(pending.Row)) continue;
                if (pending.Issue.Severity == "Warning" || FieldValue(pending.Row, pending.Field) == pending.Original)
                    Add(pending.Row is null ? pending.Issue.FieldPath : RowPath(pending.Row) + "." + pending.Field,
                        pending.Issue.Message, pending.Issue.Severity, pending.Issue.Message);
            }
            if (Stops.Count == 0 || Stops.Any(s => s.LocationConfirmationToken is null && !s.LocationConfirmedAt.HasValue))
                Add("Stops", "Chọn và xác nhận vị trí cho từng điểm trên bản đồ. Dữ liệu Excel chưa được lưu.", "Warning");
        }
        finally { _refreshingExcelIssues = false; OnPropertyChanged(nameof(ImportTemplateVersionError)); }
    }
    private string RowPath(RequestEditorRow row) => row is TransportRequestStopEditorItem s
        ? $"Stops[{Stops.IndexOf(s)}]" : $"CargoLots[{CargoLots.IndexOf((TransportRequestCargoEditorItem)row)}]";
    private static string FieldLabel(string field) => field switch
    {
        "ImportCode" => "Mã trong file", "StopTypeText" => "Loại điểm", "SequenceText" => "Thứ tự",
        "ContactName" => "Người liên hệ", "ContactPhone" => "Số điện thoại", "Address" => "Địa chỉ",
        "WindowStartText" => "Bắt đầu khung giờ", "WindowEndText" => "Kết thúc khung giờ",
        "CargoName" => "Tên hàng", "Unit" => "Đơn vị", "QuantityText" => "Số lượng", "WeightKgText" => "Tổng khối lượng (kg)",
        "VolumeM3Text" => "Tổng thể tích (m³)", "DeclaredValueText" => "Giá trị khai báo",
        "PickupStopKey" => "Mã điểm lấy", "DeliveryStopKey" => "Mã điểm giao", _ => field
    };
}
