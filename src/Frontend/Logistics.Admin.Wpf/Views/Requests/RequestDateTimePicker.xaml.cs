using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace Logistics.Admin.Wpf.Views.Requests;

/// <summary>Edits Vietnam wall time; never supplies missing date/hour/minute automatically.</summary>
public partial class RequestDateTimePicker : UserControl
{
    public static readonly DependencyProperty DateAboveTimeProperty = DependencyProperty.Register(
        nameof(DateAboveTime), typeof(bool), typeof(RequestDateTimePicker),
        new PropertyMetadata(false, (d, _) => ((RequestDateTimePicker)d).UpdateLayoutMode()));
    public bool DateAboveTime { get => (bool)GetValue(DateAboveTimeProperty); set => SetValue(DateAboveTimeProperty, value); }
    public static readonly DependencyProperty AllowRawTextProperty = DependencyProperty.Register(nameof(AllowRawText), typeof(bool), typeof(RequestDateTimePicker),
        new PropertyMetadata(false, (d, _) => ((RequestDateTimePicker)d).ReadText()));
    public bool AllowRawText { get => (bool)GetValue(AllowRawTextProperty); set => SetValue(AllowRawTextProperty, value); }
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(RequestDateTimePicker),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            (d, _) => ((RequestDateTimePicker)d).ReadText()));
    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    private TimeProvider _clock = TimeProvider.System;
    public TimeProvider Clock
    {
        get => _clock;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _clock = value;
            if (DatePart is not null) RefreshCalendar();
        }
    }
    private bool _updating;
    private DateTime? _calendarStart;

    public RequestDateTimePicker()
    {
        InitializeComponent();
        _updating = true;
        HourPart.ItemsSource = Enumerable.Range(0, 24).Select(n => n.ToString("D2")).ToArray();
        MinutePart.ItemsSource = Enumerable.Range(0, 60).Select(n => n.ToString("D2")).ToArray();
        _updating = false;
        ReadText();
    }

    private void UpdateLayoutMode()
    {
        if (PickerLayout is null) return;
        var stacked = DateAboveTime;
        var widths = stacked ? new[] { double.NaN, 12d, double.NaN, 0d, 44d }
            : new[] { double.NaN, 64d, 12d, 64d, 36d };
        for (var i = 0; i < widths.Length; i++)
        {
            PickerLayout.ColumnDefinitions[i].Width = double.IsNaN(widths[i]) ? new GridLength(1, GridUnitType.Star) : new GridLength(widths[i]);
            PickerLayout.ColumnDefinitions[i].MinWidth = i == 0 && !stacked ? 130 : 0;
        }
        Grid.SetColumnSpan(DatePart, stacked ? 5 : 1);
        DatePart.Margin = stacked ? new Thickness(0) : new Thickness(0, 0, 8, 0);
        var timeParts = new FrameworkElement[] { HourPart, TimeSeparator, MinutePart, ClearTimeButton };
        var columns = stacked ? new[] { 0, 1, 2, 4 } : new[] { 1, 2, 3, 4 };
        for (var i = 0; i < timeParts.Length; i++)
        {
            Grid.SetRow(timeParts[i], stacked ? 1 : 0);
            Grid.SetColumn(timeParts[i], columns[i]);
            timeParts[i].Margin = new Thickness(i == 3 ? 6 : 0, stacked ? 12 : 0, 0, 0);
        }
    }

    private void ReadText()
    {
        if (_updating || DatePart is null || HourPart is null || MinutePart is null) return;
        _updating = true;
        try
        {
            DatePart.BlackoutDates.Clear();
            var valid = DateTime.TryParseExact(Text, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time);
            RawTextPanel.Visibility = AllowRawText && !string.IsNullOrWhiteSpace(Text) && !valid ? Visibility.Visible : Visibility.Collapsed;
            if (valid)
            {
                DatePart.SelectedDate = time.Date;
                HourPart.SelectedItem = time.ToString("HH", CultureInfo.InvariantCulture);
                MinutePart.SelectedItem = time.ToString("mm", CultureInfo.InvariantCulture);
            }
            else if (string.IsNullOrWhiteSpace(Text) || AllowRawText)
            {
                DatePart.SelectedDate = null;
                HourPart.SelectedIndex = MinutePart.SelectedIndex = -1;
            }
        }
        finally { _updating = false; }
        RefreshCalendar();
    }

    internal void LimitCalendar(DateTime start, DateTime end)
    {
        _calendarStart = start.Date;
        DatePart.BlackoutDates.Clear();
        DatePart.ClearValue(DatePicker.CalendarStyleProperty);
        DatePart.DisplayDateStart = start.Date;
        DatePart.DisplayDateEnd = end.Date;
        RefreshCalendar();
    }

    private void RefreshCalendar()
    {
        if (_calendarStart is { } start)
        {
            DatePart.DisplayDate = DatePart.SelectedDate ?? start;
            return;
        }

        // Exclude an existing old draft date from blackouts so merely opening it cannot change data.
        var today = Clock.GetUtcNow().ToOffset(TimeSpan.FromHours(7)).Date;
        ((RequestCalendarDay)Resources["CalendarDay"]).Today = today;
        if (!DatePart.SelectedDate.HasValue) DatePart.DisplayDate = today;
        DatePart.BlackoutDates.Clear();
        var old = DatePart.SelectedDate?.Date;
        if (old.HasValue && old.Value < today)
        {
            if (old.Value > DateTime.MinValue.Date)
                DatePart.BlackoutDates.Add(new CalendarDateRange(DateTime.MinValue, old.Value.AddDays(-1)));
            if (old.Value.AddDays(1) < today)
                DatePart.BlackoutDates.Add(new CalendarDateRange(old.Value.AddDays(1), today.AddDays(-1)));
        }
        else if (today > DateTime.MinValue.Date)
            DatePart.BlackoutDates.Add(new CalendarDateRange(DateTime.MinValue, today.AddDays(-1)));
    }

    private void Part_Changed(object sender, EventArgs e)
    {
        if (_updating || DatePart is null || HourPart is null || MinutePart is null) return;
        var any = DatePart.SelectedDate.HasValue || HourPart.SelectedItem is not null || MinutePart.SelectedItem is not null;
        var date = DatePart.SelectedDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "[chưa chọn ngày]";
        var hour = HourPart.SelectedItem as string ?? "--";
        var minute = MinutePart.SelectedItem as string ?? "--";
        // Keep partial selections visible; VM rejects incomplete input instead of treating it as blank.
        _updating = true;
        SetCurrentValue(TextProperty, any ? $"{date} {hour}:{minute}" : string.Empty);
        _updating = false;
        RefreshCalendar();
    }
    private void Clear_Click(object sender, RoutedEventArgs e) { SetCurrentValue(TextProperty, string.Empty); }
    private void Calendar_Opened(object? sender, RoutedEventArgs e) => RefreshCalendar();
    private void Picker_Loaded(object sender, RoutedEventArgs e)
    {
        RefreshCalendar();
        DatePart.ApplyTemplate();
        if (DatePart.Template.FindName("PART_TextBox",DatePart) is System.Windows.Controls.Primitives.DatePickerTextBox text)
        {
            text.ApplyTemplate();
            if(text.Template.FindName("PART_Watermark",text) is ContentControl watermark) watermark.Content="Chọn ngày";
        }
        // Restyle the native button, retaining DatePicker's own mouse/popup handling.
        // Opening from PreviewMouseDown interferes with popup capture and can close it immediately.
        if (DatePart.Template.FindName("PART_Button", DatePart) is Button button)
        {
            button.Visibility = Visibility.Visible;
            button.ClearValue(HeightProperty);
            button.VerticalAlignment = VerticalAlignment.Stretch;
            button.VerticalContentAlignment = VerticalAlignment.Center;
            button.Margin = new Thickness(0);
            button.Template = (ControlTemplate)FindResource("DateDropDownArrow");
            button.ToolTip = "Mở hoặc đóng lịch";
        }
    }
}
