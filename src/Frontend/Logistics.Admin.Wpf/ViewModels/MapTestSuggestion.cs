using System.Globalization;
using Logistics.Admin.Wpf.Commands;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Contracts.Geospatial;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed partial class MapTestViewModel
{
    private readonly IGeoRouteSuggestionClient? _suggestionClient;
    private CancellationTokenSource? _suggestionCancellation;
    private long _suggestionVersion;
    private SuggestionStopDto[]? _suggestionSnapshot;
    private RouteSuggestionResponse? _suggestion;
    private bool _isSuggesting;
    private string _suggestionMessage = "";
    public AsyncRelayCommand SuggestRouteCommand { get; private set; } = null!;
    public AsyncRelayCommand ApplySuggestionCommand { get; private set; } = null!;
    public AsyncRelayCommand DismissSuggestionCommand { get; private set; } = null!;
    public RouteSuggestionResponse? Suggestion { get => _suggestion; private set { if (SetProperty(ref _suggestion, value)) { OnPropertyChanged(nameof(HasSuggestion)); OnPropertyChanged(nameof(CanApplySuggestion)); OnPropertyChanged(nameof(SuggestionComparison)); NotifySuggestionCommands(); } } }
    public bool HasSuggestion => Suggestion is not null;
    public bool CanApplySuggestion => Suggestion?.IsImproved == true && !IsSuggesting;
    public bool IsSuggesting { get => _isSuggesting; private set { if (SetProperty(ref _isSuggesting, value)) { OnPropertyChanged(nameof(CanApplySuggestion)); NotifySuggestionCommands(); NotifyRoutingCommands(); } } }
    public string SuggestionMessage { get => _suggestionMessage; private set => SetProperty(ref _suggestionMessage, value); }
    public string SuggestionComparison => Suggestion is not { } s ? "" : string.Create(CultureInfo.InvariantCulture,
        $"Hiện tại: {s.OriginalRoute.DistanceMeters / 1000:0.##} km · {s.OriginalRoute.DurationSeconds / 60:0.##} phút\nĐề xuất: {s.ProposedRoute.DistanceMeters / 1000:0.##} km · {s.ProposedRoute.DurationSeconds / 60:0.##} phút\nChênh lệch: {s.DistanceDeltaMeters / 1000:+0.##;-0.##;0} km · {s.DurationDeltaSeconds / 60:+0.##;-0.##;0} phút");
    private void InitializeSuggestionCommands()
    {
        SuggestRouteCommand = new AsyncRelayCommand(SuggestRouteAsync, () => !_disposed && !IsSuggesting && !IsRouting);
        ApplySuggestionCommand = ActionCommand(ApplySuggestion, () => CanApplySuggestion);
        DismissSuggestionCommand = ActionCommand(DismissSuggestion);
    }
    private void NotifySuggestionCommands() { SuggestRouteCommand?.NotifyCanExecuteChanged(); ApplySuggestionCommand?.NotifyCanExecuteChanged(); DismissSuggestionCommand?.NotifyCanExecuteChanged(); }
    private void CancelSuggestion() { _suggestionVersion++; _suggestionCancellation?.Cancel(); }
    public void DismissSuggestion()
    {
        if (_disposed) return;
        CancelSuggestion(); IsSuggesting = false; Suggestion = null; _suggestionSnapshot = null; SuggestionMessage = "";
    }
    private SuggestionStopDto[] CaptureStops() => Points.Select(p => new SuggestionStopDto(p.Id, p.Kind.ToString(), new() { Latitude = p.Coordinate.Latitude, Longitude = p.Coordinate.Longitude })).ToArray();
    // Record CoordinateDto has reference equality: compare named coordinates explicitly.
    private bool MatchesSnapshot(IReadOnlyList<SuggestionStopDto> snapshot)
    {
        var current = CaptureStops(); return current.Length == snapshot.Count && current.Select((p, i) => p.Id == snapshot[i].Id && p.Kind == snapshot[i].Kind && GeoApiClient.SameCoordinate(p.Coordinate, snapshot[i].Coordinate)).All(x => x);
    }
    public async Task SuggestRouteAsync()
    {
        if (_disposed || IsSuggesting || IsRouting) return;
        DismissSuggestion();
        var snapshot = CaptureStops();
        if (Pickups.Count == 0 || Deliveries.Count == 0) { SuggestionMessage = "Cần ít nhất một điểm lấy và một điểm giao."; return; }
        if (_suggestionClient is null) { SuggestionMessage = "Chưa cấu hình dịch vụ đề xuất tuyến."; return; }
        var version = _suggestionVersion;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token); _suggestionCancellation = cancellation;
        IsSuggesting = true; SuggestionMessage = "Đang đề xuất tuyến… Có thể hủy; thứ tự hiện tại được giữ.";
        bool Current() => !_disposed && version == _suggestionVersion && MatchesSnapshot(snapshot);
        try
        {
            var response = await _suggestionClient.SuggestAsync(new() { Stops = snapshot.ToList() }, cancellation.Token);
            if (!Current()) return;
            GeoRouteSuggestionClient.Validate(response, snapshot);
            _suggestionSnapshot = snapshot; Suggestion = response;
            SuggestionMessage = response.IsImproved ? "Có tuyến cải thiện dự kiến. Bấm Áp dụng để đổi thứ tự." : "Chưa tìm được tuyến tốt hơn.";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (GeoApiException e) { if (Current()) SuggestionMessage = SuggestionError(e); }
        catch (Exception) { if (Current()) SuggestionMessage = "Không đề xuất được tuyến lúc này. Giữ nguyên tuyến hiện tại để thử lại."; }
        finally { if (Current()) IsSuggesting = false; if (ReferenceEquals(_suggestionCancellation, cancellation)) _suggestionCancellation = null; }
    }
    private static string SuggestionError(GeoApiException e) => e.Failure switch
    {
        GeoApiFailure.Timeout => "Đề xuất tuyến phản hồi quá lâu. Giữ nguyên tuyến hiện tại; có thể thử lại.",
        GeoApiFailure.InvalidInput => "Danh sách đề xuất không hợp lệ hoặc vượt giới hạn cấu hình (mặc định 50 điểm).",
        GeoApiFailure.NoRoute => "Không tìm được đường để đề xuất tuyến qua các điểm.",
        GeoApiFailure.Connection or GeoApiFailure.Provider => "Không kết nối được hoặc dịch vụ đề xuất tuyến đang lỗi.",
        _ => e.Message
    };
    public void ApplySuggestion()
    {
        if (_disposed || !CanApplySuggestion || _suggestionSnapshot is null || !MatchesSnapshot(_suggestionSnapshot)) { DismissSuggestion(); return; }
        var result = Suggestion!; CancelRouting(); IsRouting = false;
        var ordered = result.ProposedOrder.Select(id => Points.Single(p => p.Id == id)).ToArray();
        void Reorder(System.Collections.ObjectModel.ObservableCollection<MapSessionPoint> group, MapPointKind kind)
        {
            var target = ordered.Where(p => p.Kind == kind).ToArray();
            for (var i = 0; i < target.Length; i++) group.Move(group.IndexOf(target[i]), i);
        }
        Reorder(Pickups, MapPointKind.Pickup); Reorder(Deliveries, MapPointKind.Delivery); Renumber();
        foreach (var check in result.ProposedAreaChecks)
        {
            var point = Points.Single(p => p.Id == check.Id); CancelPointArea(point); point.IsChecking = false;
            point.Area = check.Check.IsInServiceArea switch { true => ServiceAreaState.Inside, false => ServiceAreaState.Outside, null => ServiceAreaState.Unverified };
            point.AreaMessage = point.Area switch { ServiceAreaState.Inside => "Trong vùng thử nghiệm snapshot 2020.", ServiceAreaState.Outside => "Ngoài vùng phục vụ; tuyến vẫn được tính.", _ => "Chưa xác minh vùng; tuyến vẫn được tính với cảnh báo." };
        }
        SetConfirmedRoute(result.ProposedRoute, CaptureStops()); RoutingMessage = "Đã áp dụng tuyến đề xuất; điểm chỉ giữ trong phiên thử.";
        DismissSuggestion(); OnPropertyChanged(nameof(MapSnapshot));
    }
}
