using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Trips;
using Logistics.Contracts.Incidents;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Views.Incidents;

internal sealed class IncidentTextWindow : Window
{
    private readonly TextBox input = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalContentAlignment = VerticalAlignment.Top, Padding = new Thickness(8), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Height = 110, MaxLength = 4000 };
    private bool isSaving;
    public bool OutcomeUnknown { get; private set; }
    public string Value => input.Text.Trim();

    public IncidentTextWindow(string title, string label, Func<string, Task> saveAsync)
    {
        Title = title;
        Width = 480;
        Height = 270;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Closing += (_, e) => e.Cancel = isSaving;
        RedeliveryUi.Resources(Resources);
        Background = RedeliveryUi.Background;
        var content = new StackPanel { Margin = new Thickness(22) };
        content.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 8) });
        content.Children.Add(input);
        var save = new Button { Content = "Xác nhận", Tag = global::Wpf.Ui.Controls.SymbolRegular.Checkmark24,
            HorizontalAlignment = HorizontalAlignment.Right, Height = 38, Padding = new Thickness(16, 0, 16, 0), Margin = new Thickness(0, 12, 0, 0) };
        save.SetResourceReference(StyleProperty, "WorkspacePrimaryButton");
        save.Click += async (_, _) =>
        {
            if (isSaving || OutcomeUnknown) return;
            if (string.IsNullOrWhiteSpace(Value)) { MessageBox.Show("Hãy nhập nội dung.", title); return; }
            isSaving = true;
            save.IsEnabled = false;
            try { await saveAsync(Value); isSaving = false; DialogResult = true; }
            catch (AuthenticationApiException error)
            {
                if (error.OutcomeUnknown)
                {
                    OutcomeUnknown = true;
                    MessageBox.Show(error.Message + " Nội dung vẫn được giữ; hãy đóng cửa sổ và bấm Làm mới để đối chiếu.", title);
                }
                else
                {
                    MessageBox.Show(error.Message + " Nội dung vẫn được giữ để bạn kiểm tra.", title);
                }
            }
            catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
            {
                OutcomeUnknown = true;
                MessageBox.Show("Chưa xác định được kết quả lưu. Nội dung vẫn được giữ; hãy đóng cửa sổ và bấm Làm mới để đối chiếu.", title);
            }
            finally { isSaving = false; save.IsEnabled = !OutcomeUnknown; }
        };
        content.Children.Add(save);
        Content = content;
    }
}

