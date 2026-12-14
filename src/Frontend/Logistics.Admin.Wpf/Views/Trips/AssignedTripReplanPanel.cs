using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Views.Trips;

// Explicit preview/save: changing an input invalidates the preview. Unknown writes
// require a fresh backend read before another save; there is no automatic reschedule.
internal sealed class AssignedTripReplanPanel : ScrollViewer
{
    private readonly ITripApiClient api;
    private readonly long trip;
    private readonly DatePicker day = new();
    private readonly TextBox hour = new() { Width = 60, Text = "08" }, minute = new() { Width = 60, Text = "00" };
    private readonly TextBlock feedback = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 12) };
    private readonly Button previewButton = new() { Content = "Xem trước phương án", Margin = new Thickness(4) };
    private readonly Button saveButton = new() { Content = "Lưu phương án đã thống nhất", Margin = new Thickness(4), IsEnabled = false };
    private AssignedReplanPreview? preview;
    private DateTimeOffset? previewStart;
    private bool busy;

    internal AssignedTripReplanPanel(ITripApiClient api, long trip)
    {
        this.api = api; this.trip = trip;
        TripDetailUi.Install(this);VerticalScrollBarVisibility=ScrollBarVisibility.Auto;HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled;
        var panel = new StackPanel { Margin = new Thickness(22,18,22,18) }; Content = panel;
        var form=TripDetailUi.Section(panel,"Đổi kế hoạch đã phân công");
        form.Children.Add(TripDetailUi.Text("Chỉ đổi kế hoạch sau khi đã trao đổi và thống nhất với khách. Giữ nguyên tài xế đã phân công.",true));
        form.Children.Add(TripDetailUi.Text("Bắt đầu thực hiện mới · Giờ Việt Nam (UTC+7)"));
        var inputs = new WrapPanel { Margin=new Thickness(0,4,0,14) };
        day.Width=230;day.Margin=new(0,0,10,6);hour.Width=70;minute.Width=70;hour.MaxLength=minute.MaxLength=2;
        hour.Margin=new(0,0,0,6);minute.Margin=new(0,0,0,6);
        inputs.Children.Add(day);inputs.Children.Add(hour);inputs.Children.Add(new TextBlock { Text = ":",VerticalAlignment=VerticalAlignment.Center,Margin=new(8,0,8,6) });inputs.Children.Add(minute);form.Children.Add(inputs);
        TripDetailUi.Button(previewButton,"Eye24");TripDetailUi.Button(saveButton,"Save24",true);
        previewButton.Margin=new(0,0,8,0);saveButton.Margin=new(0);
        var actions=new WrapPanel();actions.Children.Add(previewButton);actions.Children.Add(saveButton);form.Children.Add(actions);
        feedback.SetResourceReference(StyleProperty,"TripDetailHint");form.Children.Add(feedback);
        day.SelectedDateChanged += (_, _) => Invalidate(); hour.TextChanged += (_, _) => Invalidate(); minute.TextChanged += (_, _) => Invalidate();
        previewButton.Click += async (_, _) => await PreviewAsync();
        saveButton.Click += async (_, _) => await SaveAsync();
    }

    private void Invalidate() { preview = null; previewStart = null; saveButton.IsEnabled = false; }
    internal static bool TryReadStart(DateTime? date, string hours, string minutes, out DateTimeOffset value)
    {
        value = default;
        if (date is not { } d || !int.TryParse(hours, NumberStyles.None, CultureInfo.InvariantCulture, out var h)
            || !int.TryParse(minutes, NumberStyles.None, CultureInfo.InvariantCulture, out var m) || h is < 0 or > 23 || m is < 0 or > 59) return false;
        value = new DateTimeOffset(new DateTime(d.Year, d.Month, d.Day, h, m, 0, DateTimeKind.Unspecified), TimeSpan.FromHours(7));
        return true;
    }
    private void SetBusy(bool value) { busy = value; previewButton.IsEnabled = day.IsEnabled = hour.IsEnabled = minute.IsEnabled = !value; saveButton.IsEnabled = !value && preview?.Driver.Outcome == "Eligible" && preview.Plan.Outcome == "Calculated"; }
    private async Task PreviewAsync()
    {
        if (busy) return;
        Invalidate();
        if (!TryReadStart(day.SelectedDate, hour.Text, minute.Text, out var start)) { feedback.Text = "Cần ngày và giờ/phút hợp lệ."; return; }
        SetBusy(true);
        try {
            preview = await api.PreviewAssignedPlanAsync(trip, new(start)); previewStart = start;
            var plan = preview.Plan;
            feedback.Text = $"Tài xế: {preview.Driver.Name} · {preview.Driver.Outcome}\nBốc: {TripPresentation.Time(plan.StartAt)}\nHoàn tất: {TripPresentation.Time(plan.CompletionAt)}\nChiếm lịch đến: {TripPresentation.Time(plan.OccupiedUntil)}\n"
                + string.Join("\n", plan.Issues.Concat(preview.Driver.Issues).Select(i => i.Message))
                + "\n" + new DriverCandidateRow(preview.Driver).Connections;
        } catch (Exception e) { Invalidate(); feedback.Text = e.Message; }
        finally { SetBusy(false); }
    }
    private async Task SaveAsync()
    {
        if (busy || preview is not { } p || previewStart is not { } start || p.Driver.Outcome != "Eligible") return;
        SetBusy(true);
        try {
            await api.ReplanAssignedAsync(trip, new(p.RowVersion, p.AssignmentId, p.Plan.Basis, start, Guid.NewGuid(), p.PreviewBasis));
            feedback.Text = "Đã lưu kế hoạch mới. Tải lại chi tiết chuyến để xem các mốc mới.";
        } catch (Exception e) { feedback.Text = e.Message + " Xem trước lại để đối chiếu backend trước khi lưu tiếp."; }
        finally { Invalidate(); SetBusy(false); }
    }
}
