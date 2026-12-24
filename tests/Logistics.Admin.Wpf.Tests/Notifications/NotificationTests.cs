using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Notifications;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Notifications;

namespace Logistics.Admin.Wpf.Tests;

public sealed class NotificationTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-11T01:00:00Z");
    private static readonly NotificationFeedResponse Data = new(Now, 1, 20, 1, NotificationKinds.All, "",
        [new("assignment:0001", NotificationKinds.Assignment, 42, "TRIP-42", "Driver fixture", "Đã phân công tài xế", "Phân công từ DB fixture", Now)]);
    private sealed class Api : INotificationApiClient
    {
        public List<NotificationFeedQuery> Queries = [];
        public Func<NotificationFeedQuery, CancellationToken, Task<NotificationFeedResponse>> Read = (_, _) => Task.FromResult(Data);
        public Task<NotificationFeedResponse> ReadAsync(NotificationFeedQuery query, CancellationToken ct = default)
        { Queries.Add(query); return Read(query, ct); }
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token); }
    private static IAuthenticationSession Session(bool login = true)
    {
        var session = (IAuthenticationSession)Activator.CreateInstance(typeof(INotificationApiClient).Assembly
            .GetType("Logistics.Admin.Wpf.Services.AuthenticationSession", true)!)!;
        if (login) session.Set(new LoginResponse(1, "admin-fixture", "Admin", "fixture-token", DateTimeOffset.UtcNow.AddMinutes(10), null, null, false));
        return session;
    }

    [Fact]
    public async Task ClientUsesAuthenticatedGetEscapesSearchAndPreservesApiBasePath()
    {
        using var http = new HttpClient(new Handler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method); Assert.Null(request.Content);
            Assert.Equal("/base/api/notifications", request.RequestUri!.AbsolutePath);
            Assert.Contains("search=Tess%20%26%20A%2F1", request.RequestUri.Query);
            Assert.Contains("kind=Assignment", request.RequestUri.Query); Assert.Contains("page=2", request.RequestUri.Query);
            Assert.Equal("fixture-token", request.Headers.Authorization?.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Data) });
        })) { BaseAddress = new("https://fixture.invalid/base/") };
        var result = await new NotificationApiClient(http, Session()).ReadAsync(new() { Kind = NotificationKinds.Assignment, Search = "Tess & A/1", Page = 2 });
        Assert.Equal(42, Assert.Single(result.Items).TripId);
    }

    [Theory]
    [InlineData(400)] [InlineData(401)] [InlineData(403)] [InlineData(503)]
    public async Task ClientDoesNotExposePrivateServerDetails(int status)
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            { Content = new StringContent("private-db-details") }))) { BaseAddress = new("https://fixture.invalid/") };
        var error = await Assert.ThrowsAsync<AuthenticationApiException>(() => new NotificationApiClient(http, Session()).ReadAsync(new()));
        Assert.Equal((HttpStatusCode)status, error.StatusCode); Assert.DoesNotContain("private-db-details", error.Message);
    }

    [Theory]
    [InlineData("not-json")] [InlineData("null")] [InlineData("{}")]
    public async Task ClientRejectsMissingOrMalformedPayload(string json)
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") }))) { BaseAddress = new("https://fixture.invalid/") };
        await Assert.ThrowsAsync<AuthenticationApiException>(() => new NotificationApiClient(http, Session()).ReadAsync(new()));
    }

    [Fact]
    public async Task ClientRequiresSessionAndDistinguishesCallerCancellationTimeoutAndNetworkFailure()
    {
        using var http = new HttpClient(new Handler((_, _) => throw new TaskCanceledException())) { BaseAddress = new("https://fixture.invalid/") };
        var unauthenticated = await Assert.ThrowsAsync<AuthenticationApiException>(() => new NotificationApiClient(http, Session(false)).ReadAsync(new()));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        var client = new NotificationApiClient(http, Session());
        Assert.True((await Assert.ThrowsAsync<AuthenticationApiException>(() => client.ReadAsync(new()))).IsTimeout);
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ReadAsync(new(), cancellation.Token));
        using var failed = new HttpClient(new Handler((_, _) => throw new HttpRequestException("private-network-details"))) { BaseAddress = new("https://fixture.invalid/") };
        var network = await Assert.ThrowsAsync<AuthenticationApiException>(() => new NotificationApiClient(failed, Session()).ReadAsync(new()));
        Assert.DoesNotContain("private-network-details", network.Message);
    }

    [Fact]
    public async Task ViewModelLoadsRealRowsWithVietnamTimeAndDistinguishesEmptyFromFailure()
    {
        var api = new Api { Read = (_, _) => throw new HttpRequestException() }; var vm = new NotificationViewModel(api);
        Assert.Empty(vm.Items); await vm.RefreshAsync(); Assert.False(vm.HasSnapshot); Assert.Contains("Chưa có dữ liệu", vm.Status);
        api.Read = (_, _) => Task.FromResult(Data); await vm.RefreshAsync();
        var row = Assert.Single(vm.Items); Assert.Equal(42, row.Source.TripId); Assert.Contains("08:00:00", row.TimeDisplay);
        Assert.Contains("Phân công lúc", row.TimeDisplay); Assert.DoesNotContain("xác nhận", row.Source.Title);
        api.Read = (_, _) => throw new HttpRequestException("private-details"); await vm.RefreshAsync();
        Assert.Single(vm.Items); Assert.Contains("dữ liệu cũ", vm.Status); Assert.DoesNotContain("private-details", vm.Status);
        api.Read = (_, _) => Task.FromResult(Data with { Total = 0, Items = [] }); await vm.RefreshAsync();
        Assert.True(vm.HasSnapshot); Assert.Empty(vm.Items); Assert.Contains("Không có", vm.EmptyMessage);
        Assert.False(vm.CanNext); Assert.False(vm.CanPrevious); Assert.DoesNotContain("dữ liệu cũ", vm.Status);
    }

    [Fact]
    public async Task FiltersResetPageAndRefreshUsesLastAppliedFilterWhilePagingUsesServerClampedPage()
    {
        var api = new Api { Read = (q, _) => Task.FromResult(Data with { Page = q.Page, PageSize = 2, Total = 5, Kind = q.Kind ?? NotificationKinds.All, Search = q.Search ?? "" }) };
        var vm = new NotificationViewModel(api); await vm.RefreshAsync(); Assert.True(vm.CanNext);
        await vm.NextAsync(); Assert.Equal(2, api.Queries[^1].Page); Assert.True(vm.CanPrevious);
        vm.SelectedKind = NotificationKinds.StaleGps; vm.Search = "TRIP-42"; await vm.ApplyFiltersAsync();
        Assert.Equal(1, api.Queries[^1].Page); Assert.Equal(NotificationKinds.StaleGps, api.Queries[^1].Kind);
        vm.Search = "not-applied"; await vm.RefreshAsync(); Assert.Equal("TRIP-42", api.Queries[^1].Search);
        api.Read = (_, _) => Task.FromResult(Data with { Total = 0, Items = [] }); await vm.NextAsync();
        Assert.False(vm.CanNext); Assert.False(vm.CanPrevious); Assert.Contains("Trang 1/1", vm.Summary);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task SupersededOrNavigatedAwayReadsCannotPublishLateRowsOrErrors(bool failOld)
    {
        var completion = new TaskCompletionSource<NotificationFeedResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new Api { Read = (_, _) => completion.Task }; var vm = new NotificationViewModel(api);
        var old = vm.RefreshAsync(); await vm.RefreshAsync(); Assert.Single(api.Queries);
        vm.Deactivate(); api.Read = (_, _) => Task.FromResult(Data with { Total = 0, Items = [] });
        await vm.RefreshAsync();
        if (failOld) completion.SetException(new HttpRequestException()); else completion.SetResult(Data);
        await old; Assert.Empty(vm.Items); Assert.Contains("Không có", vm.EmptyMessage); Assert.True(vm.CanReload);
    }

    [Fact]
    public async Task ChangingFilterCancelsAnInFlightRequestAndUsesLatestResponse()
    {
        var pending = new TaskCompletionSource<NotificationFeedResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken first = default;
        var api = new Api { Read = (_, ct) => { first = ct; return pending.Task; } }; var vm = new NotificationViewModel(api);
        var old = vm.RefreshAsync();
        vm.SelectedKind = NotificationKinds.MissingGps;
        api.Read = (_, _) => Task.FromResult(Data with { Kind = NotificationKinds.MissingGps, Items = [], Total = 0 });
        await vm.ApplyFiltersAsync(); Assert.True(first.IsCancellationRequested);
        pending.SetResult(Data); await old;
        Assert.Empty(vm.Items); Assert.Contains("Chưa có GPS", vm.Summary);
    }

    [Fact]
    public async Task ExplicitRefreshUsesCurrentFiltersResetsChangedFiltersAndCancelsOlderReads()
    {
        var api = new Api
        {
            Read = (query, _) => Task.FromResult(Data with
            {
                Total = 40, PageSize = 20, Page = query.Page, Kind = query.Kind ?? NotificationKinds.All,
                Search = query.Search ?? ""
            })
        };
        var vm = new NotificationViewModel(api);
        await vm.RefreshAsync();
        await vm.NextAsync();
        await vm.RefreshCurrentAsync();
        Assert.Equal(2, api.Queries[^1].Page);

        var old = new TaskCompletionSource<NotificationFeedResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken oldToken = default;
        api.Read = (_, token) => { oldToken = token; return old.Task; };
        var first = vm.RefreshCurrentAsync();
        vm.Search = "  TRIP-42  ";
        vm.SelectedKind = NotificationKinds.MissingGps;
        api.Read = (query, _) => Task.FromResult(Data with
        {
            Kind = query.Kind!, Search = query.Search!, Total = 0, Items = []
        });
        await vm.RefreshCurrentAsync();
        Assert.True(oldToken.IsCancellationRequested);
        Assert.Equal(1, api.Queries[^1].Page);
        Assert.Equal("TRIP-42", api.Queries[^1].Search);
        Assert.Equal(NotificationKinds.MissingGps, api.Queries[^1].Kind);
        old.SetResult(Data);
        await first;
        Assert.Empty(vm.Items);
        Assert.Contains("Chưa có GPS", vm.Summary);
    }

    [Fact]
    public void SharedFilterShowsLocalizedLabelsAndStillAppliesTheSelectedApiCode() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var api = new Api { Read = (query, _) => Task.FromResult(Data with { Kind = query.Kind ?? NotificationKinds.All, Search = query.Search ?? "" }) };
        var view = new NotificationView(api);
        var window = new Window { Content = view, Width = 1100, Height = 700, ShowInTaskbar = false };
        try
        {
            window.Show();
            await RedeliveryWorkflowTests.Idle();
            var search = Assert.IsType<FluentSearchBox>(view.FindName("SearchBox"));
            var filter = Assert.IsType<ComboBox>(view.FindName("KindFilter"));
            Assert.Equal("Mã chuyến hoặc tên tài xế", search.PlaceholderText);
            await WorkspaceChoiceFilterAssertions.OpensFromFullSurface(filter);

            search.Text = "TRIP-42";
            filter.SelectedValue = NotificationKinds.MissingGps;
            await RedeliveryWorkflowTests.Idle();
            Assert.Equal(2, api.Queries.Count);
            Assert.Equal(NotificationKinds.MissingGps, api.Queries[^1].Kind);
            Assert.Equal("TRIP-42", api.Queries[^1].Search);
            Assert.Equal("Chưa có GPS", filter.Text);
            search.Text = "TRIP-43";
            RedeliveryWorkflowTests.Click(view, "Làm mới");
            await RedeliveryWorkflowTests.Idle();

            Assert.Equal(NotificationKinds.MissingGps, api.Queries[^1].Kind);
            Assert.Equal("TRIP-43", api.Queries[^1].Search);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void RowsLabelGpsEvidenceWithoutClaimingConnectivityOrNotificationCreationTime()
    {
        var gps = new NotificationRow(Data.Items[0] with { Kind = NotificationKinds.StaleGps, IsSimulated = true });
        Assert.Equal("GPS đã cũ", gps.Category); Assert.Equal("GPS mô phỏng", gps.GpsSource);
        Assert.Contains("Vị trí cuối", gps.TimeDisplay);
        var missing = new NotificationRow(gps.Source with { Kind = NotificationKinds.MissingGps });
        Assert.Empty(missing.GpsSource); Assert.Contains("Bắt đầu công việc", missing.TimeDisplay);
    }
}
