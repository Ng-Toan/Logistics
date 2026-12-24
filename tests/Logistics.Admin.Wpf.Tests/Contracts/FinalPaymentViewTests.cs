using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Contracts;
using static Logistics.Admin.Wpf.Tests.RedeliveryWorkflowTests;

namespace Logistics.Admin.Wpf.Tests;

public sealed class FinalPaymentViewTests
{
    private static readonly DateTimeOffset MailTimestamp = new(2026, 12, 9, 2, 9, 0, TimeSpan.Zero);
    private static readonly object First = new { requestId = 41, requestCode = "REQ-41", contractNumber = "CON-41",
        customerName = "Khách kiểm thử", totalAmount = 100_000m, state = "pending" };
    private static readonly object Second = new { requestId = 42, requestCode = "REQ-42", contractNumber = "CON-42",
        customerName = "Khách thứ hai", totalAmount = 100_000m, state = "waiting" };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> serve) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => serve(request, token);
    }

    private static HttpResponseMessage Ok(object? data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };
    private static Task<HttpResponseMessage> Json(object? data) => Task.FromResult(Ok(data));
    private static bool List(HttpRequestMessage request) => request.RequestUri!.AbsolutePath.EndsWith("/final-payments", StringComparison.Ordinal);
    private static T Named<T>(FinalPaymentView view, string name) where T : class => (T)view.FindName(name)!;
    private static string Label(FinalPaymentView view, string name) => Named<TextBlock>(view, name).Text;
    private static void Click(FinalPaymentView view, string name) => Named<Button>(view, name)
        .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));

    private static object Detail(long id = 41, bool paid = false, bool pending = true, bool emailAllowed = true,
        string? emailBlock = null, bool providerCollected = false, bool emailSent = false, bool missingVersion = false,
        decimal amount = 70_000m) => new
    {
        evidence = new { rootRequestId = id, rootRequestCode = $"REQ-{id}", rootStatus = paid ? "CLOSED" : "COMPLETED",
            rootStarted = true, rootObligationsComplete = true, rootTripsCompleted = true, currentContractActive = true,
            rootRowVersion = missingVersion ? 0 : 13, currentContractId = id + 100, basis = "fixture" },
        contract = new { id = id + 100, contractNumber = $"CON-{id}", customerName = id == 41 ? "Khách kiểm thử" : "Khách thứ hai",
            email = "fixture@example.invalid", totalAmount = 100_000m, depositAmount = 30_000m },
        depositPaid = 30_000m, remaining = paid ? 0 : amount, canRecordManual = !paid,
        canSendEmail = !paid && emailAllowed, canCheckVnPay = pending, emailBlockedReason = emailBlock,
        history = paid
            ? new[] { new { provider = "MANUAL", expectedAmount = 70_000m, paidAmount = 70_000m, purpose = "FinalPayment",
                status = "Success", paidAt = MailTimestamp, confirmedByAccountId = 7 } }
            : Array.Empty<object>(),
        emails = emailSent ? new[] { new { recipient = "fixture@example.invalid", state = "SENT", createdAt = MailTimestamp } }
            : Array.Empty<object>(),
        providerEvents = providerCollected ? new[] { new { source = "IPN", providerCollected = true,
            amount = 70_000m, receivedAt = MailTimestamp } } : Array.Empty<object>()
    };

    private static async Task WaitFor(Func<bool> ready)
    {
        for (var i = 0; i < 80; i++)
        {
            await Idle();
            if (ready()) return;
            await Task.Delay(10);
        }
        Assert.True(ready());
    }

    private static async Task WithView(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> serve,
        Func<FinalPaymentView, Window, Task> test, Func<string, bool>? confirm = null)
    {
        using var http = new HttpClient(new Handler(serve)) { BaseAddress = new Uri("https://fixture.invalid/") };
        var view = new FinalPaymentView(http, new AuthenticationSession(), confirm);
        var window = new Window { Content = view, Width = 780, Height = 555, ShowInTaskbar = false };
        try
        {
            window.Show();
            await Idle();
            await test(view, window);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void PaymentPanesSwitchAt960AndKeepTheListUsableWhenStacked() => TripPlanningWorkflowTests.Sta(async () =>
    {
        await WithView((request, _) => List(request) ? Json(new[] { First, Second }) : Json(Detail()), async (view, window) =>
        {
            window.Width = 1200;
            window.Height = 670;
            await WaitFor(() => Named<TabControl>(view, "DetailTabs").Visibility == Visibility.Visible);

            var pane = Named<Border>(view, "DetailPane");
            var list = Named<Border>(view, "ListPane");
            var grid = Named<DataGrid>(view, "PaymentsGrid");
            var actions = Named<Border>(view, "ActionPane");
            foreach (var width in new[] { 959, 960, 1050, 850 })
            {
                view.Width = width;
                window.UpdateLayout();
                await Idle();

                var wide = width >= 960;
                Assert.Equal(wide ? 0 : 1, Grid.GetRow(pane));
                Assert.Equal(wide ? 1 : 0, Grid.GetColumn(pane));
                Assert.True(list.ActualHeight >= 190);
                Assert.True(grid.ActualHeight >= 150);
                Assert.InRange(actions.TranslatePoint(new Point(0, actions.ActualHeight), view).Y, 0, view.ActualHeight + 1);
            }
        });
    });

    [Fact]
    public void SearchEnterClearAndFilterUseLatestResponseAndKeepSelectionOnReload() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var old = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken superseded = default;
        await WithView((request, token) =>
        {
            if (!List(request)) return Json(Detail(request.RequestUri!.AbsolutePath.EndsWith("/42") ? 42 : 41));
            var query = request.RequestUri!.Query;
            if (query.Contains("search=slow"))
            {
                superseded = token;
                oldStarted.SetResult();
                return old.Task;
            }
            return Json(query.Contains("search=second") || query.Contains("state=waiting") ? new[] { Second } : new[] { First, Second });
        }, async (view, window) =>
        {
            var grid = Named<DataGrid>(view, "PaymentsGrid");
            var search = Named<TextBox>(view, "SearchBox");
            await WaitFor(() => Label(view, "IdentityTitle").Contains("REQ-41"));
            search.Text = "slow";
            search.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, Key.Enter)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            await oldStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
            search.Text = "second";
            Click(view, "SearchButton");
            await WaitFor(() => Label(view, "IdentityTitle").Contains("REQ-42"));
            Assert.True(superseded.IsCancellationRequested);
            old.TrySetResult(Ok(new[] { First }));
            await Idle();
            Assert.Single(grid.Items);
            Assert.Contains("REQ-42", Label(view, "IdentityTitle"));

            search.Text = "second";
            Click(view, "SearchButton");
            await WaitFor(() => grid.Items.Count == 1);
            search.Clear();
            await WaitFor(() => grid.Items.Count == 2);

            Click(view, "ClearButton");
            await WaitFor(() => grid.Items.Count == 2 && Label(view, "IdentityTitle").Contains("REQ-42"));
            Assert.Equal("", search.Text);
            var filter = Named<ComboBox>(view, "StatusFilter");
            await WorkspaceChoiceFilterAssertions.OpensFromFullSurface(filter);
            filter.SelectedValue = "waiting";
            await WaitFor(() => grid.Items.Count == 1 && Label(view, "IdentityTitle").Contains("REQ-42"));
            Click(view, "ReloadButton");
            await WaitFor(() => Named<TabControl>(view, "DetailTabs").Visibility == Visibility.Visible);
            Assert.Equal("waiting", filter.SelectedValue);
            Assert.Contains("REQ-42", Label(view, "IdentityTitle"));
        });
    });

    [Fact]
    public void LateDetailNeverOverridesNewSelectionOrEnablesAnOldCommand() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var old = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken previous = default;
        await WithView((request, token) =>
        {
            if (List(request)) return Json(new[] { First, Second });
            if (request.RequestUri!.AbsolutePath.EndsWith("/42")) return Json(Detail(42, paid: true, pending: false));
            previous = token;
            return old.Task;
        }, async (view, _) =>
        {
            var grid = Named<DataGrid>(view, "PaymentsGrid");
            await WaitFor(() => grid.Items.Count == 2 && previous.CanBeCanceled);
            Assert.Contains("Đang tải", Label(view, "DetailPlaceholder"));
            Assert.False(Named<Button>(view, "ManualButton").IsEnabled);
            grid.SelectedIndex = 1;
            await WaitFor(() => Label(view, "IdentityTitle").Contains("REQ-42"));
            Assert.True(previous.IsCancellationRequested);
            old.TrySetResult(Ok(Detail()));
            await Idle();
            Assert.Contains("REQ-42", Label(view, "IdentityTitle"));
            Assert.Equal("0 VND", Label(view, "RemainingAmount"));
            Assert.False(Named<Button>(view, "ManualButton").IsEnabled);
        });
    });

    [Fact]
    public void PendingCanBeRecordedAfterQueryFailureAndBusyBlocksOtherActions() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paid = false;
        var writes = 0;
        var checks = 0;
        string? confirmation = null;
        await WithView(async (request, token) =>
        {
            if (List(request))
                return Ok(paid && request.RequestUri!.Query.Contains("state=pending") ? Array.Empty<object>() : new[] { First });
            if (request.Method == HttpMethod.Get) return Ok(Detail(paid: paid, providerCollected: paid));
            Assert.True(request.Options.TryGetValue(AuthenticatedHttpHandler.NoReplay, out var noReplay) && noReplay);
            if (request.RequestUri!.AbsolutePath.EndsWith("/reconcile"))
            {
                checks++;
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = JsonContent.Create(new { detail = "raw token forbidden" }) };
            }
            Assert.EndsWith("/manual", request.RequestUri.AbsolutePath);
            writes++;
            await hold.Task.WaitAsync(token);
            paid = true;
            throw new HttpRequestException("raw exception forbidden");
        }, async (view, window) =>
        {
            var manual = Named<Button>(view, "ManualButton");
            var filter = Named<ComboBox>(view, "StatusFilter");
            await WaitFor(() => manual.IsEnabled);
            filter.SelectedValue = "pending";
            await WaitFor(() => manual.IsEnabled);
            Click(view, "CheckButton");
            await WaitFor(() => Label(view, "ActionMessage").Contains("Chưa xác minh được"));
            Assert.DoesNotContain("raw", Label(view, "ActionMessage"));
            Assert.True(manual.IsEnabled);
            Click(view, "ManualButton");
            Assert.Equal(1, writes);
            Assert.Equal("Đang ghi nhận thanh toán…", Label(view, "ActionMessage"));
            Assert.False(manual.IsEnabled);
            Assert.False(Named<Button>(view, "EmailButton").IsEnabled);
            Assert.False(Named<Button>(view, "CheckButton").IsEnabled);
            Click(view, "ManualButton");
            Click(view, "CheckButton");
            Assert.Equal(1, writes);
            Assert.Equal(1, checks);
            hold.SetResult();
            await WaitFor(() => Label(view, "DetailStatus").Contains("đã rời bộ lọc") &&
                Label(view, "ActionMessage").Contains("Không nhận được kết quả chắc chắn"));
            Assert.Equal("pending", filter.SelectedValue);
            Assert.Equal("0 VND", Label(view, "RemainingAmount"));
            Assert.Contains("Có khoản VNPay cần đối soát", Label(view, "FinalState"));
            Assert.DoesNotContain("raw", Label(view, "ActionMessage"));
            Assert.False(manual.IsEnabled);
            Assert.Contains("REQ-41", confirmation);
            Assert.Contains("CON-41", confirmation);
            Assert.Contains("Khách kiểm thử", confirmation);
            Assert.Contains("70.000 VND", confirmation);
            window.Height = 535;
            await Idle();
            var bottom = Named<Border>(view, "ActionPane").TranslatePoint(new Point(), view).Y + Named<Border>(view, "ActionPane").ActualHeight;
            Assert.True(bottom <= view.ActualHeight);
        }, prompt => { confirmation = prompt; return true; });
    });

    [Fact]
    public void RetryAfterLostResponseRetainsCommandForTheSameSnapshot() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var ids = new List<Guid>();
        await WithView(async (request, token) =>
        {
            if (List(request)) return Ok(new[] { First });
            if (request.Method == HttpMethod.Get) return Ok(Detail(paid: ids.Count == 2));
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
            ids.Add(body.GetProperty("commandId").GetGuid());
            throw new HttpRequestException();
        }, async (view, _) =>
        {
            var manual = Named<Button>(view, "ManualButton");
            await WaitFor(() => manual.IsEnabled);
            Click(view, "ManualButton");
            await WaitFor(() => ids.Count == 1 && manual.IsEnabled);
            Click(view, "ManualButton");
            await WaitFor(() => ids.Count == 2 && Label(view, "RemainingAmount") == "0 VND");
            Assert.Equal(ids[0], ids[1]);
            Assert.False(manual.IsEnabled);
        }, _ => true);
    });

    [Fact]
    public void EmailConfirmationShowsRecipientAndMailAcceptanceDoesNotMarkPaymentPaid() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var accepted = false;
        string? confirmation = null;
        await WithView(async (request, token) =>
        {
            if (List(request)) return Ok(new[] { First });
            if (request.Method == HttpMethod.Get) return Ok(Detail(emailSent: accepted));
            Assert.EndsWith("/email", request.RequestUri!.AbsolutePath);
            var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
            Assert.Equal("fixture@example.invalid", payload.GetProperty("recipient").GetString());
            Assert.True(request.Options.TryGetValue(AuthenticatedHttpHandler.NoReplay, out var value) && value);
            accepted = true;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }, async (view, _) =>
        {
            await WaitFor(() => Named<Button>(view, "EmailButton").IsEnabled);
            Click(view, "EmailButton");
            await WaitFor(() => Label(view, "ActionMessage").Contains("Máy chủ email đã chấp nhận thư."));
            Assert.Contains("REQ-41", confirmation);
            Assert.Contains("CON-41", confirmation);
            Assert.Contains("Khách kiểm thử", confirmation);
            Assert.Contains("70.000 VND", confirmation);
            Assert.Contains("fixture@example.invalid", confirmation);
            Assert.Equal("70.000 VND", Label(view, "RemainingAmount"));
            Assert.Single(Named<DataGrid>(view, "EmailHistoryGrid").Items);
            Assert.True(Named<Button>(view, "ManualButton").IsEnabled);
        }, prompt => { confirmation = prompt; return true; });
    });

    [Fact]
    public void EmailPolicyAndMissingWriteBasisAreReflectedWithoutClientSideGuesses() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var missing = false;
        await WithView((request, _) => List(request) ? Json(new[] { First }) :
            Json(Detail(emailAllowed: false, emailBlock: "Chưa có PDF chính thức của hợp đồng đã ký.", missingVersion: missing)),
            async (view, _) =>
            {
                await WaitFor(() => Named<Button>(view, "ManualButton").IsEnabled);
                Assert.Contains("PDF chính thức", Label(view, "EmailBlock"));
                Assert.False(Named<Button>(view, "EmailButton").IsEnabled);
                missing = true;
                Click(view, "ReloadButton");
                await WaitFor(() => Named<TabControl>(view, "DetailTabs").IsVisible);
                Assert.False(Named<Button>(view, "ManualButton").IsEnabled);
            });
    });

    [Fact]
    public void ManualConfirmationShowsTheExactBackendAmountWithoutRounding() => TripPlanningWorkflowTests.Sta(async () =>
    {
        string? confirmation = null;
        await WithView((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return List(request) ? Json(new[] { First }) : Json(Detail(amount: 5123.45m));
        }, async (view, _) =>
        {
            var manual = Named<Button>(view, "ManualButton");
            await WaitFor(() => manual.IsEnabled);
            Assert.Equal("5.123,45 VND", Label(view, "RemainingAmount"));
            Click(view, "ManualButton");
            Assert.Contains("5.123,45 VND", confirmation);
            Assert.True(manual.IsEnabled);
        }, prompt => { confirmation = prompt; return false; });
    });

    [Fact]
    public void MissingDetailAndConnectionErrorHaveSafeFeedbackAndKeepList() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var fail = false;
        await WithView((request, _) =>
        {
            if (fail) throw new HttpRequestException("token must not be shown");
            return List(request) ? Json(new[] { First }) : Json(new { evidence = (object?)null, contract = (object?)null });
        }, async (view, _) =>
        {
            await WaitFor(() => Label(view, "DetailPlaceholder").Contains("Không tải được chi tiết"));
            Assert.False(Named<Button>(view, "ManualButton").IsEnabled);
            fail = true;
            Click(view, "ReloadButton");
            await WaitFor(() => Label(view, "ListStatus").Contains("Không tải được"));
            Assert.Single(Named<DataGrid>(view, "PaymentsGrid").Items);
            Assert.DoesNotContain("token", Label(view, "ListStatus"));
        });
    });
}
