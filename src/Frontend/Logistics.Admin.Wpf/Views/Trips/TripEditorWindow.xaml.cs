using System.Globalization;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Views.Trips;

public partial class TripEditorWindow : Window
{
    private readonly ITripApiClient _api;
    private readonly long? _initialRequestId;
    private readonly long? _editingId;
    private TripSummaryResponse? _editing;
    private TripCreatePreviewResponse? _preview;
    private bool _loading;
    private bool _saving;
    private bool _detailReady;
    private int _previewVersion;
    private bool _outcomeUnknown;
    private CancellationTokenSource? _lifetime=new();
    private readonly CancellationToken _token;
    private bool _closed,_saveSucceeded,_writing;
    private Window? _subscribedOwner;
    internal bool OwnerIsClosing { get; private set; }
    private int _loadVersion;
    private long? _submittedRequestId;
    internal TripSummaryResponse? ResultTrip { get; private set; }
    internal bool CreationOutcomeUnknown=>_editingId is null&&_outcomeUnknown;
    internal Func<Window,string,bool> ConfirmCreate { get; set; }=(owner,text)=>MessageBox.Show(owner,text,"Xác nhận tạo chuyến",MessageBoxButton.YesNo,MessageBoxImage.Question)==MessageBoxResult.Yes;

    internal TripEditorWindow(ITripApiClient api,TripSummaryResponse? editing):this(api,editing,null){}
    internal TripEditorWindow(ITripApiClient api, TripSummaryResponse? editing,long? initialRequestId)
    {
        _token=_lifetime!.Token;
        _initialRequestId=initialRequestId;
        InitializeComponent();
        PreviewKeyDown+=(_,e)=>{if(e.Key==System.Windows.Input.Key.Escape){e.Handled=true;Close();}};
        Loaded+=(_,_)=>
        {
            if(_subscribedOwner!=null||Owner==null)return;
            _subscribedOwner=Owner;_subscribedOwner.Closing+=Owner_Closing;
        };
        Closed+=(_,_)=>
        {
            _closed=true;_previewVersion++;_loadVersion++;
            if(_writing&&!_saveSucceeded)_outcomeUnknown=true;
            if(_subscribedOwner!=null){_subscribedOwner.Closing-=Owner_Closing;_subscribedOwner=null;}
            var stopped=_lifetime;_lifetime=null;
            if(stopped!=null)try{stopped.Cancel();}finally{stopped.Dispose();}
        };
        MaxHeight = Math.Max(570,SystemParameters.WorkArea.Height-24);
        Loaded += (_, _) =>
        {
            SetDateWatermark(StartDate);
            SetDateWatermark(EndDate);
        };
        var hours = Enumerable.Range(0, 24).Select(value => value.ToString("00")).ToArray();
        var minutes = Enumerable.Range(0, 60).Select(value => value.ToString("00")).ToArray();
        StartHour.ItemsSource = hours;
        EndHour.ItemsSource = hours;
        StartMinute.ItemsSource = minutes;
        EndMinute.ItemsSource = minutes;
        _api = api;
        _editingId = editing?.Id;
        SaveButton.IsEnabled = false;
        if (editing is null)
            Loaded += async (_, _) => await LoadEligibleAsync();
        else
        {
            Title = "Điều chỉnh giờ chuyến";
            FormEyebrow.Text = "QUẢN LÝ CHUYẾN  /  ĐIỀU CHỈNH THỜI GIAN";
            Heading.Text = "Điều chỉnh giờ dự kiến";
            FooterHint.Text = "Chỉ điều chỉnh thời gian của chuyến đang chờ phân công";
            SaveButton.Content = "Lưu thay đổi";
            RequestSection.Visibility = Visibility.Collapsed;
            ContactSection.Visibility = Visibility.Collapsed;
            ReloadDetailButton.Visibility = Visibility.Visible;
            Loaded += async (_, _) => await LoadEditingDetailAsync();
        }
    }
    private void Owner_Closing(object? sender,System.ComponentModel.CancelEventArgs e)
    {if(e.Cancel||_closed)return;OwnerIsClosing=true;Close();}

    private async Task LoadEligibleAsync()
    {
        if(_closed)return;var version=++_loadVersion;var token=_token;
        try
        {
            _loading = true;
            var requests = await _api.EligibleRequestsAsync(token);
            if(_closed||token.IsCancellationRequested||version!=_loadVersion)return;
            if(_initialRequestId is {} initial)requests=requests.Where(r=>r.Id==initial).ToArray();
            RequestPicker.ItemsSource = requests.Select(r => new RequestOption(r)).ToArray();
            if (requests.Count == 0)
                PreviewText.Text = "Hiện chưa có yêu cầu đủ điều kiện để tạo chuyến.";
        }
        catch (Exception ex) { if(!_closed&&version==_loadVersion)ShowError(TripErrorMessage.From(ex)); }
        finally { if(!_closed&&version==_loadVersion){_loading=false;if(_initialRequestId is {} selected)RequestPicker.SelectedItem=RequestPicker.Items.OfType<RequestOption>().FirstOrDefault(r=>r.Source.Id==selected);} }
    }

