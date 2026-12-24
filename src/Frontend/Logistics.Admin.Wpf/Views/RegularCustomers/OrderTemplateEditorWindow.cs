using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Quotations;
using Logistics.Contracts.RegularCustomers;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Views.RegularCustomers;

internal sealed class OrderTemplateEditorWindow : Window
{
    private sealed class StopRow
    {
        public Guid ClientKey { get; set; } = Guid.NewGuid();
        public long? Id { get; set; }
        public long? SavedAddressId { get; set; }
        public int SequenceNumber { get; set; }
        public string StopType { get; set; } = "PICKUP";
        public string Address { get; set; } = "";
        public decimal? Latitude { get; set; }
        public decimal? Longitude { get; set; }
        public string? LocationConfirmationToken { get; set; }
        public string ContactName { get; set; } = "";
        public string ContactPhone { get; set; } = "";
        public string HandlingProvider { get; set; } = "CUSTOMER";
        public string DisplayLabel => $"#{SequenceNumber} · {RegularCustomerDialogStyle.StopLabel(StopType)} · {Address}";
    }

    private sealed class LotRow
    {
        public Guid PickupStopKey { get; set; }
        public Guid DeliveryStopKey { get; set; }
        public string CargoName { get; set; } = "";
        public string Unit { get; set; } = "BOX";
        public string UnitLabel
        {
            get => Unit == "BOX" ? "Thùng" : Unit;
            set
            {
                if (value != UnitLabel) Unit = value;
            }
        }
        public decimal Quantity { get; set; } = 1m;
        public decimal WeightKg { get; set; } = 10m;
        public string? Note { get; set; }
    }

