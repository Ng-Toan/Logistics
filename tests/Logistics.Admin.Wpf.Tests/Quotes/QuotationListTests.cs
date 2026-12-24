using Logistics.Admin.Wpf.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Quotes;
using Logistics.Contracts.Quotations;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls.Primitives;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows;

namespace Logistics.Admin.Wpf.Tests;

public sealed class QuotationListInteractionTests
{
    private sealed class Client : IQuotationApiClient
    {
        public List<QuotationListQuery> Queries { get; } = [];
        public Func<QuotationListQuery, Task<QuotationPageResponse>> Read = q => Task.FromResult(new QuotationPageResponse(Rows(), 6, q.Page, q.PageSize));
        public Func<long, Task<QuotationDetailResponse>> ReadDetail = _ => throw new NotSupportedException();
        public Func<Task<QuotationDispatchResponse>> Dispatch = () => throw new NotSupportedException();
        public int DispatchCalls;
        public Task<QuotationPageResponse> GetPageAsync(QuotationListQuery q) { Queries.Add(q); return Read(q); }
        public Task<QuotationDetailResponse> CreateAsync(CreateQuotationDraftRequest input) => throw new NotSupportedException();
        public Task<QuotationDetailResponse> UpdateAsync(long id, UpdateQuotationDraftRequest input) => throw new NotSupportedException();
        public Task<QuotationDetailResponse> GetByIdAsync(long id) => ReadDetail(id);
        public Task<QuotationDispatchResponse> DispatchAsync(long id, QuotationDispatchRequest input, string key, bool resend)
        {
            DispatchCalls++;
            return Dispatch();
        }
        public Task<QuotationEligibleRequestPage> GetEligibleRequestsAsync(string? search, int page) => throw new NotSupportedException();
    }
    private static QuotationSummaryResponse[] Rows() => new[] { "Draft", "Sent", "Accepted", "Rejected", "RevisionRequested", "Superseded" }
        .Select((status, i) => new QuotationSummaryResponse(i+1, $"QUO-{i+1:000000}", 7, "REQ-TEST", "Khách mẫu", i+1, status,
            100000, 0, 100000, DateTimeOffset.MaxValue, null, 1)
            { InternalReview = new(new[] { "NOT_SUBMITTED", "PENDING_REVIEW", "APPROVED", "RETURNED" }[i%4], 1, null, null, null, null, null, false) }).ToArray();
    private static IEnumerable<T> Visuals<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i=0; i<VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child=VisualTreeHelper.GetChild(root,i);
            if (child is T match) yield return match;
            foreach (var nested in Visuals<T>(child)) yield return nested;
        }
    }
    private static void Sta(Func<Task> action) => TripPlanningWorkflowTests.Sta(action);
    private static async Task Idle() => await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    private static Window Host(QuoteView view, int width=1280) => new()
        {Content=view,Width=width,Height=850,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
    private static void Invoke(Button button)
        => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

    [Theory][InlineData(950)][InlineData(1280)][InlineData(1920)]
    public void SearchButtonAndEnterUseSameFilterAndBlankSearchStaysDisabled(int width) => Sta(async()=>
    {
        var api=new Client();var vm=new QuotationListViewModel(api);var view=new QuoteView(vm);var window=Host(view,width);
        try
        {
            window.Show();await Idle();window.UpdateLayout();
            var search=(FluentSearchBox)view.FindName("QuoteSearchBox");var button=(Button)view.FindName("SearchQuotesButton");
            Assert.False(button.IsEnabled);Assert.Equal(36,button.ActualHeight);
            Assert.True(search.ActualWidth>250);Assert.Same(view.FindResource("WorkspaceToolbarButton"),button.Style);
            search.Text="QUO-000004";search.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();await Idle();
            Assert.True(button.IsEnabled);var before=api.Queries.Count;Invoke(button);await Idle();
            Assert.Equal(before+1,api.Queries.Count);Assert.Equal("QUO-000004",api.Queries[^1].Search);Assert.Equal(1,api.Queries[^1].Page);
            search.Text="Khách mẫu";search.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
            var key=new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(window)!,0,Key.Enter){RoutedEvent=Keyboard.KeyDownEvent};
            before=api.Queries.Count;search.RaiseEvent(key);await Idle();
            Assert.True(key.Handled);Assert.Equal(before+1,api.Queries.Count);Assert.Equal("Khách mẫu",api.Queries[^1].Search);
            search.Text="  ";search.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();await Idle();Assert.False(button.IsEnabled);
            Assert.Equal("  ", api.Queries[^1].Search);
            Assert.Equal(1, api.Queries[^1].Page);
            before = api.Queries.Count;
            search.Text = "";
            await Idle();
            Assert.Equal(before, api.Queries.Count);
        }
        finally{window.Close();}
    });

    [Fact]
    public void ClearingSearchSupersedesAnOlderListResponse() => Sta(async () =>
    {
        var api = new Client();
        var vm = new QuotationListViewModel(api);
        var view = new QuoteView(vm);
        var window = Host(view);
        try
        {
            window.Show();
            await Idle();
            var search = (FluentSearchBox)view.FindName("QuoteSearchBox");
            search.Text = "slow-filter";
            var old = new TaskCompletionSource<QuotationPageResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.Read = _ => old.Task;
            var loading = vm.LoadAsync();
            api.Read = q => Task.FromResult(new QuotationPageResponse(Rows(), 6, q.Page, q.PageSize));
            search.Clear();
            await Idle();
            Assert.Equal("", api.Queries[^1].Search);
            Assert.Equal(6, vm.Items.Count);
            old.SetResult(new([], 0, 1, 25));
            await loading;
            Assert.Equal(6, vm.Items.Count);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClearWaitsForDetailOrSendBeforeRefreshingTheLatestFilter(bool sending) => Sta(async () =>
    {
        var detail = new QuotationDetailResponse(Rows()[0], null, null, "fixture@example.invalid", "0901234567",
            true, true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, [], null);
        var pendingDetail = new TaskCompletionSource<QuotationDetailResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingSend = new TaskCompletionSource<QuotationDispatchResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new Client { ReadDetail = _ => Task.FromResult(detail), Dispatch = () => pendingSend.Task };
        var vm = new QuotationListViewModel(api);
        var view = new QuoteView(vm);
        var window = Host(view);
        try
        {
            window.Show();
            await Idle();
            var search = (FluentSearchBox)view.FindName("QuoteSearchBox");
            search.Text = "QUO-000001";
            vm.Selected = vm.Items[0];
            Task operation;
            if (sending)
            {
                await vm.LoadDetailAsync();
                operation = vm.DispatchAsync(false);
            }
            else
            {
                api.ReadDetail = _ => pendingDetail.Task;
                operation = vm.LoadDetailAsync();
            }
            Assert.True(vm.IsBusy);
            var before = api.Queries.Count;
            search.Clear();
            await Idle();
            Assert.Equal(before, api.Queries.Count);
            Assert.True(vm.IsBusy);
            if (sending)
            {
                await vm.DispatchAsync(false);
                Assert.Equal(1, api.DispatchCalls);
                pendingSend.SetResult(new(detail, new(1, "SENT", null, null, null, false)));
            }
            else
                pendingDetail.SetResult(detail);

            await operation;
            await Idle();
            Assert.Equal(before + 1, api.Queries.Count);
            Assert.Equal("", api.Queries[^1].Search);
            Assert.False(vm.IsBusy);
            Assert.Null(vm.Detail);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void StatusDropdownHasFullClickSurfaceNoTrailingGapAndFiltersWhilePreviousReadIsPending() => Sta(async()=>
    {
        var api=new Client();var vm=new QuotationListViewModel(api);var view=new QuoteView(vm);var window=Host(view);
        try
        {
            window.Show();await Idle();window.UpdateLayout();
            var combo=(ComboBox)view.FindName("QuoteStatusFilter");
            Assert.Equal("Tất cả trạng thái",combo.Text);Assert.Equal(36,combo.ActualHeight);Assert.True(combo.ActualWidth>=230);
            var toggle=(ToggleButton)combo.Template.FindName("StatusToggle",combo);
            Assert.InRange(Math.Abs(toggle.ActualWidth-combo.ActualWidth),0,1);Assert.InRange(Math.Abs(toggle.ActualHeight-combo.ActualHeight),0,1);
            var popup=(Popup)combo.Template.FindName("PART_Popup",combo);((UIElement)popup.Child).Opacity=0;
            ((IToggleProvider)new ToggleButtonAutomationPeer(toggle).GetPattern(PatternInterface.Toggle)).Toggle();await Idle();
            Assert.True(combo.IsDropDownOpen);
            var last=vm.StatusOptions[^1];Assert.Equal("Superseded",last.Code);
            var choice=Assert.IsType<ComboBoxItem>(combo.ItemContainerGenerator.ContainerFromItem(last));
            var scroll=(ScrollViewer)combo.Template.FindName("StatusItemsScroll",combo);scroll.ScrollToBottom();await Idle();scroll.UpdateLayout();
            var lastBottom=choice.TranslatePoint(new Point(0,choice.ActualHeight),scroll).Y;
            Assert.InRange(scroll.ActualHeight-lastBottom,-1,4);
            var peer=new ComboBoxAutomationPeer(combo);
            var item=Assert.Single(peer.GetChildren(),p=>p is ItemAutomationPeer entry&&Equals(entry.Item,last));
            ((ISelectionItemProvider)item.GetPattern(PatternInterface.SelectionItem)).Select();combo.IsDropDownOpen=false;await Idle();
            Assert.Equal("Superseded",vm.Status);Assert.Equal("Superseded",api.Queries[^1].Status);Assert.Equal(1,api.Queries[^1].Page);
            var old=new TaskCompletionSource<QuotationPageResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.Read=_=>old.Task;var loading=vm.LoadAsync();Assert.True(combo.IsEnabled);
            api.Read=q=>Task.FromResult(new QuotationPageResponse(Rows().Where(r=>r.Status==q.Status).ToArray(),1,1,25));
            combo.SelectedValue="Rejected";await Idle();
            Assert.Equal("Rejected",vm.Status);Assert.Equal("Rejected",Assert.Single(vm.Items).Status);
            old.SetResult(new([],0,1,25));await loading;
            Assert.Equal("Rejected",Assert.Single(vm.Items).Status);Assert.Equal("Đã từ chối",combo.Text);
            combo.SelectedValue="";await Idle();Assert.Equal("",api.Queries[^1].Status);
        }
        finally{window.Close();}
    });

    [Fact]
    public void SelectedRowStaysBlueAfterFocusMovesAndStateBadgesAreCenteredWithBorders() => Sta(async()=>
    {
        var api=new Client();var session=new AuthenticationSession();
        session.Update(new(1,"synthetic","Admin",false){StaffWorkflowEnabled=true});
        var vm=new QuotationListViewModel(api,session);var view=new QuoteView(vm);var window=Host(view,1600);
        try
        {
            window.Show();await Idle();window.UpdateLayout();
            var grid=(DataGrid)view.FindName("QuotesGrid");grid.SelectedItem=vm.Items[0];grid.CurrentCell=new DataGridCellInfo(vm.Items[0],grid.Columns[0]);
            ((FluentSearchBox)view.FindName("QuoteSearchBox")).Focus();await Idle();window.UpdateLayout();
            var row=Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromItem(vm.Items[0]));
            Assert.Equal("#FFBFDBFE",row.Background.ToString());
            Assert.All(Visuals<DataGridCell>(row),cell=>
            {
                Assert.Equal("#FFBFDBFE",cell.Background.ToString());Assert.Null(cell.FocusVisualStyle);
            });
            var state=Visuals<Border>(grid).Where(b=>ReferenceEquals(b.Style,view.FindResource("QuoteStateBadge"))).ToArray();
            var review=Visuals<Border>(grid).Where(b=>ReferenceEquals(b.Style,view.FindResource("QuoteReviewBadge"))).ToArray();
            Assert.Equal(6,state.Length);Assert.Equal(6,review.Length);
            foreach(var badge in state.Concat(review))
            {
                Assert.Equal(28,badge.ActualHeight);Assert.Equal(new Thickness(1),badge.BorderThickness);Assert.Equal(new CornerRadius(6),badge.CornerRadius);
                Assert.Equal(HorizontalAlignment.Center,badge.HorizontalAlignment);Assert.Equal(VerticalAlignment.Center,badge.VerticalAlignment);
                Assert.Equal(TextWrapping.NoWrap,Assert.IsType<TextBlock>(badge.Child).TextWrapping);
            }
            Assert.Equal("#FFDCFCE7",state.Single(b=>((QuotationSummaryResponse)b.DataContext).Status=="Accepted").Background.ToString());
            Assert.Equal("#FFFEE2E2",state.Single(b=>((QuotationSummaryResponse)b.DataContext).Status=="Rejected").Background.ToString());
            Assert.Equal("#FFFEF3C7",review.First(b=>((QuotationSummaryResponse)b.DataContext).InternalReview!.Status=="PENDING_REVIEW").Background.ToString());
        }
        finally{window.Close();}
    });
}

public class QuotationListViewModelTests
{
    private sealed class FakeClient : IQuotationApiClient
    {
        public Task<QuotationDetailResponse> CreateAsync(CreateQuotationDraftRequest input) => throw new NotSupportedException();
        public Task<QuotationEligibleRequestPage> GetEligibleRequestsAsync(string? search, int page) => throw new NotSupportedException();
        public Func<QuotationListQuery, Task<QuotationPageResponse>> Read { get; set; }
            = q => Task.FromResult(new QuotationPageResponse([], 0, q.Page, q.PageSize));
        public int Calls { get; private set; }
        public Task<QuotationPageResponse> GetPageAsync(QuotationListQuery query) { Calls++; return Read(query); }
        public Task<QuotationDetailResponse> GetByIdAsync(long id) => throw new NotSupportedException();
        public Task<QuotationDetailResponse> UpdateAsync(long id, UpdateQuotationDraftRequest input) => throw new NotSupportedException();
    }

    private static QuotationSummaryResponse Summary() => new(1, "Q-test", 2, "REQ-test", "Customer",
        1, "Draft", 100m, 0m, 100m, DateTimeOffset.MaxValue, null, 0);

    [Fact]
    public async Task Failed_filter_clears_both_old_rows_and_old_page_metadata()
    {
        var api = new FakeClient { Read = q => Task.FromResult(new QuotationPageResponse([Summary()], 51, 2, 25)) };
        var vm = new QuotationListViewModel(api);
        await vm.LoadAsync(2);
        Assert.Single(vm.Items);
        Assert.Contains("51", vm.PageLabel);
        vm.Search = "search kept";
        api.Read = _ => throw new AuthenticationApiException("Lỗi thử nghiệm");
        await vm.LoadAsync(1);
        Assert.Empty(vm.Items);
        Assert.Equal("Chưa tải được danh sách", vm.PageLabel);
        Assert.True(vm.ListFailed); Assert.False(vm.HasItems);
        Assert.Equal("search kept", vm.Search);
        Assert.False(vm.IsBusy);
        Assert.False(vm.NextCommand.CanExecute(null));
        Assert.True(vm.RefreshCommand.CanExecute(null));
        Assert.Equal("Lỗi thử nghiệm", vm.Message);
    }

    [Fact]
    public async Task Concurrent_load_is_ignored_and_buttons_recover_after_response()
    {
        var response = new TaskCompletionSource<QuotationPageResponse>();
        var api = new FakeClient { Read = _ => response.Task };
        var vm = new QuotationListViewModel(api);
        var first = vm.LoadAsync();
        await vm.LoadAsync();
        Assert.True(vm.IsBusy);
        Assert.False(vm.RefreshCommand.CanExecute(null));
        Assert.Equal(1, api.Calls);
        response.SetResult(new([], 0, 1, 25));
        await first;
        Assert.False(vm.IsBusy);
        Assert.True(vm.RefreshCommand.CanExecute(null));
        Assert.Contains("Không có", vm.Message);
    }

    [Fact]
    public void SearchButtonRequiresTextAndResetsPageWithoutDuplicatingPendingReads()
    {
        var response = new TaskCompletionSource<QuotationPageResponse>();
        var queries = new List<QuotationListQuery>();
        var api = new FakeClient { Read = q => { queries.Add(q); return response.Task; } };
        var vm = new QuotationListViewModel(api);
        Assert.False(vm.SearchCommand.CanExecute(null));
        vm.Search = "  "; Assert.False(vm.SearchCommand.CanExecute(null));
        vm.Search = "QUO-004"; vm.Status = "Draft";
        Assert.True(vm.SearchCommand.CanExecute(null)); vm.SearchCommand.Execute(null);
        Assert.False(vm.SearchCommand.CanExecute(null)); vm.SearchCommand.Execute(null);
        Assert.Single(queries); Assert.Equal(1, queries[0].Page);
        Assert.Equal("QUO-004", queries[0].Search); Assert.Equal("Draft", queries[0].Status);
        response.SetResult(new([], 0, 1, 25));
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task SupersededStatusResponseOrFailureCannotOverwriteLatestFilter(bool fails)
    {
        var old = new TaskCompletionSource<QuotationPageResponse>();
        var queries = new List<QuotationListQuery>();
        var api = new FakeClient { Read = q =>
        {
            queries.Add(q);
            return q.Status == "Rejected" ? Task.FromResult(new QuotationPageResponse([Summary() with { Status = "Rejected" }], 1, 1, 25)) : old.Task;
        } };
        var vm = new QuotationListViewModel(api) { Search = "Khách mẫu", Status = "Draft" };
        var first = vm.LoadAsync(); Assert.True(vm.CanFilterStatus);
        vm.Status = "Rejected"; await vm.ApplyStatusFilterAsync();
        Assert.Equal("Rejected", Assert.Single(vm.Items).Status); var message = vm.Message;
        if (fails) old.SetException(new AuthenticationApiException("Superseded request failed"));
        else old.SetResult(new([Summary()], 60, 2, 25));
        await first;
        Assert.Equal("Rejected", Assert.Single(vm.Items).Status); Assert.Equal(message, vm.Message);
        Assert.False(vm.IsBusy); Assert.False(vm.ListFailed); Assert.Contains("Trang 1", vm.PageLabel);
        Assert.Equal("Khách mẫu", queries[^1].Search); Assert.Equal(1, queries[^1].Page);
    }

    [Fact]
    public async Task OldResponseDoesNotUnlockControlsWhileLatestStatusIsStillLoading()
    {
        var old = new TaskCompletionSource<QuotationPageResponse>(); var latest = new TaskCompletionSource<QuotationPageResponse>();
        var api = new FakeClient { Read = q => q.Status == "Accepted" ? latest.Task : old.Task };
        var vm = new QuotationListViewModel(api) { Search = "QUO" };
        var first = vm.LoadAsync(); vm.Status = "Accepted"; var second = vm.ApplyStatusFilterAsync();
        old.SetResult(new([Summary()], 1, 1, 25)); await first;
        Assert.True(vm.IsBusy); Assert.True(vm.CanFilterStatus); Assert.False(vm.SearchCommand.CanExecute(null));
        latest.SetResult(new([Summary() with { Status = "Accepted" }], 1, 1, 25)); await second;
        Assert.False(vm.IsBusy); Assert.True(vm.SearchCommand.CanExecute(null)); Assert.Equal("Accepted", Assert.Single(vm.Items).Status);
    }
}
