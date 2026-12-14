using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
            Assert.Equal("Tất cả trạng thái",((TextBlock)combo.Template.FindName("SelectedStatusLabel",combo)).Text);
            combo.SelectedItem=vm.StatusOptions.Single(s=>s.Code=="Cancelled");await FilterFinished(vm);Assert.Equal("Cancelled",vm.SelectedStatus!.Code);Assert.Equal("Cancelled",vm.RequestItems.Single().Status);
            var pending=new TaskCompletionSource<TransportRequestPageResponse>();api.Page=_=>pending.Task;var load=vm.LoadAsync();Assert.True(combo.IsEnabled);Keyboard.Focus(combo);combo.IsDropDownOpen=true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);Assert.True(combo.IsDropDownOpen);Assert.Equal("Đã hủy",((TextBlock)combo.Template.FindName("SelectedStatusLabel",combo)).Text);combo.IsDropDownOpen=false;Capture(window,"list-cancelled-focus-1000x700");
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
