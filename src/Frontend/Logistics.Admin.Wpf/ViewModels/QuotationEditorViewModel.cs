using System.Collections.ObjectModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using Logistics.Admin.Wpf.Commands;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Quotations;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed class QuotationEditorLine : BaseViewModel
{
    public Guid ClientKey { get; } = Guid.NewGuid();
    public long? Id { get; init; }
    private string _description = "", _quantity = "", _price = "", _error = "";
    private bool _validateDescription;
    public string ChargeType { get; init; } = "ADJUSTMENT";
    public string Description { get => _description; set { if (SetProperty(ref _description, value ?? "")) ValidateDescription(); } }
    public string DescriptionError
    {
        get
        {
            if (!_validateDescription) return "";
            var input = new QuotationChargeInput { Description = Description };
            var errors = new List<ValidationResult>();
            Validator.TryValidateProperty(input.Description, new ValidationContext(input) { MemberName = nameof(input.Description) }, errors);
            return errors.FirstOrDefault()?.ErrorMessage ?? "";
        }
    }
    public void ValidateDescription() { _validateDescription = true; OnPropertyChanged(nameof(DescriptionError)); }
    public string Quantity { get => _quantity; set { if (SetProperty(ref _quantity, value ?? "")) OnPropertyChanged(nameof(Amount)); } }
    public string UnitPrice { get => _price; set { if (SetProperty(ref _price, value ?? "")) OnPropertyChanged(nameof(Amount)); } }
    public string Amount
    {
        get
        {
            if (!ExactDecimalInput.TryParse(Quantity, 3, out var q) || !ExactDecimalInput.TryParse(UnitPrice, 0, out var p)) return "—";
            try { var amount = QuotationMoney.LineAmount(q, p); return q > 0 && p >= 0 && amount <= QuotationMoney.MaximumVnd
                ? amount.ToString("#,##0.##", CultureInfo.InvariantCulture) : "Không hợp lệ"; }
            catch (OverflowException) { return "Vượt giới hạn"; }
        }
    }
    public string Error { get => _error; set => SetProperty(ref _error, value); }
}