    private readonly IRegularCustomerApiClient _regularApi;
    private readonly ITransportRequestApiClient _requestApi;
    private readonly IRequestStopLocationPicker _locationPicker;
    private readonly long _customerId;
    private readonly OrderTemplateDetailResponse? _existing;
    private readonly ObservableCollection<StopRow> _stops = [];
    private readonly ObservableCollection<LotRow> _lots = [];
    private readonly TextBox _nameBox = new() { Height = 34, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly ComboBox _vehicleCombo = new() { Height = 34, DisplayMemberPath = "Name", SelectedValuePath = "Id" };
    private readonly CheckBox _useFrameworkCheck = new() { Content = "Mặc định áp dụng Hợp đồng nguyên tắc", IsChecked = true, Margin = new Thickness(0, 8, 0, 8) };
    private readonly TextBox _noteBox = new() { Height = 48, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true };
    private readonly DataGrid _stopsGrid = new() { AutoGenerateColumns = false, MinHeight = 200, MaxHeight = 320, CanUserAddRows = false };
    private readonly DataGrid _lotsGrid = new() { AutoGenerateColumns = false, MinHeight = 200, MaxHeight = 320, CanUserAddRows = false };
    private readonly TextBlock _errorText = new() { Foreground = System.Windows.Media.Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly Button _saveButton = new() { Content = "Lưu mẫu", Width = 126, Height = 36 };
    private IReadOnlyList<SavedAddressResponse> _addresses = [];
    private bool _saving;

    public bool OutcomeUnknown { get; private set; }
    public OrderTemplateDetailResponse? SavedTemplate { get; private set; }

    public OrderTemplateEditorWindow(
        IRegularCustomerApiClient regularApi,
        ITransportRequestApiClient requestApi,
        IRequestStopLocationPicker locationPicker,
        long customerId,
        OrderTemplateDetailResponse? existing)
    {
        _regularApi = regularApi;
        _requestApi = requestApi;
        _locationPicker = locationPicker;
        _customerId = customerId;
        _existing = existing;

        Title = existing is null ? "Tạo mẫu vận chuyển" : $"Sửa mẫu {existing.Summary.TemplateCode}";
        Width = 760;
        Height = 680;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        RegularCustomerDialogStyle.Apply(this, _vehicleCombo);
        RegularCustomerDialogStyle.Button(_saveButton, "Checkmark24", primary: true);

        _nameBox.Text = existing?.Summary.TemplateName ?? "";
        _useFrameworkCheck.IsChecked = existing?.Summary.UseFrameworkAgreementByDefault ?? true;
        _noteBox.Text = existing?.Note ?? "";

        if (existing is not null)
        {
            var keyByStopId = new Dictionary<long, Guid>();
            foreach (var s in existing.Stops.OrderBy(x => x.SequenceNumber))
            {
                var row = new StopRow
                {
                    Id = s.Id,
                    SavedAddressId = s.SavedAddressId,
                    SequenceNumber = s.SequenceNumber,
                    StopType = s.StopType.ToUpperInvariant(),
                    Address = s.Address,
                    Latitude = s.Latitude,
                    Longitude = s.Longitude,
                    ContactName = s.ContactName,
                    ContactPhone = s.ContactPhone,
                    HandlingProvider = s.HandlingProvider
                };
                _stops.Add(row);
                keyByStopId[s.Id] = row.ClientKey;
            }
            foreach (var l in existing.Lots)
            {
                _lots.Add(new LotRow
                {
                    PickupStopKey = keyByStopId.GetValueOrDefault(l.PickupTemplateStopId),
                    DeliveryStopKey = keyByStopId.GetValueOrDefault(l.DeliveryTemplateStopId),
                    CargoName = l.CargoName,
                    Unit = l.Unit,
                    Quantity = l.Quantity,
                    WeightKg = l.WeightKg,
                    Note = l.Note
                });
            }
        }

        NestedScrollBehavior.SetForwardWheel(_stopsGrid, true);
        NestedScrollBehavior.SetForwardWheel(_lotsGrid, true);
        _stopsGrid.SetResourceReference(StyleProperty, "WorkspaceDataGrid");
        _lotsGrid.SetResourceReference(StyleProperty, "WorkspaceDataGrid");
        var choiceStyle = (Style)FindResource("WorkspaceChoiceFilter");
        _stopsGrid.ItemsSource = _stops;
        _stopsGrid.Columns.Add(new DataGridTextColumn { Header = "STT", Binding = new System.Windows.Data.Binding(nameof(StopRow.SequenceNumber)), Width = 50 });
        _stopsGrid.Columns.Add(new DataGridComboBoxColumn
        {
            Header = "Loại", Width = 130, ItemsSource = RegularCustomerDialogStyle.StopTypes,
            DisplayMemberPath = nameof(RegularCustomerDialogStyle.StopChoice.Label),
            SelectedValuePath = nameof(RegularCustomerDialogStyle.StopChoice.Code),
            SelectedValueBinding = new System.Windows.Data.Binding(nameof(StopRow.StopType)),
            EditingElementStyle = choiceStyle
        });
        _stopsGrid.Columns.Add(new DataGridTextColumn { Header = "Địa chỉ", Binding = new System.Windows.Data.Binding(nameof(StopRow.Address)), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        _stopsGrid.Columns.Add(new DataGridComboBoxColumn
        {
            Header = "Bốc/dỡ", Width = 180, ItemsSource = HandlingProviderLabels.Choices,
            DisplayMemberPath = nameof(HandlingProviderChoice.Label), SelectedValuePath = nameof(HandlingProviderChoice.Code),
            SelectedValueBinding = new System.Windows.Data.Binding(nameof(StopRow.HandlingProvider)),
            EditingElementStyle = choiceStyle
        });
        _stopsGrid.Columns.Add(new DataGridTextColumn { Header = "Liên hệ", Binding = new System.Windows.Data.Binding(nameof(StopRow.ContactName)), Width = 120 });

        _lotsGrid.ItemsSource = _lots;
        _lotsGrid.Columns.Add(new DataGridTextColumn { Header = "Tên hàng", Binding = new System.Windows.Data.Binding(nameof(LotRow.CargoName)), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        _lotsGrid.Columns.Add(new DataGridTextColumn { Header = "Đơn vị", Binding = new System.Windows.Data.Binding(nameof(LotRow.UnitLabel)), Width = 80 });
        _lotsGrid.Columns.Add(new DataGridTextColumn { Header = "SL", Binding = new System.Windows.Data.Binding(nameof(LotRow.Quantity)), Width = 75 });
        _lotsGrid.Columns.Add(new DataGridTextColumn { Header = "Khối lượng (kg)", Binding = new System.Windows.Data.Binding(nameof(LotRow.WeightKg)), Width = 120 });

        var addPickupFromSaved = new Button { Content = "+ Điểm lấy từ sổ", Height = 32, Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 0, 10, 0) };
        var addDeliveryFromSaved = new Button { Content = "+ Điểm giao từ sổ", Height = 32, Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 0, 10, 0) };
        var addStopMap = new Button { Content = "+ Điểm từ bản đồ", Height = 32, Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 0, 10, 0) };
        var removeStop = new Button { Content = "Xóa điểm", Height = 32, Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 0, 10, 0) };
        addPickupFromSaved.Click += (_, _) => AddFromSavedAddress("PICKUP");
        addDeliveryFromSaved.Click += (_, _) => AddFromSavedAddress("DELIVERY");
        addStopMap.Click += AddStopFromMap_Click;
        removeStop.Click += (_, _) => { if (_stopsGrid.SelectedItem is StopRow r) _stops.Remove(r); };

        var addLot = new Button { Content = "+ Thêm lô hàng (kg)", Height = 32, Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 0, 10, 0) };
        var removeLot = new Button { Content = "Xóa lô", Height = 32, Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 0, 10, 0) };
        foreach (var button in new[] { addPickupFromSaved, addDeliveryFromSaved, addStopMap, addLot })
            RegularCustomerDialogStyle.Button(button, "Add24");
        foreach (var button in new[] { removeStop, removeLot })
            RegularCustomerDialogStyle.Button(button, "Delete24");
        addLot.Click += AddLot_Click;
        removeLot.Click += (_, _) => { if (_lotsGrid.SelectedItem is LotRow r) _lots.Remove(r); };

        var stopBar = new WrapPanel { Margin = new Thickness(0, 6, 0, 6) };
        stopBar.Children.Add(addPickupFromSaved);
        stopBar.Children.Add(addDeliveryFromSaved);
        stopBar.Children.Add(addStopMap);
        stopBar.Children.Add(removeStop);

        var lotBar = new WrapPanel { Margin = new Thickness(0, 6, 0, 6) };
        lotBar.Children.Add(addLot);
        lotBar.Children.Add(removeLot);

        var form = new StackPanel { Margin = new Thickness(20) };
        form.Children.Add(new TextBlock { Text = Title, FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) });
        form.Children.Add(new TextBlock { Text = "Tên mẫu *" });
        form.Children.Add(_nameBox);
        form.Children.Add(new TextBlock { Text = "Loại xe mặc định", Margin = new Thickness(0, 8, 0, 2) });
        form.Children.Add(_vehicleCombo);
        form.Children.Add(_useFrameworkCheck);
        form.Children.Add(new TextBlock { Text = "Ghi chú mẫu" });
        form.Children.Add(_noteBox);
        form.Children.Add(new TextBlock { Text = "Điểm dừng (xếp điểm lấy trước điểm giao)", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 0) });
        form.Children.Add(stopBar);
        form.Children.Add(_stopsGrid);
        form.Children.Add(new TextBlock { Text = "Lô hàng (chỉ tính theo khối lượng kg)", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 0) });
        form.Children.Add(lotBar);
        form.Children.Add(_lotsGrid);
        form.Children.Add(_errorText);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancelButton = new Button { Content = "Hủy", Width = 86, Height = 36, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        RegularCustomerDialogStyle.Button(cancelButton, "Dismiss24");
        buttons.Children.Add(cancelButton);
        Closing += (_, args) => { if (_saving) args.Cancel = true; };
        _saveButton.Click += Save_Click;
        buttons.Children.Add(_saveButton);
        form.Children.Add(buttons);

        Content = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Loaded += async (_, _) => await LoadLookupsAsync();
    }

    private async Task LoadLookupsAsync()
    {
        try
        {
            _addresses = await _regularApi.GetSavedAddressesAsync(_customerId, includeInactive: false);
            var vehicles = await _regularApi.GetRoutePricingVehiclesAsync();
            _vehicleCombo.ItemsSource = new List<RoutePricingVehicle>(vehicles);
            if (_existing?.Summary.DefaultVehicleTypeId is { } vtId)
            {
                _vehicleCombo.SelectedValue = vtId;
            }
        }
        catch (Exception ex)
        {
            _errorText.Text = ex.Message;
        }
    }

    private void AddFromSavedAddress(string stopType)
    {
        if (_addresses.Count == 0)
        {
            _errorText.Text = "Khách hàng chưa có địa chỉ đã lưu đang hoạt động.";
            return;
        }

        var combo = new ComboBox { ItemsSource = _addresses, DisplayMemberPath = "Label", SelectedIndex = 0, Height = 34, Margin = new Thickness(0, 8, 0, 12) };
        var ok = new Button { Content = "Chọn", Width = 84, Height = 34, IsDefault = true };
        var dlg = new Window { Title = $"Chọn địa chỉ · {RegularCustomerDialogStyle.StopLabel(stopType)}", Width = 380, Height = 170, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this };
        RegularCustomerDialogStyle.Apply(dlg, combo);
        RegularCustomerDialogStyle.Button(ok, "Checkmark24", primary: true);
        ok.Click += (_, _) => dlg.DialogResult = true;
        var sp = new StackPanel { Margin = new Thickness(16) };
        sp.Children.Add(new TextBlock { Text = "Chọn từ sổ địa chỉ đã xác nhận bản đồ:" });
        sp.Children.Add(combo);
        sp.Children.Add(ok);
        dlg.Content = sp;
        if (dlg.ShowDialog() != true || combo.SelectedItem is not SavedAddressResponse addr) return;

        _stops.Add(new StopRow
        {
            SavedAddressId = addr.Id,
            SequenceNumber = _stops.Count == 0 ? 1 : _stops.Max(s => s.SequenceNumber) + 1,
            StopType = stopType,
            Address = addr.Address,
            Latitude = addr.Latitude,
            Longitude = addr.Longitude,
            ContactName = addr.ContactName,
            ContactPhone = addr.ContactPhone,
            HandlingProvider = addr.DefaultHandlingProvider
        });
    }

    private async void AddStopFromMap_Click(object sender, RoutedEventArgs e)
    {
        var key = Guid.NewGuid();
        var stop = new RequestMapStop(key, null, "PICKUP", _stops.Count + 1, "", "", "", false);
        await _locationPicker.PickAsync(new RequestStopLocationRequest([stop], [], Guid.NewGuid().ToString("N"), key), this, async (sel, ct) =>
        {
            var picked = sel.Stops.FirstOrDefault(x => x.ClientKey == key);
            if (picked is null) return new LocationSelectionOutcome(LocationSelectionStatus.Stale);
            var confirmed = await _requestApi.ConfirmLocationAsync(new ConfirmRequestLocationRequest
            {
                ClientKey = key,
                Address = picked.Address,
                Latitude = picked.Latitude,
                Longitude = picked.Longitude
            }, ct);
            _stops.Add(new StopRow
            {
                ClientKey = key,
                SequenceNumber = _stops.Count == 0 ? 1 : _stops.Max(s => s.SequenceNumber) + 1,
                StopType = _stops.Count == 0 ? "PICKUP" : "DELIVERY",
                Address = picked.Address,
                Latitude = picked.Latitude,
                Longitude = picked.Longitude,
                LocationConfirmationToken = confirmed.Token
            });
            var last = _stops[^1];
            if (!PromptStopDetails(last))
            {
                _stops.Remove(last);
                return new LocationSelectionOutcome(LocationSelectionStatus.Cancelled);
            }
            _stopsGrid.Items.Refresh();
            return new LocationSelectionOutcome(LocationSelectionStatus.Applied, confirmed.IsInServiceArea);
        });
    }

    private bool PromptStopDetails(StopRow row)
    {
        var typeCombo = new ComboBox
        {
            ItemsSource = RegularCustomerDialogStyle.StopTypes, Height = 34,
            DisplayMemberPath = nameof(RegularCustomerDialogStyle.StopChoice.Label),
            SelectedValuePath = nameof(RegularCustomerDialogStyle.StopChoice.Code), SelectedValue = row.StopType
        };
        var nameBox = new TextBox { Height = 34, Text = row.ContactName, VerticalContentAlignment = VerticalAlignment.Center };
        var phoneBox = new TextBox { Height = 34, Text = row.ContactPhone, VerticalContentAlignment = VerticalAlignment.Center };
        var handlingCombo = new ComboBox
        {
            ItemsSource = HandlingProviderLabels.Choices, SelectedIndex = -1, Height = 34,
            DisplayMemberPath = nameof(HandlingProviderChoice.Label), SelectedValuePath = nameof(HandlingProviderChoice.Code)
        };
        var err = new TextBlock { Foreground = System.Windows.Media.Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        var ok = new Button { Content = "Xác nhận", Width = 92, Height = 34, IsDefault = true, Margin = new Thickness(8, 0, 0, 0) };
        var cancel = new Button { Content = "Hủy", Width = 78, Height = 34, IsCancel = true };
        var dlg = new Window { Title = "Thông tin điểm dừng từ bản đồ", Width = 420, Height = 360, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this };
        RegularCustomerDialogStyle.Apply(dlg, typeCombo, handlingCombo);
        RegularCustomerDialogStyle.Button(ok, "Checkmark24", primary: true);
        RegularCustomerDialogStyle.Button(cancel, "Dismiss24");
        ok.Click += (_, _) =>
        {
            if (nameBox.Text.Trim().Length < 2) { err.Text = "Vui lòng nhập tên người liên hệ hợp lệ (tối thiểu 2 ký tự)."; return; }
            if (phoneBox.Text.Trim().Length < 8) { err.Text = "Vui lòng nhập số điện thoại liên hệ thực tế."; return; }
            if (handlingCombo.SelectedValue is not string) { err.Text = "Vui lòng chọn bên bốc/dỡ."; return; }
            dlg.DialogResult = true;
        };
        var sp = new StackPanel { Margin = new Thickness(16) };
        sp.Children.Add(new TextBlock { Text = row.Address, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        sp.Children.Add(new TextBlock { Text = "Loại điểm *" });
        sp.Children.Add(typeCombo);
        sp.Children.Add(new TextBlock { Text = "Người liên hệ *", Margin = new Thickness(0, 8, 0, 0) });
        sp.Children.Add(nameBox);
        sp.Children.Add(new TextBlock { Text = "Số điện thoại *", Margin = new Thickness(0, 8, 0, 0) });
        sp.Children.Add(phoneBox);
        sp.Children.Add(new TextBlock { Text = "Bên bốc/dỡ *", Margin = new Thickness(0, 8, 0, 0) });
        sp.Children.Add(handlingCombo);
        sp.Children.Add(err);
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        btns.Children.Add(cancel);
        btns.Children.Add(ok);
        sp.Children.Add(btns);
        dlg.Content = sp;
        if (dlg.ShowDialog() != true) return false;
        row.StopType = (typeCombo.SelectedValue as string) ?? "PICKUP";
        row.ContactName = nameBox.Text.Trim();
        row.ContactPhone = phoneBox.Text.Trim();
        row.HandlingProvider = (handlingCombo.SelectedValue as string)!;
        return true;
    }

    private void AddLot_Click(object sender, RoutedEventArgs e)
    {
        var pickups = _stops.Where(s => s.StopType == "PICKUP").ToList();
        var deliveries = _stops.Where(s => s.StopType == "DELIVERY").ToList();
        if (pickups.Count == 0 || deliveries.Count == 0)
        {
            _errorText.Text = "Hãy thêm ít nhất một điểm lấy hàng và một điểm giao hàng trước khi thêm lô.";
            return;
        }

        var pCombo = new ComboBox { ItemsSource = pickups, DisplayMemberPath = nameof(StopRow.DisplayLabel), SelectedIndex = 0, Height = 34 };
        var dCombo = new ComboBox { ItemsSource = deliveries, DisplayMemberPath = nameof(StopRow.DisplayLabel), SelectedIndex = 0, Height = 34 };
        var nameBox = new TextBox { Height = 34, Text = "Hàng hóa mẫu", VerticalContentAlignment = VerticalAlignment.Center };
        var lot = new LotRow();
        var unitBox = new TextBox { Height = 34, Text = lot.UnitLabel, VerticalContentAlignment = VerticalAlignment.Center };
        var qtyBox = new TextBox { Height = 34, Text = "1", VerticalContentAlignment = VerticalAlignment.Center };
        var weightBox = new TextBox { Height = 34, Text = "10", VerticalContentAlignment = VerticalAlignment.Center };
        var err = new TextBlock { Foreground = System.Windows.Media.Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        var ok = new Button { Content = "Thêm lô", Width = 92, Height = 34, IsDefault = true, Margin = new Thickness(8, 0, 0, 0) };
        var cancel = new Button { Content = "Hủy", Width = 78, Height = 34, IsCancel = true };
        var dlg = new Window { Title = "Thêm lô hàng (chỉ tính kg)", Width = 440, Height = 420, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this };
        RegularCustomerDialogStyle.Apply(dlg, pCombo, dCombo);
        RegularCustomerDialogStyle.Button(ok, "Add24", primary: true);
        RegularCustomerDialogStyle.Button(cancel, "Dismiss24");
        decimal qty = 1m, weight = 10m;
        ok.Click += (_, _) =>
        {
            if (pCombo.SelectedItem is not StopRow || dCombo.SelectedItem is not StopRow) { err.Text = "Chọn điểm lấy và điểm giao."; return; }
            if (string.IsNullOrWhiteSpace(nameBox.Text) || string.IsNullOrWhiteSpace(unitBox.Text)) { err.Text = "Nhập tên hàng và đơn vị."; return; }
            if (!decimal.TryParse(qtyBox.Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out qty) || qty <= 0) { err.Text = "Số lượng phải > 0."; return; }
            if (!decimal.TryParse(weightBox.Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out weight) || weight <= 0) { err.Text = "Khối lượng (kg) phải > 0."; return; }
            dlg.DialogResult = true;
        };
        var sp = new StackPanel { Margin = new Thickness(16) };
        sp.Children.Add(new TextBlock { Text = "Điểm lấy hàng *" });
        sp.Children.Add(pCombo);
        sp.Children.Add(new TextBlock { Text = "Điểm giao hàng *", Margin = new Thickness(0, 8, 0, 0) });
        sp.Children.Add(dCombo);
        sp.Children.Add(new TextBlock { Text = "Tên hàng *", Margin = new Thickness(0, 8, 0, 0) });
        sp.Children.Add(nameBox);
        sp.Children.Add(new TextBlock { Text = "Đơn vị *", Margin = new Thickness(0, 8, 0, 0) });
        sp.Children.Add(unitBox);
        sp.Children.Add(new TextBlock { Text = "Số lượng *", Margin = new Thickness(0, 8, 0, 0) });
        sp.Children.Add(qtyBox);
        sp.Children.Add(new TextBlock { Text = "Khối lượng (kg) *", Margin = new Thickness(0, 8, 0, 0) });
        sp.Children.Add(weightBox);
        sp.Children.Add(err);
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        btns.Children.Add(cancel);
        btns.Children.Add(ok);
        sp.Children.Add(btns);
        dlg.Content = new ScrollViewer { Content = sp, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        if (dlg.ShowDialog() != true) return;

        lot.PickupStopKey = ((StopRow)pCombo.SelectedItem).ClientKey;
        lot.DeliveryStopKey = ((StopRow)dCombo.SelectedItem).ClientKey;
        lot.CargoName = nameBox.Text.Trim();
        lot.UnitLabel = unitBox.Text.Trim();
        lot.Quantity = qty;
        lot.WeightKg = weight;
        _lots.Add(lot);
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_saving || OutcomeUnknown) return;
        _errorText.Text = "";

        if (_stops.Count < 2 || _lots.Count < 1)
        {
            _errorText.Text = "Mẫu cần ít nhất hai điểm dừng lấy/giao và một lô hàng.";
            return;
        }

        var pickups = _stops.Where(s => s.StopType == "PICKUP").ToList();
        var deliveries = _stops.Where(s => s.StopType == "DELIVERY").ToList();
        if (pickups.Count == 0 || deliveries.Count == 0 || pickups.Max(s => s.SequenceNumber) >= deliveries.Min(s => s.SequenceNumber))
        {
            _errorText.Text = "Tất cả điểm lấy hàng phải có thứ tự trước điểm giao hàng.";
            return;
        }

        _saving = true;
        _saveButton.IsEnabled = false;
        try
        {
            var req = new UpsertOrderTemplateRequest
            {
                TemplateName = _nameBox.Text.Trim(),
                DefaultVehicleTypeId = _vehicleCombo.SelectedValue is long id ? id : _existing?.Summary.DefaultVehicleTypeId,
                UseFrameworkAgreementByDefault = _useFrameworkCheck.IsChecked == true,
                Note = string.IsNullOrWhiteSpace(_noteBox.Text) ? null : _noteBox.Text.Trim(),
                RowVersion = _existing?.Summary.RowVersion,
                Stops = _stops.Select(s => new OrderTemplateStopInput
                {
                    ClientKey = s.ClientKey,
                    Id = s.Id,
                    SavedAddressId = s.SavedAddressId,
                    SequenceNumber = s.SequenceNumber,
                    StopType = s.StopType,
                    Address = s.Address,
                    Latitude = s.Latitude,
                    Longitude = s.Longitude,
                    LocationConfirmationToken = s.LocationConfirmationToken,
                    ContactName = s.ContactName,
                    ContactPhone = s.ContactPhone,
                    HandlingProvider = s.HandlingProvider
                }).ToList(),
                Lots = _lots.Select(l => new OrderTemplateLotInput
                {
                    PickupStopKey = l.PickupStopKey,
                    DeliveryStopKey = l.DeliveryStopKey,
                    CargoName = l.CargoName,
                    Unit = l.Unit,
                    Quantity = l.Quantity,
                    WeightKg = l.WeightKg,
                    Note = l.Note
                }).ToList()
            };

            SavedTemplate = _existing is null
                ? await _regularApi.CreateTemplateAsync(_customerId, req)
                : await _regularApi.UpdateTemplateAsync(_customerId, _existing.Summary.Id, req);
            _saving = false;
            DialogResult = true;
        }
        catch (AuthenticationApiException ex)
        {
            if (ex.OutcomeUnknown)
            {
                OutcomeUnknown = true;
                _errorText.Text = ex.Message + " Đóng hộp thoại và bấm Làm mới để đối chiếu.";
            }
            else
            {
                _errorText.Text = ex.Message;
            }
        }
        catch (Exception ex)
        {
            OutcomeUnknown = true;
            _errorText.Text = "Chưa rõ kết quả lưu mẫu: " + ex.Message;
        }
        finally
        {
            _saving = false;
            _saveButton.IsEnabled = !OutcomeUnknown;
        }
    }
}
