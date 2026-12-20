using System.Collections.ObjectModel;
using System.Globalization;
using Logistics.Admin.Wpf.Commands;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Customers;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed partial class TransportRequestEditorViewModel : BaseViewModel
{
    private readonly ITransportRequestApiClient _requestClient;
    private readonly ICustomerApiClient _customerClient;
    private readonly IRegularCustomerApiClient? _regularCustomerClient;
    private readonly TimeProvider _clock;
    private readonly IAuthenticationSession? _session;
    private Logistics.Contracts.RegularCustomers.FrameworkAgreementResponse? _activeAgreement;
    private bool? _useFrameworkAgreement;
    private bool _frameworkAgreementChanged;
    private long _agreementVersion;
    public bool IsStaff => WorkspaceAccess.IsStaff(_session);
    public string CustomerSearch { get; set; } = "";
    public System.Windows.Visibility CustomerLookupVisibility => IsStaff ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    private readonly List<AsyncRelayCommand> _commands = [];

    private long? _requestId;
    private long? _rowVersion;
    private int _originalLotCount;
    private string _requestCode = string.Empty;
    private string _sourceType = "Manual";
    public string SourceType => _sourceType;

    private bool _isBusy;
    private bool _initialized;
    private string _statusMessage = string.Empty;
    private int _selectedTabIndex;
    public int SelectedTabIndex { get => _selectedTabIndex; set => SetProperty(ref _selectedTabIndex, value); }

    private long? _selectedCustomerId;
    private string _requestedPickupText = string.Empty;
    private string _requestedDeliveryText = string.Empty;

    private TransportRequestStopEditorItem? _selectedStop;
    private TransportRequestCargoEditorItem? _selectedLot;

    public TransportRequestEditorViewModel(
        ITransportRequestApiClient requestClient,
        ICustomerApiClient customerClient,
        TimeProvider? clock = null,
        IAuthenticationSession? session = null,
        IRegularCustomerApiClient? regularCustomerClient = null)
    {
        _requestClient = requestClient;
        _customerClient = customerClient;
        _regularCustomerClient = regularCustomerClient;
        _session = session;
        _clock = clock ?? TimeProvider.System;

        InitializeRowCommands();
        InitializeSaveCommand();
        InitializeUx();
    }

    public ObservableCollection<RequestCustomerOption> Customers { get; } = [];

    public ObservableCollection<TransportRequestStopEditorItem> Stops
    {
        get;
    } = [];

    public ObservableCollection<TransportRequestCargoEditorItem> CargoLots
    {
        get;
    } = [];

    public ObservableCollection<string> ValidationMessages { get; } = [];

    public TransportRequestDetailResponse? SavedResult { get; private set; }

    public string Heading => !_requestId.HasValue
        ? "Tạo yêu cầu vận chuyển"
        : string.IsNullOrEmpty(_requestCode)
            ? "Đang mở yêu cầu..."
            : $"Sửa nháp {_requestCode}";

    public bool CanEdit =>
        _initialized
        && !IsBusy
        && SavedResult is null
        && !_saveNeedsRecheck;

    // Theo guard SQL, yêu cầu đã có lô không đổi Customer.
    public bool CanChooseCustomer =>
        CanEdit && _originalLotCount == 0;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                NotifyEditorStateChanged();
            }
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public Logistics.Contracts.RegularCustomers.FrameworkAgreementResponse? ActiveAgreement
    {
        get => _activeAgreement;
        private set
        {
            if (SetProperty(ref _activeAgreement, value))
            {
                OnPropertyChanged(nameof(HasFrameworkAgreementOption));
                OnPropertyChanged(nameof(FrameworkAgreementSummaryText));
            }
        }
    }

    public bool HasFrameworkAgreementOption =>
        _activeAgreement is not null || _loadedDetail?.Request.FrameworkAgreementId.HasValue == true;

    public bool UseFrameworkAgreement
    {
        get => _useFrameworkAgreement ?? _loadedDetail?.Request.FrameworkAgreementId.HasValue == true;
        set
        {
            if (_useFrameworkAgreement == value && _frameworkAgreementChanged) return;
            _useFrameworkAgreement = value;
            _frameworkAgreementChanged = true;
            OnPropertyChanged(nameof(UseFrameworkAgreement));
            OnPropertyChanged(nameof(FrameworkAgreementSummaryText));
        }
    }

    public string FrameworkAgreementSummaryText
    {
        get
        {
            if (_activeAgreement is { } fa)
            {
                return $"HĐNT đang hiệu lực: {fa.AgreementNumber} (đến {fa.EffectiveTo.ToLocalTime():dd/MM/yyyy HH:mm})";
            }
            if (_loadedDetail?.Request.FrameworkAgreementNumber is { } existingNum)
            {
                return $"Đang gắn HĐNT: {existingNum}";
            }
            return "Khách hàng chưa có hợp đồng nguyên tắc hiệu lực.";
        }
    }

    private async Task LoadActiveAgreementAsync(long? customerId)
    {
        var version = ++_agreementVersion;
        if (_regularCustomerClient is null || customerId is not { } id || id <= 0)
        {
            ActiveAgreement = null;
            return;
        }

        try
        {
            var active = await _regularCustomerClient.GetActiveAgreementAsync(id);
            if (version != _agreementVersion || SelectedCustomerId != id) return;
            ActiveAgreement = active;
        }
        catch (Exception)
        {
            if (version == _agreementVersion) ActiveAgreement = null;
        }
    }

    public long? SelectedCustomerId
    {
        get => _selectedCustomerId;
        set
        {
            if (SetProperty(ref _selectedCustomerId, value))
            {
                if (_initialized)
                {
                    _frameworkAgreementChanged = false;
                    _useFrameworkAgreement = _requestId.HasValue ? null : false;
                    OnPropertyChanged(nameof(UseFrameworkAgreement));
                }
                _ = LoadActiveAgreementAsync(value);
                NotifyEditorStateChanged();
            }
        }
    }

    public string RequestedPickupText
    {
        get => _requestedPickupText;
        set
        {
            if (_requestedPickupText == value) return;
            RequestedPickupError = RequestedDeliveryError = string.Empty;
            SetProperty(ref _requestedPickupText, value);
        }
    }

    public string RequestedDeliveryText
    {
        get => _requestedDeliveryText;
        set
        {
            if (_requestedDeliveryText == value) return;
            RequestedDeliveryError = string.Empty;
            SetProperty(ref _requestedDeliveryText, value);
        }
    }

    private string _requestedDeliveryError = string.Empty;
    private string _requestedPickupError = string.Empty;
    public string RequestedPickupError
    {
        get => _requestedPickupError;
        private set => SetProperty(ref _requestedPickupError, value);
    }
    public string RequestedDeliveryError
    {
        get => _requestedDeliveryError;
        private set => SetProperty(ref _requestedDeliveryError, value);
    }

    public TransportRequestStopEditorItem? SelectedStop
    {
        get => _selectedStop;
        set
        {
            if (SetProperty(ref _selectedStop, value))
            {
                NotifyEditorStateChanged();
            }
        }
    }

    public TransportRequestCargoEditorItem? SelectedLot
    {
        get => _selectedLot;
        set
        {
            if (SetProperty(ref _selectedLot, value))
            {
                NotifyEditorStateChanged();
            }
        }
    }

    public async Task SearchCustomersAsync()
    {
        if (!IsStaff || !CanChooseCustomer) return;
        var current = SelectedCustomer;
        IsBusy = true;
        try
        {
            var rows = await _customerClient.LookupAsync(CustomerSearch);
            Customers.Clear();
            foreach (var row in rows.Where(row => row.EligibleForRequest)) Customers.Add(RequestCustomerOption.FromLookup(row));
            if (current is not null && Customers.All(c => c.Id != current.Id)) Customers.Add(current);
            SelectedCustomerId = current?.Id;
            StatusMessage = $"Tìm thấy {rows.Count(row => row.EligibleForRequest)} khách hàng đủ điều kiện.";
        }
        catch (Exception error) { StatusMessage = error.Message; }
        finally { IsBusy = false; }
    }

    public async Task InitializeAsync(
        long? requestId = null,
        CancellationToken cancellationToken = default)
    {
        if (IsBusy || _initialized)
        {
            return;
        }

        _requestId = requestId;
        OnPropertyChanged(nameof(Heading));

        IsBusy = true;
        StatusMessage = "Đang tải dữ liệu form...";

        try
        {
            var customers = (IsStaff
                ? (await _customerClient.LookupAsync(null, cancellationToken)).Select(RequestCustomerOption.FromLookup)
                : (await _customerClient.GetListAsync(cancellationToken)).Select(RequestCustomerOption.FromCustomer)).ToList();

            TransportRequestDetailResponse? detail = null;

            if (requestId.HasValue)
            {
                detail = await _requestClient.GetByIdAsync(
                    requestId.Value,
                    cancellationToken);

                if (detail.Request.Status != "Draft"
                    || detail.Request.SourceType is not ("Manual" or "Excel" or "FixedForm")
                    || detail.Request.RequestType != "Normal")
                {
                    throw new AuthenticationApiException(
                        "Chỉ mở sửa yêu cầu thường đang ở trạng thái nháp.");
                }
            }

            if (IsStaff && detail is not null && customers.All(c => c.Id != detail.Request.CustomerId))
                customers.Add(new(detail.Request.CustomerId, "", detail.Request.CustomerName,
                    detail.CustomerIsActive && detail.CustomerIsEmailVerified, Email: detail.CustomerEmail));

            var stopItems = detail?.Stops
                .Select(TransportRequestStopEditorItem.FromResponse)
                .ToArray()
                ?? [];

            var stopKeys = stopItems.ToDictionary(
                stop => stop.Id!.Value,
                stop => stop.ClientKey);

            var cargoItems = detail?.CargoLots
                .Select(lot =>
                    TransportRequestCargoEditorItem.FromResponse(
                        lot,
                        stopKeys))
                .ToArray()
                ?? [];

            cancellationToken.ThrowIfCancellationRequested();

            Customers.Clear();

            foreach (var customer in customers)
            {
                var isEligible =
                    customer.Eligible;

                var isCurrent =
                    detail is not null
                    && customer.Id == detail.Request.CustomerId;

                if (isEligible || isCurrent)
                {
                    Customers.Add(customer);
                }
            }

            Stops.Clear();

            foreach (var stop in stopItems)
            {
                Stops.Add(stop);
            }

            CargoLots.Clear();

            foreach (var cargo in cargoItems)
            {
                CargoLots.Add(cargo);
            }
            _loadedDetail = detail;
            _sourceType = detail?.Request.SourceType ?? "Manual";
            _rowVersion = detail?.Request.RowVersion;
            _requestCode = detail?.Request.RequestCode ?? string.Empty;
            _originalLotCount = cargoItems.Length;
            _frameworkAgreementChanged = false;
            _useFrameworkAgreement = detail is null ? false : null;

            SelectedCustomerId = detail?.Request.CustomerId;
            OnPropertyChanged(nameof(UseFrameworkAgreement));
            OnPropertyChanged(nameof(HasFrameworkAgreementOption));
            OnPropertyChanged(nameof(FrameworkAgreementSummaryText));

            RequestedPickupText = FormatEditorTime(
                detail?.RequestedPickupAt);

            RequestedDeliveryText = FormatEditorTime(
                detail?.RequestedDeliveryAt);

            _initialized = true;
            MarkClean();
            SelectedStop = Stops.FirstOrDefault(); SelectedLot = CargoLots.FirstOrDefault();

            OnPropertyChanged(nameof(Heading));
            NotifyEditorStateChanged();

            StatusMessage = Customers.Count == 0
                ? "Chưa có Customer hoạt động và đã xác minh email."
                : detail is null
                    ? "Chọn Customer và nhập thông tin yêu cầu."
                    : "Đã mở nháp. Thay đổi chỉ được lưu khi bấm Lưu nháp.";
            if (detail is not null)
            {
                var now = _clock.GetUtcNow();
                if (detail.RequestedPickupAt < now || detail.RequestedDeliveryAt < now)
                    StatusMessage += " Có thời gian đã qua; dữ liệu được giữ nguyên. Hãy điều chỉnh trước khi lưu/gửi.";
            }
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            StatusMessage = "Đã hủy tải dữ liệu form.";
        }
        catch (AuthenticationApiException exception)
        {
            StatusMessage = exception.Message;
        }
        catch (Exception)
        {
            StatusMessage =
                "Không tải được dữ liệu form. Vui lòng đóng và mở lại.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private AsyncRelayCommand RegisterCommand(
        AsyncRelayCommand command)
    {
        _commands.Add(command);
        return command;
    }

    private void NotifyEditorStateChanged()
    {
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanChooseCustomer));

        foreach (var command in _commands)
        {
            command.NotifyCanExecuteChanged();
        }
    }

    private static string FormatEditorTime(DateTimeOffset? value)
    {
        return value.HasValue
            ? value.Value.ToOffset(TimeSpan.FromHours(7))
                .ToString(
                    "yyyy-MM-dd HH:mm",
                    CultureInfo.InvariantCulture)
            : string.Empty;
    }
}
