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

    private sealed class FakeInboxApi : INotificationInboxApiClient
    {
        public Func<NotificationInboxQuery, CancellationToken, Task<NotificationInboxResponse>> ReadInbox =
            (q, _) => Task.FromResult(new NotificationInboxResponse(
                Now,
                1,
                q.Page,
                q.PageSize,
                1,
                q.Type ?? NotificationInboxTypes.All,
                q.UnreadOnly,
                q.Search ?? string.Empty,
                [
                    new NotificationInboxItem(10, NotificationInboxTypes.Incident, "Sự cố mới", "Chi tiết", "TRIP", 77, false, null, Now)
                ]));

        public Func<CancellationToken, Task<NotificationUnreadCountResponse>> GetCount =
            _ => Task.FromResult(new NotificationUnreadCountResponse(1, Now));

        public Func<long, CancellationToken, Task<NotificationMarkReadResponse>> MarkRead =
            (id, _) => Task.FromResult(new NotificationMarkReadResponse(id, true, Now, 0));

        public Func<CancellationToken, Task<NotificationMarkAllReadResponse>> MarkAll =
            _ => Task.FromResult(new NotificationMarkAllReadResponse(1, 0));

        public Task<NotificationInboxResponse> ReadInboxAsync(NotificationInboxQuery query, CancellationToken ct = default) =>
            ReadInbox(query, ct);

        public Task<NotificationUnreadCountResponse> GetUnreadCountAsync(CancellationToken ct = default) =>
            GetCount(ct);

        public Task<NotificationMarkReadResponse> MarkReadAsync(long notificationId, CancellationToken ct = default) =>
            MarkRead(notificationId, ct);

        public Task<NotificationMarkAllReadResponse> MarkAllReadAsync(CancellationToken ct = default) =>
            MarkAll(ct);
    }

    [Fact]
    public async Task InboxClientSetsNoReplayOnPostsAndDistinguishesTimeout()
    {
        var seenNoReplay = new List<(HttpMethod Method, bool NoReplay)>();
        using var http = new HttpClient(new Handler((request, _) =>
        {
            var hasNoReplay = request.Options.TryGetValue(AuthenticatedHttpHandler.NoReplay, out var val) && val;
            seenNoReplay.Add((request.Method, hasNoReplay));
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/read-all", StringComparison.Ordinal))
            {
                throw new TaskCanceledException();
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new NotificationMarkReadResponse(10, true, Now, 0))
            });
        })) { BaseAddress = new("https://fixture.invalid/base/") };

        var client = new NotificationInboxApiClient(http, Session());
        await client.MarkReadAsync(10);
        var ex = await Assert.ThrowsAsync<AuthenticationApiException>(() => client.MarkAllReadAsync());

        Assert.True(ex.IsTimeout);
        Assert.Equal([(HttpMethod.Post, true), (HttpMethod.Post, true)], seenNoReplay);
    }

    [Fact]
    public async Task BadgeCoordinatorDiscardsReversedPollsMutationSpanningPollsAndStopRestartStalePolls()
    {
        var calls = new List<TaskCompletionSource<NotificationUnreadCountResponse>>();
        var api = new FakeInboxApi
        {
            GetCount = _ =>
            {
                var tcs = new TaskCompletionSource<NotificationUnreadCountResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
                calls.Add(tcs);
                return tcs.Task;
            }
        };

        var coordinator = new AdminNotificationBadgeCoordinator(api, Session(), enableTimer: false);
        coordinator.Start(); // call[0]
        var poll2 = coordinator.PollOnceAsync(); // call[1]

        // Reversed completion: call[1] wins, call[0] discarded.
        calls[1].SetResult(new NotificationUnreadCountResponse(5, Now));
        await poll2;
        Assert.Equal(5, coordinator.UnreadCount);

        calls[0].SetResult(new NotificationUnreadCountResponse(99, Now));
        await Task.Yield();
        Assert.Equal(5, coordinator.UnreadCount);

        // Poll spanning mutation is discarded.
        var poll3 = coordinator.PollOnceAsync(); // call[2]
        coordinator.NotifyMutationCompleted(2);
        calls[2].SetResult(new NotificationUnreadCountResponse(50, Now));
        await poll3;
        Assert.Equal(2, coordinator.UnreadCount);

        // Stop + Start invalidates outstanding poll from previous lifecycle epoch.
        var poll4 = coordinator.PollOnceAsync(); // call[3]
        coordinator.Stop();
        coordinator.Start(); // call[4]
        calls[3].SetResult(new NotificationUnreadCountResponse(77, Now));
        await poll4;
        Assert.Equal(2, coordinator.UnreadCount);

        calls[4].SetResult(new NotificationUnreadCountResponse(3, Now));
        await Task.Delay(10);
        Assert.Equal(3, coordinator.UnreadCount);
        coordinator.Stop();
    }

    [Fact]
    public async Task PreMutationInboxGetCannotClearLaterOutcomeUnknownLockUntilRecoveryGetSucceeds()
    {
        var preMutationGetGate = new TaskCompletionSource<NotificationInboxResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var getCalls = 0;
        var api = new FakeInboxApi
        {
            ReadInbox = (q, _) =>
            {
                getCalls++;
                if (getCalls == 1)
                {
                    return preMutationGetGate.Task;
                }

                return Task.FromResult(new NotificationInboxResponse(
                    Now, 0, 1, 20, 1, NotificationInboxTypes.All, false, "",
                    [new NotificationInboxItem(10, NotificationInboxTypes.Incident, "Sự cố", "Chi tiết", "TRIP", 77, true, Now, Now)]));
            },
            MarkRead = (_, _) => throw new AuthenticationApiException("timeout", isTimeout: true)
        };

        var vm = new NotificationViewModel(new Api(), api);

        // 1. Pre-mutation GET starts.
        var getBefore = vm.RefreshInboxAsync();

        // 2. POST starts and fails ambiguously (timeout -> OutcomeUnknown).
        await vm.MarkInboxReadAsync(10);
        Assert.False(vm.InboxIsLoading);
        Assert.True(vm.CanInboxReload);
        Assert.True(vm.InboxWriteLocked);

        // 3. Even if pre-mutation GET resolves AFTER timeout, lock MUST remain active and reload stays usable!
        preMutationGetGate.SetResult(new NotificationInboxResponse(
            Now, 1, 1, 20, 1, NotificationInboxTypes.All, false, "",
            [new NotificationInboxItem(10, NotificationInboxTypes.Incident, "Old", "Old", "TRIP", 77, false, null, Now)]));
        await getBefore;
        Assert.False(vm.InboxIsLoading);
        Assert.True(vm.CanInboxReload);
        Assert.True(vm.InboxWriteLocked);

        // 4. Deactivate preserves OutcomeUnknown lock across navigation.
        vm.Deactivate();
        Assert.True(vm.InboxWriteLocked);

        // 5. Recovery GET started strictly AFTER OutcomeUnknown unlocks writes.
        await vm.RefreshInboxAsync();
        Assert.False(vm.InboxWriteLocked);
        Assert.Equal(0, vm.InboxUnreadCount);
    }

    [Fact]
    public void TwoTabNotificationViewSupportsLazyInboxLoadAllowlistedNavAndNoRefreshButtonCollision() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var liveApi = new Api();
        var inboxLoads = 0;
        var inboxApi = new FakeInboxApi
        {
            ReadInbox = (q, _) =>
            {
                inboxLoads++;
                return Task.FromResult(new NotificationInboxResponse(
                    Now, 3, 1, 20, 6, NotificationInboxTypes.All, false, "",
                    [
                        new NotificationInboxItem(1, NotificationInboxTypes.Incident, "Sự cố", "Nội dung", "TRIP", 77, false, null, Now),
                        new NotificationInboxItem(2, NotificationInboxTypes.System, "Đơn mới", "Nội dung", "TRANSPORT_REQUEST", 5, false, null, Now),
                        new NotificationInboxItem(3, NotificationInboxTypes.System, "Báo giá", "Nội dung", "QUOTATION", 6, true, Now, Now),
                        new NotificationInboxItem(4, NotificationInboxTypes.Payment, "Hợp đồng", "Nội dung", "CONTRACT", 7, true, Now, Now),
                        new NotificationInboxItem(5, NotificationInboxTypes.Schedule, "Lịch", "Nội dung", "WORK_SCHEDULE", 8, true, Now, Now),
                        new NotificationInboxItem(6, NotificationInboxTypes.Account, "Tài khoản", "Nội dung", "ACCOUNT", 9, true, Now, Now)
                    ]));
            }
        };

        var view = new NotificationView(liveApi, inboxApi);
        var window = new Window { Content = view, Width = 1280, Height = 820, Left = -30000, Top = -30000, ShowInTaskbar = false, ShowActivated = false };
        try
        {
            window.Show();
            await RedeliveryWorkflowTests.Idle();

            // Tab 1 selected initially; Tab 2 inbox not loaded yet (lazy load).
            Assert.Equal(0, inboxLoads);
            RedeliveryWorkflowTests.Click(view, "Làm mới");
            await RedeliveryWorkflowTests.Idle();
            Assert.Equal(2, liveApi.Queries.Count);

            // Switch to Tab 2 -> lazy-loads inbox once.
            var tabs = Assert.IsType<TabControl>(view.FindName("NotificationTabControl"));
            tabs.SelectedIndex = 1;
            await RedeliveryWorkflowTests.Idle();
            Assert.Equal(1, inboxLoads);

            var vm = (NotificationViewModel)view.DataContext;
            Assert.Equal(3, vm.InboxUnreadCount);
            Assert.Equal(Visibility.Visible, ((Border)view.FindName("UnreadBadgePill")).Visibility);
            Assert.Equal("Mở chuyến", vm.InboxItems[0].ActionLabel);
            Assert.Equal("Mở yêu cầu", vm.InboxItems[1].ActionLabel);
            Assert.Equal("Mở báo giá", vm.InboxItems[2].ActionLabel);
            Assert.Equal("Mở hợp đồng", vm.InboxItems[3].ActionLabel);
            Assert.Equal("Mở lịch làm việc", vm.InboxItems[4].ActionLabel);
            Assert.False(vm.InboxItems[5].CanNavigate);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public async Task InboxBlocksReadsDuringMutationAndReloadsFilteredUnreadViewAfterSuccess()
    {
        var markReadGate = new TaskCompletionSource<NotificationMarkReadResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readCalls = 0;
        var api = new FakeInboxApi
        {
            ReadInbox = (q, _) =>
            {
                readCalls++;
                return readCalls switch
                {
                    // Initial load on page 1 with Total=3 (PageSize=1 -> 3 pages) so Prev/Next are eligible.
                    1 => Task.FromResult(new NotificationInboxResponse(
                        Now, 3, 2, 1, 3, NotificationInboxTypes.All, true, "",
                        [new NotificationInboxItem(20, NotificationInboxTypes.Incident, "Chưa đọc 2", "Chi tiết", "TRIP", 1, false, null, Now)])),
                    // Reload after MarkRead: remaining 1 unread item, server clamps page to 1.
                    2 => Task.FromResult(new NotificationInboxResponse(
                        Now, 1, 1, 1, 1, NotificationInboxTypes.All, true, "",
                        [new NotificationInboxItem(21, NotificationInboxTypes.Trip, "Chưa đọc còn lại", "Chi tiết", "TRIP", 2, false, null, Now)])),
                    // Reload after MarkAllRead: filtered unread inbox is now empty.
                    _ => Task.FromResult(new NotificationInboxResponse(
                        Now, 0, 1, 1, 0, NotificationInboxTypes.All, true, "", []))
                };
            },
            MarkRead = (_, _) => markReadGate.Task,
            MarkAll = _ => Task.FromResult(new NotificationMarkAllReadResponse(1, 0))
        };

        var vm = new NotificationViewModel(new Api(), api);
        vm.InboxUnreadOnly = true;
        await vm.ApplyInboxFiltersAsync();
        Assert.Equal(1, readCalls);
        Assert.True(vm.CanInboxPrevious);
        Assert.True(vm.CanInboxNext);

        // Start MarkRead and verify all inbox read paths are blocked while IsInboxMutating is true.
        var markTask = vm.MarkInboxReadAsync(20);
        Assert.True(vm.IsInboxMutating);
        Assert.False(vm.CanInboxReload);
        Assert.False(vm.CanInboxPrevious);
        Assert.False(vm.CanInboxNext);

        await vm.RefreshInboxAsync();
        await vm.ApplyInboxFiltersAsync();
        await vm.PreviousInboxAsync();
        await vm.NextInboxAsync();
        Assert.Equal(1, readCalls);

        // Complete MarkRead -> filtered unread view automatically reloads and reflects server-clamped page.
        markReadGate.SetResult(new NotificationMarkReadResponse(20, true, Now, 1));
        await markTask;
        Assert.Equal(2, readCalls);
        Assert.Equal(1, vm.InboxUnreadCount);
        Assert.Equal(21, Assert.Single(vm.InboxItems).Source.Id);
        Assert.Contains("Trang 1/1", vm.InboxSummary);
        Assert.Contains("1 thông báo", vm.InboxSummary);

        // Complete MarkAllRead -> filtered unread view reloads to empty state cleanly.
        await vm.MarkAllInboxReadAsync();
        Assert.Equal(3, readCalls);
        Assert.Equal(0, vm.InboxUnreadCount);
        Assert.Empty(vm.InboxItems);
        Assert.Contains("Trang 1/1", vm.InboxSummary);
        Assert.Contains("0 thông báo", vm.InboxSummary);
        Assert.NotEmpty(vm.InboxEmptyMessage);
    }
}