public sealed class QuotationEditorViewModel : BaseViewModel
{
    private readonly IQuotationApiClient _api;
    private QuotationDetailResponse? _original;
    private readonly TimeProvider _clock = TimeProvider.System;
    private bool _creationUncertain;
    private string? _writePayload, _writeKey;
    private bool _revision;
    private QuotationRevisionContext? _revisionContext;
    private bool _useDefaultValidity;
    private QuotationEligibleRequest? _request;
    private string? _hour, _minute;
    private string _requestSearch = "";
    private int _requestPage = 1;
    private long _requestTotal;
    private bool _busy;
    private string _message = "Chỉ lưu khi bấm Lưu nháp. Số lượng dùng dấu chấm, tối đa 3 số lẻ; đơn giá nguyên VND, không dùng dấu phân cách nghìn. Thành tiền từng dòng làm tròn đến đồng, 0.5 lên.";
    private DateTime? _validDate;
    private QuotationEditorLine? _selected;
    public QuotationEditorViewModel(IQuotationApiClient api, QuotationDetailResponse original)
    {
        _api = api; _original = original;
        ValidDate = original.Quotation.ValidUntil.ToOffset(TimeSpan.FromHours(7)).Date;
        var local = original.Quotation.ValidUntil.ToOffset(TimeSpan.FromHours(7));
        Hour = local.ToString("HH"); Minute = local.ToString("mm");
        LoadLines(original);
        SaveCommand = new(SaveAsync, () => !IsBusy && _original.Quotation.Status == "Draft");
    }
    public QuotationEditorViewModel(IQuotationApiClient api, TimeProvider? clock = null)
    {
        _api = api; _clock = clock ?? TimeProvider.System;
        _useDefaultValidity = true;
        SaveCommand = new(SaveAsync, () => CanSave);
        Message = "Hạn mặc định 7×24 giờ từ lúc server tạo nháp. Bỏ chọn mặc định nếu muốn khai báo hạn khác.";
    }
    public static QuotationEditorViewModel Revision(IQuotationApiClient api, QuotationDetailResponse source, QuotationRevisionContext? context = null)
    {
        var model = new QuotationEditorViewModel(api)
        {
            SelectedRequest = new(source.Quotation.RequestId, source.Quotation.RequestCode,
                source.Quotation.CustomerName, source.CustomerEmail, source.CustomerPhone)
        };
        model._revision = true;
        model._revisionContext = context ?? new(source.Quotation.Id, source.Quotation.RowVersion,
            source.Quotation.Status != "Accepted", null, null, "Cần tải ngữ cảnh hợp đồng trước khi sửa giá bản ACCEPTED.");
        model.Requests.Add(model.SelectedRequest!);
        foreach (var line in source.Items) model.Lines.Add(new()
        {
            ChargeType = Type(line.ChargeType), Description = line.Description,
            Quantity = line.Quantity.ToString("0.###", CultureInfo.InvariantCulture),
            UnitPrice = line.UnitPrice.ToString("0.##", CultureInfo.InvariantCulture)
        });
        model.Message = $"Nháp mới từ {source.Quotation.QuotationNumber}; chưa vô hiệu bản cũ. Hạn mặc định 7×24 giờ từ lúc server tạo bản mới. Bảng giá tự động không áp dụng cho bản sao thủ công.";
        if (context is not null || !model._revisionContext.CanRevise) model.Message = model._revisionContext.Notice;
        return model;
    }
    public ObservableCollection<QuotationEligibleRequest> Requests { get; } = [];
    public QuotationEligibleRequest? SelectedRequest
    {
        get => _request;
        set { if (SetProperty(ref _request, value)) { OnPropertyChanged(nameof(RequestLabel)); OnPropertyChanged(nameof(CustomerContact)); } }
    }
    public string RequestSearch { get => _requestSearch; set => SetProperty(ref _requestSearch, value); }
    public string RequestPageLabel => $"Trang {_requestPage} · {_requestTotal} yêu cầu phù hợp";
    public bool CanChooseRequest => _original is null && !_revision && !IsBusy;
    public bool IsNew => _original is null;
    public bool UseDefaultValidity { get => _useDefaultValidity; set { SetProperty(ref _useDefaultValidity, value); OnPropertyChanged(nameof(CanChooseExpiry)); } }
    public bool CanChooseExpiry => CanEdit && !UseDefaultValidity;
    public string[] Hours { get; } = Enumerable.Range(0, 24).Select(i => i.ToString("D2")).ToArray();
    public string[] Minutes { get; } = Enumerable.Range(0, 60).Select(i => i.ToString("D2")).ToArray();
    public string? Hour { get => _hour; set => SetProperty(ref _hour, value); }
    public string? Minute { get => _minute; set => SetProperty(ref _minute, value); }
    public async Task LoadRequestsAsync(int page = 1)
    {
        if (IsBusy || _original is not null) return;
        IsBusy = true;
        try
        {
            var result = await _api.GetEligibleRequestsAsync(RequestSearch, Math.Max(1, page));
            Requests.Clear(); SelectedRequest = null;
            foreach (var item in result.Items) Requests.Add(item);
            _requestPage = result.Page; _requestTotal = result.TotalCount;
            Message = Requests.Count == 0 ? "Không có yêu cầu NORMAL/APPROVED phù hợp." : "Chọn yêu cầu để lập nháp.";
        }
        catch (Exception e) when (e is AuthenticationApiException or HttpRequestException or TaskCanceledException or JsonException)
        { Requests.Clear(); SelectedRequest = null; _requestPage = 1; _requestTotal = 0; Message = "Không tải được yêu cầu. Vui lòng thử lại."; }
        finally { IsBusy = false; OnPropertyChanged(nameof(RequestPageLabel)); }
    }
    public Task NextRequestsAsync() => (long)_requestPage * 25 < _requestTotal ? LoadRequestsAsync(_requestPage + 1) : Task.CompletedTask;
    public Task PreviousRequestsAsync() => _requestPage > 1 ? LoadRequestsAsync(_requestPage - 1) : Task.CompletedTask;
    public ObservableCollection<QuotationEditorLine> Lines { get; } = [];
    public string Title => _original is null ? "Tạo báo giá thủ công" : $"Sửa nháp {_original.Quotation.QuotationNumber} · Phiên bản {_original.Quotation.VersionNumber}";
    public string RequestLabel => _original is null ? SelectedRequest?.Label ?? "Chưa chọn yêu cầu" : $"{_original.Quotation.RequestCode} · {_original.Quotation.CustomerName}";
    public string CustomerContact => _original is null ? $"{SelectedRequest?.Email} · {SelectedRequest?.Phone}" : $"{_original.CustomerEmail} · {_original.CustomerPhone}";
    public string TotalLabel => _original is null ? "Tổng tiền khách thanh toán (VND) · Chưa lưu" : $"Tổng tiền khách thanh toán (VND): {_original.Quotation.TotalAmount:#,##0.##}";
    public string Message { get => _message; private set => SetProperty(ref _message, value); }
    public DateTime? ValidDate { get => _validDate; set => SetProperty(ref _validDate, value); }
    public QuotationEditorLine? Selected { get => _selected; set => SetProperty(ref _selected, value); }
    public bool IsBusy { get => _busy; private set { SetProperty(ref _busy, value); SaveCommand.NotifyCanExecuteChanged(); OnPropertyChanged(nameof(CanEdit)); OnPropertyChanged(nameof(CanChooseExpiry)); OnPropertyChanged(nameof(CanChooseRequest)); OnPropertyChanged(nameof(CanSave)); } }
    public bool CanEdit => !IsBusy;
    public bool CanSave => !IsBusy && !_creationUncertain;
    public bool Saved { get; private set; }
    public AsyncRelayCommand SaveCommand { get; }
    private static string Type(string name) => name switch
    {
        "OutsideArea" => "OUTSIDE_AREA", "ExtraStop" => "EXTRA_STOP", "SpecialHandling" => "SPECIAL_HANDLING", _ => name.ToUpperInvariant()
    };
    private void LoadLines(QuotationDetailResponse detail)
    {
        Lines.Clear();
        foreach (var line in detail.Items) Lines.Add(new() { Id = line.Id, ChargeType = Type(line.ChargeType),
            Description = line.Description, Quantity = line.Quantity.ToString("0.###", CultureInfo.InvariantCulture),
            UnitPrice = line.UnitPrice.ToString("0.##", CultureInfo.InvariantCulture) });
    }
    public UpdateQuotationDraftRequest? BuildInput()
    {
        var items = new List<QuotationChargeInput>(); var invalid = false; decimal total = 0;
        for (var i = 0; i < Lines.Count; i++)
        {
            var line = Lines[i]; line.Error = "";
            if (!ExactDecimalInput.TryParse(line.Quantity, 3, out var quantity) || quantity <= 0 || quantity > 99999999999.999m)
                line.Error = "Số lượng phải dương, dùng dấu chấm và tối đa 3 số lẻ, trong giới hạn numeric(14,3).";
            if (!ExactDecimalInput.TryParse(line.UnitPrice, 0, out var price) || price < 0 || price > QuotationMoney.MaximumVnd)
                line.Error += " Đơn giá phải là số nguyên VND không âm, tối đa 9999999999999999; không dùng dấu phân cách nghìn.";
            line.ValidateDescription();
            if (line.ChargeType == "DISCOUNT") line.Error += " Đợt này không áp dụng chiết khấu.";
            if (line.Error.Length == 0 && line.DescriptionError.Length == 0)
            {
                try
                {
                    var amount = QuotationMoney.LineAmount(quantity, price);
                    if (amount > QuotationMoney.MaximumVnd)
                        line.Error = "Thành tiền sau làm tròn vượt giới hạn numeric(18,2).";
                    else total += amount;
                }
                catch (OverflowException) { line.Error = "Thành tiền vượt giới hạn."; }
            }
            invalid |= line.Error.Length > 0 || line.DescriptionError.Length > 0;
            items.Add(new() { ClientKey = line.ClientKey, Id = line.Id, SequenceNumber = i + 1,
                Description = line.Description, ChargeType = line.ChargeType, Quantity = quantity, UnitPrice = price });
        }
        if (total > QuotationMoney.MaximumVnd) { Message = "Tổng báo giá vượt giới hạn numeric(18,2). Nội dung nhập được giữ nguyên."; return null; }
        if (_original is null && UseDefaultValidity)
        {
            if (SelectedRequest is null) { Message = "Cần chọn Request NORMAL/APPROVED."; return null; }
            if (invalid) { Message = "Kiểm tra lỗi tại các dòng phí; nội dung nhập được giữ nguyên."; return null; }
            return new() { RequestId = SelectedRequest.Id, Items = items, ValidUntil = null };
        }
        if (ValidDate is null) { Message = "Cần chọn ngày hết hiệu lực."; return null; }
        if (Hour is null || Minute is null || !int.TryParse(Hour, out var hour) || !int.TryParse(Minute, out var minute)
            || hour is < 0 or > 23 || minute is < 0 or > 59)
        { Message = "Cần chọn giờ/phút hết hiệu lực hợp lệ."; return null; }
        // Preserve exact existing time/offset if the calendar date is unchanged; never truncate on open/save.
        var originalLocal = _original?.Quotation.ValidUntil.ToOffset(TimeSpan.FromHours(7));
        var expiry = originalLocal.HasValue && ValidDate.Value.Date == originalLocal.Value.Date
            && hour == originalLocal.Value.Hour && minute == originalLocal.Value.Minute ? _original!.Quotation.ValidUntil
            : new DateTimeOffset(DateTime.SpecifyKind(ValidDate.Value.Date.AddHours(hour).AddMinutes(minute), DateTimeKind.Unspecified), TimeSpan.FromHours(7)).ToUniversalTime();
        if (expiry <= (_original?.CreatedAt ?? _clock.GetUtcNow())) { Message = "Hạn hiệu lực phải sau thời điểm tạo báo giá."; return null; }
        if (_original is null && SelectedRequest is null) { Message = "Cần chọn Request NORMAL/APPROVED."; return null; }
        if (invalid) { Message = "Kiểm tra lỗi tại các dòng phí; nội dung nhập được giữ nguyên."; return null; }
        return new() { RequestId = _original?.Quotation.RequestId ?? SelectedRequest?.Id, PricingRuleId = _original?.PricingRuleId,
            RowVersion = _original?.Quotation.RowVersion, ValidUntil = expiry, Items = items };
    }
    public async Task SaveAsync()
    {
        if (!CanSave) return;
        if (_revision && _revisionContext?.CanRevise != true) { Message = _revisionContext?.Notice ?? "Chưa tải ngữ cảnh bản chỉnh sửa."; return; }
        if (_original is not null && _original.Quotation.Status != "Draft") { Message = "Chỉ sửa trực tiếp báo giá DRAFT."; return; }
        var input = BuildInput(); if (input is null) return;
        IsBusy = true; Message = "Đang lưu nháp…";
        try
        {
            QuotationDraftInput write = _original is not null ? input : _revision ? new CreateQuotationRevisionRequest {
                RequestId = input.RequestId, SourceRowVersion = _revisionContext!.RowVersion,
                PendingContractId = _revisionContext.PendingContractId, ContractRowVersion = _revisionContext.ContractRowVersion,
                PricingRuleId = input.PricingRuleId, ValidUntil = input.ValidUntil, Items = input.Items }
                : new CreateQuotationDraftRequest { RequestId = input.RequestId,
                PricingRuleId = input.PricingRuleId, ValidUntil = input.ValidUntil, Items = input.Items };
            var payload = JsonSerializer.Serialize(write, write.GetType());
            if (_writePayload != payload) { _writePayload = payload; _writeKey = Guid.NewGuid().ToString("N"); }
            var result = _original is not null ? await _api.UpdateAsync(_original.Quotation.Id, input, _writeKey!)
                : _revision ? await _api.CreateRevisionAsync(_revisionContext!.QuotationId, (CreateQuotationRevisionRequest)write, _writeKey!)
                : await _api.CreateAsync((CreateQuotationDraftRequest)write, _writeKey!);
            _writePayload = _writeKey = null;
            _original = result; Saved = true; LoadLines(result);
            UseDefaultValidity = false;
            var savedLocal = result.Quotation.ValidUntil.ToOffset(TimeSpan.FromHours(7));
            ValidDate = savedLocal.Date; Hour = savedLocal.ToString("HH"); Minute = savedLocal.ToString("mm");
            OnPropertyChanged(nameof(TotalLabel));
            OnPropertyChanged(nameof(RequestLabel)); OnPropertyChanged(nameof(CustomerContact));
            OnPropertyChanged(nameof(Title)); OnPropertyChanged(nameof(CanChooseRequest));
            OnPropertyChanged(nameof(IsNew));
            Message = "Đã lưu nháp. Tổng tiền được tính lại tại máy chủ.";
        }
        catch (Exception e) when (e is AuthenticationApiException or HttpRequestException or TaskCanceledException or JsonException)
        {
            Message = e is AuthenticationApiException ? e.Message : "Chưa xác định kết quả lưu. Giữ nội dung; hãy mở lại báo giá kiểm tra trước khi thử lại.";
            if (_original is null && (e is not AuthenticationApiException apiError || apiError.StatusCode is null || (int)apiError.StatusCode >= 500))
            {
                _creationUncertain = true;
                Message = "Chưa xác định nháp mới đã được lưu hay chưa. Không tự gửi lại để tránh tạo trùng; đóng và kiểm tra danh sách trước.";
            }
            if (e is AuthenticationApiException { ValidationErrors: { } errors })
                foreach (var pair in errors)
                {
                    var match = System.Text.RegularExpressions.Regex.Match(pair.Key, @"^Items\[(\d+)\]");
                    if (match.Success && int.TryParse(match.Groups[1].Value, out var index) && index < Lines.Count)
                        Lines[index].Error = string.Join(" ", pair.Value);
                    else Message += " " + string.Join(" ", pair.Value);
                }
        }
        finally { IsBusy = false; }
    }
}
