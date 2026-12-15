using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using Logistics.Admin.Wpf.Views.Requests;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Tests;

public sealed partial class RequestReviewUiTests
{
    [Fact]
    public void RootScopeSurvivesPaginationAndFallbackToLastRemainingPage()=>Sta(async()=>
    {
        var queries=new List<TransportRequestListQuery>();var shrink=false;
        var api=new Api{Page=q=>{queries.Add(q);return Task.FromResult(new TransportRequestPageResponse(q.Page>1?[]:[Detail().Request],shrink?1:60,q.Page,25));}};
        var vm=new TransportRequestListViewModel(api){SearchText="sticky"};await vm.LoadAsync();shrink=true;
        vm.NextPageCommand.Execute(null);await FilterFinished(vm);
        Assert.Equal(new[]{1,2,1},queries.Select(q=>q.Page));Assert.All(queries,q=>{Assert.Equal("Roots",q.Scope);Assert.Equal("sticky",q.Search);});
        Assert.Contains("Trang 1",vm.PageText);Assert.Contains("Tổng 1",vm.PageText);
    });

    [Theory]
    [InlineData("")] [InlineData("   ")] [InlineData("\t")]
    public void EmptyOrWhitespaceDisablesSearchButRefreshStillAppliesClearedKeyword(string blank) => Sta(async () =>
    {
        var queries = new List<TransportRequestListQuery>();
        var api = new Api { Page = q => { queries.Add(q); return Task.FromResult(new TransportRequestPageResponse([], 0, 1, 25)); } };
        var vm = new TransportRequestListViewModel(api);
        await vm.LoadAsync();
        var changes = 0; vm.SearchCommand.CanExecuteChanged += (_, _) => changes++;
        vm.SearchText = "REQ000001"; Assert.True(vm.SearchCommand.CanExecute(null));
        vm.SearchText = blank; Assert.False(vm.SearchCommand.CanExecute(null)); Assert.True(changes > 0);
        var before = queries.Count; vm.SearchCommand.Execute(null); Assert.Equal(before, queries.Count);
        Assert.True(vm.RefreshCommand.CanExecute(null)); vm.RefreshCommand.Execute(null); await FilterFinished(vm);
        Assert.Equal(before + 1, queries.Count); Assert.Equal(blank, queries[^1].Search);
    });

