using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Drivers;
using Logistics.Contracts.Schedules;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Schedules;

public partial class ScheduleView : UserControl
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);
    private static readonly string[] DayNames = ["Thứ Hai", "Thứ Ba", "Thứ Tư", "Thứ Năm", "Thứ Sáu", "Thứ Bảy", "Chủ nhật"];
    private static readonly (string Code, string Label, string Time, Color Accent, Color SoftBg, Color SoftBorder, string? Note)[] Shifts =
    [
        ("MORNING", "Ca sáng", "06:00–14:00",
            Color.FromRgb(217, 119, 6), Color.FromRgb(255, 251, 235), Color.FromRgb(253, 230, 138), null),
        ("AFTERNOON", "Ca chiều", "14:00–22:00",
            Color.FromRgb(37, 99, 235), Color.FromRgb(239, 246, 255), Color.FromRgb(191, 219, 254), null),
        ("NIGHT", "Ca tối", "22:00–06:00",
            Color.FromRgb(79, 70, 229), Color.FromRgb(238, 242, 255), Color.FromRgb(199, 210, 254), "Bắt buộc cho xe ≥ 2,5 tấn")
    ];

    private readonly IWorkScheduleApiClient _client;
    private readonly IDriverApiClient _drivers;
    private DateOnly _weekStart;
    private WorkScheduleWeekResponse? _week;
    private bool _loaded;
    private readonly ScheduleOperationState _operations = new();
    private bool _busy => _operations.IsBusy;
    private bool _loadSucceeded;
    private bool _outcomeUnknown;
    private bool _updatingDriverFilter;
    private bool _dialogOpen;
    private bool _redrawAfterOperation;
    private string _appliedSearch = "";
    private string _appliedDetailSearch = "";

    private sealed record DriverFilterOption(long? DriverId, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record EntryRow(WorkScheduleEntryResponse Entry)
    {
        public string TimeLabel => $"{Entry.StartAt.ToOffset(TimeSpan.FromHours(7)):dd/MM HH:mm} – {Entry.EndAt.ToOffset(TimeSpan.FromHours(7)):dd/MM HH:mm}";
        public string DriverLabel => $"{Entry.DriverName} · {Entry.DriverCode}";
        public string TypeLabel => Entry.EntryType switch
        {
            "SHIFT" => Entry.ShiftType switch
            {
                "MORNING" => "Ca sáng",
                "AFTERNOON" => "Ca chiều",
                "NIGHT" => "Ca tối",
                _ => "Ca làm việc"
            },
            "LEAVE" => "Nghỉ phép",
            "DAY_OFF" => "Ngày nghỉ",
            _ => Entry.EntryType
        };

        public Brush TypeBackground => new SolidColorBrush(Entry.EntryType switch
        {
            "SHIFT" => Entry.ShiftType switch
            {
                "MORNING" => Color.FromRgb(254, 243, 199),
                "AFTERNOON" => Color.FromRgb(219, 234, 254),
                "NIGHT" => Color.FromRgb(224, 231, 255),
                _ => Color.FromRgb(241, 245, 249)
            },
            "LEAVE" => Color.FromRgb(254, 226, 226),
            "DAY_OFF" => Color.FromRgb(241, 245, 249),
            _ => Color.FromRgb(241, 245, 249)
        });

        public Brush TypeBorder => new SolidColorBrush(Entry.EntryType switch
        {
            "SHIFT" => Entry.ShiftType switch
            {
                "MORNING" => Color.FromRgb(252, 211, 77),
                "AFTERNOON" => Color.FromRgb(147, 197, 253),
                "NIGHT" => Color.FromRgb(165, 180, 252),
                _ => Color.FromRgb(203, 213, 225)
            },
            "LEAVE" => Color.FromRgb(252, 165, 165),
            "DAY_OFF" => Color.FromRgb(203, 213, 225),
            _ => Color.FromRgb(203, 213, 225)
        });

        public Brush TypeForeground => new SolidColorBrush(Entry.EntryType switch
        {
            "SHIFT" => Entry.ShiftType switch
            {
                "MORNING" => Color.FromRgb(146, 64, 14),
                "AFTERNOON" => Color.FromRgb(29, 78, 216),
                "NIGHT" => Color.FromRgb(55, 48, 163),
                _ => Color.FromRgb(71, 85, 105)
            },
            "LEAVE" => Color.FromRgb(153, 27, 27),
            "DAY_OFF" => Color.FromRgb(71, 85, 105),
            _ => Color.FromRgb(71, 85, 105)
        });

        public string Note => Entry.Note ?? string.Empty;
    }

    private sealed record QuickAddTarget(DateOnly Date, string ShiftCode);

    public ScheduleView()
        : this(
            App.Services.GetRequiredService<IWorkScheduleApiClient>(),
            App.Services.GetRequiredService<IDriverApiClient>())
    {
    }

    internal ScheduleView(IWorkScheduleApiClient client, IDriverApiClient drivers)
    {
        InitializeComponent();
        _client = client;
        _drivers = drivers;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(VietnamOffset).DateTime);
        _weekStart = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        Unloaded += (_, _) =>
        {
            _loaded = false;
            _operations.Invalidate();
        };
        Draw();
    }

    private async void ScheduleView_Loaded(object sender, RoutedEventArgs e)
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        await LoadWeekAsync();
    }

    private async void PreviousWeek_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        _weekStart = _weekStart.AddDays(-7);
        await LoadWeekAsync();
    }

    private async void NextWeek_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        _weekStart = _weekStart.AddDays(7);
        await LoadWeekAsync();
    }

    private async void Reload_Click(object sender, RoutedEventArgs e)
    {
        if (!_busy)
        {
            await LoadWeekAsync(clearOutcomeUnknown: true);
        }
    }

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        if (_outcomeUnknown || _week?.Schedule is not null)
        {
            return;
        }

        var weekStart = _weekStart;
        await RunOperationAsync(async current =>
        {
            await OpenEntryDialogAsync(
                current,
                requireShift: true,
                submitAsync: async input =>
                {
                    if (!current())
                    {
                        return false;
                    }

                    await WriteAsync(() => _client.CreateAsync(new CreateWorkScheduleRequest(weekStart, [input])), current);
                    return true;
                });
        });
    }

    private async void Add_Click(object sender, RoutedEventArgs e) =>
        await AddEntryAsync();

    private async Task AddEntryAsync(DateOnly? prefillDate = null, string? prefillShift = null)
    {
        if (_outcomeUnknown || !_loaded || !_loadSucceeded || _week?.Schedule is not { } schedule)
        {
            return;
        }

        if (prefillDate.HasValue && !string.IsNullOrWhiteSpace(prefillShift))
        {
            var shiftStart = ShiftStartUtc(prefillDate.Value, prefillShift);
            if (shiftStart <= DateTimeOffset.UtcNow)
            {
                return;
            }
        }

        await RunOperationAsync(async current =>
        {
            await OpenEntryDialogAsync(
                current,
                existing: null,
                requireShift: false,
                prefillDate: prefillDate,
                prefillShift: prefillShift,
                submitAsync: async input =>
                {
                    if (!current())
                    {
                        return false;
                    }

                    var reason = AskReasonIfPublished(schedule, "Lý do thêm mục vào lịch đã công bố");
                    if (!current() || (schedule.Status == "PUBLISHED" && reason is null))
                    {
                        return false;
                    }

                    await WriteAsync(
                        () => _client.AddEntryAsync(schedule.Id, new AddWorkScheduleEntryRequest(input, reason)),
                        current);
                    return true;
                });
        });
    }

    private async void Holiday_Click(object sender, RoutedEventArgs e)
    {
        if (_outcomeUnknown)
        {
            return;
        }

        var savedHoliday = false;
        await RunOperationAsync(async current =>
        {
            var drivers = await _drivers.GetDriversAsync();
            if (!current())
            {
                return;
            }

            CreateScheduleDayOffResponse? result = null;
            var dialog = new HolidayDayOffDialog(
                drivers,
                _weekStart,
                submitAsync: async request =>
                {
                    if (!current())
                    {
                        return false;
                    }

                    result = await _client.CreateDayOffAsync(request);
                    return true;
                })
            {
                Owner = Window.GetWindow(this)
            };
            if (dialog.ShowDialog() != true)
            {
                if (dialog.OutcomeUnknown && current())
                {
                    MarkOutcomeUnknown("Chưa rõ kết quả lưu ngày nghỉ lễ. Hãy bấm Làm mới để đối chiếu lịch trước khi thao tác tiếp.");
                }
                return;
            }

            if (!current() || result is null)
            {
                return;
            }

            savedHoliday = true;
            MessageBox.Show(
                Window.GetWindow(this),
                $"Đã thêm {result.CreatedEntries} mục nghỉ vào lịch của {result.WeekStarts.Count} tuần.",
                "Đã lưu ngày nghỉ lễ",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        });
        if (savedHoliday && _loaded)
        {
            await LoadWeekAsync();
        }
    }

    private async void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (EntryGrid.SelectedItem is EntryRow row)
        {
            await EditEntryAsync(row.Entry);
        }
    }

    private async Task EditEntryAsync(WorkScheduleEntryResponse entry)
    {
        if (_outcomeUnknown || !_loaded || !_loadSucceeded || _week?.Schedule is not { } schedule)
        {
            return;
        }

        await RunOperationAsync(async current =>
        {
            await OpenEntryDialogAsync(
                current,
                entry,
                submitAsync: async input =>
                {
                    if (!current())
                    {
                        return false;
                    }

                    var reason = AskReasonIfPublished(schedule, "Lý do sửa lịch đã công bố");
                    if (!current() || (schedule.Status == "PUBLISHED" && reason is null))
                    {
                        return false;
                    }

                    await WriteAsync(
                        () => _client.UpdateEntryAsync(
                            schedule.Id,
                            entry.Id,
                            new UpdateWorkScheduleEntryRequest(entry.RowVersion, input, reason)),
                        current);
                    return true;
                });
        });
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_week?.Schedule is not { } schedule || EntryGrid.SelectedItem is not EntryRow row)
        {
            return;
        }

        await RunOperationAsync(async current =>
        {
            if (MessageBox.Show(
                    Window.GetWindow(this),
                    $"Xóa {row.TypeLabel.ToLowerInvariant()} của {row.Entry.DriverName}?\n"
                    + "Nếu mục kéo dài nhiều ngày, toàn bộ khoảng thời gian của mục này sẽ bị xóa.",
                    "Xác nhận xóa",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning) != MessageBoxResult.Yes || !current())
            {
                return;
            }

            var reason = AskReasonIfPublished(schedule, "Lý do xóa mục khỏi lịch đã công bố");
            if (!current() || (schedule.Status == "PUBLISHED" && reason is null))
            {
                return;
            }

            await WriteAsync(
                () => _client.DeleteEntryAsync(
                    schedule.Id,
                    row.Entry.Id,
                    new DeleteWorkScheduleEntryRequest(row.Entry.RowVersion, reason)),
                current);
        });
    }

    private async void Publish_Click(object sender, RoutedEventArgs e)
    {
        if (_week?.Schedule is not { Status: "DRAFT" } schedule)
        {
            return;
        }

        await RunOperationAsync(async current =>
        {
            if (MessageBox.Show(
                    Window.GetWindow(this),
                    "Công bố lịch tuần này cho tài xế?\n"
                    + "Các thay đổi sau khi công bố cần nhập lý do và không được ảnh hưởng đến chuyến đã phân công.",
                    "Xác nhận công bố",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question) != MessageBoxResult.Yes || !current())
            {
                return;
            }

            await WriteAsync(() => _client.PublishAsync(schedule.Id, schedule.RowVersion), current);
        });
    }

    private void EntryGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    internal void SelectEntryInDetail(WorkScheduleEntryResponse entry)
    {
        if (EntryGrid is null)
        {
            return;
        }

        var visible = GetVisibleWeekEntries();
        if (!visible.Any(x => x.Id == entry.Id) && _appliedSearch.Length > 0)
        {
            _appliedSearch = string.Empty;
            SearchBox.Text = string.Empty;
            Draw();
            visible = GetVisibleWeekEntries();
        }

        var existingRow = EntryGrid.Items
            .OfType<EntryRow>()
            .FirstOrDefault(r => r.Entry.Id == entry.Id);

        if (existingRow is null)
        {
            _appliedDetailSearch = string.Empty;
            DetailSearchBox.Text = string.Empty;
            _updatingDriverFilter = true;
            try
            {
                if (DriverFilterBox.Items.Count > 0)
                {
                    DriverFilterBox.SelectedIndex = 0;
                }
            }
            finally
            {
                _updatingDriverFilter = false;
            }

            RefreshDetailEntries(visible);
            existingRow = EntryGrid.Items
                .OfType<EntryRow>()
                .FirstOrDefault(r => r.Entry.Id == entry.Id);
        }

        if (existingRow is not null)
        {
            EntryGrid.SelectedItem = existingRow;
            EntryGrid.ScrollIntoView(existingRow);
        }

        UpdateButtons();
    }

    private string? AskReasonIfPublished(WorkScheduleHeaderResponse schedule, string title)
    {
        if (schedule.Status != "PUBLISHED")
        {
            return null;
        }

        var dialog = new DriverActionReasonDialog(title) { Owner = Window.GetWindow(this) };
        return dialog.ShowDialog() == true ? dialog.Reason : null;
    }

    private async Task<WorkScheduleEntryInput?> OpenEntryDialogAsync(
        Func<bool> current,
        WorkScheduleEntryResponse? existing = null,
        bool requireShift = false,
        DateOnly? prefillDate = null,
        string? prefillShift = null,
        Func<WorkScheduleEntryInput, Task<bool>>? submitAsync = null)
    {
        if (_dialogOpen)
        {
            return null;
        }

        _dialogOpen = true;
        try
        {
            var drivers = await _drivers.GetDriversAsync();
            if (!current())
            {
                return null;
            }

            var dialog = new ScheduleEntryDialog(
                drivers,
                _weekStart,
                existing,
                requireShift,
                prefillDate,
                prefillShift,
                submitAsync)
            {
                Owner = Window.GetWindow(this)
            };
            if (dialog.ShowDialog() == true)
            {
                return dialog.Result;
            }

            if (dialog.OutcomeUnknown && current())
            {
                MarkOutcomeUnknown("Chưa rõ kết quả lưu mục lịch. Hãy bấm Làm mới để đối chiếu lịch trước khi thao tác tiếp.");
            }
            return null;
        }
        catch (Exception ex)
        {
            if (!current())
            {
                return null;
            }

            MessageBox.Show(
                Window.GetWindow(this),
                ex.Message,
                "Không tải được tài xế",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return null;
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private async Task WriteAsync(Func<Task<WorkScheduleWeekResponse>> action, Func<bool> current)
    {
        var result = await action();
        if (!current())
        {
            return;
        }

        _week = result;
        _loadSucceeded = true;
        _redrawAfterOperation = true;
    }

    private async Task RunOperationAsync(Func<Func<bool>, Task> action)
    {
        if (_outcomeUnknown || !_loaded || !_loadSucceeded || !_operations.TryBegin(out var version))
        {
            return;
        }

        var week = _weekStart;
        bool Current() => _loaded && _operations.IsCurrent(version) && _weekStart == week;
        _redrawAfterOperation = false;
        UpdateButtons();
        try
        {
            await action(Current);
        }
        catch (AuthenticationApiException ex)
        {
            if (!Current())
            {
                return;
            }

            if (ex.OutcomeUnknown)
            {
                MarkOutcomeUnknown(ex.Message + " Hãy bấm Làm mới để đối chiếu lịch trước khi thao tác tiếp.");
            }

            MessageBox.Show(
                Window.GetWindow(this),
                ex.Message,
                "Không thể cập nhật lịch",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            if (!ex.OutcomeUnknown && Current())
            {
                await LoadWeekAsync();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            if (!Current())
            {
                return;
            }

            MarkOutcomeUnknown("Chưa xác định được kết quả cập nhật lịch. Hãy bấm Làm mới để đối chiếu lịch trước khi thao tác tiếp.");
            MessageBox.Show(
                Window.GetWindow(this),
                ex.Message,
                "Không thể cập nhật lịch",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            var shouldRedraw = _redrawAfterOperation;
            _redrawAfterOperation = false;
            _operations.End();
            if (shouldRedraw && _loaded && _loadSucceeded && _weekStart == week)
            {
                // Draw again once _busy is false so quick-add buttons reappear immediately.
                Draw();
            }
            else
            {
                UpdateButtons();
            }
        }
    }

    private void MarkOutcomeUnknown(string message)
    {
        _outcomeUnknown = true;
        InfoText.Text = message;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        if (CreateButton is null)
        {
            return;
        }

        PreviousWeekButton.IsEnabled = NextWeekButton.IsEnabled = ReloadButton.IsEnabled = !_busy;
        var weekStartInstant = new DateTimeOffset(_weekStart.ToDateTime(TimeOnly.MinValue), VietnamOffset);
        var beforeWeek = DateTimeOffset.UtcNow < weekStartInstant;
        var hasSchedule = _week?.Schedule is not null;
        var canMutate = !_busy && !_outcomeUnknown && _loadSucceeded;
        CreateButton.IsEnabled = canMutate && !hasSchedule && beforeWeek;
        AddButton.IsEnabled = canMutate && hasSchedule;
        HolidayButton.IsEnabled = canMutate;
        PublishButton.IsEnabled = canMutate && _week?.Schedule?.Status == "DRAFT" && beforeWeek;
        var selected = EntryGrid.SelectedItem as EntryRow;
        var canEdit = canMutate && hasSchedule && selected?.Entry.StartAt > DateTimeOffset.UtcNow;
        EditButton.IsEnabled = canEdit;
        DeleteButton.IsEnabled = canEdit;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (SearchScheduleButton is null)
        {
            return;
        }

        SearchScheduleButton.IsEnabled = !string.IsNullOrWhiteSpace(SearchBox.Text);
        if (string.IsNullOrWhiteSpace(SearchBox.Text) && WeekGrid is not null)
        {
            _appliedSearch = "";
            Draw();
        }
    }

    private void SearchSchedule_Click(object sender, RoutedEventArgs e)
    {
        _appliedSearch = SearchBox.Text.Trim();
        Draw();
    }

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || string.IsNullOrWhiteSpace(SearchBox.Text))
        {
            return;
        }

        SearchSchedule_Click(sender, e);
        e.Handled = true;
    }

    private void DetailSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (SearchDetailButton is null)
        {
            return;
        }

        SearchDetailButton.IsEnabled = !string.IsNullOrWhiteSpace(DetailSearchBox.Text);
        if (string.IsNullOrWhiteSpace(DetailSearchBox.Text) && EntryGrid is not null)
        {
            _appliedDetailSearch = "";
            RefreshDetailEntries(GetVisibleWeekEntries());
        }
    }

    private void SearchDetail_Click(object sender, RoutedEventArgs e)
    {
        _appliedDetailSearch = DetailSearchBox.Text.Trim();
        RefreshDetailEntries(GetVisibleWeekEntries());
    }

    private void DetailSearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || string.IsNullOrWhiteSpace(DetailSearchBox.Text))
        {
            return;
        }

        SearchDetail_Click(sender, e);
        e.Handled = true;
    }

    private void DriverFilterBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatingDriverFilter && EntryGrid is not null)
        {
            RefreshDetailEntries(GetVisibleWeekEntries());
        }
    }

    private WorkScheduleEntryResponse[] GetVisibleWeekEntries()
    {
        var keyword = _appliedSearch;
        return (_week?.Entries ?? [])
            .Where(x => keyword.Length == 0
                || x.DriverName.Contains(keyword, StringComparison.CurrentCultureIgnoreCase)
                || x.DriverCode.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    private void PopulateDetailDrivers(IReadOnlyList<WorkScheduleEntryResponse> entries)
    {
        var selectedId = (DriverFilterBox.SelectedItem as DriverFilterOption)?.DriverId;
        _updatingDriverFilter = true;
        try
        {
            DriverFilterBox.Items.Clear();
            DriverFilterBox.Items.Add(new DriverFilterOption(null, "Tất cả tài xế"));
            foreach (var entry in entries.DistinctBy(x => x.DriverId).OrderBy(x => x.DriverName))
            {
                DriverFilterBox.Items.Add(new DriverFilterOption(
                    entry.DriverId,
                    $"{entry.DriverName} · {entry.DriverCode}"));
            }

            DriverFilterBox.SelectedItem = DriverFilterBox.Items.Cast<DriverFilterOption>()
                .FirstOrDefault(x => x.DriverId == selectedId) ?? DriverFilterBox.Items[0];
        }
        finally
        {
            _updatingDriverFilter = false;
        }
    }

    private void RefreshDetailEntries(IReadOnlyList<WorkScheduleEntryResponse> entries)
    {
        var keyword = _appliedDetailSearch;
        var driverId = (DriverFilterBox.SelectedItem as DriverFilterOption)?.DriverId;
        var filtered = entries.Where(x => (!driverId.HasValue || x.DriverId == driverId.Value)
            && (keyword.Length == 0
                || x.DriverName.Contains(keyword, StringComparison.CurrentCultureIgnoreCase)
                || x.DriverCode.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        EntryGrid.ItemsSource = filtered.Select(x => new EntryRow(x)).ToArray();
        DetailCountText.Text = $"Hiển thị {filtered.Length}/{entries.Count} mục";
        UpdateButtons();
    }

    private async Task LoadWeekAsync(bool clearOutcomeUnknown = false)
    {
        var version = _operations.Invalidate();
        var requestedWeek = _weekStart;
        _week = null;
        _loadSucceeded = false;
        Draw();
        InfoText.Text = "Đang tải lịch từ hệ thống...";
        try
        {
            var result = await _client.GetWeekAsync(requestedWeek);
            if (!_loaded || !_operations.IsCurrent(version) || requestedWeek != _weekStart)
            {
                return;
            }

            _week = result;
            _loadSucceeded = true;
            if (clearOutcomeUnknown)
            {
                _outcomeUnknown = false;
            }
            Draw();
            if (_outcomeUnknown)
            {
                InfoText.Text = "Chưa rõ kết quả thao tác trước đó. Hãy bấm Làm mới để đối chiếu lịch trước khi thao tác tiếp.";
            }
        }
        catch (Exception ex)
        {
            if (!_loaded || !_operations.IsCurrent(version) || requestedWeek != _weekStart)
            {
                return;
            }

            Draw();
            InfoText.Text = ex.Message;
        }
    }

    private void Draw()
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var todayVn = DateOnly.FromDateTime(nowUtc.ToOffset(VietnamOffset).DateTime);
        WeekText.Text = $"{_weekStart:dd/MM/yyyy} – {_weekStart.AddDays(6):dd/MM/yyyy}";

        var status = _week?.Schedule?.Status;
        (StatusText.Text, var badgeBg, var badgeBorder, var badgeFg) = status switch
        {
            "DRAFT" => ("Bản nháp", Color.FromRgb(254, 243, 199), Color.FromRgb(252, 211, 77), Color.FromRgb(146, 64, 14)),
            "PUBLISHED" => ("Đã công bố", Color.FromRgb(220, 252, 231), Color.FromRgb(134, 239, 172), Color.FromRgb(22, 101, 52)),
            _ => ("Chưa có lịch", Color.FromRgb(241, 245, 249), Color.FromRgb(203, 213, 225), Color.FromRgb(71, 85, 105))
        };
        StatusBadge.Background = new SolidColorBrush(badgeBg);
        StatusBadge.BorderBrush = new SolidColorBrush(badgeBorder);
        StatusText.Foreground = new SolidColorBrush(badgeFg);

        var entries = GetVisibleWeekEntries();
        InfoText.Text = _week?.Schedule is null
            ? "Tuần này chưa có lịch trong hệ thống."
            : entries.Length == 0 && _appliedSearch.Length > 0
                ? "Không tìm thấy tài xế phù hợp trong lịch tuần đang xem."
                : $"{entries.Count(x => x.EntryType == "SHIFT")} lượt phân ca · {entries.Count(x => x.EntryType == "LEAVE")} lượt nghỉ phép · {entries.Count(x => x.EntryType == "DAY_OFF")} ngày nghỉ";

        PopulateDetailDrivers(entries);
        RefreshDetailEntries(entries);

        WeekGrid.Children.Clear();
        WeekGrid.RowDefinitions.Clear();
        WeekGrid.ColumnDefinitions.Clear();
        WeekGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(168) });
        for (var i = 0; i < 7; i++)
        {
            WeekGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        for (var i = 0; i < 5; i++)
        {
            WeekGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        AddCornerHeader();
        for (var day = 0; day < 7; day++)
        {
            var date = _weekStart.AddDays(day);
            AddDayHeader(day, date, isToday: date == todayVn, isSunday: day == 6);
        }

        var canQuickAddBase = _loaded && _loadSucceeded && !_busy && !_outcomeUnknown && _week?.Schedule is not null;

        for (var shiftIndex = 0; shiftIndex < Shifts.Length; shiftIndex++)
        {
            var shift = Shifts[shiftIndex];
            var weeklyShiftCount = entries.Count(x => x.EntryType == "SHIFT" && x.ShiftType == shift.Code);
            AddShiftHeader(shiftIndex + 1, shift.Label, shift.Time, shift.Accent, weeklyShiftCount, shift.Note);

            for (var day = 0; day < 7; day++)
            {
                var date = _weekStart.AddDays(day);
                var isClosed = day == 6 || (day == 5 && shiftIndex == 2);
                var isToday = date == todayVn;
                var cellEntries = entries
                    .Where(x => x.EntryType == "SHIFT"
                        && x.ShiftType == shift.Code
                        && DateOnly.FromDateTime(x.StartAt.ToOffset(VietnamOffset).DateTime) == date)
                    .ToArray();
                var allowQuickAdd = canQuickAddBase && !isClosed && ShiftStartUtc(date, shift.Code) > nowUtc;
                AddShiftCell(
                    shiftIndex + 1,
                    day + 1,
                    date,
                    shift.Code,
                    shift.Accent,
                    shift.SoftBg,
                    shift.SoftBorder,
                    cellEntries,
                    isClosed,
                    isToday,
                    allowQuickAdd);
            }
        }

        var leaveCount = entries.Count(x => x.EntryType is "LEAVE" or "DAY_OFF");
        AddShiftHeader(4, "Nghỉ", "Phép / Lễ", Color.FromRgb(100, 116, 139), leaveCount, null);
        for (var day = 0; day < 7; day++)
        {
            var date = _weekStart.AddDays(day);
            var dayStart = date.ToDateTime(TimeOnly.MinValue);
            var nextDayStart = date.AddDays(1).ToDateTime(TimeOnly.MinValue);
            var cellEntries = entries
                .Where(x => x.EntryType is "LEAVE" or "DAY_OFF"
                    && x.StartAt.ToOffset(VietnamOffset).DateTime < nextDayStart
                    && x.EndAt.ToOffset(VietnamOffset).DateTime > dayStart)
                .ToArray();
            AddLeaveCell(4, day + 1, cellEntries, isToday: date == todayVn, isSunday: day == 6);
        }
    }

    private void AddCornerHeader()
    {
        var border = new Border
        {
            BorderBrush = (Brush)FindResource("WorkspaceBorderBrush"),
            BorderThickness = new Thickness(0, 0, 1, 1),
            Background = (Brush)FindResource("WorkspaceGridHeaderBrush"),
            Padding = new Thickness(12, 10, 12, 10),
            MinHeight = 58
        };
        border.Child = new TextBlock
        {
            Text = "Ca / Ngày",
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(23, 32, 51)),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetRow(border, 0);
        Grid.SetColumn(border, 0);
        WeekGrid.Children.Add(border);
    }

    private void AddDayHeader(int dayIndex, DateOnly date, bool isToday, bool isSunday)
    {
        var border = new Border
        {
            BorderBrush = (Brush)FindResource("WorkspaceBorderBrush"),
            BorderThickness = new Thickness(0, isToday ? 3 : 0, 1, 1),
            Background = isToday
                ? new SolidColorBrush(Color.FromRgb(239, 246, 255))
                : isSunday
                    ? new SolidColorBrush(Color.FromRgb(241, 245, 249))
                    : (Brush)FindResource("WorkspaceGridHeaderBrush"),
            Padding = new Thickness(10, 8, 10, 8),
            MinHeight = 58
        };
        if (isToday)
        {
            border.BorderBrush = new SolidColorBrush(Color.FromRgb(37, 99, 235));
        }

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var topRow = new StackPanel { Orientation = Orientation.Horizontal };
        topRow.Children.Add(new TextBlock
        {
            Text = DayNames[dayIndex],
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(isToday
                ? Color.FromRgb(29, 78, 216)
                : isSunday
                    ? Color.FromRgb(100, 116, 139)
                    : Color.FromRgb(23, 32, 51))
        });
        if (isToday)
        {
            topRow.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(6, 0, 0, 0),
                Child = new TextBlock
                {
                    Text = "Hôm nay",
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brushes.White
                }
            });
        }

        stack.Children.Add(topRow);
        stack.Children.Add(new TextBlock
        {
            Text = date.ToString("dd/MM"),
            FontSize = 12,
            Foreground = new SolidColorBrush(isToday
                ? Color.FromRgb(37, 99, 235)
                : Color.FromRgb(100, 116, 139)),
            Margin = new Thickness(0, 2, 0, 0)
        });

        border.Child = stack;
        Grid.SetRow(border, 0);
        Grid.SetColumn(border, dayIndex + 1);
        WeekGrid.Children.Add(border);
    }

    private void AddShiftHeader(
        int row,
        string label,
        string time,
        Color accent,
        int weeklyCount,
        string? note)
    {
        var outer = new Border
        {
            BorderBrush = (Brush)FindResource("WorkspaceBorderBrush"),
            BorderThickness = new Thickness(0, 0, 1, 1),
            Background = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
            MinHeight = 106
        };

        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var accentBar = new Border
        {
            Background = new SolidColorBrush(accent)
        };
        Grid.SetColumn(accentBar, 0);
        layout.Children.Add(accentBar);

        var inner = new Border
        {
            Padding = new Thickness(10, 10, 10, 10)
        };
        Grid.SetColumn(inner, 1);
        layout.Children.Add(inner);

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(new TextBlock
        {
            Text = label,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(23, 32, 51)),
            VerticalAlignment = VerticalAlignment.Center
        });
        titleRow.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = weeklyCount.ToString(),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(51, 65, 85))
            }
        });
        stack.Children.Add(titleRow);
        stack.Children.Add(new TextBlock
        {
            Text = time,
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105)),
            Margin = new Thickness(0, 2, 0, 0)
        });
        if (!string.IsNullOrWhiteSpace(note))
        {
            stack.Children.Add(new TextBlock
            {
                Text = note,
                FontSize = 10.5,
                Foreground = new SolidColorBrush(Color.FromRgb(67, 56, 202)),
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0)
            });
        }

        inner.Child = stack;
        outer.Child = layout;
        Grid.SetRow(outer, row);
        Grid.SetColumn(outer, 0);
        WeekGrid.Children.Add(outer);
    }

    private void AddShiftCell(
        int row,
        int column,
        DateOnly date,
        string shiftCode,
        Color accent,
        Color softBg,
        Color softBorder,
        WorkScheduleEntryResponse[] cellEntries,
        bool closed,
        bool isToday,
        bool allowQuickAdd)
    {
        var border = new Border
        {
            BorderBrush = (Brush)FindResource("WorkspaceBorderBrush"),
            BorderThickness = new Thickness(0, 0, 1, 1),
            Background = new SolidColorBrush(closed
                ? Color.FromRgb(248, 250, 252)
                : isToday
                    ? Color.FromRgb(248, 251, 255)
                    : Colors.White),
            Padding = new Thickness(6),
            MinHeight = 106
        };

        var panel = new StackPanel();
        if (closed && cellEntries.Length > 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "Cần kiểm tra dữ liệu",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(185, 28, 28)),
                Margin = new Thickness(2, 0, 2, 4)
            });
        }

        foreach (var entry in cellEntries)
        {
            panel.Children.Add(CreateDriverChip(entry, accent, softBg, softBorder));
        }

        if (cellEntries.Length == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = closed ? "Không xếp ca" : "Chưa phân ca",
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                Margin = new Thickness(4, 4, 4, 4)
            });
        }

        if (allowQuickAdd)
        {
            var quickAdd = new Button
            {
                Content = "+ Thêm",
                Tag = new QuickAddTarget(date, shiftCode),
                Cursor = Cursors.Hand,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(2, 4, 2, 0),
                Padding = new Thickness(8, 3, 8, 3),
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
                Background = new SolidColorBrush(Color.FromRgb(239, 246, 255)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(191, 219, 254)),
                BorderThickness = new Thickness(1),
                ToolTip = $"Thêm nhanh vào {date:dd/MM}"
            };
            quickAdd.Click += QuickAdd_Click;
            panel.Children.Add(quickAdd);
        }

        border.Child = panel;
        Grid.SetRow(border, row);
        Grid.SetColumn(border, column);
        WeekGrid.Children.Add(border);
    }

    private void AddLeaveCell(
        int row,
        int column,
        WorkScheduleEntryResponse[] cellEntries,
        bool isToday,
        bool isSunday)
    {
        var border = new Border
        {
            BorderBrush = (Brush)FindResource("WorkspaceBorderBrush"),
            BorderThickness = new Thickness(0, 0, 1, 1),
            Background = new SolidColorBrush(isSunday
                ? Color.FromRgb(248, 250, 252)
                : isToday
                    ? Color.FromRgb(248, 251, 255)
                    : Colors.White),
            Padding = new Thickness(6),
            MinHeight = 72
        };

        if (cellEntries.Length == 0)
        {
            border.Child = new TextBlock
            {
                Text = "—",
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                Margin = new Thickness(4)
            };
        }
        else
        {
            var panel = new StackPanel();
            foreach (var entry in cellEntries)
            {
                var isLeave = entry.EntryType == "LEAVE";
                panel.Children.Add(CreateDriverChip(
                    entry,
                    isLeave ? Color.FromRgb(220, 38, 38) : Color.FromRgb(100, 116, 139),
                    isLeave ? Color.FromRgb(254, 242, 242) : Color.FromRgb(241, 245, 249),
                    isLeave ? Color.FromRgb(254, 202, 202) : Color.FromRgb(203, 213, 225),
                    leaveSuffix: isLeave
                        ? "Nghỉ phép"
                        : string.IsNullOrWhiteSpace(entry.Note) ? "Ngày nghỉ" : entry.Note));
            }

            border.Child = panel;
        }

        Grid.SetRow(border, row);
        Grid.SetColumn(border, column);
        WeekGrid.Children.Add(border);
    }

    private Button CreateDriverChip(
        WorkScheduleEntryResponse entry,
        Color accent,
        Color bg,
        Color borderColor,
        string? leaveSuffix = null)
    {
        var isHeavy = WorkScheduleShiftRules.IsNightShiftOnlyVehicle(
            entry.VehicleTypeCode,
            entry.VehicleTypeMaxWeightKg);

        var card = new Border
        {
            Background = new SolidColorBrush(bg),
            BorderBrush = new SolidColorBrush(borderColor),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            ClipToBounds = true
        };

        var cardGrid = new Grid();
        cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
        cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var accentStrip = new Border
        {
            Background = new SolidColorBrush(accent)
        };
        Grid.SetColumn(accentStrip, 0);
        cardGrid.Children.Add(accentStrip);

        var stack = new StackPanel
        {
            Margin = new Thickness(7, 5, 7, 5)
        };
        Grid.SetColumn(stack, 1);
        cardGrid.Children.Add(stack);
        stack.Children.Add(new TextBlock
        {
            Text = entry.DriverName,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(23, 32, 51)),
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var metaRow = new WrapPanel { Margin = new Thickness(0, 1, 0, 0) };
        metaRow.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(leaveSuffix)
                ? entry.DriverCode
                : $"{entry.DriverCode} · {leaveSuffix}",
            FontSize = 10.5,
            Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105)),
            Margin = new Thickness(0, 0, 4, 0)
        });

        if (!string.IsNullOrWhiteSpace(entry.VehicleTypeName) || !string.IsNullOrWhiteSpace(entry.VehicleTypeCode))
        {
            var vehicleText = !string.IsNullOrWhiteSpace(entry.VehicleTypeName)
                ? entry.VehicleTypeName
                : entry.VehicleTypeCode!;
            metaRow.Children.Add(new Border
            {
                Background = new SolidColorBrush(isHeavy
                    ? Color.FromRgb(254, 243, 199)
                    : Color.FromRgb(255, 255, 255)),
                BorderBrush = new SolidColorBrush(isHeavy
                    ? Color.FromRgb(245, 158, 11)
                    : Color.FromRgb(203, 213, 225)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4, 0, 4, 0),
                Child = new TextBlock
                {
                    Text = isHeavy ? $"{vehicleText} · Ca tối" : vehicleText,
                    FontSize = 9.5,
                    FontWeight = isHeavy ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = new SolidColorBrush(isHeavy
                        ? Color.FromRgb(146, 64, 14)
                        : Color.FromRgb(71, 85, 105))
                }
            });
        }

        stack.Children.Add(metaRow);
        card.Child = cardGrid;

        var chip = new Button
        {
            Content = card,
            Tag = entry,
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 0, 4),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ToolTip = $"{entry.DriverName} ({entry.DriverCode}) · Nhấn để chọn, nhấn đúp để sửa"
        };
        chip.Click += Chip_Click;
        chip.PreviewMouseLeftButtonDown += Chip_PreviewMouseLeftButtonDown;
        return chip;
    }

    private void Chip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: WorkScheduleEntryResponse entry })
        {
            SelectEntryInDetail(entry);
        }
    }

    private async void Chip_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not Button { Tag: WorkScheduleEntryResponse entry })
        {
            return;
        }

        e.Handled = true;
        await HandleChipDoubleClickAsync(entry);
    }

    internal async Task HandleChipDoubleClickAsync(WorkScheduleEntryResponse entry)
    {
        if (_busy || !_loadSucceeded || _week?.Schedule is null || entry.StartAt <= DateTimeOffset.UtcNow)
        {
            return;
        }

        SelectEntryInDetail(entry);
        await EditEntryAsync(entry);
    }

    private async void QuickAdd_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: QuickAddTarget target })
        {
            await AddEntryAsync(target.Date, target.ShiftCode);
        }
    }

    private static DateTimeOffset ShiftStartUtc(DateOnly date, string shiftCode)
    {
        var hour = shiftCode.ToUpperInvariant() switch
        {
            "MORNING" => 6,
            "AFTERNOON" => 14,
            _ => 22
        };
        return new DateTimeOffset(date.ToDateTime(new TimeOnly(hour, 0)), VietnamOffset).ToUniversalTime();
    }
}