    private async void RequestPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading||_closed||_saving||_outcomeUnknown||_saveSucceeded) return;
        var token=_token;
        var version = ++_previewVersion;
        _preview = null;
        CustomerContactConfirmed.IsChecked = false;
        ContactNote.Clear();
        StartDate.SelectedDate = EndDate.SelectedDate = null;
        StartHour.Text = StartMinute.Text = EndHour.Text = EndMinute.Text = "";
        ErrorText.Visibility = Visibility.Collapsed;
        SaveButton.IsEnabled = false;
        if (RequestPicker.SelectedItem is not RequestOption option)
        {
            PreviewText.Text = "Chọn yêu cầu để xem điểm dừng và lô hàng.";
            return;
        }
        PreviewText.Text = "Đang tải thông tin yêu cầu...";
        StartDate.SelectedDate = null;
        EndDate.SelectedDate = null;
        StartHour.Text = StartMinute.Text = EndHour.Text = EndMinute.Text = "";
        try
        {
            var preview = await _api.PreviewAsync(option.Source.Id,token);
            if (_closed||token.IsCancellationRequested||version != _previewVersion || !ReferenceEquals(RequestPicker.SelectedItem, option)) return;
            _preview = preview;
            SaveButton.IsEnabled = !_saving;
            PreviewText.Text = FormatPreview(_preview);
            if (_preview.RequestedPickupAt is { } pickup)
            {
                StartDate.SelectedDate = pickup.ToOffset(TimeSpan.FromHours(7)).Date;
                SetTime(StartHour, StartMinute, pickup.ToOffset(TimeSpan.FromHours(7)));
            }
            if (_preview.RequestedDeliveryAt is { } delivery)
            {
                EndDate.SelectedDate = delivery.ToOffset(TimeSpan.FromHours(7)).Date;
                SetTime(EndHour, EndMinute, delivery.ToOffset(TimeSpan.FromHours(7)));
            }
        }
        catch (Exception ex)
        {
            if (!_closed&&version == _previewVersion && ReferenceEquals(RequestPicker.SelectedItem, option)) ShowError(TripErrorMessage.From(ex));
        }
    }

    private async Task LoadEditingDetailAsync()
    {
        if (_closed||_editingId is not { } id || _loading || _saving) return;
        var version=++_loadVersion;var token=_token;
        _detailReady = false;
        _loading = true;
        SaveButton.IsEnabled = ReloadDetailButton.IsEnabled = false;
        ErrorText.Visibility = Visibility.Collapsed;
        try
        {
            var detail = await _api.GetAsync(id,token);
            if(_closed||token.IsCancellationRequested||version!=_loadVersion)return;
            _editing = detail.Trip;
            _outcomeUnknown = false;
            _detailReady = detail.CanEditPlannedTime && detail.Trip.Status == "WaitingAssignment";
            StartDate.SelectedDate = detail.Trip.PlannedStartAt.ToOffset(TimeSpan.FromHours(7)).Date;
            SetTime(StartHour, StartMinute, detail.Trip.PlannedStartAt.ToOffset(TimeSpan.FromHours(7)));
            EndDate.SelectedDate = detail.Trip.PlannedEndAt.ToOffset(TimeSpan.FromHours(7)).Date;
            SetTime(EndHour, EndMinute, detail.Trip.PlannedEndAt.ToOffset(TimeSpan.FromHours(7)));
            PreviewText.Text = $"Yêu cầu: {detail.Trip.RequestCode} — {detail.Trip.CustomerName}\n" +
                $"Trạng thái: {detail.Trip.Status}\n" +
                $"Điểm dừng: {detail.Stops.Count}, lô hàng: {detail.CargoLots.Count}.";
            if (!_detailReady) ShowError("Chuyến không còn đủ điều kiện sửa giờ trước phân công. Hãy đóng và tải lại danh sách.");
        }
        catch (Exception ex) { if(!_closed&&version==_loadVersion)ShowError(TripErrorMessage.From(ex)); }
        finally
        {
            if(!_closed&&version==_loadVersion){_loading=false;ReloadDetailButton.IsEnabled=true;SaveButton.IsEnabled=_detailReady;}
        }
    }

    private async void ReloadDetail_Click(object sender, RoutedEventArgs e)
    {if(_editingId is null)await VerifyCreationAsync();else await LoadEditingDetailAsync();}

    private async void Save_Click(object sender,RoutedEventArgs e)
    {
        if(_closed||_loading||_saving||_saveSucceeded||_outcomeUnknown||(_editingId!=null&&!_detailReady))return;
        if(_editingId==null&&_preview==null){ShowError("Hãy chọn một yêu cầu đủ điều kiện.");return;}
        if(!TryReadTime(StartDate,StartHour,StartMinute,out var start)||!TryReadTime(EndDate,EndHour,EndMinute,out var end)||start<=DateTimeOffset.UtcNow||end<=start)
        {ShowError("Chọn ngày và giờ hợp lệ: giờ 00–23, phút 00–59; bắt đầu ở tương lai và kết thúc sau bắt đầu.");return;}
        var token=_token;
        _saving=true;SaveButton.IsEnabled=false;RequestPicker.IsEnabled=ReloadDetailButton.IsEnabled=false;
        try
        {
            TripDetailResponse response;
            if(_editingId==null)
            {
                var preview=_preview!;
                if(!ConfirmCreate(this,$"Tạo chuyến cho yêu cầu {preview.RequestCode}?\nDự kiến: {start.ToOffset(TimeSpan.FromHours(7)):dd/MM/yyyy HH:mm} – {end.ToOffset(TimeSpan.FromHours(7)):dd/MM/yyyy HH:mm}\nChuyến sẽ ở trạng thái Chờ phân công.")||_closed)return;
                _submittedRequestId=preview.RequestId;
                _writing=true;
                response=await _api.CreateAsync(new(preview.RequestId,start,end,CustomerContactConfirmed.IsChecked==true,ContactNote.Text),token);
            }
            else{_writing=true;response=await _api.UpdateTimeAsync(_editing!.Id,new(start,end,_editing.RowVersion),token);}
            // Record the authoritative write result before any UI work (including Close handlers).
            ResultTrip=response.Trip;_saveSucceeded=true;_outcomeUnknown=false;
        }
        catch(AuthenticationApiException ex) when(ex.StatusCode==HttpStatusCode.Conflict&&!ex.OutcomeUnknown)
        {
            if(_closed)return;
            _detailReady=false;
            if(_editingId==null){_preview=null;EnableCreationReadback();}
            ShowError(TripErrorMessage.From(ex)+(_editingId==null
                ? " Kiểm tra chuyến theo yêu cầu trước khi chọn lại yêu cầu để thử tiếp."
                : " Dữ liệu nhập được giữ lại. Nhấn Tải lại chi tiết để đọc bản mới (giờ đang nhập sẽ được thay thế), kiểm tra rồi lưu lại."));
        }
        catch(Exception ex)
        {
            // A known 4xx refusal is safe to correct. Missing responses and transport errors remain unknown.
            var unknown=ex is not AuthenticationApiException error||error.OutcomeUnknown||error.IsTimeout||error.StatusCode==null||((int?)error.StatusCode>=500);
            if(unknown){_outcomeUnknown=true;_detailReady=false;}
            if(_closed)return;
            if(unknown&&_editingId==null){_preview=null;EnableCreationReadback();}
            ShowError(TripErrorMessage.From(ex)+(unknown?(_editingId==null
                ? $" Chưa rõ kết quả tạo chuyến cho yêu cầu #{_submittedRequestId}. Kiểm tra danh sách theo yêu cầu; không gửi Tạo chuyến lần nữa."
                : " Nhấn Tải lại chi tiết để kiểm tra kết quả ghi trước khi lưu tiếp."):" Dữ liệu nhập được giữ lại để điều chỉnh."));
        }
        finally
        {
            _saving=false;_writing=false;
            if(!_closed)
            {
                RequestPicker.IsEnabled=!_outcomeUnknown&&!_saveSucceeded;
                ReloadDetailButton.IsEnabled=true;
                SaveButton.IsEnabled=!_outcomeUnknown&&!_saveSucceeded&&(_editingId==null?_preview!=null:_detailReady);
            }
        }
        if(_saveSucceeded&&!_closed)CloseWithResult();
    }
    private void EnableCreationReadback()
    {ReloadDetailButton.Content="Kiểm tra chuyến theo yêu cầu";ReloadDetailButton.Visibility=Visibility.Visible;}
    private async Task VerifyCreationAsync()
    {
        if(_closed||_saving||_loading||_submittedRequestId is not {} requestId)return;
        var token=_token;_loading=true;ReloadDetailButton.IsEnabled=false;
        try
        {
            var matches=(await _api.ListAsync(token)).Where(t=>t.RequestId==requestId).ToArray();
            if(_closed||token.IsCancellationRequested)return;
            if(matches.Length==1){ResultTrip=matches[0];_outcomeUnknown=false;CloseWithResult();}
            else ShowError(matches.Length==0
                ? $"Chưa thấy chuyến cho yêu cầu #{requestId}. Chưa thể kết luận lần ghi đã thất bại. Tiếp tục đọc lại danh sách; không tự tạo lại."
                : "Có nhiều chuyến cho cùng yêu cầu. Cần kiểm tra dữ liệu; không tạo thêm.");
        }
        catch(Exception ex){if(!_closed)ShowError(TripErrorMessage.From(ex)+" Chưa xác minh được kết quả tạo chuyến. Không gửi lại.");}
        finally{if(!_closed){_loading=false;ReloadDetailButton.IsEnabled=true;}}
    }
    private void CloseWithResult()
    {
        // One result mechanism works for both modal and modeless hosts; DialogResult is never set on Show().
        try{Close();if(!_closed)ShowError($"Chuyến {ResultTrip?.TripCode} đã được xác nhận trên hệ thống. Đóng cửa sổ và tải lại danh sách để tiếp tục; không tạo lại.");}
        catch(Exception)
        {if(!_closed)ShowError($"Chuyến {ResultTrip?.TripCode} đã được xác nhận trên hệ thống. Đóng cửa sổ và tải lại danh sách để tiếp tục; không tạo lại.");}
    }
    private void Cancel_Click(object sender,RoutedEventArgs e)=>Close();
    private static void SetTime(ComboBox hour, ComboBox minute, DateTimeOffset value)
    {
        hour.Text = value.Hour.ToString("00", CultureInfo.InvariantCulture);
        minute.Text = value.Minute.ToString("00", CultureInfo.InvariantCulture);
    }

    private static void SetDateWatermark(DatePicker picker)
    {
        picker.ApplyTemplate();
        if (picker.Template.FindName("PART_TextBox", picker) is not DatePickerTextBox textBox) return;
        textBox.ApplyTemplate();
        if (textBox.Template.FindName("PART_Watermark", textBox) is ContentControl watermark)
            watermark.Content = "Chọn ngày";
    }

    private static bool TryReadTime(DatePicker date, ComboBox hour, ComboBox minute,
        out DateTimeOffset value)
    {
        value = default;
        if (date.SelectedDate is not { } day
            || !int.TryParse(hour.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var h)
            || !int.TryParse(minute.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var m)
            || h is < 0 or > 23 || m is < 0 or > 59)
            return false;
        var wallTime = new DateTime(day.Year, day.Month, day.Day,
            h, m, 0, DateTimeKind.Unspecified);
        value = new DateTimeOffset(wallTime, TimeSpan.FromHours(7));
        return true;
    }

    private static string FormatPreview(TripCreatePreviewResponse p)
    {
        var stops = string.Join("\n", p.Stops.Select(s =>
            $"  {s.SequenceNumber}. {(s.StopType == "Pickup" ? "Lấy" : "Giao")} — {s.Address}\n" +
            $"     Liên hệ: {s.ContactName} ({s.ContactPhone})" +
            (string.IsNullOrWhiteSpace(s.Note) ? "" : $"; ghi chú: {s.Note}")));
        var cargo = string.Join("\n", p.CargoLots.Select(c =>
            $"  • {c.CargoName} ({c.CargoCode}): {c.Quantity} {c.Unit}, {c.WeightKg} kg; " +
            $"điểm lấy #{p.Stops.FirstOrDefault(s => s.RequestStopId == c.PickupStopId)?.SequenceNumber}, " +
            $"điểm giao #{p.Stops.FirstOrDefault(s => s.RequestStopId == c.DeliveryStopId)?.SequenceNumber}"));
        return $"Yêu cầu: {p.RequestCode} — {p.CustomerName}\n" +
               $"Khách mong muốn lấy: {p.RequestedPickupAt?.ToOffset(TimeSpan.FromHours(7)):dd/MM/yyyy HH:mm}\n" +
               $"Khách mong muốn giao: {p.RequestedDeliveryAt?.ToOffset(TimeSpan.FromHours(7)):dd/MM/yyyy HH:mm}\n" +
               $"Tổng: {p.TotalWeightKg} kg, {p.TotalVolumeM3} m³\n\nĐiểm dừng:\n{stops}\n\nLô hàng:\n{cargo}";
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private sealed record RequestOption(EligibleTripRequestResponse Source)
    {
        public string Display => $"{Source.RequestCode} — {Source.CustomerName}";
    }
}
