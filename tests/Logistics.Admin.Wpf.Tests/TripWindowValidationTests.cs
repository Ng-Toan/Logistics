using System.Reflection;
using System.Net.Http;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Trips;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Tests;

public sealed class TripWindowValidationTests
{
    [Fact]
    public void Review_ChangingRequestMustClearContactConfirmation()
        => OnStaAsync(async () =>
        {
            var api = new StubClient { Eligible = [new(1,"REQ-1","Khách 1",null,null,1,1), new(2,"REQ-2","Khách 2",null,null,1,1)] };
            var window = Editor(api, null);
            await (Task)typeof(TripEditorWindow).GetMethod("LoadEligibleAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window,null)!;
            var picker = Field<ComboBox>(window,"RequestPicker");
            picker.SelectedIndex=0;
            api.ResolvePreview(1);
            await Task.Delay(20);
            Field<CheckBox>(window,"CustomerContactConfirmed").IsChecked=true;
            Field<TextBox>(window,"ContactNote").Text="Đã liên hệ riêng khách 1";
            picker.SelectedIndex=1;
            api.ResolvePreview(2);
            await Task.Delay(20);
            try
            {
                Assert.False(Field<CheckBox>(window,"CustomerContactConfirmed").IsChecked);
                Assert.Empty(Field<TextBox>(window,"ContactNote").Text);
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData("2026-12-15T16:30:00Z")]
    [InlineData("2026-12-15T17:30:00Z")]
    public void Review_EditMustLoadCurrentTimesAndVersionTogether(string utc)
        => OnStaAsync(async () =>
        {
            var old = Summary("WaitingAssignment") with { PlannedStartAt=DateTimeOffset.Parse(utc), PlannedEndAt=DateTimeOffset.Parse(utc).AddHours(2) };
            var fresh = old with { RowVersion=2, PlannedStartAt=old.PlannedStartAt.AddDays(1), PlannedEndAt=old.PlannedEndAt.AddDays(1) };
            var window=Editor(new StubClient { Rows=[fresh] }, old);
            await (Task)typeof(TripEditorWindow).GetMethod("LoadEditingDetailAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window,null)!;
            try
            {
                Assert.Equal(fresh.PlannedStartAt.ToOffset(TimeSpan.FromHours(7)).Date, Field<DatePicker>(window,"StartDate").SelectedDate);
                Assert.Equal(fresh.RowVersion, Field<TripSummaryResponse>(window,"_editing").RowVersion);
            }
            finally { window.Close(); }
        });

    [Fact]
    public void EditorAndDetailWindowsInitializeWithoutCrashing()
        => OnSta(() =>
        {
            var api = new StubClient();
            var summary = Summary("WaitingAssignment");
            var create = Editor(api, null);
            var edit = Editor(api, summary);
            var detail = (TripDetailWindow)Activator.CreateInstance(typeof(TripDetailWindow),
                BindingFlags.Instance | BindingFlags.NonPublic, null,
                [new TripDetailResponse(summary, null, null, [], [], true)], null)!;
            Assert.Equal("Tạo chuyến", create.Title);
            Assert.Equal("Điều chỉnh giờ chuyến", edit.Title);
            Assert.Equal("TRP-TEST", ((TripDetailWindow.DetailViewModel)detail.DataContext).TripCode);
            create.Close(); edit.Close(); detail.Close();
        });

    [Fact]
    public void EmptyCreateFormUsesVietnameseMessageAndDateWatermarks()
        => OnSta(() =>
        {
            var window = Editor(new StubClient(), null);
            window.Show();
            Assert.Equal("Hiện chưa có yêu cầu đủ điều kiện để tạo chuyến.",
                Field<System.Windows.Controls.TextBlock>(window, "PreviewText").Text);
            foreach (var name in new[] { "StartDate", "EndDate" })
            {
                var picker = Field<DatePicker>(window, name);
                picker.ApplyTemplate();
                var textBox = Assert.IsType<System.Windows.Controls.Primitives.DatePickerTextBox>(
                    picker.Template.FindName("PART_TextBox", picker));
                textBox.ApplyTemplate();
                var watermark = Assert.IsType<ContentControl>(textBox.Template.FindName("PART_Watermark", textBox));
                Assert.Equal("Chọn ngày", watermark.Content);
            }
            window.Close();
        });

    [Fact]
    public void TimeInputsRejectMissingInvalidAndReversedValues()
        => OnSta(() =>
        {
            var window = Editor(new StubClient(), null);
            var date = Field<DatePicker>(window, "StartDate");
            var hour = Field<ComboBox>(window, "StartHour");
            var minute = Field<ComboBox>(window, "StartMinute");
            Assert.Equal(24, hour.Items.Count);
            Assert.Equal(60, minute.Items.Count);
            Assert.False(ReadTime(date, hour, minute, out _));
            date.SelectedDate = DateTime.Today.AddDays(2);
            foreach (var (h, m) in new[] { ("24", "00"), ("-1", "00"), ("12", "60"), ("abc", "30"), ("12", "") })
            {
                hour.Text = h; minute.Text = m;
                Assert.False(ReadTime(date, hour, minute, out _));
            }
            hour.Text = "23"; minute.Text = "59";
            Assert.True(ReadTime(date, hour, minute, out var valid));
            Assert.Equal(23, valid.Hour);
            Assert.Equal(59, valid.Minute);
            window.Close();
        });

    [Theory]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    [InlineData(DateTimeKind.Utc)]
    public void TimeInputsPreserveWallTimeAndVietnamOffsetRegardlessOfDateKind(DateTimeKind kind)
        => OnSta(() =>
        {
            var window = Editor(new StubClient(), null);
            try
            {
                var date = Field<DatePicker>(window, "StartDate");
                var hour = Field<ComboBox>(window, "StartHour");
                var minute = Field<ComboBox>(window, "StartMinute");
                date.SelectedDate = new DateTime(2026, 12, 2, 0, 0, 0, kind);
                Assert.Equal(kind, date.SelectedDate!.Value.Kind);

                foreach (var (h, m, utc) in new[]
                {
                    ("00", "15", new DateTime(2026, 12, 1, 17, 15, 0, DateTimeKind.Utc)),
                    ("23", "59", new DateTime(2026, 12, 2, 16, 59, 0, DateTimeKind.Utc))
                })
                {
                    hour.Text = h; minute.Text = m;
                    Assert.True(ReadTime(date, hour, minute, out var value));
                    Assert.Equal(new DateTime(2026, 12, 2, int.Parse(h), int.Parse(m), 0,
                        DateTimeKind.Unspecified), value.DateTime);
                    Assert.Equal(TimeSpan.FromHours(7), value.Offset);
                    Assert.Equal(utc, value.UtcDateTime);
                }

                foreach (var (h, m) in new[]
                {
                    ("24", "00"), ("-1", "00"), ("", "00"), ("abc", "30"),
                    ("12", "60"), ("12", "-1"), ("12", ""), ("12", "abc")
                })
                {
                    hour.Text = h; minute.Text = m;
                    Assert.False(ReadTime(date, hour, minute, out _));
                }
            }
            finally { window.Close(); }
        });

    [Fact]
    public void EarlierPreviewCannotReplaceNewlySelectedRequest()
        => OnStaAsync(async () =>
        {
            var api = new StubClient { Eligible = [
                new(1, "REQ-1", "Khách 1", null, null, 1, 1),
                new(2, "REQ-2", "Khách 2", null, null, 1, 1)] };
            var window = Editor(api, null);
            await (Task)typeof(TripEditorWindow).GetMethod("LoadEligibleAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, null)!;
            var picker = Field<ComboBox>(window, "RequestPicker");
            picker.SelectedIndex = 0;
            picker.SelectedIndex = 1;
            api.ResolvePreview(2);
            await Task.Delay(20);
            api.ResolvePreview(1);
            await Task.Delay(20);
            Assert.Equal(2, Field<TripCreatePreviewResponse>(window, "_preview").RequestId);
            Assert.Contains("REQ-2", Field<System.Windows.Controls.TextBlock>(window, "PreviewText").Text);
            window.Close();
        });

    [Fact]
    public void ListSearchAndStatusFilterRefreshWithoutCrashing()
        => OnSta(() =>
        {
            var api = new StubClient { Rows = [Summary("WaitingAssignment"),
                Summary("InProgress") with { Id = 3, TripCode = "TRP-OTHER", CustomerName = "Khách khác" }] };
            var view = (TripView)Activator.CreateInstance(typeof(TripView),
                BindingFlags.Instance | BindingFlags.NonPublic, null, [api], null)!;
            view.Model.ReloadAsync().GetAwaiter().GetResult();
            Assert.Equal(2,view.Model.Trips.Count);
            view.Model.Search="OTHER";
            Assert.Single(view.Model.View.Cast<object>());
            view.Model.Search=""; view.Model.Status="WaitingAssignment";
            Assert.Equal("TRP-TEST",((TripListRow)view.Model.View.Cast<object>().Single()).TripCode);
        });

    [Fact]
    public void CreateEditDetailAndRefreshHandlersOpenAndCloseWithoutCrashing()
        => OnSta(() =>
        {
            var api = new StubClient { Rows = [Summary("WaitingAssignment")] };
            var view = (TripView)Activator.CreateInstance(typeof(TripView),
                BindingFlags.Instance | BindingFlags.NonPublic, null, [api], null)!;
            var active = true;
            RoutedEventHandler closeDialog = (sender, _) =>
            {
                if (active && sender is Window window)
                    window.Dispatcher.BeginInvoke(() => window.Close(), DispatcherPriority.Background);
            };
            EventManager.RegisterClassHandler(typeof(TripEditorWindow), FrameworkElement.LoadedEvent, closeDialog);
            EventManager.RegisterClassHandler(typeof(TripDetailWindow), FrameworkElement.LoadedEvent, closeDialog);
            try
            {
                view.Model.ReloadAsync().GetAwaiter().GetResult();
                Assert.Single(view.Model.Trips);
                InvokeHandler(view, "Create_Click", new Button());
                var row = view.Model.Trips.Single();
                view.Model.Selected=row; InvokeHandler(view, "Edit_Click", new Button { Tag = row });
                view.Model.Selected=view.Model.Trips.Single(); InvokeHandler(view, "Detail_Click", new Button { Tag = row });
                Assert.Single(view.Model.Trips);
            }
            finally { active = false; }
        });

    [Theory]
    [InlineData("WaitingAssignment", true, "Chờ phân công")]
    [InlineData("Assigned", false, "Đã phân công")]
    [InlineData("InProgress", false, "Đang thực hiện")]
    [InlineData("Completed", false, "Đã hoàn thành")]
    public void RowActionsRespectStatus(string status, bool canEdit, string label)
    {
        using var model=new TripListViewModel(new StubClient(),true); model.Selected=new(Summary(status));
        Assert.Equal(canEdit, model.CanEdit);
        Assert.Equal(label, model.Selected.Status);
    }

    [Fact]
    public void EditCannotSaveWhileDetailIsLoadingOrAfterFailure()
        => OnStaAsync(async () =>
        {
            var pending = new TaskCompletionSource<TripDetailResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            var api = new StubClient { PendingDetail = pending };
            var window = Editor(api, Summary("WaitingAssignment"));
            Assert.False(Field<Button>(window,"SaveButton").IsEnabled);
            var loading = (Task)typeof(TripEditorWindow).GetMethod("LoadEditingDetailAsync", BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(window,null)!;
            InvokeSave(window);
            Assert.Null(api.Updated);
            pending.SetException(new HttpRequestException("Không tải được chi tiết."));
            await loading;
            Assert.False(Field<Button>(window,"SaveButton").IsEnabled);
            InvokeSave(window);
            Assert.Null(api.Updated);
            Assert.Contains("Không hoàn tất",Field<TextBlock>(window,"ErrorText").Text);
            window.Close();
        });

    [Theory]
    [InlineData("Assigned",false)]
    [InlineData("WaitingAssignment",false)]
    public void EditRejectsIneligibleDetail(string status,bool canEdit)
        => OnStaAsync(async () =>
        {
            var pending = new TaskCompletionSource<TripDetailResponse>();
            var api = new StubClient { PendingDetail=pending };
            var summary=Summary(status);
            pending.SetResult(new(summary,null,null,[],[],canEdit));
            var window=Editor(api,Summary("WaitingAssignment"));
            await (Task)typeof(TripEditorWindow).GetMethod("LoadEditingDetailAsync",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(window,null)!;
            Assert.False(Field<Button>(window,"SaveButton").IsEnabled);
            InvokeSave(window);
            Assert.Null(api.Updated);
            window.Close();
        });

    [Fact]
    public void EditSendsFreshVersionAndConflictPreservesInputWithoutAutomaticRetry()
        => OnStaAsync(async () =>
        {
            var old=Summary("WaitingAssignment");
            var fresh=old with {RowVersion=7,PlannedStartAt=old.PlannedStartAt.AddDays(1),PlannedEndAt=old.PlannedEndAt.AddDays(1)};
            var api=new StubClient {Rows=[fresh]};
            var window=Editor(api,old);
            await (Task)typeof(TripEditorWindow).GetMethod("LoadEditingDetailAsync",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(window,null)!;
            var day=Field<DatePicker>(window,"StartDate").SelectedDate;
            InvokeSave(window);
            Assert.Equal(7,api.Updated!.RowVersion);
            Assert.Equal(day,Field<DatePicker>(window,"StartDate").SelectedDate);
            Assert.False(Field<Button>(window,"SaveButton").IsEnabled);
            Assert.Contains("Tải lại chi tiết",Field<TextBlock>(window,"ErrorText").Text);
            Assert.Equal(7,Field<TripSummaryResponse>(window,"_editing").RowVersion);
            window.Close();
        });

    private static void InvokeSave(TripEditorWindow window)
        => typeof(TripEditorWindow).GetMethod("Save_Click",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(window,[new Button(),new RoutedEventArgs()]);

    [Fact]
    public void EditReloadAfterUnknownOutcomeReopensSaveWithFreshVersion()
        => OnStaAsync(async () =>
        {
            var fresh = Summary("WaitingAssignment") with { RowVersion = 12 };
            var api = new StubClient { Rows = [fresh], UpdateError = new AuthenticationApiException("Timeout", isTimeout: true) };
            var window = Editor(api, fresh);
            async Task Reload() => await (Task)typeof(TripEditorWindow).GetMethod("LoadEditingDetailAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null)!;
            await Reload();
            InvokeSave(window);
            Assert.True(Field<bool>(window, "_outcomeUnknown"));
            Assert.False(Field<Button>(window, "SaveButton").IsEnabled);
            Assert.True(Field<Button>(window, "ReloadDetailButton").IsEnabled);
            api.Rows = [fresh with { RowVersion = 13 }];
            await Reload();
            Assert.False(Field<bool>(window, "_outcomeUnknown"));
            Assert.True(Field<Button>(window, "SaveButton").IsEnabled);
            Assert.Equal(13, Field<TripSummaryResponse>(window, "_editing").RowVersion);
            window.Close();
        });

    private static TripSummaryResponse Summary(string status)
        => new(1, "TRP-TEST", 2, "REQ-TEST", "Khách test", status,
            DateTimeOffset.Parse("2030-01-09T00:30:00Z"), DateTimeOffset.Parse("2030-01-09T02:30:00Z"), 1, 1, 1);

    private static TripEditorWindow Editor(ITripApiClient api, TripSummaryResponse? editing)
        => (TripEditorWindow)Activator.CreateInstance(typeof(TripEditorWindow),
            BindingFlags.Instance | BindingFlags.NonPublic, null, [api, editing], null)!;

    private static T Field<T>(object target, string name)
        => (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(target)!;

    private static bool ReadTime(DatePicker date, ComboBox hour, ComboBox minute, out DateTimeOffset value)
    {
        var args = new object?[] { date, hour, minute, null };
        var result = (bool)typeof(TripEditorWindow).GetMethod("TryReadTime", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, args)!;
        value = (DateTimeOffset)args[3]!;
        return result;
    }

    private static void InvokeHandler(TripView view, string name, Button sender)
        => typeof(TripView).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(view, [sender, new RoutedEventArgs()]);

    private static void OnSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() => { try { action(); } catch (Exception e) { error = e; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)));
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }

    private static void OnStaAsync(Func<Task> action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                try { await action(); }
                catch (Exception e) { error = e; }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)));
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }

    private sealed class StubClient : ITripApiClient
    {
        public TaskCompletionSource<TripDetailResponse>? PendingDetail { get; init; }
        public Exception? DetailError { get; init; }
        public UpdateTripTimeRequest? Updated { get; private set; }
        public Exception UpdateError { get; init; } = new AuthenticationApiException("Chuyến đã thay đổi.", System.Net.HttpStatusCode.Conflict);
        public IReadOnlyList<TripSummaryResponse> Rows { get; set; } = [];
        public IReadOnlyList<EligibleTripRequestResponse> Eligible { get; init; } = [];
        private readonly Dictionary<long, TaskCompletionSource<TripCreatePreviewResponse>> _previews = new()
        {
            [1] = new(TaskCreationOptions.RunContinuationsAsynchronously),
            [2] = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        public Task<IReadOnlyList<EligibleTripRequestResponse>> EligibleRequestsAsync(CancellationToken token = default)
            => Task.FromResult(Eligible);
        public Task<TripCreatePreviewResponse> PreviewAsync(long requestId, CancellationToken token = default)
            => _previews[requestId].Task;
        public void ResolvePreview(long id) => _previews[id].SetResult(new(
            id, $"REQ-{id}", $"Khách {id}", null, null, 1, 1, [], []));
        public Task<IReadOnlyList<TripSummaryResponse>> ListAsync(CancellationToken token = default)
            => Task.FromResult(Rows);
        public Task<TripDetailResponse> GetAsync(long id, CancellationToken token = default)
            => DetailError is not null ? Task.FromException<TripDetailResponse>(DetailError)
                : PendingDetail?.Task ?? Task.FromResult(new TripDetailResponse(Rows.FirstOrDefault(r => r.Id == id)
                ?? TripWindowValidationTests.Summary("WaitingAssignment"),
                null, null, [], [], true));
        public Task<TripDetailResponse> CreateAsync(CreateTripRequest input, CancellationToken token = default) => throw new NotSupportedException();
        public Task<TripDetailResponse> UpdateTimeAsync(long id, UpdateTripTimeRequest input, CancellationToken token = default)
        {
            Updated = input;
            return Task.FromException<TripDetailResponse>(UpdateError);
        }
    }
}