    [Fact]
    public void SelectedRequestHasCustomerSelectionColorAfterFocusMovesToToolbar() => Sta(async () =>
    {
        var vm = new TransportRequestListViewModel(new Api()); var view = new RequestView(vm);
        var window = new Window { Content = view, Width = 1000, Height = 700, ShowInTaskbar = false, Opacity = 0, ShowActivated = false };
        try
        {
            window.Show(); await FilterFinished(vm); window.UpdateLayout();
            var search = (Button)view.FindName("SearchRequestsButton"); Assert.False(search.IsEnabled);
            ((TextBox)view.FindName("RequestSearchBox")).Text = "REQ";
            await Dispatcher.Yield(DispatcherPriority.DataBind); Assert.True(search.IsEnabled);
            var grid = (DataGrid)view.FindName("RequestGrid"); grid.SelectedItem = vm.RequestItems[0];
            window.UpdateLayout();
            var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0);
            Assert.True(row.IsSelected);
            var expected = Color.FromRgb(191, 219, 254);
            Assert.Equal(expected, ((SolidColorBrush)row.Background).Color);
            Keyboard.Focus((Button)view.FindName("CreateRequestButton")); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(expected, ((SolidColorBrush)row.Background).Color);
            Assert.Same(vm.RequestItems[0], vm.SelectedRequest);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void SearchButtonAndEnterApplyLatestTextToPageOneWithCurrentStatus(bool enter) => Sta(async () =>
    {
        var queries = new List<TransportRequestListQuery>();
        var api = new Api { Page = q =>
        {
            queries.Add(q);
            return Task.FromResult(new TransportRequestPageResponse([Detail(71, q.Status ?? "Approved").Request], 60, q.Page, 25));
        }};
        var vm = new TransportRequestListViewModel(api);
        var view = new RequestView(vm);
        var window = new Window { Content = view, Width = 1000, Height = 700, ShowInTaskbar = false, Opacity = 0, ShowActivated = false };
        try
        {
            window.Show(); await FilterFinished(vm);
            ((ComboBox)view.FindName("RequestStatusFilter")).SelectedItem = vm.StatusOptions.Single(s => s.Code == "Approved");
            await FilterFinished(vm);
            vm.NextPageCommand.Execute(null); await FilterFinished(vm); Assert.Contains("Trang 2", vm.PageText);
            var search = (TextBox)view.FindName("RequestSearchBox"); search.Text = "  req-mẫu-71  ";
            var readsBefore = queries.Count;
            if (enter)
            {
                var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(search), 0, Key.Enter)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                search.RaiseEvent(key); Assert.True(key.Handled);
            }
            else
            {
                var button = (Button)view.FindName("SearchRequestsButton");
                Assert.Same(vm.SearchCommand, button.Command); Assert.True(button.Command.CanExecute(null));
                button.Command.Execute(null);
            }
            await FilterFinished(vm);
            Assert.Equal(readsBefore + 1, queries.Count);
            Assert.Equal("  req-mẫu-71  ", queries[^1].Search);
            Assert.Equal("Approved", queries[^1].Status); Assert.Equal(1, queries[^1].Page);
            Assert.False(vm.ShowEmptyState);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void LoadingEmptyAndFailedReadsHaveDistinctFeedbackAndKeepFiltersUsable() => Sta(async () =>
    {
        var response = new TaskCompletionSource<TransportRequestPageResponse>();
        var api = new Api { Page = _ => response.Task };
        var vm = new TransportRequestListViewModel(api);
        var view = new RequestView(vm);
        var window = new Window { Content = view, Width = 1000, Height = 700, ShowInTaskbar = false, Opacity = 0, ShowActivated = false };
        try
        {
            window.Show(); window.UpdateLayout();
            var loading = (FrameworkElement)view.FindName("RequestLoadingIndicator");
            var empty = (TextBlock)view.FindName("RequestEmptyState");
            Assert.True(vm.IsBusy); Assert.False(vm.ShowEmptyState);
            Assert.Equal(Visibility.Visible, loading.Visibility); Assert.Equal(Visibility.Collapsed, empty.Visibility);
            Assert.False(vm.SearchCommand.CanExecute(null));
            Assert.True(((ComboBox)view.FindName("RequestStatusFilter")).IsEnabled);
            response.SetResult(new([], 0, 1, 25)); await FilterFinished(vm); window.UpdateLayout();
            Assert.Equal(Visibility.Collapsed, loading.Visibility); Assert.Equal(Visibility.Visible, empty.Visibility);
            Assert.Equal("Chưa có yêu cầu vận chuyển.", empty.Text);

            vm.SearchText = "không tìm thấy"; Assert.False(vm.ShowEmptyState);
            api.Page = _ => Task.FromResult(new TransportRequestPageResponse([], 0, 1, 25));
            await vm.SearchAsync(); window.UpdateLayout();
            Assert.True(vm.ShowEmptyState); Assert.Contains("Không có yêu cầu phù hợp", empty.Text);
            api.Page = _ => throw new AuthenticationApiException("Lỗi đọc dữ liệu giả lập", HttpStatusCode.ServiceUnavailable);
            await vm.LoadAsync(); window.UpdateLayout();
            Assert.False(vm.ShowEmptyState); Assert.Equal(Visibility.Collapsed, empty.Visibility);
            Assert.Contains("Không tải được danh sách", vm.StatusMessage);
        }
        finally { window.Close(); }
    });
    private static async Task FilterFinished(TransportRequestListViewModel vm)
    {
        var until=DateTime.UtcNow.AddSeconds(5);
        while(vm.IsBusy&&DateTime.UtcNow<until)await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.False(vm.IsBusy);
    }
    [Fact]public void SelectingStatusAutomaticallyQueriesPageOneAndKeepsSearch()=>Sta(async()=>
    {
        var queries=new List<TransportRequestListQuery>();
        var api=new Api{Page=q=>{queries.Add(q);return Task.FromResult(new TransportRequestPageResponse([Detail(71,q.Status??"Approved").Request],60,q.Page,25));}};
        var vm=new TransportRequestListViewModel(api);Assert.Empty(queries);await vm.LoadAsync();vm.NextPageCommand.Execute(null);await FilterFinished(vm);Assert.Contains("Trang 2",vm.PageText);
        vm.SearchText="A&B mã mẫu";vm.SelectedStatus=vm.StatusOptions.Single(s=>s.Code=="Cancelled");await FilterFinished(vm);
        Assert.Equal("Cancelled",queries[^1].Status);Assert.Equal(1,queries[^1].Page);Assert.Equal("A&B mã mẫu",queries[^1].Search);Assert.Equal("Cancelled",vm.RequestItems.Single().Status);Assert.Contains("Trang 1",vm.PageText);
        vm.SelectedStatus=vm.StatusOptions[0];await FilterFinished(vm);Assert.Null(queries[^1].Status);Assert.Equal("A&B mã mẫu",queries[^1].Search);
    });
    [Theory][InlineData(false)][InlineData(true)]
    public void OldPageResultOrErrorCannotOverwriteNewStatus(bool oldFails)=>Sta(async()=>
    {
        var api=new Api();var vm=new TransportRequestListViewModel(api);await vm.LoadAsync();
        var old=new TaskCompletionSource<TransportRequestPageResponse>();api.Page=_=>old.Task;var oldLoad=vm.LoadAsync();
        var newest=new TaskCompletionSource<TransportRequestPageResponse>();api.Page=q=>{Assert.Equal("Cancelled",q.Status);Assert.Equal(1,q.Page);return newest.Task;};
        vm.SelectedStatus=vm.StatusOptions.Single(s=>s.Code=="Cancelled");Assert.True(vm.IsBusy);
        newest.SetResult(new([Detail(72,"Cancelled").Request],1,1,25));await FilterFinished(vm);var message=vm.StatusMessage;
        if(oldFails)old.SetException(new AuthenticationApiException("old error",HttpStatusCode.ServiceUnavailable));else old.SetResult(new([Detail(71,"Approved").Request],60,2,25));
        await oldLoad;Assert.Equal("Cancelled",vm.RequestItems.Single().Status);Assert.Equal(message,vm.StatusMessage);Assert.Contains("Trang 1",vm.PageText);
    });
    [Fact]public void SelectingAnotherStatusSupersedesPendingStatusWithoutSendingOldFallback()=>Sta(async()=>
    {
        var api=new Api();var vm=new TransportRequestListViewModel(api);await vm.LoadAsync();var first=new TaskCompletionSource<TransportRequestPageResponse>();var queries=new List<string?>();
        api.Page=q=>{queries.Add(q.Status);return q.Status=="Approved"?first.Task:Task.FromResult(new TransportRequestPageResponse([Detail(73,"Rejected").Request],1,1,25));};
        vm.SelectedStatus=vm.StatusOptions.Single(s=>s.Code=="Approved");vm.SelectedStatus=vm.StatusOptions.Single(s=>s.Code=="Rejected");await FilterFinished(vm);
        first.SetResult(new([],60,3,25));await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal(new[]{"Approved","Rejected"},queries);Assert.Equal("Rejected",vm.RequestItems.Single().Status);
    });
    [Fact]public void StatusComboBindingAppliesSelectionAndRemainsUsableDuringReads()=>Sta(async()=>
    {
        var api=new Api{Page=q=>Task.FromResult(new TransportRequestPageResponse([Detail(71,q.Status??"Approved").Request],1,q.Page,25))};var vm=new TransportRequestListViewModel(api);var view=new RequestView(vm);var window=new Window{Content=view,Width=1000,Height=700,ShowInTaskbar=false};
        try
        {
            window.Show();await vm.LoadAsync();var combo=(ComboBox)view.FindName("RequestStatusFilter");window.UpdateLayout();
            Assert.Equal("Tất cả trạng thái",combo.Text);
            Assert.NotNull(combo.Template.FindName("PART_Popup",combo));
            Keyboard.Focus(combo);
            var toggle=(ToggleButton)combo.Template.FindName("StatusToggle",combo);
            Assert.Equal(36,combo.ActualHeight);
            Assert.True(combo.ActualWidth>=230);
            Assert.InRange(Math.Abs(toggle.ActualWidth-combo.ActualWidth),0,1);
            Assert.InRange(Math.Abs(toggle.ActualHeight-combo.ActualHeight),0,1);
            var togglePeer=new ToggleButtonAutomationPeer(toggle);
            ((IToggleProvider)togglePeer.GetPattern(PatternInterface.Toggle)).Toggle();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(combo.IsDropDownOpen);
            var choice=(ComboBoxItem)combo.ItemContainerGenerator.ContainerFromItem(vm.StatusOptions.Single(s=>s.Code=="Cancelled"));
            Assert.NotNull(choice);
            var scroll=(ScrollViewer)combo.Template.FindName("StatusItemsScroll",combo);
            scroll.ScrollToBottom(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); scroll.UpdateLayout();
            var lastBottom=choice.TranslatePoint(new Point(0,choice.ActualHeight),scroll).Y;
            Assert.InRange(scroll.ActualHeight-lastBottom, -1, 4);
            var comboPeer=new ComboBoxAutomationPeer(combo);
            var peer=Assert.Single(comboPeer.GetChildren(),p=>p is ItemAutomationPeer item && Equals(item.Item,choice.Content));
            var selection=Assert.IsAssignableFrom<ISelectionItemProvider>(peer.GetPattern(PatternInterface.SelectionItem));
            selection.Select();
            combo.IsDropDownOpen=false;
            await FilterFinished(vm);Assert.Equal("Cancelled",vm.SelectedStatus!.Code);Assert.Equal("Cancelled",vm.RequestItems.Single().Status);
            var pending=new TaskCompletionSource<TransportRequestPageResponse>();api.Page=_=>pending.Task;var load=vm.LoadAsync();Assert.True(combo.IsEnabled);Keyboard.Focus(combo);combo.IsDropDownOpen=true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);Assert.True(combo.IsDropDownOpen);Assert.Equal("Đã hủy",combo.Text);combo.IsDropDownOpen=false;Capture(window,"list-cancelled-focus-1000x700");
            pending.SetResult(new([Detail(71,"Cancelled").Request],1,1,25));await load;
        }
        finally{window.Close();}
    });
}

public sealed partial class TransportRequestApiClientTests
{
    [Fact]
    public async Task RootScopeIsExplicitlySerializedAndDefaultSharedScopeRemainsUnchanged()
    {
        var handler=new Handler(request=>
        {Assert.Contains("scope=Roots",request.RequestUri!.Query);return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(new TransportRequestPageResponse([],0,1,25))});});
        await Client(handler).GetPageAsync(new(){Scope="Roots"});Assert.Equal(1,handler.Calls);
    }
    [Theory][InlineData(null)][InlineData("")][InlineData(" ")][InlineData("Cancelled")]
    public async Task StatusQueryOmitsAllAndEncodesActualStatus(string? status)
    {
        var handler=new Handler(request=>
        {
            var query=request.RequestUri!.Query;
            if(string.IsNullOrWhiteSpace(status))Assert.DoesNotContain("status=",query);else Assert.Contains("status=Cancelled",query);
            Assert.Contains("search=A%26B",query);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(new TransportRequestPageResponse([],0,1,25))});
        });
        await Client(handler).GetPageAsync(new(){Status=status,Search="A&B"});Assert.Equal(1,handler.Calls);
    }
}
