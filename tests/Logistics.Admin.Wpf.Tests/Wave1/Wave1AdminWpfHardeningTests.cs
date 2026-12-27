using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Commands;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Customers;
using Logistics.Admin.Wpf.Views.Drivers;
using Logistics.Admin.Wpf.Views.Incidents;
using Logistics.Admin.Wpf.Views.Schedules;
using Logistics.Admin.Wpf.Views.Settings;
using Logistics.Admin.Wpf.Views.Tracking;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Customers;
using Logistics.Contracts.Drivers;
using Logistics.Contracts.Quotations;
using Logistics.Contracts.Realtime;
using Logistics.Contracts.RegularCustomers;
using Logistics.Contracts.Schedules;
using Logistics.Contracts.Settings;
using Logistics.Contracts.Staff;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;
using Microsoft.AspNetCore.SignalR.Client;

namespace Logistics.Admin.Wpf.Tests.Wave1;

public sealed class Wave1AdminWpfHardeningTests
{
    private sealed class RecordingHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, bool NoReplay, bool ReplayedContent)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var noReplay = request.Options.TryGetValue(AuthenticatedHttpHandler.NoReplay, out var flag) && flag;
            var replayed = request.Content is ByteArrayContent;
            Requests.Add((request.Method, request.RequestUri?.PathAndQuery ?? string.Empty, noReplay, replayed));
            return respond(request, cancellationToken);
        }
    }

    private sealed class FakeAuthClient(Func<LoginResponse>? onRefresh = null) : IAuthenticationApiClient
    {
        public int RefreshCalls;

        public Task<LoginResponse> RefreshAsync(string refreshToken, string? deviceName = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref RefreshCalls);
            return Task.FromResult(onRefresh?.Invoke() ?? new LoginResponse(
                1, "admin", "Admin", "new-access", DateTimeOffset.UtcNow.AddMinutes(30), "new-refresh", DateTimeOffset.UtcNow.AddDays(1), false));
        }

        public Task<LoginResponse> LoginAdminAsync(LoginRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LoginResponse> ChangeTemporaryPasswordAsync(ChangePasswordRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ChangePasswordAsync(ChangePasswordRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task LogoutAsync(string refreshToken, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CurrentUserResponse> GetCurrentUserAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static (HttpClient Http, AuthenticationSession Session, RecordingHandler Inner, FakeAuthClient Auth) BuildHttp(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
    {
        var session = new AuthenticationSession();
        session.Set(new LoginResponse(
            1, "admin", "Admin", "old-access", DateTimeOffset.UtcNow.AddMinutes(10), "old-refresh", DateTimeOffset.UtcNow.AddDays(1), false));
        var auth = new FakeAuthClient();
        var coordinator = new AuthenticationRefreshCoordinator(session, auth);
        var inner = new RecordingHandler(respond);
        var handler = new AuthenticatedHttpHandler(coordinator) { InnerHandler = inner };
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.test/") };
        return (http, session, inner, auth);
    }

    private sealed class NonBufferableStreamContent : HttpContent
    {
        public bool WasRead { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            WasRead = true;
            return stream.WriteAsync("{}"u8.ToArray()).AsTask();
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 2;
            return true;
        }
    }

    [Fact]
    public async Task AuthenticatedHttpHandler_NoReplaySkipsBufferingWhileGeoRoutesReplays()
    {
        var (http, _, inner, auth) = BuildHttp((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        using var client = http;

        var content = new NonBufferableStreamContent();
        using var writeReq = new HttpRequestMessage(HttpMethod.Post, "api/drivers") { Content = content };
        writeReq.Headers.Authorization = new("Bearer", "old-access");
        writeReq.Options.Set(AuthenticatedHttpHandler.NoReplay, true);

        using var writeResp = await client.SendAsync(writeReq);
        Assert.Equal(HttpStatusCode.Unauthorized, writeResp.StatusCode);
        Assert.Single(inner.Requests);
        Assert.True(inner.Requests[0].NoReplay);
        Assert.False(inner.Requests[0].ReplayedContent);
        Assert.False(content.WasRead);
        Assert.Equal(0, auth.RefreshCalls);

        using var geoReq = new HttpRequestMessage(HttpMethod.Post, "api/geo/routes") { Content = JsonContent.Create(new { a = 1 }) };
        geoReq.Headers.Authorization = new("Bearer", "old-access");
        using var geoResp = await client.SendAsync(geoReq);
        Assert.Equal(HttpStatusCode.Unauthorized, geoResp.StatusCode);
        Assert.Equal(3, inner.Requests.Count);
        Assert.False(inner.Requests[1].NoReplay);
        Assert.False(inner.Requests[1].ReplayedContent);
        Assert.True(inner.Requests[2].ReplayedContent);
        Assert.Equal(1, auth.RefreshCalls);
    }

    [Fact]
    public async Task AllEightApiClients_SetNoReplayAndFlagOutcomeUnknownOn5xx()
    {
        var (http, session, inner, _) = BuildHttp((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        using var client = http;

        var tripErr = await Assert.ThrowsAsync<AuthenticationApiException>(() =>
            new TripApiClient(client, session).CompleteAsync(1, new ExecutionCommand(1, Guid.NewGuid())));
        Assert.True(tripErr.OutcomeUnknown);

        var schedErr = await Assert.ThrowsAsync<AuthenticationApiException>(() =>
            new WorkScheduleApiClient(client, session).PublishAsync(1, 1));
        Assert.True(schedErr.OutcomeUnknown);

        var driverErr = await Assert.ThrowsAsync<AuthenticationApiException>(() =>
            new DriverApiClient(client, session).LockAsync(1, new LockDriverAccountRequest { Reason = "test" }));
        Assert.True(driverErr.OutcomeUnknown);

        var incidentErr = await Assert.ThrowsAsync<AuthenticationApiException>(() =>
            new IncidentApiClient(client, session).AcceptAsync(1, new(1, null)));
        Assert.True(incidentErr.OutcomeUnknown);

        await Assert.ThrowsAsync<SystemSettingsApiException>(() =>
            new SystemSettingsApiClient(client, session).UpdateAsync(new UpdateSystemSettingsRequest(new SystemSettingsData(), 1)));

        await Assert.ThrowsAsync<AuthenticationApiException>(() =>
            new ContractApiClient(client, session).CheckDepositAsync(1));

        var reqErr = await Assert.ThrowsAsync<AuthenticationApiException>(() =>
            new TransportRequestApiClient(client, session).SubmitAsync(1, new SubmitTransportRequestRequest { RowVersion = 1 }));
        Assert.True(reqErr.OutcomeUnknown);

        var custErr = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new CustomerApiClient(client, session).SendVerificationEmailAsync(1));
        Assert.True(custErr.Data["OutcomeUnknown"] is true);

        Assert.Equal(8, inner.Requests.Count);
        Assert.All(inner.Requests, r => Assert.True(r.NoReplay, $"Expected NoReplay on {r.Method} {r.Path}"));
    }

    [Fact]
    public async Task AllEightApiClients_FlagOutcomeUnknownOnTimeout()
    {
        var (http, session, inner, _) = BuildHttp((_, ct) => throw new TaskCanceledException("timeout"));
        using var client = http;

        var tripErr = await Assert.ThrowsAsync<AuthenticationApiException>(() =>
            new TripApiClient(client, session).CompleteAsync(1, new ExecutionCommand(1, Guid.NewGuid())));
        Assert.True(tripErr.OutcomeUnknown);

        var schedErr = await Assert.ThrowsAsync<AuthenticationApiException>(() =>
            new WorkScheduleApiClient(client, session).PublishAsync(1, 1));
        Assert.True(schedErr.OutcomeUnknown);

        var driverErr = await Assert.ThrowsAsync<AuthenticationApiException>(() =>
            new DriverApiClient(client, session).LockAsync(1, new LockDriverAccountRequest { Reason = "test" }));
        Assert.True(driverErr.OutcomeUnknown);

        var incidentErr = await Assert.ThrowsAsync<AuthenticationApiException>(() =>
            new IncidentApiClient(client, session).AcceptAsync(1, new(1, null)));
        Assert.True(incidentErr.OutcomeUnknown);

        var reqErr = await Assert.ThrowsAsync<AuthenticationApiException>(() =>
            new TransportRequestApiClient(client, session).SubmitAsync(1, new SubmitTransportRequestRequest { RowVersion = 1 }));
        Assert.True(reqErr.OutcomeUnknown);

        Assert.Equal(5, inner.Requests.Count);
        Assert.All(inner.Requests, r => Assert.True(r.NoReplay));
    }

    [Fact]
    public void SimulationMonitoring_ShouldRefreshOnlyOnReconnectedMessage()
    {
        Assert.True(SimulationMonitoringView.ShouldRefreshOnConnectionMessage("Đã kết nối lại"));
        Assert.True(SimulationMonitoringView.ShouldRefreshOnConnectionMessage("Đã kết nối lại (OK)"));
        Assert.False(SimulationMonitoringView.ShouldRefreshOnConnectionMessage("Đang kết nối lại..."));
        Assert.False(SimulationMonitoringView.ShouldRefreshOnConnectionMessage("Mất kết nối"));
        Assert.False(SimulationMonitoringView.ShouldRefreshOnConnectionMessage(null));
    }

    [Fact]
    public async Task AsyncRelayCommand_HandlesCancelErrorRethrowAndCanExecuteLock()
    {
        var prevDefault = AsyncRelayCommand.DefaultErrorHandler;
        AsyncRelayCommand.DefaultErrorHandler = null;
        try
        {
            var cancelledCmd = new AsyncRelayCommand(() => Task.FromCanceled(new CancellationToken(true)));
            cancelledCmd.Execute(null);
            await Task.Delay(20);
            Assert.True(cancelledCmd.CanExecute(null));

            Exception? captured = null;
            var expected = new InvalidOperationException("boom");
            var handledCmd = new AsyncRelayCommand(async () =>
            {
                await Task.Yield();
                throw expected;
            }, onError: ex => captured = ex);
            handledCmd.Execute(null);
            await Task.Delay(30);
            Assert.Same(expected, captured);
            Assert.True(handledCmd.CanExecute(null));

            Exception? defaultCaptured = null;
            AsyncRelayCommand.DefaultErrorHandler = ex => defaultCaptured = ex;
            var defaultCmd = new AsyncRelayCommand(async () =>
            {
                await Task.Yield();
                throw expected;
            });
            defaultCmd.Execute(null);
            await Task.Delay(30);
            Assert.Same(expected, defaultCaptured);

            var locked = true;
            var runs = 0;
            var gatedCmd = new AsyncRelayCommand(() => { runs++; return Task.CompletedTask; }, () => !locked);
            Assert.False(gatedCmd.CanExecute(null));
            gatedCmd.Execute(null);
            Assert.Equal(0, runs);
            locked = false;
            gatedCmd.NotifyCanExecuteChanged();
            Assert.True(gatedCmd.CanExecute(null));
            gatedCmd.Execute(null);
            Assert.Equal(1, runs);

            // When neither onError nor DefaultErrorHandler is set, unexpected exceptions rethrow cleanly.
            AsyncRelayCommand.DefaultErrorHandler = null;
            var prevSync = SynchronizationContext.Current;
            var sync = new CapturingSyncContext();
            SynchronizationContext.SetSynchronizationContext(sync);
            try
            {
                var unhandled = new InvalidOperationException("rethrow-me");
                var rawCmd = new AsyncRelayCommand(async () =>
                {
                    await Task.Yield();
                    throw unhandled;
                });
                rawCmd.Execute(null);
                await sync.Captured.Task.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Same(unhandled, await sync.Captured.Task);
                Assert.True(rawCmd.CanExecute(null));
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevSync);
            }
        }
        finally
        {
            AsyncRelayCommand.DefaultErrorHandler = prevDefault;
        }
    }

    private sealed class CapturingSyncContext : SynchronizationContext
    {
        public TaskCompletionSource<Exception> Captured { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                d(state);
            }
            catch (Exception ex)
            {
                Captured.TrySetResult(ex);
            }
        }
    }

    private sealed class FakeHubConnection : IRealtimeHubConnection
    {
        private Action<DriverLocationUpdated>? _onLocation;
        private Action<TripStatusUpdated>? _onStatus;
        public HubConnectionState State { get; set; } = HubConnectionState.Disconnected;
        public event Func<Exception?, Task>? Reconnecting;
        public event Func<string?, Task>? Reconnected;
        public event Func<Exception?, Task>? Closed;
        public List<long> Joined { get; } = [];
        public List<long> Left { get; } = [];
        public HashSet<long> FailJoinIds { get; } = [];
        public Func<long, Task<TripRealtimeSnapshot>>? OnJoin { get; set; }
        public TaskCompletionSource? DisposeStarted { get; set; }

        public void OnLocationUpdated(Action<DriverLocationUpdated> handler) => _onLocation = handler;
        public void OnStatusUpdated(Action<TripStatusUpdated> handler) => _onStatus = handler;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            State = HubConnectionState.Connected;
            return Task.CompletedTask;
        }

        public async Task<TripRealtimeSnapshot> JoinTripAsync(long tripId, CancellationToken cancellationToken)
        {
            if (OnJoin is not null)
            {
                return await OnJoin(tripId);
            }

            if (FailJoinIds.Remove(tripId))
            {
                throw new InvalidOperationException($"Join failed for {tripId}");
            }

            Joined.Add(tripId);
            return new TripRealtimeSnapshot(tripId, $"TRIP-{tripId}", "InProgress", null);
        }

        public Task LeaveTripAsync(long tripId, CancellationToken cancellationToken)
        {
            Left.Add(tripId);
            return Task.CompletedTask;
        }

        public async Task TriggerReconnectingAsync()
        {
            State = HubConnectionState.Reconnecting;
            if (Reconnecting is not null) await Reconnecting.Invoke(null);
        }

        public async Task TriggerReconnectedAsync()
        {
            State = HubConnectionState.Connected;
            if (Reconnected is not null) await Reconnected.Invoke("conn-1");
        }

        public Task TriggerClosedAsync()
        {
            State = HubConnectionState.Disconnected;
            return Closed?.Invoke(null) ?? Task.CompletedTask;
        }

        public void EmitLocation(DriverLocationUpdated update) => _onLocation?.Invoke(update);
        public void EmitStatus(TripStatusUpdated update) => _onStatus?.Invoke(update);

        public ValueTask DisposeAsync()
        {
            DisposeStarted?.TrySetResult();
            State = HubConnectionState.Disconnected;
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task RealtimeTrackingClient_HandlesOverlapReconnectRapidSwitchRetryAndDispose()
    {
        var session = new AuthenticationSession();
        session.Set(new LoginResponse(
            1, "admin", "Admin", "tok", DateTimeOffset.UtcNow.AddHours(1), "ref", DateTimeOffset.UtcNow.AddDays(1), false));
        var hub = new FakeHubConnection();
        var client = new RealtimeTrackingClient(session, hub, reconnectDelay: TimeSpan.FromMilliseconds(20));
        var snapshots = new List<long>();
        var locations = 0;
        var statuses = 0;
        client.SnapshotReceived += s => snapshots.Add(s.TripId);
        client.LocationReceived += _ => locations++;
        client.StatusReceived += _ => statuses++;

        // Overlap: trip 10 monitored & selected -> 1 SnapshotReceived per JoinTrip call, 0 LocationReceived.
        await client.MonitorTripsAsync([10, 20], default);
        await client.JoinTripAsync(10);
        Assert.Equal(0, locations);
        Assert.Equal(hub.Joined.Count(id => id == 10), snapshots.Count(id => id == 10));
        Assert.Equal(1, snapshots.Count(id => id == 20));
        // Leaving selected trip 10 must NOT leave group 10 while it remains monitored.
        hub.Left.Clear();
        await client.LeaveTripAsync();
        Assert.DoesNotContain(10, hub.Left);

        // Update/remove while Reconnecting updates intent without throwing and reconciles on Reconnected.
        await hub.TriggerReconnectingAsync();
        await client.MonitorTripsAsync([30], default);
        await client.JoinTripAsync(40);
        hub.Joined.Clear();
        hub.Left.Clear();
        await hub.TriggerReconnectedAsync();
        Assert.Contains(30, hub.Joined);
        Assert.Contains(40, hub.Joined);
        Assert.DoesNotContain(20, hub.Joined);

        // Rapid A -> B switch leaves previous selected trip if not monitored.
        await client.JoinTripAsync(50);
        await client.JoinTripAsync(60);
        Assert.Contains(50, hub.Left);
        Assert.Contains(60, hub.Joined);

        // Failed join in MonitorTripsAsync leaves trip unconfirmed and next reconcile retries it.
        hub.FailJoinIds.Add(70);
        hub.Joined.Clear();
        await client.MonitorTripsAsync([70], default);
        Assert.DoesNotContain(70, hub.Joined);
        await client.MonitorTripsAsync([70], default);
        Assert.Contains(70, hub.Joined);

        // Dispose while Closed reconnect loop is running must not deadlock, and suppresses all events afterward.
        _ = hub.TriggerClosedAsync();
        await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var snapshotsAfter = snapshots.Count;
        hub.EmitLocation(new DriverLocationUpdated(1, 10, 1, 10.77m, 106.69m, 5, DateTimeOffset.UtcNow, true));
        hub.EmitStatus(new TripStatusUpdated(10, "Completed", DateTimeOffset.UtcNow, false));
        Assert.Equal(0, locations);
        Assert.Equal(0, statuses);
        Assert.Equal(snapshotsAfter, snapshots.Count);
    }

    [Fact]
    public void Option2A_DialogsAndViewModels_PreserveInputAndLockOnOutcomeUnknown() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var futureWeek = DateOnly.FromDateTime(DateTimeOffset.UtcNow.AddDays(14).DateTime);
        futureWeek = futureWeek.AddDays(-(((int)futureWeek.DayOfWeek + 6) % 7));
        var driver = new DriverListItemResponse(
            1,
            "DRV001",
            "Tài xế Test",
            "0901234567",
            "drv001@test.com",
            "GPLX123456",
            DateOnly.FromDateTime(DateTime.UtcNow.AddYears(2)),
            "ACTIVE",
            1,
            "VAN_1T",
            "Xe 1T",
            "drv001",
            "ACTIVE",
            false,
            null,
            false)
        {
            VehicleTypeMaxWeightKg = 1000m
        };

        // ScheduleEntryDialog preserves note & sets OutcomeUnknown + disables Save on ambiguous error.
        var scheduleDialog = new ScheduleEntryDialog(
            [driver],
            futureWeek,
            requireShift: true,
            prefillDate: futureWeek,
            prefillShift: "MORNING",
            submitAsync: _ => throw new AuthenticationApiException("Timeout", isTimeout: true) { OutcomeUnknown = true });
        ((TextBox)scheduleDialog.FindName("NoteBox")!).Text = "Ghi chú giữ nguyên";
        var saveSchedule = (Button)scheduleDialog.FindName("SaveScheduleButton")!;
        typeof(ScheduleEntryDialog).GetMethod("Save_Click", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(scheduleDialog, [saveSchedule, new RoutedEventArgs()]);
        await Task.Delay(30);
        Assert.True(scheduleDialog.OutcomeUnknown);
        Assert.False(saveSchedule.IsEnabled);
        Assert.Equal("Ghi chú giữ nguyên", ((TextBox)scheduleDialog.FindName("NoteBox")!).Text);

        // HolidayDayOffDialog preserves holiday name & locks Save on OutcomeUnknown.
        var holidayDialog = new HolidayDayOffDialog(
            [driver],
            futureWeek,
            submitAsync: _ => throw new AuthenticationApiException("Timeout", isTimeout: true) { OutcomeUnknown = true });
        ((TextBox)holidayDialog.FindName("HolidayNameBox")!).Text = "Tết thử nghiệm";
        var saveHoliday = (Button)holidayDialog.FindName("SaveScheduleButton")!;
        typeof(HolidayDayOffDialog).GetMethod("Save_Click", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(holidayDialog, [saveHoliday, new RoutedEventArgs()]);
        await Task.Delay(30);
        Assert.True(holidayDialog.OutcomeUnknown);
        Assert.False(saveHoliday.IsEnabled);
        Assert.Equal("Tết thử nghiệm", ((TextBox)holidayDialog.FindName("HolidayNameBox")!).Text);

        // DriverEditorWindow preserves fields & locks Save on OutcomeUnknown.
        var vt = new VehicleTypeOptionResponse(1, "VAN_1T", "Xe 1T", 1000m, 10m);
        var driverDialog = new DriverEditorWindow(
            [vt],
            null,
            submitAsync: _ => throw new AuthenticationApiException("500", HttpStatusCode.InternalServerError) { OutcomeUnknown = true });
        driverDialog.FullNameBox.Text = "Nguyễn Văn A";
        driverDialog.PhoneBox.Text = "0901234567";
        driverDialog.EmailBox.Text = "nguyenvana@example.com";
        driverDialog.LicenseBox.Text = "012345678901";
        driverDialog.VehicleTypeBox.SelectedValue = "1";
        driverDialog.LicenseExpiryBox.SelectedDate = DateTime.UtcNow.AddYears(2).Date;
        driverDialog.LicenseExpiryBox.Text = DateTime.UtcNow.AddYears(2).ToString("dd/MM/yyyy");
        typeof(DriverEditorWindow).GetMethod("Save_Click", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(driverDialog, [driverDialog.SaveDriverButton, new RoutedEventArgs()]);
        await Task.Delay(30);
        Assert.True(driverDialog.OutcomeUnknown);
        Assert.False(driverDialog.SaveDriverButton.IsEnabled);
        Assert.Equal("Nguyễn Văn A", driverDialog.FullNameBox.Text);

        // RegularCustomerViewModel locks mutations on unexpected exception in DeactivateAddressAsync / DeactivateTemplateAsync.
        var session = new AuthenticationSession();
        session.Set(new LoginResponse(1, "admin", "Admin", "tok", DateTimeOffset.UtcNow.AddHours(1), "ref", DateTimeOffset.UtcNow.AddDays(1), false));
        var customerItem = new CustomerLookupItem(1, "C1", "Customer 1", true, "0901234567", "c1@test.com", true);
        var addressItem = new SavedAddressResponse(10, 1, "Addr", "Addr", 10.77m, 106.69m, DateTimeOffset.UtcNow, "Contact", "0901234567", "CUSTOMER", null, true, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);
        var templateItem = new OrderTemplateSummaryResponse(20, 1, "T1", "Tpl", 1, "Xe 1T", false, 1, 1, 100m, true, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var vm = new RegularCustomerViewModel(new ThrowingRegularApi(), new StubCustomerApi(), session)
        {
            SelectedCustomer = customerItem,
            SelectedAddress = addressItem,
            SelectedTemplate = templateItem
        };
        await vm.DeactivateAddressAsync();
        Assert.True(vm.OutcomeUnknownLock);
        Assert.False(vm.CanMutate);

        var vm2 = new RegularCustomerViewModel(new ThrowingRegularApi(), new StubCustomerApi(), session)
        {
            SelectedCustomer = customerItem,
            SelectedAddress = addressItem,
            SelectedTemplate = templateItem
        };
        await vm2.DeactivateTemplateAsync();
        Assert.True(vm2.OutcomeUnknownLock);
        Assert.False(vm2.CanMutate);

        // SettingsView locks SaveButton (_stale = true) on 5xx / null status and unlocks after reload.
        var settingsApi = new StubSettingsApi();
        var settingsView = new SettingsView(settingsApi, confirm: _ => true);
        typeof(SettingsView).GetField("_lifetime", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(settingsView, new CancellationTokenSource());
        var settingsCts = (CancellationTokenSource)typeof(SettingsView).GetField("_lifetime", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(settingsView)!;
        typeof(SettingsView).GetField("_activeToken", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(settingsView, settingsCts.Token);
        await (Task)typeof(SettingsView).GetMethod("LoadAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(settingsView, [settingsCts.Token])!;
        var dirtyField = typeof(SettingsView).GetField("_dirty", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var validField = typeof(SettingsView).GetField("_valid", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var staleField = typeof(SettingsView).GetField("_stale", BindingFlags.NonPublic | BindingFlags.Instance)!;
        dirtyField.SetValue(settingsView, true);
        validField.SetValue(settingsView, true);
        typeof(SettingsView).GetMethod("UpdateActions", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(settingsView, null);
        Assert.True(settingsView.SaveButton.IsEnabled);

        settingsApi.UpdateError = new SystemSettingsApiException("500", statusCode: HttpStatusCode.InternalServerError);
        typeof(SettingsView).GetMethod("Save_Click", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(settingsView, [settingsView.SaveButton, new RoutedEventArgs()]);
        await Task.Delay(30);
        Assert.True((bool)staleField.GetValue(settingsView)!);
        Assert.False(settingsView.SaveButton.IsEnabled);

        await (Task)typeof(SettingsView).GetMethod("LoadAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(settingsView, [settingsCts.Token])!;
        Assert.False((bool)staleField.GetValue(settingsView)!);
        settingsCts.Dispose();
    });

    private sealed class StubSettingsApi : ISystemSettingsApiClient
    {
        public SystemSettingsApiException? UpdateError { get; set; }

        public Task<SystemSettingsResponse> ReadAsync(CancellationToken ct = default) =>
            Task.FromResult(new SystemSettingsResponse(new SystemSettingsData(), 1, DateTimeOffset.UtcNow));

        public Task<SystemSettingsResponse> UpdateAsync(UpdateSystemSettingsRequest input, CancellationToken ct = default) =>
            UpdateError is not null
                ? Task.FromException<SystemSettingsResponse>(UpdateError)
                : Task.FromResult(new SystemSettingsResponse(input.Values, input.Version + 1, DateTimeOffset.UtcNow));

        public Task<SystemInfoResponse> InfoAsync(CancellationToken ct = default) =>
            Task.FromResult(new SystemInfoResponse([], []));

        public Task<DocumentDefaults> DefaultsAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class StubCustomerApi : ICustomerApiClient
    {
        public Task<IReadOnlyList<CustomerLookupItem>> LookupAsync(string? search, CancellationToken token = default) => Task.FromResult<IReadOnlyList<CustomerLookupItem>>([]);
        public Task<IReadOnlyList<CustomerResponse>> GetListAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<CustomerResponse>>([]);
        public Task<CreateCustomerResponse> CreateAsync(CreateCustomerRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CustomerResponse> UpdateAsync(long id, UpdateCustomerRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SendVerificationEmailAsync(long id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeactivateAsync(long id, long rowVersion, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class ThrowingRegularApi : IRegularCustomerApiClient
    {
        public Task<IReadOnlyList<FrameworkAgreementResponse>> GetAgreementsAsync(long? customerId = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<FrameworkAgreementResponse?> GetActiveAgreementAsync(long customerId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<FrameworkAgreementResponse> CreateAgreementAsync(CreateFrameworkAgreementRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<FrameworkAgreementResponse> UpdateAgreementAsync(long id, UpdateFrameworkAgreementRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<FrameworkAgreementResponse> ActivateAgreementAsync(long id, long rowVersion, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<FrameworkAgreementResponse> SuspendAgreementAsync(long id, long rowVersion, string reason, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<FrameworkAgreementResponse> ResumeAgreementAsync(long id, long rowVersion, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<FrameworkAgreementResponse> TerminateAgreementAsync(long id, long rowVersion, string reason, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<FrameworkAgreementResponse> MarkAgreementExpiredAsync(long id, long rowVersion, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<SavedAddressResponse>> GetSavedAddressesAsync(long customerId, bool includeInactive = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SavedAddressResponse> CreateSavedAddressAsync(long customerId, UpsertSavedAddressRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SavedAddressResponse> UpdateSavedAddressAsync(long customerId, long addressId, UpsertSavedAddressRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeactivateSavedAddressAsync(long customerId, long addressId, long rowVersion, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected failure");
        public Task<RequestLocationConfirmationResponse> IssueSavedAddressLocationConfirmationAsync(long customerId, long addressId, Guid clientKey, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<OrderTemplateSummaryResponse>> GetTemplatesAsync(long customerId, bool includeInactive = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OrderTemplateDetailResponse> GetTemplateByIdAsync(long customerId, long templateId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OrderTemplateDetailResponse> CreateTemplateAsync(long customerId, UpsertOrderTemplateRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OrderTemplateDetailResponse> UpdateTemplateAsync(long customerId, long templateId, UpsertOrderTemplateRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeactivateTemplateAsync(long customerId, long templateId, long rowVersion, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected failure");
        public Task<IReadOnlyList<RoutePricingVehicle>> GetRoutePricingVehiclesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
