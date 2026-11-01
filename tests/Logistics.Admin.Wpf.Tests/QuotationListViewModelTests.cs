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
}
