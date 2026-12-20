using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Staff;

namespace Logistics.Admin.Wpf.Tests.Staff;

public sealed class StaffWorkspaceClientTests
{
    [Fact]
    public void Review_filters_are_available_in_staff_workspace_without_changing_admin_filter_options()
    {
        using var http = new HttpClient { BaseAddress = new("https://fixture.invalid/") };
        var staff = Session();
        var staffQuotes = new Logistics.Admin.Wpf.ViewModels.QuotationListViewModel(new QuotationApiClient(http, staff), staff);
        var staffContracts = new Logistics.Admin.Wpf.ViewModels.ContractListViewModel(new ContractApiClient(http, staff), staff);
        Assert.Contains(staffQuotes.StatusOptions, option => option.Code == "REVIEW_Returned");
        Assert.Contains(staffContracts.ReviewStatusOptions, option => option.Code == "REVIEW_Returned");
        var adminQuotes = new Logistics.Admin.Wpf.ViewModels.QuotationListViewModel(new QuotationApiClient(http, staff));
        var adminContracts = new Logistics.Admin.Wpf.ViewModels.ContractListViewModel(new ContractApiClient(http, staff));
        Assert.DoesNotContain(adminQuotes.StatusOptions, option => option.Code?.StartsWith("REVIEW_", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(adminContracts.ReviewStatusOptions, option => option.Code?.StartsWith("REVIEW_", StringComparison.Ordinal) == true);
    }

    private static AuthenticationSession Session()
    {
        var session = new AuthenticationSession();
        session.Set(new(41, "fixture-staff", "Staff", "fixture-access", DateTimeOffset.UtcNow.AddMinutes(15), "fixture-refresh", DateTimeOffset.UtcNow.AddDays(1), false));
        return session;
    }

    [Fact]
    public async Task Workspace_reads_use_the_current_staff_session_and_never_signalr()
    {
        using var http = new HttpClient(new Handler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/staff/workspace/notifications", request.RequestUri!.AbsolutePath);
            Assert.Equal("fixture-access", request.Headers.Authorization?.Parameter);
            Assert.Null(request.Content);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new StaffNotificationResponse(0, [])) });
        })) { BaseAddress = new("https://fixture.invalid/") };
        Assert.Empty((await new StaffWorkspaceApiClient(http, Session()).NotificationsAsync(default)).Items);
    }

    [Fact]
    public async Task A_response_from_a_logged_out_session_cannot_be_shown()
    {
        var completion = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = Session();
        using var http = new HttpClient(new Handler((_, _) => completion.Task)) { BaseAddress = new("https://fixture.invalid/") };
        var task = new StaffWorkspaceApiClient(http, session).NotificationsAsync(default);
        session.Clear();
        completion.SetResult(new(HttpStatusCode.OK) { Content = JsonContent.Create(new StaffNotificationResponse(1, [])) });
        await Assert.ThrowsAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public async Task Read_commands_are_not_replayed_and_do_not_accept_private_server_text()
    {
        var calls = 0;
        using var http = new HttpClient(new Handler((request, _) =>
        {
            calls++;
            Assert.True(request.Options.TryGetValue(AuthenticatedHttpHandler.NoReplay, out var noReplay) && noReplay);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("private database stack") });
        })) { BaseAddress = new("https://fixture.invalid/") };
        var error = await Assert.ThrowsAsync<AuthenticationApiException>(() => new StaffWorkspaceApiClient(http, Session()).ReadAsync(new(All: true), default));
        Assert.DoesNotContain("private database", error.Message);
        Assert.Equal(1, calls);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }
}
