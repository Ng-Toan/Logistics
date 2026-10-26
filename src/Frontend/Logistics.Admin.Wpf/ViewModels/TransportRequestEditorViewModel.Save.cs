using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Logistics.Admin.Wpf.Commands;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed partial class TransportRequestEditorViewModel
{
    private TransportRequestDetailResponse? _loadedDetail;
    private bool _saveNeedsRecheck;

    public AsyncRelayCommand SaveCommand { get; private set; } = null!;
    public AsyncRelayCommand SubmitCommand { get; private set; } = null!;

    // Cửa sổ sẽ đăng ký sự kiện để đóng sau khi lưu thành công.
    public event EventHandler? Saved;
    public TransportRequestDetailResponse? LastPersistedResult { get; private set; }

    private void InitializeSaveCommand()
    {
        SaveCommand = RegisterCommand(new AsyncRelayCommand(
            () => SaveAsync(false),
            () => CanEdit));
        SubmitCommand = RegisterCommand(new AsyncRelayCommand(() => SaveAsync(true), () => CanEdit));
    }

    private async Task SaveAsync(bool submit)
    {
        if (!CanEdit)
        {
            return;
        }

        ClearValidation();

        var input = BuildDraftInput();
        RefreshExcelIssues();
        if (submit) ValidateForSubmission();

        if (input is null || ValidationMessages.Count > 0)
        {
            StatusMessage = "Vui lòng sửa các lỗi trước khi lưu.";
            return;
        }

        IsBusy = true;
        StatusMessage = "Đang lưu nháp...";

        var saved = false;
        var draftPersisted = false;

        try
        {
            TransportRequestDetailResponse result;

            if (input is UpdateTransportRequestDraftRequest update)
            {
                result = await _requestClient.UpdateDraftAsync(
                    _requestId!.Value,
                    update);
            }
            else
            {
                result = await _requestClient.CreateDraftAsync(
                    (CreateTransportRequestDraftRequest)input);
            }

            _requestId = result.Request.Id;
            _rowVersion = result.Request.RowVersion;
            _requestCode = result.Request.RequestCode;
            _loadedDetail = result;
            _originalLotCount = result.CargoLots.Count;
            LastPersistedResult = result;
            draftPersisted = true;
            OnPropertyChanged(nameof(Heading));
            var savedStops = result.Stops.ToDictionary(s => s.ClientKey ?? throw new InvalidOperationException("API thiếu khóa điểm."));
            var savedLots = result.CargoLots.ToDictionary(l => l.ClientKey ?? throw new InvalidOperationException("API thiếu khóa lô."));
            if (savedStops.Count != Stops.Count || savedLots.Count != CargoLots.Count
                || Stops.Any(s => !savedStops.ContainsKey(s.ClientKey))
                || CargoLots.Any(l => !savedLots.ContainsKey(l.ClientKey)))
                throw new InvalidOperationException("API trả ánh xạ dòng không hợp lệ.");
            foreach (var stop in Stops)
            {
                var row = savedStops[stop.ClientKey];
                stop.Id = row.Id;
                stop.ApplySavedConfirmation(row.LocationConfirmedAt);
            }
            foreach (var lot in CargoLots)
            {
                var row = savedLots[lot.ClientKey];
                lot.Id = row.Id; lot.CargoCode = row.CargoCode;
            }
            MarkClean();
            if (submit)
            {
                StatusMessage = "Đang gửi duyệt...";
                result = await _requestClient.SubmitAsync(result.Request.Id,
                    new SubmitTransportRequestRequest { RowVersion = result.Request.RowVersion });
            }
            SavedResult = result;
            LastPersistedResult = result;

            OnPropertyChanged(nameof(Heading));

            StatusMessage = submit ? $"Đã gửi duyệt {_requestCode}." : $"Đã lưu nháp {_requestCode}.";
            saved = true;
        }
        catch (AuthenticationApiException exception)
        {
            StatusMessage = exception.Message;
            if (submit && draftPersisted)
                StatusMessage = $"Đã lưu nháp {_requestCode}, nhưng chưa gửi duyệt thành công. " + StatusMessage;
            if (exception.ValidationErrors is not null)
                foreach (var error in exception.ValidationErrors)
                    foreach (var message in error.Value) AddValidationMessage(DescribeServerError(error.Key, message),error.Key);
            if (exception.StatusCode == System.Net.HttpStatusCode.Conflict)
                StatusMessage += " Dữ liệu đang nhập vẫn được giữ. Đóng và mở lại yêu cầu để kiểm tra phiên bản mới trước khi lưu lại.";

            // Không có HTTP response: chưa xác định được kết quả lưu.
            // Không cho bấm lại và vô tình tạo dữ liệu trùng.
            if (!exception.StatusCode.HasValue
                || (int)exception.StatusCode.Value >= 500 && exception.StatusCode != System.Net.HttpStatusCode.ServiceUnavailable)
            {
                _saveNeedsRecheck = true;

                StatusMessage +=
                    " Hãy đóng form và kiểm tra danh sách/chi tiết " +
                    "trước khi mở lại để lưu.";
            }

            // Với 400/409, giữ dữ liệu nhập.
            // Không tự lấy phiên bản mới để ghi đè.
        }
        catch (Exception)
        {
            _saveNeedsRecheck = true;

            StatusMessage =
                "Chưa xác định được kết quả lưu. Hãy đóng form và " +
                "kiểm tra danh sách/chi tiết trước khi thử lại.";
            if (draftPersisted) StatusMessage = $"Đã lưu nháp {_requestCode}. " + StatusMessage;
        }
        finally
        {
            IsBusy = false;
        }

        // Chỉ đóng form sau khi IsBusy được trả về false.
        if (saved)
        {
            Saved?.Invoke(this, EventArgs.Empty);
        }
    }

    private TransportRequestDraftInput? BuildDraftInput()
    {
        var customer = Customers.FirstOrDefault(
            item => item.Id == SelectedCustomerId);

        if (customer is null
            || !customer.IsActive
            || !customer.IsEmailVerified)
        {
            AddValidationMessage(
                "Vui lòng chọn Customer đang hoạt động và đã xác minh email.","CustomerId");
        }

        var pickupAt = ReadOptionalTime(
            RequestedPickupText,
            "Giờ lấy dự kiến",
            _loadedDetail?.RequestedPickupAt ?? _excelImport?.RequestedPickupAt,"RequestedPickupAt");

        var deliveryAt = ReadOptionalTime(
            RequestedDeliveryText,
            "Giờ giao dự kiến",
            _loadedDetail?.RequestedDeliveryAt ?? _excelImport?.RequestedDeliveryAt,"RequestedDeliveryAt");

        var stopInputs = new List<RequestStopInput>();

        foreach (var stop in Stops)
        {
            var prefix = $"Stops[{Stops.IndexOf(stop)}]";
            var label = $"Điểm {stop.SequenceNumber}";

            var original = stop.Id.HasValue
                ? _loadedDetail?.Stops.FirstOrDefault(
                    item => item.Id == stop.Id.Value)
                : null;

            var latitude = ReadDecimal(
                stop.LatitudeText,
                $"{label}: vị trí từ Map (vĩ độ)",
                required: true, scale: 6,path: prefix+".Latitude");

            var longitude = ReadDecimal(
                stop.LongitudeText,
                $"{label}: vị trí từ Map (kinh độ)",
                required: true, scale: 6,path: prefix+".Longitude");

            if (latitude.HasValue
                && decimal.Round(latitude.Value, 6) != latitude.Value)
            {
                AddValidationMessage(
                    $"{label}: vĩ độ tối đa 6 chữ số thập phân.");
            }

            if (longitude.HasValue
                && decimal.Round(longitude.Value, 6) != longitude.Value)
            {
                AddValidationMessage(
                    $"{label}: kinh độ tối đa 6 chữ số thập phân.");
            }

            var input = new RequestStopInput
            {
                Id = stop.Id,
                LocationConfirmationToken = stop.LocationConfirmationToken,
                ClientKey = stop.ClientKey,
                StopType = stop.StopType,
                SequenceNumber = stop.SequenceNumber,
                ContactName = stop.ContactName?.Trim() ?? string.Empty,
                ContactPhone = stop.ContactPhone?.Trim() ?? string.Empty,
                Address = stop.Address?.Trim() ?? string.Empty,
                Latitude = latitude,
                Longitude = longitude,

                WindowStartAt = ReadOptionalTime(
                    stop.WindowStartText,
                    $"{label}: giờ bắt đầu",
                    original?.WindowStartAt ?? _excelImport?.Stops.FirstOrDefault(s=>s.ClientKey==stop.ClientKey)?.WindowStartAt,prefix+".WindowStartAt"),

                WindowEndAt = ReadOptionalTime(
                    stop.WindowEndText,
                    $"{label}: giờ kết thúc",
                    original?.WindowEndAt ?? _excelImport?.Stops.FirstOrDefault(s=>s.ClientKey==stop.ClientKey)?.WindowEndAt,prefix+".WindowEndAt"),

                Note = OptionalText(stop.Note)
            };

            ValidateInput(input, label,prefix);
            stopInputs.Add(input);
        }

        var lotInputs = new List<CargoLotInput>();

        for (var index = 0; index < CargoLots.Count; index++)
        {
            var lot = CargoLots[index];
            var label = $"Lô {index + 1}";
            var prefix = $"CargoLots[{index}]";

            var input = new CargoLotInput
            {
                ClientKey = lot.ClientKey,
                Id = lot.Id,
                CargoName = lot.CargoName?.Trim() ?? string.Empty,
                Unit = lot.Unit?.Trim() ?? string.Empty,

                PickupStopKey = lot.PickupStopKey ?? Guid.Empty,
                DeliveryStopKey = lot.DeliveryStopKey ?? Guid.Empty,

                Quantity = ReadDecimal(
                    lot.QuantityText,
                    $"{label}: số lượng",
                    required: true,path: prefix+".Quantity"),

                WeightKg = ReadDecimal(
                    lot.WeightKgText,
                    $"{label}: khối lượng",
                    required: true,path: prefix+".WeightKg"),

                VolumeM3 = ReadDecimal(
                    lot.VolumeM3Text,
                    $"{label}: thể tích",
                    required: false,path: prefix+".VolumeM3"),

                DeclaredValue = ReadDecimal(
                    lot.DeclaredValueText,
                    $"{label}: giá trị khai báo",
                    required: false, scale: 2,path: prefix+".DeclaredValue"),

                HandlingNote = OptionalText(lot.HandlingNote)
            };

            ValidateInput(input, label,prefix);
            lotInputs.Add(input);
        }

        TransportRequestDraftInput request;

        if (_requestId.HasValue)
        {
            request = new UpdateTransportRequestDraftRequest
            {
                CustomerId = SelectedCustomerId,
                RowVersion = _rowVersion,
                RequestedPickupAt = pickupAt,
                RequestedDeliveryAt = deliveryAt,
                Stops = stopInputs,
                CargoLots = lotInputs
            };
        }
        else
        {
            request = new CreateTransportRequestDraftRequest
            {
                SourceType = _sourceType,
                CustomerId = SelectedCustomerId,
                RequestedPickupAt = pickupAt,
                RequestedDeliveryAt = deliveryAt,
                Stops = stopInputs,
                CargoLots = lotInputs
            };
        }

        ValidateInput(request, "Yêu cầu");
        foreach (var error in TransportRequestTimeRules.Validate(request, _clock))
            foreach (var message in error.Value)
                AddValidationMessage(DescribeServerError(error.Key, message),error.Key);
        try
        {
            if(lotInputs.Sum(l=>l.WeightKg ?? 0)>99999999999.999m || lotInputs.Sum(l=>l.VolumeM3 ?? 0)>99999999999.999m)
                AddValidationMessage("Lô hàng: tổng khối lượng/thể tích vượt numeric(14,3) hiện có. Kiểm tra lại số liệu.","CargoLots");
        }
        catch(OverflowException) { AddValidationMessage("Lô hàng: tổng vượt phạm vi số cho phép.","CargoLots"); }

        return ValidationMessages.Count == 0 ? request : null;
    }

    private decimal? ReadDecimal(
        string? text,
        string label,
        bool required, int scale = 3,string? path = null)
    {
        var value = text?.Trim();

        if (string.IsNullOrEmpty(value))
        {
            if (required)
            {
                AddValidationMessage($"{label}: chưa nhập.",path);
            }

            return null;
        }

        if (!ExactDecimalInput.TryParse(value, scale, out var number))
        {
            AddValidationMessage(
                $"{label}: nhập số hợp lệ, dùng dấu chấm cho phần " +
                $"thập phân (tối đa {scale} chữ số) và không dùng dấu phân cách hàng nghìn.",path);

            return null;
        }

        return number;
    }

    private DateTimeOffset? ReadOptionalTime(
        string? text,
        string label,
        DateTimeOffset? original,string? path = null)
    {
        var value = text?.Trim();

        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        // Giữ nguyên thời điểm gốc, gồm giây/phần lẻ,
        // nếu người dùng không sửa chuỗi giờ hiển thị.
        if (original.HasValue
            && value == FormatEditorTime(original))
        {
            return original.Value.ToUniversalTime();
        }

        if (!DateTime.TryParseExact(
                value,
                "yyyy-MM-dd HH:mm",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var time))
        {
            AddValidationMessage(
                $"{label}: vui lòng chọn đủ ngày (dd/MM/yyyy), giờ và phút (HH:mm), hoặc xóa toàn bộ để bỏ trống.",path);

            return null;
        }

        try
        {
            var vietnamTime = new DateTimeOffset(
                DateTime.SpecifyKind(time, DateTimeKind.Unspecified), TimeSpan.FromHours(7));
            return vietnamTime.ToUniversalTime();
        }
        catch (ArgumentOutOfRangeException)
        {
            AddValidationMessage($"{label}: thời điểm vượt phạm vi xử lý múi giờ.",path);
            return null;
        }
    }

    private void ValidateInput(object input, string label,string prefix = "")
    {
        var results = new List<ValidationResult>();

        Validator.TryValidateObject(
            input,
            new ValidationContext(input),
            results,
            validateAllProperties: true);

        foreach (var result in results)
        {
            if (result.MemberNames.Contains(nameof(TransportRequestDraftInput.RequestedDeliveryAt)))
                RequestedDeliveryError = result.ErrorMessage ?? "Giờ giao dự kiến không hợp lệ.";
            var members = result.MemberNames.ToArray();
            foreach(var member in members.Length==0 ? new[]{""} : members)
                AddValidationMessage($"{label}: {result.ErrorMessage ?? "Dữ liệu không hợp lệ."}",
                    string.IsNullOrEmpty(prefix) ? member : prefix+"."+member);
        }
    }

    private void AddValidationMessage(string message,string? path = null)
    {
        RecordIssue(message,path);
        if (!ValidationMessages.Contains(message))
        {
            ValidationMessages.Add(message);
        }
    }

    private string DescribeServerError(string path, string message)
    {
        path = path.TrimStart('$', '.');
        if (path.StartsWith("request.", StringComparison.OrdinalIgnoreCase)) path = path[8..];
        if (path.Equals(nameof(TransportRequestDraftInput.RequestedPickupAt), StringComparison.OrdinalIgnoreCase))
        {
            RequestedPickupError = message;
            return $"Giờ lấy dự kiến: {message}";
        }
        if (path.Equals(nameof(TransportRequestDraftInput.RequestedDeliveryAt), StringComparison.OrdinalIgnoreCase))
        {
            RequestedDeliveryError = message;
            return $"Giờ giao dự kiến: {message}";
        }
        var match = System.Text.RegularExpressions.Regex.Match(path,
            @"^(StopsById|CargoLotsById|Stops|CargoLots)\[(\d+)\](?:\.(.*))?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success || !long.TryParse(match.Groups[2].Value, out var key))
            return $"{path}: {message}";
        var group = match.Groups[1].Value;
        var byId = group.EndsWith("ById", StringComparison.OrdinalIgnoreCase);
        if (group.StartsWith("Stops", StringComparison.OrdinalIgnoreCase))
        {
            var stop = byId ? Stops.FirstOrDefault(s => s.Id == key)
                : key < Stops.Count ? Stops[(int)key] : null;
            if (stop is not null)
            {
                if (ValidationMessages.Count == 0) SelectedStop = stop;
                return $"Điểm {stop.SequenceNumber} ({match.Groups[3].Value}): {message}";
            }
        }
        else
        {
            var lot = byId ? CargoLots.FirstOrDefault(l => l.Id == key)
                : key < CargoLots.Count ? CargoLots[(int)key] : null;
            if (lot is not null)
            {
                if (ValidationMessages.Count == 0) SelectedLot = lot;
                return $"Lô {CargoLots.IndexOf(lot) + 1} — {lot.CargoName} ({match.Groups[3].Value}): {message}";
            }
        }
        return $"{path}: {message}";
    }

    private static string? OptionalText(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? null
            : value.Trim();
    }
}
