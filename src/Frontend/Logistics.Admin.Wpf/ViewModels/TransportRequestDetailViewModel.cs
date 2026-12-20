using System.Collections.ObjectModel;
using Logistics.Admin.Wpf.Commands;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed partial class TransportRequestDetailViewModel : BaseViewModel
{
    private readonly ITransportRequestApiClient _apiClient;
    private readonly ITripApiClient? _tripClient;
    private readonly IAuthenticationSession? _session;
    public System.Windows.Visibility AdminVisibility => WorkspaceAccess.IsStaff(_session) ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
    public bool CanOpenTrips=>!WorkspaceAccess.IsStaff(_session);
    private string _tripProgress = "";
    public string TripProgress { get => _tripProgress; private set => SetProperty(ref _tripProgress, value); }

    private long _requestId;
    private bool _isBusy;
    private string _statusMessage = string.Empty;
    private TransportRequestDetailResponse? _detail;

    public TransportRequestDetailViewModel(
        ITransportRequestApiClient apiClient, RequestReviewCoordinator? review = null,
        ITripApiClient? tripClient = null, IAuthenticationSession? session = null)
    {
        _apiClient = apiClient;
        _tripClient = tripClient;
        _session = session;
        Review=review;

        RefreshCommand = new AsyncRelayCommand(
            () => LoadAsync(_requestId),
            () => !IsBusy && _requestId > 0);
    }

    private static string TripStatusText(string status) => status switch
    {
        "WaitingAssignment" => "Chờ phân công",
        "Assigned" => "Đã phân công",
        "InProgress" => "Đang thực hiện",
        "Completed" => "Hoàn thành",
        "Cancelled" => "Đã hủy",
        _ => status
    };

    public AsyncRelayCommand RefreshCommand { get; }

    public ObservableCollection<RequestStopResponse> Stops { get; } = [];

    public ObservableCollection<CargoLotResponse> CargoLots { get; } = [];

    public TransportRequestDetailResponse? Detail
    {
        get => _detail;
        private set
        {
            if (SetProperty(ref _detail, value))
            {
                OnPropertyChanged(nameof(Summary));
                OnPropertyChanged(nameof(Heading));
                OnPropertyChanged(nameof(PickupTimeText));
                OnPropertyChanged(nameof(DeliveryTimeText));
                OnPropertyChanged(nameof(IsFastTrack));
                OnPropertyChanged(nameof(FastTrackSummaryText));
                OnPropertyChanged(nameof(DecisionText));NotifyReviewState();
            }
        }
    }

    public TransportRequestListItem? Summary =>
        Detail is null
            ? null
            : new TransportRequestListItem(Detail.Request);

    public string Heading =>
        Detail is null
            ? "Chi tiết yêu cầu vận chuyển"
            : $"Chi tiết {Detail.Request.RequestCode}";

    public bool IsFastTrack => Detail?.Request.IsFastTrack == true;
    public string FastTrackSummaryText
    {
        get
        {
            if (Detail is not { Request.IsFastTrack: true } d)
            {
                return "";
            }

            var vn = System.Globalization.CultureInfo.GetCultureInfo("vi-VN");
            var header = $"Hợp đồng nguyên tắc: {d.Request.FrameworkAgreementNumber ?? $"#{d.Request.FrameworkAgreementId}"}";
            if (!d.Request.AgreedTotalAmount.HasValue)
            {
                return header + "\nChưa khóa giá (sẽ tự động tính khi Admin chấp nhận yêu cầu).";
            }

            var lines = new List<string>
            {
                header,
                $"Tổng tiền đã khóa (miễn cọc): {d.Request.AgreedTotalAmount.Value.ToString("N0", vn)} VND"
            };
            if (d.FrameworkRouteBasis is { } basis)
            {
                lines.Add($"Quãng đường: {basis.DistanceKm:0.##} km");
                lines.Add($"Cước cơ bản: {basis.FareVnd.ToString("N0", vn)} VND");
                lines.Add($"Điểm dừng thêm ({basis.ExtraStops}): {(basis.ExtraStops * basis.ExtraStopVnd).ToString("N0", vn)} VND");
                lines.Add($"Bốc/dỡ: {basis.Handling?.TotalVnd.ToString("N0", vn) ?? "0"} VND");
            }
            return string.Join("\n", lines);
        }
    }

    public string PickupTimeText =>
        FormatTime(Detail?.RequestedPickupAt);

    public string DeliveryTimeText =>
        FormatTime(Detail?.RequestedDeliveryAt);

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RefreshCommand.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(RefreshButtonText));
                NotifyReviewState();
            }
        }
    }

    public string RefreshButtonText =>
        IsBusy ? "Đang tải..." : "Làm mới";

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public async Task LoadAsync(
        long id,
        CancellationToken cancellationToken = default)
    {
        if (IsBusy)
        {
            return;
        }

        if (id <= 0)
        {
            StatusMessage = "ID yêu cầu không hợp lệ.";
            return;
        }

        _requestId = id;
        var revision=++_readRevision;
        var reviewRevision=Review?.Revision;
        IsBusy = true;
        StatusMessage = "Đang tải chi tiết yêu cầu...";

        try
        {
            var detail = await _apiClient.GetByIdAsync(
                id,
                cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            if(revision!=_readRevision)return;
            _dataCurrent=true;Review?.ReadSucceeded(id,reviewRevision);

            Detail = detail;
            if(detail.Request.Fulfillment is {} fulfillment)TripProgress=FulfillmentPresentation.Label(fulfillment);
            else if (_tripClient is not null && WorkspaceAccess.IsStaff(_session))
            {
                TripProgress = "Đang tải tiến độ chuyến…";
                try
                {
                    var trips = await _tripClient.ListAsync(cancellationToken);
                    var matches = trips.Where(trip => trip.RequestId == id)
                        .Select(trip => $"{trip.TripCode} · {TripStatusText(trip.Status)}");
                    var progress = string.Join("\n", matches);
                    TripProgress = progress.Length == 0 ? "Chưa có chuyến cho yêu cầu này." : progress;
                }
                catch (Exception error) when (error is not OperationCanceledException)
                { TripProgress = "Chưa tải được tiến độ chuyến. " + error.Message; }
            }

            Stops.Clear();

            foreach (var stop in detail.Stops)
            {
                Stops.Add(stop);
            }

            CargoLots.Clear();

            foreach (var lot in detail.CargoLots)
            {
                CargoLots.Add(lot);
            }

            StatusMessage =
                $"Đã tải {Stops.Count} điểm và {CargoLots.Count} lô hàng.";
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            StatusMessage = "Đã hủy tải chi tiết.";
        }
        catch (AuthenticationApiException exception)
        {
            if(revision!=_readRevision)return;
            _dataCurrent=false;
            StatusMessage = "Không tải được chi tiết. "
                + exception.Message;
        }
        catch (Exception)
        {
            if(revision!=_readRevision)return;
            _dataCurrent=false;
            StatusMessage =
                "Không tải được chi tiết. Vui lòng thử lại.";
        }
        finally
        {
            if(revision==_readRevision){IsBusy = false;NotifyReviewState();}
        }
    }

    private static string FormatTime(DateTimeOffset? value)
    {
        return value.HasValue
            ? value.Value
                .ToOffset(TimeSpan.FromHours(7))
                .ToString("dd/MM/yyyy HH:mm")
            : "Chưa khai báo";
    }
}
