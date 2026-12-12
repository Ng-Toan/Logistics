using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Quotations;

namespace Logistics.Admin.Wpf.Tests;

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