internal sealed class IncidentCreateWindow : Window
{
    private readonly IIncidentApiClient incidents;
    private readonly ITripApiClient trips;
    private readonly ComboBox trip = new() { Name = "TripChoice", ItemTemplate = TextTemplate("TripCode"), Margin = new Thickness(0, 4, 0, 10) };
    private readonly ComboBox type = new() { Name = "TypeChoice", ItemTemplate = TextTemplate("Label"), SelectedValuePath = "Value", Margin = new Thickness(0, 4, 0, 10) };
    private readonly ComboBox stop = new() { Name = "StopChoice", ItemTemplate = TextTemplate("Label"), SelectedValuePath = "Id", Margin = new Thickness(0, 4, 0, 10) };
    private readonly ComboBox continuation = new() { Name = "ContinuationChoice", ItemTemplate = TextTemplate("Label"), SelectedValuePath = "Value", Margin = new Thickness(0, 4, 0, 10) };
    private readonly ComboBox injuries = new() { Name = "InjuriesChoice", ItemTemplate = TextTemplate("Label"), SelectedValuePath = "Value", Margin = new Thickness(0, 4, 0, 10) };
    private readonly TextBox description = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalContentAlignment = VerticalAlignment.Top, Padding = new Thickness(8), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Height = 75, MaxLength = 4000 };
    private readonly TextBlock feedback = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly Guid requestId = Guid.NewGuid();
    private bool confirmAdditional;
    private bool isSaving;
    public bool OutcomeUnknown { get; private set; }

    public IncidentCreateWindow(IIncidentApiClient incidents, ITripApiClient trips)
    {
        this.incidents = incidents;
        this.trips = trips;
        Title = "Tạo báo cáo sự cố";
        Width = 580;
        Height = 680;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Closing += (_, e) => e.Cancel = isSaving;
        RedeliveryUi.Resources(Resources);
        Background = RedeliveryUi.Background;
        foreach (var choice in new[] { trip, type, stop, continuation, injuries })
            choice.SetResourceReference(StyleProperty, "WorkspaceChoiceFilter");
        var content = new StackPanel { Margin = new Thickness(24) };
        content.Children.Add(new TextBlock { Text = "Tạo báo cáo sự cố", FontSize = 22, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 14) });
        AddField(content, "Chuyến đang thực hiện", trip);
        type.ItemsSource = new[] { new Choice("TRAFFIC", "Giao thông/chậm hành trình"), new Choice("VEHICLE_BREAKDOWN", "Sự cố phương tiện"),
            new Choice("ACCIDENT", "Tai nạn/va chạm"), new Choice("STOP_ISSUE", "Vướng mắc tại điểm lấy/giao"), new Choice("OTHER", "Khác") };
        type.SelectedIndex = 0;
        AddField(content, "Loại sự cố", type);
        AddField(content, "Điểm liên quan", stop);
        continuation.ItemsSource = new[] { new Choice("UNKNOWN", "Chưa xác định"), new Choice("CAN_CONTINUE", "Vẫn tiếp tục được"), new Choice("CANNOT_CONTINUE", "Hiện không thể tiếp tục") };
        continuation.SelectedIndex = 0;
        AddField(content, "Khả năng tiếp tục", continuation);
        injuries.ItemsSource = new[] { new Choice("UNKNOWN", "Chưa xác định"), new Choice("YES", "Có"), new Choice("NO", "Không") };
        injuries.SelectedIndex = 0;
        var injurySection = new StackPanel { Visibility = Visibility.Collapsed };
        AddField(injurySection, "Có người bị thương không?", injuries);
        content.Children.Add(injurySection);
        type.SelectionChanged += (_, _) => injurySection.Visibility = Equals(type.SelectedValue, "ACCIDENT") ? Visibility.Visible : Visibility.Collapsed;
        content.Children.Add(new TextBlock { Text = "Mô tả tình hình" });
        content.Children.Add(description);
        content.Children.Add(feedback);
        var save = new Button { Content = "Lưu báo cáo", Tag = global::Wpf.Ui.Controls.SymbolRegular.Checkmark24,
            HorizontalAlignment = HorizontalAlignment.Right, Height = 38, Padding = new Thickness(16, 0, 16, 0), Margin = new Thickness(0, 14, 0, 0) };
        save.SetResourceReference(StyleProperty, "WorkspacePrimaryButton");
        save.Click += async (_, _) =>
        {
            if (isSaving || OutcomeUnknown) return;
            if (trip.SelectedItem is not TripSummaryResponse selected || type.SelectedValue is not string selectedType)
            { feedback.Text = "Hãy chọn chuyến và loại sự cố."; return; }
            if (string.IsNullOrWhiteSpace(description.Text)) { feedback.Text = "Hãy nhập mô tả sự cố."; return; }
            if (selectedType == "STOP_ISSUE" && stop.SelectedValue is not long) { feedback.Text = "Hãy chọn điểm lấy hoặc giao."; return; }
            isSaving = true;
            save.IsEnabled = false;
            try
            {
                await incidents.CreateAsync(new IncidentCreateRequest(selected.Id, stop.SelectedValue as long?, selectedType,
                    description.Text, (string)continuation.SelectedValue, selectedType == "ACCIDENT" ? (string)injuries.SelectedValue : null,
                    requestId, confirmAdditional));
                isSaving = false;
                DialogResult = true;
            }
            catch (AuthenticationApiException error)
            {
                if (error.OutcomeUnknown)
                {
                    OutcomeUnknown = true;
                    feedback.Text = error.Message + " Hãy đóng cửa sổ và bấm Làm mới để đối chiếu danh sách trước khi gửi lại.";
                    return;
                }
                feedback.Text = error.Message;
                if (error.StatusCode == System.Net.HttpStatusCode.Conflict && error.Message.Contains("đã có sự cố"))
                {
                    try
                    {
                        var related = (await incidents.ListAsync()).Where(item => item.TripId == selected.Id && item.Status != "Resolved")
                            .Select(item => $"#{item.Id} · {item.Description}");
                        var message = "Chuyến đã có báo cáo đang xử lý:\n" + string.Join("\n", related)
                            + "\n\nĐây có phải sự cố khác cần tạo báo cáo riêng?";
                        confirmAdditional = MessageBox.Show(message, "Sự cố liên quan", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
                        if (confirmAdditional) feedback.Text = "Đã xác nhận đây là sự cố khác. Bấm Lưu báo cáo để tiếp tục.";
                    }
                    catch (Exception listError) { feedback.Text = listError.Message + " Hãy tải lại danh sách để kiểm tra."; }
                }
            }
            catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
            {
                OutcomeUnknown = true;
                feedback.Text = "Chưa xác định được kết quả tạo sự cố. Hãy đóng cửa sổ và bấm Làm mới để đối chiếu danh sách.";
            }
            finally { isSaving = false; save.IsEnabled = !OutcomeUnknown; }
        };
        content.Children.Add(save);
        Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = content };
        Loaded += async (_, _) =>
        {
            try { trip.ItemsSource = (await trips.ListAsync()).Where(item => item.Status == "InProgress" && item.CurrentDriverId is not null).ToArray(); }
            catch (Exception error) { feedback.Text = error.Message; }
        };
        trip.SelectionChanged += async (_, _) =>
        {
            stop.ItemsSource = null;
            if (trip.SelectedItem is not TripSummaryResponse selected) return;
            try
            {
                var progress = await trips.ExecutionAsync(selected.Id);
                if (trip.SelectedItem is TripSummaryResponse current && current.Id == selected.Id)
                    stop.ItemsSource = progress.Stops.Select(item => new StopChoice(item.Id, item.Address)).ToArray();
            }
            catch (Exception error) { feedback.Text = error.Message; }
        };
    }

    private static void AddField(Panel content, string label, Control input)
    {
        content.Children.Add(new TextBlock { Text = label });
        content.Children.Add(input);
    }
    private static DataTemplate TextTemplate(string path)
    {
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new Binding(path));
        return new DataTemplate { VisualTree = text };
    }
    private sealed record Choice(string Value, string Label);
    private sealed record StopChoice(long Id, string Label);
}
