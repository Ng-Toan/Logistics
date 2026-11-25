using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using Logistics.Admin.Wpf.Commands;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed class TripListViewModel : BaseViewModel, IDisposable
{
    private readonly ITripApiClient api;
    private readonly bool admin;
    private CancellationTokenSource? request;
    private int generation;
    private bool busy, loaded, disposed;
    private string search = "", status = "", feedback = "Đang tải chuyến…";
    private TripListRow? selected;
    public TripListViewModel(ITripApiClient api, bool isAdmin)
    {
        this.api = api; admin = isAdmin;
        View = CollectionViewSource.GetDefaultView(Trips); View.Filter = Matches;
        ReloadCommand = new(ReloadAsync, () => !IsBusy);
    }
    public ObservableCollection<TripListRow> Trips { get; } = [];
    public ICollectionView View { get; }
    public AsyncRelayCommand ReloadCommand { get; }
    public bool IsBusy => busy;
    public bool IsAdmin => admin;
    public bool CanCreate => admin && !busy;
    public bool CanOpen => !busy && selected is not null;
    public bool CanEdit => admin && CanOpen && selected!.Source.Status == "WaitingAssignment" && selected.Source.CurrentDriverId is null;
    public bool CanAssign => CanEdit;
    public string Feedback => feedback;
    public string Counts => !loaded ? "Danh sách chưa tải đầy đủ." : $"{View.Cast<object>().Count()} kết quả / {Trips.Count} chuyến đã tải đầy đủ · {Trips.Count(t => t.Source.Status == "WaitingAssignment")} chờ phân công";
    public bool IsEmpty => loaded && !View.Cast<object>().Any();
    public string EmptyText => Trips.Count == 0 ? "Chưa có chuyến. Tạo chuyến từ yêu cầu đã sẵn sàng điều phối." : "Không có chuyến khớp tìm kiếm hoặc bộ lọc.";
    public string Search { get => search; set { if (SetProperty(ref search, value ?? "")) RefreshFilter(); } }
    public string Status { get => status; set { if (SetProperty(ref status, value ?? "")) RefreshFilter(); } }
    public TripListRow? Selected { get => selected; set { if (SetProperty(ref selected, value)) OnPropertyChanged(string.Empty); } }
    private bool Matches(object value) => value is TripListRow row && (status.Length == 0 || row.Source.Status == status)
        && new[] { row.TripCode, row.RequestCode, row.CustomerName }.Any(s => s.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase));
    private void RefreshFilter() { View.Refresh(); OnPropertyChanged(string.Empty); }
    public async Task ReloadAsync()
    {
        if (disposed) return;
        request?.Cancel(); request?.Dispose(); request = new();
        var current = ++generation; busy = true; loaded = false; selected = null; Trips.Clear(); feedback = "Đang tải chuyến…"; Notify();
        try
        {
            var rows = await api.ListAsync(request.Token);
            if (disposed || generation != current) return;
            foreach (var item in rows) Trips.Add(new(item));
            loaded = true; feedback = "Danh sách chuyến · giờ Việt Nam (UTC+7)";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!disposed && generation == current) feedback = TripErrorMessage.From(ex) + " Nhấn Làm mới để thử lại."; }
        finally { if (!disposed && generation == current) { busy = false; RefreshFilter(); Notify(); } }
    }
    private void Notify() { OnPropertyChanged(string.Empty); ReloadCommand.NotifyCanExecuteChanged(); }
    public void CancelLoading() { generation++; request?.Cancel(); busy = false; }
    public void Dispose() { disposed = true; CancelLoading(); request?.Dispose(); }
}

public sealed record TripListRow(TripSummaryResponse Source)
{
    public string TripCode => Source.TripCode;
    public string RequestCode => Source.RequestCode;
    public string CustomerName => Source.CustomerName;
    public string Driver => Source.CurrentDriverName ?? "Chưa phân công";
    public string Start => Source.ExecutionStartAt is null ? "Chưa có kế hoạch tính toán" : "Bắt đầu  " + TripPresentation.Time(Source.ExecutionStartAt);
    public string Completion => Source.ExecutionCompletionAt is null ? "" : "Hoàn tất  " + TripPresentation.Time(Source.ExecutionCompletionAt);
    public string Occupied => Source.OccupiedUntil is null ? "—" : TripPresentation.Time(Source.OccupiedUntil);
    public string Status => TripPresentation.Status(Source.Status);
    public string Legacy => $"Giờ legacy: {TripPresentation.Time(Source.PlannedStartAt)} → {TripPresentation.Time(Source.PlannedEndAt)}";
}
