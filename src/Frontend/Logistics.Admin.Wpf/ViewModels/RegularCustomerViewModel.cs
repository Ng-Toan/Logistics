using System.Collections.ObjectModel;
using System.Windows;
using Logistics.Admin.Wpf.Commands;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.RegularCustomers;
using Logistics.Contracts.Staff;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed class RegularCustomerViewModel : BaseViewModel, IDisposable
{
    private readonly IRegularCustomerApiClient _regularApi;
    private readonly ICustomerApiClient _customerApi;
    private readonly IAuthenticationSession _session;

    private CancellationTokenSource? _loadCts;
    private long _loadVersion;
    private bool _isLoading;
    private bool _isBusy;
    private bool _outcomeUnknownLock;
    private bool _includeInactive;
    private string _customerSearch = string.Empty;
    private string _statusMessage = "Chọn khách hàng để quản lý hợp đồng nguyên tắc, sổ địa chỉ và mẫu vận chuyển.";
    private CustomerLookupItem? _selectedCustomer;
    private FrameworkAgreementResponse? _selectedAgreement;
    private SavedAddressResponse? _selectedAddress;
    private OrderTemplateSummaryResponse? _selectedTemplate;
    private FrameworkAgreementResponse? _activeAgreement;
    private int _selectedTabIndex;

    public RegularCustomerViewModel(
        IRegularCustomerApiClient regularApi,
        ICustomerApiClient customerApi,
        IAuthenticationSession session)
    {
        _regularApi = regularApi;
        _customerApi = customerApi;
        _session = session;

        SearchCustomersCommand = new AsyncRelayCommand(() => LoadCustomersAsync(), () => !IsBusy);
        RefreshCommand = new AsyncRelayCommand(() => LoadCustomerDataAsync(), () => !IsBusy && SelectedCustomer is not null);
    }

    public ObservableCollection<CustomerLookupItem> Customers { get; } = [];
    public ObservableCollection<FrameworkAgreementResponse> Agreements { get; } = [];
    public ObservableCollection<SavedAddressResponse> SavedAddresses { get; } = [];
    public ObservableCollection<OrderTemplateSummaryResponse> Templates { get; } = [];

    public AsyncRelayCommand SearchCustomersCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }

    public bool IsAdmin => _session.IsAuthenticated && !WorkspaceAccess.IsStaff(_session);
    public Visibility AdminVisibility => IsAdmin ? Visibility.Visible : Visibility.Collapsed;

    public string CustomerSearch
    {
        get => _customerSearch;
        set => SetProperty(ref _customerSearch, value);
    }

    public bool IncludeInactive
    {
        get => _includeInactive;
        set
        {
            if (SetProperty(ref _includeInactive, value) && SelectedCustomer is not null)
            {
                _ = LoadCustomerDataAsync();
            }
        }
    }

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set => SetProperty(ref _selectedTabIndex, value);
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                NotifyActions();
            }
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                SearchCustomersCommand.NotifyCanExecuteChanged();
                RefreshCommand.NotifyCanExecuteChanged();
                NotifyActions();
            }
        }
    }

    public bool OutcomeUnknownLock
    {
        get => _outcomeUnknownLock;
        private set
        {
            if (SetProperty(ref _outcomeUnknownLock, value))
            {
                NotifyActions();
            }
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    public CustomerLookupItem? SelectedCustomer
    {
        get => _selectedCustomer;
        set
        {
            if (SetProperty(ref _selectedCustomer, value))
            {
                ActiveAgreement = null;
                Agreements.Clear();
                SavedAddresses.Clear();
                Templates.Clear();
                SelectedAgreement = null;
                SelectedAddress = null;
                SelectedTemplate = null;
                RefreshCommand.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(SelectedCustomerSummary));
                NotifyActions();
                if (value is not null)
                {
                    _ = LoadCustomerDataAsync();
                }
            }
        }
    }

    public FrameworkAgreementResponse? ActiveAgreement
    {
        get => _activeAgreement;
        private set
        {
            if (SetProperty(ref _activeAgreement, value))
            {
                OnPropertyChanged(nameof(ActiveAgreementText));
            }
        }
    }

    public string SelectedCustomerSummary => SelectedCustomer is null
        ? "Chưa chọn khách hàng."
        : $"{SelectedCustomer.Code} · {SelectedCustomer.Name} · {(SelectedCustomer.IsRegular ? "Khách quen" : "Khách thường")}";

    public string ActiveAgreementText => ActiveAgreement is null
        ? "Chưa có hợp đồng nguyên tắc còn hiệu lực."
        : $"Đang hiệu lực: {ActiveAgreement.AgreementNumber} (đến {ActiveAgreement.EffectiveTo.ToLocalTime():dd/MM/yyyy HH:mm})";

    public FrameworkAgreementResponse? SelectedAgreement
    {
        get => _selectedAgreement;
        set
        {
            if (SetProperty(ref _selectedAgreement, value))
            {
                NotifyActions();
            }
        }
    }

    public SavedAddressResponse? SelectedAddress
    {
        get => _selectedAddress;
        set
        {
            if (SetProperty(ref _selectedAddress, value))
            {
                NotifyActions();
            }
        }
    }

    public OrderTemplateSummaryResponse? SelectedTemplate
    {
        get => _selectedTemplate;
        set
        {
            if (SetProperty(ref _selectedTemplate, value))
            {
                NotifyActions();
            }
        }
    }

    public bool CanMutate => IsAdmin && !IsBusy && !OutcomeUnknownLock && SelectedCustomer is not null;
    public bool CanEditAgreement => CanMutate && SelectedAgreement is { Status: "DRAFT" or "ACTIVE" or "SUSPENDED" };
    public bool CanActivateAgreement => CanMutate && SelectedAgreement is { Status: "DRAFT" };
    public bool CanSuspendAgreement => CanMutate && SelectedAgreement is { Status: "ACTIVE" };
    public bool CanResumeAgreement => CanMutate && SelectedAgreement is { Status: "SUSPENDED" };
    public bool CanTerminateAgreement => CanMutate && SelectedAgreement is { Status: "ACTIVE" or "SUSPENDED" };
    public bool CanMarkSelectedExpired => CanMutate && SelectedAgreement is { Status: "ACTIVE" or "SUSPENDED" } agreement
        && (string.Equals(agreement.EffectiveStatus, "EXPIRED", StringComparison.OrdinalIgnoreCase)
            || agreement.EffectiveTo <= DateTimeOffset.UtcNow);
    public bool CanEditAddress => CanMutate && SelectedAddress is { IsActive: true };
    public bool CanEditTemplate => CanMutate && SelectedTemplate is { IsActive: true };
    public bool CanCreateOrderFromTemplate => !IsBusy && !OutcomeUnknownLock && SelectedCustomer is not null && SelectedTemplate is { IsActive: true };

    public void NotifyActions()
    {
        OnPropertyChanged(nameof(CanMutate));
        OnPropertyChanged(nameof(CanEditAgreement));
        OnPropertyChanged(nameof(CanActivateAgreement));
        OnPropertyChanged(nameof(CanSuspendAgreement));
        OnPropertyChanged(nameof(CanResumeAgreement));
        OnPropertyChanged(nameof(CanTerminateAgreement));
        OnPropertyChanged(nameof(CanMarkSelectedExpired));
        OnPropertyChanged(nameof(CanEditAddress));
        OnPropertyChanged(nameof(CanEditTemplate));
        OnPropertyChanged(nameof(CanCreateOrderFromTemplate));
    }

    public void RegisterOutcomeUnknown(string message)
    {
        OutcomeUnknownLock = true;
        StatusMessage = message;
    }

    public async Task LoadCustomersAsync(CancellationToken cancellationToken = default)
    {
        CancelPendingLoad();
        var version = ++_loadVersion;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _loadCts = cts;
        IsLoading = true;
        try
        {
            var items = await _customerApi.LookupAsync(CustomerSearch, cts.Token);
            if (version != _loadVersion || cts.IsCancellationRequested)
            {
                return;
            }

            var priorId = SelectedCustomer?.Id;
            Customers.Clear();
            foreach (var item in items.OrderByDescending(i => i.IsRegular).ThenBy(i => i.Name))
            {
                Customers.Add(item);
            }

            var next = priorId.HasValue
                ? Customers.FirstOrDefault(c => c.Id == priorId.Value) ?? Customers.FirstOrDefault()
                : Customers.FirstOrDefault();
            SelectedCustomer = next;
            StatusMessage = Customers.Count == 0
                ? "Không tìm thấy khách hàng phù hợp."
                : $"Đã tải {Customers.Count} khách hàng.";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (version == _loadVersion)
            {
                StatusMessage = ex.Message;
            }
        }
        finally
        {
            if (version == _loadVersion)
            {
                IsLoading = false;
            }
        }
    }

    public async Task LoadCustomerDataAsync(CancellationToken cancellationToken = default)
    {
        var customer = SelectedCustomer;
        if (customer is null)
        {
            return;
        }

        CancelPendingLoad();
        var version = ++_loadVersion;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _loadCts = cts;
        IsLoading = true;
        try
        {
            var allowInactive = IsAdmin && IncludeInactive;
            var activeTask = _regularApi.GetActiveAgreementAsync(customer.Id, cts.Token);
            var addressesTask = _regularApi.GetSavedAddressesAsync(customer.Id, allowInactive, cts.Token);
            var templatesTask = _regularApi.GetTemplatesAsync(customer.Id, allowInactive, cts.Token);
            Task<IReadOnlyList<FrameworkAgreementResponse>> agreementsTask = IsAdmin
                ? _regularApi.GetAgreementsAsync(customer.Id, cts.Token)
                : Task.FromResult<IReadOnlyList<FrameworkAgreementResponse>>([]);

            await Task.WhenAll(activeTask, addressesTask, templatesTask, agreementsTask);
            if (version != _loadVersion || cts.IsCancellationRequested || SelectedCustomer?.Id != customer.Id)
            {
                return;
            }

            ActiveAgreement = activeTask.Result;
            var priorAgreementId = SelectedAgreement?.Id;
            Agreements.Clear();
            foreach (var row in IsAdmin ? agreementsTask.Result : (ActiveAgreement is null ? [] : [ActiveAgreement]))
            {
                Agreements.Add(row);
            }
            SelectedAgreement = priorAgreementId.HasValue
                ? Agreements.FirstOrDefault(a => a.Id == priorAgreementId.Value)
                : Agreements.FirstOrDefault();

            var priorAddressId = SelectedAddress?.Id;
            SavedAddresses.Clear();
            foreach (var row in addressesTask.Result)
            {
                SavedAddresses.Add(row);
            }
            SelectedAddress = priorAddressId.HasValue
                ? SavedAddresses.FirstOrDefault(a => a.Id == priorAddressId.Value)
                : SavedAddresses.FirstOrDefault();

            var priorTemplateId = SelectedTemplate?.Id;
            Templates.Clear();
            foreach (var row in templatesTask.Result)
            {
                Templates.Add(row);
            }
            SelectedTemplate = priorTemplateId.HasValue
                ? Templates.FirstOrDefault(t => t.Id == priorTemplateId.Value)
                : Templates.FirstOrDefault();

            // Explicit reload/readback succeeded, so clear any OutcomeUnknown write lock.
            OutcomeUnknownLock = false;
            StatusMessage = $"Đã tải dữ liệu khách hàng {customer.Code}.";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (version == _loadVersion)
            {
                StatusMessage = ex.Message;
            }
        }
        finally
        {
            if (version == _loadVersion)
            {
                IsLoading = false;
            }
        }
    }

    public async Task ExecuteAgreementActionAsync(Func<Task<FrameworkAgreementResponse>> action, string successMessage)
    {
        if (!CanMutate)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await action();
            StatusMessage = successMessage;
            await LoadCustomerDataAsync();
        }
        catch (AuthenticationApiException ex)
        {
            if (ex.OutcomeUnknown)
            {
                RegisterOutcomeUnknown(ex.Message + " Bấm Làm mới để đối chiếu dữ liệu trước khi thao tác tiếp.");
            }
            else
            {
                StatusMessage = ex.Message;
            }
        }
        catch (Exception ex)
        {
            RegisterOutcomeUnknown($"Chưa xác định được kết quả ({ex.Message}). Bấm Làm mới để đối chiếu.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task DeactivateAddressAsync()
    {
        if (!CanEditAddress || SelectedCustomer is null || SelectedAddress is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _regularApi.DeactivateSavedAddressAsync(SelectedCustomer.Id, SelectedAddress.Id, SelectedAddress.RowVersion);
            StatusMessage = "Đã ngừng sử dụng địa chỉ đã lưu.";
            await LoadCustomerDataAsync();
        }
        catch (AuthenticationApiException ex)
        {
            if (ex.OutcomeUnknown)
            {
                RegisterOutcomeUnknown(ex.Message + " Bấm Làm mới để đối chiếu.");
            }
            else
            {
                StatusMessage = ex.Message;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            RegisterOutcomeUnknown($"Chưa xác định được kết quả ({ex.Message}). Bấm Làm mới để đối chiếu.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task DeactivateTemplateAsync()
    {
        if (!CanEditTemplate || SelectedCustomer is null || SelectedTemplate is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _regularApi.DeactivateTemplateAsync(SelectedCustomer.Id, SelectedTemplate.Id, SelectedTemplate.RowVersion);
            StatusMessage = "Đã ngừng sử dụng mẫu vận chuyển.";
            await LoadCustomerDataAsync();
        }
        catch (AuthenticationApiException ex)
        {
            if (ex.OutcomeUnknown)
            {
                RegisterOutcomeUnknown(ex.Message + " Bấm Làm mới để đối chiếu.");
            }
            else
            {
                StatusMessage = ex.Message;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            RegisterOutcomeUnknown($"Chưa xác định được kết quả ({ex.Message}). Bấm Làm mới để đối chiếu.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void CancelPendingLoad()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
    }

    public void Dispose()
    {
        _loadVersion++;
        CancelPendingLoad();
    }
}
