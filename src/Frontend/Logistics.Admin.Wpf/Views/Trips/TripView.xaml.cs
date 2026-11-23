using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Trips;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Trips;

public partial class TripView : UserControl
{
    private readonly ITripApiClient _api;
    private readonly ICollectionView _view;
    private bool _loading;
    public ObservableCollection<TripRow> Trips { get; } = [];

    public TripView() : this(App.Services.GetRequiredService<ITripApiClient>()) { }

    internal TripView(ITripApiClient api)
    {
        InitializeComponent();
        _api = api;
        DataContext = this;
        _view = CollectionViewSource.GetDefaultView(Trips);
        _view.Filter = Matches;
        Loaded += async (_, _) => await ReloadAsync();
    }

    private bool Matches(object value)
    {
        if (value is not TripRow row) return false;
        var term = SearchBox?.Text?.Trim() ?? "";
        var status = (StatusFilter?.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        return (string.IsNullOrEmpty(status) || row.Source.Status == status)
            && (term.Length == 0 || row.Source.TripCode.Contains(term, StringComparison.OrdinalIgnoreCase)
                || row.Source.RequestCode.Contains(term, StringComparison.OrdinalIgnoreCase)
                || row.Source.CustomerName.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    private void Search_Changed(object sender, TextChangedEventArgs e) => Filter_Changed(sender, e);

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (_view is null) return;
        _view.Refresh();
        ResultCount.Text = $"{_view.Cast<object>().Count()} kết quả";
    }

    private async Task ReloadAsync()
    {
        if (_loading) return;
        _loading = true;
        UpdateActions();
        ResultCount.Text = "Đang tải chuyến…";
        try
        {
            var rows = await _api.ListAsync();
            Trips.Clear();
            foreach (var row in rows) Trips.Add(new TripRow(row));
            TotalCount.Text = Trips.Count.ToString();
            WaitingCount.Text = Trips.Count(row => row.Source.Status == "WaitingAssignment").ToString();
            ProgressCount.Text = Trips.Count(row => row.Source.Status == "InProgress").ToString();
            ResultCount.Text = $"{_view.Cast<object>().Count()} kết quả";
        }
        catch (Exception ex) { ResultCount.Text = "Không tải được chuyến. " + ex.Message; ShowError(ex.Message); }
        finally { _loading = false; UpdateActions(); }
    }

    private void TripGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActions();

    private void UpdateActions()
    {
        if (TripGrid is null || CreateTripButton is null || EditTripButton is null
            || DetailTripButton is null || ReloadTripButton is null) return;
        CreateTripButton.IsEnabled = ReloadTripButton.IsEnabled = TripGrid.IsEnabled = !_loading;
        DetailTripButton.IsEnabled = !_loading && TripGrid.SelectedItem is TripRow;
        EditTripButton.IsEnabled = !_loading && TripGrid.SelectedItem is TripRow { CanEdit: true };
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await ReloadAsync();

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new TripEditorWindow(_api, null) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true) await ReloadAsync();
    }

    private async void Edit_Click(object sender, RoutedEventArgs e)
    {
        var row = (sender as FrameworkElement)?.Tag as TripRow ?? TripGrid.SelectedItem as TripRow;
        if (_loading || row is null || !row.CanEdit) return;
        var dialog = new TripEditorWindow(_api, row.Source) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true) await ReloadAsync();
    }

    private async void Detail_Click(object sender, RoutedEventArgs e)
    {
        var row = (sender as FrameworkElement)?.Tag as TripRow ?? TripGrid.SelectedItem as TripRow;
        if (_loading || row is null) return;
        try
        {
            var detail = await _api.GetAsync(row.Source.Id);
            var window = new TripDetailWindow(detail) { Owner = Window.GetWindow(this) };
            window.ShowDialog();
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void ShowError(string message) => MessageBox.Show(Window.GetWindow(this), message,
        "Quản lý chuyến", MessageBoxButton.OK, MessageBoxImage.Warning);

    public sealed class TripRow(TripSummaryResponse source)
    {
        public TripSummaryResponse Source { get; } = source;
        public string TripCode => Source.TripCode;
        public string RequestCode => Source.RequestCode;
        public string CustomerName => Source.CustomerName;
        public DateTimeOffset PlannedStartAt => Source.PlannedStartAt.ToLocalTime();
        public DateTimeOffset PlannedEndAt => Source.PlannedEndAt.ToLocalTime();
        public string PlannedStartDisplay => $"Bắt đầu  {PlannedStartAt:dd/MM/yyyy HH:mm}";
        public string PlannedEndDisplay => $"Kết thúc  {PlannedEndAt:dd/MM/yyyy HH:mm}";
        public bool CanEdit => Source.Status == "WaitingAssignment";
        public string DisplayStatus => Source.Status switch
        {
            "WaitingAssignment" => "Chờ phân công",
            "AwaitingDriverResponse" => "Chờ tài xế phản hồi",
            "Assigned" => "Đã phân công",
            "InProgress" => "Đang thực hiện",
            "Completed" => "Đã hoàn thành",
            _ => Source.Status
        };
    }
}
