using System.Net;
using System.Net.Http;
using System.Reflection;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Authentication;
using Microsoft.Extensions.Configuration;

namespace Logistics.Admin.Wpf.Tests;

public sealed class RealtimeRefreshTests
{
    private static LoginResponse Login(string access = "new-access", string refresh = "new-refresh", double minutes = 10) =>
        new(1, "test-admin", "Admin", access, DateTimeOffset.UtcNow.AddMinutes(minutes), refresh, DateTimeOffset.UtcNow.AddDays(1), false);

    // Instantiate the application's actual session without widening its public API.
    private static IAuthenticationSession Session() => (IAuthenticationSession)Activator.CreateInstance(
        typeof(RealtimeTrackingClient).Assembly.GetType("Logistics.Admin.Wpf.Services.AuthenticationSession", throwOnError: true)!)!;

    private static RealtimeTrackingClient Realtime(IAuthenticationSession session, AuthenticationRefreshCoordinator coordinator) =>
        new(session, coordinator, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Api:BaseUrl"] = "https://api.example.invalid/" }).Build());

    // Invoke the exact AccessTokenProvider used by HubConnection; no network is opened.
    private static Task<string?> Token(RealtimeTrackingClient realtime) => (Task<string?>)typeof(RealtimeTrackingClient)
        .GetMethod("GetAccessTokenAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(realtime, null)!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HttpAndRealtime_ShareOneRefresh(bool realtimeFirst)
    {
        var session = Session();
        session.Set(Login("old-access", "old-refresh", minutes: -1));
        var auth = new PendingAuth();
        var coordinator = new AuthenticationRefreshCoordinator(session, auth);
        await using var realtime = Realtime(session, coordinator);
        using var http = new HttpClient(new AuthenticatedHttpHandler(coordinator) { InnerHandler = new Transport() });
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.example.invalid/api/tracking");
        request.Headers.Authorization = new("Bearer", "old-access");
        Task<string?> realtimeToken;
        Task<HttpResponseMessage> httpResponse;
        if (realtimeFirst) { realtimeToken = Token(realtime); httpResponse = http.SendAsync(request); }
        else { httpResponse = http.SendAsync(request); realtimeToken = Token(realtime); }
        Assert.Equal(1, auth.Calls);
        Assert.False(realtimeToken.IsCompleted);
        Assert.False(httpResponse.IsCompleted);
        auth.Result.SetResult(Login());
        Assert.Equal("new-access", await realtimeToken.WaitAsync(TimeSpan.FromSeconds(5)));
        using var response = await httpResponse.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("new-refresh", session.RefreshToken);
        Assert.Equal(1, auth.Calls);
        Assert.Equal("new-access", await Token(realtime));
        Assert.Equal(1, auth.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealtimeNearExpiryRefresh_DoesNotOverwriteNewLoginOrLogout(bool logout)
    {
        var session = Session();
        session.Set(Login("old-access", "old-refresh", minutes: .5));
        var auth = new PendingAuth();
        var coordinator = new AuthenticationRefreshCoordinator(session, auth);
        await using var realtime = Realtime(session, coordinator);
        var token = Token(realtime);
        Assert.Equal(1, auth.Calls);
        if (logout) session.Clear();
        else session.Set(Login("other-login", "other-refresh"));
        auth.Result.SetResult(Login());
        Assert.Equal(logout ? null : "other-login", await token.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(logout ? null : "other-refresh", session.RefreshToken);
    }

    [Fact]
    public async Task ValidNearExpiryAccessWithoutRefresh_IsStillUsable()
    {
        var session = Session();
        session.Set(Login("access-only", minutes: .5) with { RefreshToken = null, RefreshTokenExpiresAt = null });
        var auth = new PendingAuth();
        await using var realtime = Realtime(session, new AuthenticationRefreshCoordinator(session, auth));
        Assert.Equal("access-only", await Token(realtime));
        Assert.Equal(0, auth.Calls);
    }

    [Fact]
    public async Task DisposingRealtime_CancelsItsWaiterButHttpRefreshCompletes()
    {
        var session = Session();
        session.Set(Login("old-access", "old-refresh", minutes: -1));
        var auth = new PendingAuth();
        var coordinator = new AuthenticationRefreshCoordinator(session, auth);
        var realtime = Realtime(session, coordinator);
        try
        {
            var token = Token(realtime);
            using var http = new HttpClient(new AuthenticatedHttpHandler(coordinator) { InnerHandler = new Transport() });
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.example.invalid/api/tracking");
            request.Headers.Authorization = new("Bearer", "old-access");
            var responseTask = http.SendAsync(request);
            await realtime.DisposeAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => token);
            Assert.False(auth.Cancellation.IsCancellationRequested);
            auth.Result.SetResult(Login());
            using var response = await responseTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(1, auth.Calls);
            Assert.Equal("new-refresh", session.RefreshToken);
        }
        finally
        {
            auth.Result.TrySetResult(Login());
            await realtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task Staff_refresh_rejection_clears_session()
    {
        var session = Session();
        session.Set(Login("old-access", "old-refresh", minutes: -1) with { Role = "Staff" });
        session.Update(new(1, "fixture", "Staff", false) { StaffWorkflowEnabled = true });
        var auth = new PendingAuth();
        var coordinator = new AuthenticationRefreshCoordinator(session, auth);
        var refresh = coordinator.GetTokenAsync("old-access", false, default);
        auth.Result.SetException(new AuthenticationApiException("Tài khoản bị khóa.", HttpStatusCode.Unauthorized));
        Assert.Null(await refresh);
        Assert.False(session.IsAuthenticated);
        Assert.Null(session.AccountId);
        Assert.Null(session.RefreshToken);
        Assert.False(session.StaffWorkflowEnabled);
    }
    [Theory]
    [InlineData("Admin")]
    [InlineData("Staff")]
    public async Task Wpf_login_uses_workspace_endpoint_and_authoritative_session_role(string role)
    {
        var session = Session();
        var api = new LoginAuth(role);
        var vm = new Logistics.Admin.Wpf.ViewModels.LoginViewModel(api, session, new TestPreferences())
            { Username = "fixture", Password = "synthetic-fixture-only" };
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.AuthenticationCompleted += (_, temporary) => done.TrySetResult(temporary);
        vm.LoginCommand.Execute(null);
        Assert.False(await done.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, api.WorkspaceLogins);
        Assert.Equal(role, session.Role);
        Assert.True(session.StaffWorkflowEnabled);
    }

    private sealed class TestPreferences : IUserPreferences
    {
        public string? RememberedUsername => null;
        public void SaveUsername(string? username) { }
    }

    private sealed class LoginAuth(string role) : IAuthenticationApiClient
    {
        public int WorkspaceLogins { get; private set; }
        public Task<LoginResponse> LoginWorkspaceAsync(LoginRequest request, CancellationToken cancellationToken = default)
        {
            WorkspaceLogins++;
            return Task.FromResult(Login() with { Role = role });
        }
        public Task<LoginResponse> LoginAdminAsync(LoginRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CurrentUserResponse> GetCurrentUserAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new CurrentUserResponse(1, "fixture", role, false) { StaffWorkflowEnabled = true });
        public Task<LoginResponse> RefreshAsync(string refreshToken, string? deviceName = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LoginResponse> ChangeTemporaryPasswordAsync(ChangePasswordRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ChangePasswordAsync(ChangePasswordRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task LogoutAsync(string refreshToken, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
    private sealed class Transport : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("new-access", request.Headers.Authorization?.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class PendingAuth : IAuthenticationApiClient
    {
        public int Calls;
        public CancellationToken Cancellation;
        public TaskCompletionSource<LoginResponse> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<LoginResponse> RefreshAsync(string refreshToken, string? deviceName = null, CancellationToken cancellationToken = default)
        {
            Assert.Equal("old-refresh", refreshToken);
            Interlocked.Increment(ref Calls);
            Cancellation = cancellationToken;
            return Result.Task;
        }
        public Task<LoginResponse> LoginAdminAsync(LoginRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LoginResponse> ChangeTemporaryPasswordAsync(ChangePasswordRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ChangePasswordAsync(ChangePasswordRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task LogoutAsync(string refreshToken, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CurrentUserResponse> GetCurrentUserAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
