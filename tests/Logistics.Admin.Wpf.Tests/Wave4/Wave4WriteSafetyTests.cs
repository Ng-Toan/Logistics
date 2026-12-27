using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Contracts;
using Logistics.Admin.Wpf.Views.Drivers;
using Logistics.Admin.Wpf.Views.Payroll;
using Logistics.Admin.Wpf.Views.Quotes;
using Logistics.Admin.Wpf.Views.Staff;
using Logistics.Admin.Wpf.Views.Trips;
using Logistics.Contracts.Contracts;
using Logistics.Contracts.Payroll;
using Logistics.Contracts.Quotations;
using Logistics.Contracts.Staff;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Tests.Wave4;

public sealed class Wave4WriteSafetyTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Requests.Add(request);
            return send(request, ct);
        }
    }

    private static Task Idle() => RedeliveryWorkflowTests.Idle();

    private static AuthenticationSession AdminSession(bool workflowEnabled = true)
    {
        var session = new AuthenticationSession();
        session.Set(new(
            1,
            "admin-fixture",
            "Admin",
            "token-fixture",
            DateTimeOffset.UtcNow.AddMinutes(30),
            "refresh-fixture",
            DateTimeOffset.UtcNow.AddDays(1),
            false));
        session.Update(new(1, "admin-fixture", "Admin", false)
        {
            StaffWorkflowEnabled = workflowEnabled
        });
        return session;
    }

    private static AuthenticationSession EmptySession() => new();

    [Fact]
    public async Task PreSend_auth_rejection_never_sends_and_never_sets_OutcomeUnknown()
    {
        var handler = new StubHandler((_, _) => throw new InvalidOperationException("Should not send."));
        using var http = new HttpClient(handler) { BaseAddress = new("https://fixture.invalid/") };
        var empty = EmptySession();

        var staffEx = await Assert.ThrowsAsync<AuthenticationApiException>(
            () => new StaffAccountsApiClient(http, empty).LockAsync(1, "Lý do"));
        var payrollEx = await Assert.ThrowsAsync<AuthenticationApiException>(
            () => new Log37ApiClient(http, empty).PayrollCommandAsync(1, new(2026, 12, 1), "approve", new PayrollVersionCommand(1, null)));
        var quoteEx = await Assert.ThrowsAsync<AuthenticationApiException>(
            () => new QuotationApiClient(http, empty).ReviewAsync(1, "approve", new InternalReviewVersionRequest { RowVersion = 1 }, "key-1"));
        var contractEx = await Assert.ThrowsAsync<AuthenticationApiException>(
            () => new ContractApiClient(http, empty).WriteAsync(1, "reject", new ContractRejectionInput(1, "Lý do"), "key-2"));

        Assert.Equal(0, handler.Calls);
        foreach (var ex in new[] { staffEx, payrollEx, quoteEx, contractEx })
        {
            Assert.False(ex.OutcomeUnknown);
            Assert.Null(ex.StatusCode);
        }
    }

    [Fact]
    public async Task Get_failures_never_set_NoReplay_or_OutcomeUnknown()
    {
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>[] scenarios =
        [
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("raw stack") }),
            (_, _) => throw new TaskCanceledException("timeout"),
            (_, _) => throw new HttpRequestException("dns"),
            (_, _) => throw new IOException("socket closed"),
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{bad json", Encoding.UTF8, "application/json") })
        ];

        foreach (var scenario in scenarios)
        {
            var handler = new StubHandler(scenario);
            using var http = new HttpClient(handler) { BaseAddress = new("https://fixture.invalid/") };
            var client = new StaffAccountsApiClient(http, AdminSession());

            var ex = await Assert.ThrowsAsync<AuthenticationApiException>(() => client.ListAsync());
            Assert.False(ex.OutcomeUnknown);
            var req = Assert.Single(handler.Requests);
            Assert.False(req.Options.TryGetValue(AuthenticatedHttpHandler.NoReplay, out var noReplay) && noReplay);
            Assert.DoesNotContain("raw stack", ex.Message);
        }
    }

    [Fact]
    public async Task Mutating_methods_set_NoReplay_and_classify_uncertain_vs_deterministic_errors()
    {
        var cases = new (Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Send, bool ExpectedUnknown, HttpStatusCode? ExpectedStatus)[]
        {
            ((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"detail":"Dữ liệu sai","errors":{"Reason":["Thiếu lý do"]}}""", Encoding.UTF8, "application/json")
            }), false, HttpStatusCode.BadRequest),
            ((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
            {
                Content = new StringContent("""{"detail":"Hồ sơ đã thay đổi"}""", Encoding.UTF8, "application/json")
            }), false, HttpStatusCode.Conflict),
            ((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("Npgsql.PostgresException: secret")
            }), true, HttpStatusCode.ServiceUnavailable),
            ((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("<html>500</html>")
            }), true, HttpStatusCode.InternalServerError),
            ((_, _) => throw new TaskCanceledException("timeout"), true, null),
            ((_, _) => throw new HttpRequestException("network down"), true, null),
            ((_, _) => throw new IOException("connection reset"), true, null),
            ((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{not-json", Encoding.UTF8, "application/json")
            }), true, HttpStatusCode.OK),
            ((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("null", Encoding.UTF8, "application/json")
            }), true, HttpStatusCode.OK)
        };

        foreach (var testCase in cases)
        {
            var handler = new StubHandler(testCase.Send);
            using var http = new HttpClient(handler) { BaseAddress = new("https://fixture.invalid/") };
            var client = new QuotationApiClient(http, AdminSession());

            var ex = await Assert.ThrowsAsync<AuthenticationApiException>(
                () => client.ReviewAsync(7, "approve", new InternalReviewVersionRequest { RowVersion = 3 }, "idem-7"));

            var req = Assert.Single(handler.Requests);
            Assert.True(req.Options.TryGetValue(AuthenticatedHttpHandler.NoReplay, out var noReplay) && noReplay);
            Assert.Equal(testCase.ExpectedUnknown, ex.OutcomeUnknown);
            Assert.Equal(testCase.ExpectedStatus, ex.StatusCode);
            Assert.DoesNotContain("Npgsql", ex.Message);
            Assert.DoesNotContain("<html>", ex.Message);
            if (testCase.ExpectedStatus == HttpStatusCode.BadRequest)
            {
                Assert.NotNull(ex.ValidationErrors);
                Assert.Contains("Reason", ex.ValidationErrors!.Keys);
            }
        }
    }

    [Fact]
    public async Task Contract_CheckDeposit_sets_NoReplay_even_without_request_body()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"contractId":9,"state":"PAID"}""", Encoding.UTF8, "application/json")
        }));
        using var http = new HttpClient(handler) { BaseAddress = new("https://fixture.invalid/") };
        var client = new ContractApiClient(http, AdminSession());

        var summary = await client.CheckDepositAsync(9);
        Assert.Contains("PAID", summary);
        var req = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.True(req.Options.TryGetValue(AuthenticatedHttpHandler.NoReplay, out var noReplay) && noReplay);
    }

    [Fact]
    public void UserFacingError_sanitizes_raw_and_uncertain_errors_but_preserves_mapped_4xx()
    {
        var mapped409 = new AuthenticationApiException("RowVersion cũ", HttpStatusCode.Conflict);
        Assert.Equal("RowVersion cũ", UserFacingError.Format(mapped409, "fallback"));

        var raw500 = new AuthenticationApiException("Npgsql.PostgresException: secret", HttpStatusCode.InternalServerError) { OutcomeUnknown = true };
        Assert.DoesNotContain("Npgsql", UserFacingError.Format(raw500, "fallback"));
        Assert.Equal(UserFacingError.DefaultUncertainMessage, UserFacingError.Format(raw500, "fallback"));

        var raw400 = new AuthenticationApiException("System.ArgumentException: stack\n   at Foo.Bar()", HttpStatusCode.BadRequest);
        Assert.Equal("fallback", UserFacingError.Format(raw400, "fallback"));

        Assert.Equal(UserFacingError.DefaultUncertainMessage, UserFacingError.Format(new IOException("pipe broken"), "fallback"));
    }

    private sealed class FakeQuotationApi : IQuotationApiClient
    {
        public QuotationDetailResponse Current = CreateQuote(1, 8, "PENDING_REVIEW");
        public QuotationDetailResponse Other = CreateQuote(2, 1, "NOT_SUBMITTED");
        public List<(long Id, string Action, string Key)> ReviewCalls { get; } = [];
        public Func<Task<QuotationDetailResponse>>? OnReview;
        public Func<long, Task<QuotationDetailResponse>>? OnGetById;

        public Task<QuotationDetailResponse> ReviewAsync(long id, string action, object input, string key)
        {
            ReviewCalls.Add((id, action, key));
            return OnReview is not null ? OnReview() : Task.FromResult(Current);
        }

        public Task<QuotationDetailResponse> GetByIdAsync(long id)
            => OnGetById is not null ? OnGetById(id) : Task.FromResult(id == 1 ? Current : Other);

        public Task<QuotationPageResponse> GetPageAsync(QuotationListQuery q)
            => Task.FromResult(new QuotationPageResponse([Current.Quotation, Other.Quotation], 1, 25, 2));

        public Task<QuotationDetailResponse> CreateAsync(CreateQuotationDraftRequest input) => throw new NotSupportedException();
        public Task<QuotationDetailResponse> UpdateAsync(long id, UpdateQuotationDraftRequest input) => throw new NotSupportedException();
        public Task<QuotationEligibleRequestPage> GetEligibleRequestsAsync(string? search, int page) => throw new NotSupportedException();

        private static QuotationDetailResponse CreateQuote(long id, long rv, string reviewStatus, string? reason = null)
            => new(
                new(id, $"QUO-{id}", id, $"REQ-{id}", $"Khách {id}", 1, "Draft", 100, 0, 100, DateTimeOffset.MaxValue, null, rv)
                {
                    InternalReview = new(reviewStatus, 1, 1, null, null, null, reason, false)
                },
                null, null, "q@example.invalid", "0901234567", true, true,
                DateTimeOffset.MinValue, DateTimeOffset.MinValue,
                [new(1, "ADJUSTMENT", "Phí vận chuyển", 1, 100, 100, 1)], null);
    }

    [Fact]
    public async Task Quotation_review_keeps_lock_on_unrelated_version_bump_failed_read_selection_change_and_retries_with_same_key()
    {
        var api = new FakeQuotationApi();
        api.OnReview = () => throw new IOException("socket dropped");
        var vm = new QuotationListViewModel(api, AdminSession());
        vm.Selected = api.Current.Quotation;
        await vm.LoadDetailAsync();

        // Uncertain review acquires lock and preserves exact idempotency key.
        await vm.ReviewAsync("approve");
        Assert.True(vm.HasUncertainReview);
        Assert.False(vm.CanDecideReview);
        var originalKey = Assert.Single(api.ReviewCalls).Key;

        // Repeated click must NOT send a second mutation or mint a fresh key.
        await vm.ReviewAsync("approve");
        Assert.Single(api.ReviewCalls);

        // Failed reload must NOT clear the lock.
        api.OnGetById = _ => throw new HttpRequestException("offline");
        await vm.LoadDetailAsync();
        Assert.True(vm.HasUncertainReview);

        // List-only reload must NOT clear the lock; re-selecting quote 1 keeps lock.
        api.OnGetById = id => Task.FromResult(id == 1 ? api.Current : api.Other);
        vm.Selected = api.Other.Quotation;
        await vm.LoadDetailAsync();
        Assert.False(vm.HasUncertainReview);
        vm.Selected = api.Current.Quotation;
        await vm.LoadDetailAsync();
        Assert.True(vm.HasUncertainReview);
        Assert.Contains("chưa thay đổi", vm.Message);

        // Option A: Concurrent unrelated update advances RowVersion without setting APPROVED -> MUST stay locked!
        api.Current = api.Current with
        {
            Quotation = api.Current.Quotation with { RowVersion = 9 }
        };
        await vm.LoadDetailAsync();
        Assert.True(vm.HasUncertainReview);
        Assert.Contains("thao tác khác", vm.Message);

        // Retrying explicitly reuses the exact original key.
        api.OnReview = () => Task.FromResult(api.Current with
        {
            Quotation = api.Current.Quotation with
            {
                RowVersion = 10,
                InternalReview = api.Current.Quotation.InternalReview! with { Status = "APPROVED" }
            }
        });
        await vm.RetryPendingReviewAsync();
        Assert.False(vm.HasUncertainReview);
        Assert.Equal(2, api.ReviewCalls.Count);
        Assert.Equal(originalKey, api.ReviewCalls[1].Key);
    }

    [Fact]
    public async Task Quotation_stale_detail_response_after_selection_change_is_discarded_and_never_clears_lock()
    {
        var api = new FakeQuotationApi
        {
            OnReview = () => throw new IOException("connection lost")
        };
        var vm = new QuotationListViewModel(api, AdminSession());
        vm.Selected = api.Current.Quotation;
        await vm.LoadDetailAsync();
        await vm.ReviewAsync("approve");
        Assert.True(vm.HasUncertainReview);

        var staleRead = new TaskCompletionSource<QuotationDetailResponse>();
        api.OnGetById = id => id == 1 ? staleRead.Task : Task.FromResult(api.Other);

        var inFlightLoad = vm.LoadDetailAsync();
        vm.Selected = api.Other.Quotation;
        staleRead.SetResult(api.Current with
        {
            Quotation = api.Current.Quotation with
            {
                RowVersion = 9,
                InternalReview = api.Current.Quotation.InternalReview! with { Status = "APPROVED" }
            }
        });
        await inFlightLoad;

        Assert.Null(vm.Detail);
        vm.Selected = api.Current.Quotation;
        Assert.True(vm.HasUncertainReview);
    }

    private sealed class FakeContractApi : IContractApiClient
    {
        public ContractDetail Current = new(
            new(1, "CON-1", 1, "REQ-1", 1, "QUO-1", "Khách", 1, "DRAFT", 100, 30, 70, 5, true, null, null, null)
            {
                InternalReview = new("PENDING_REVIEW", 1, 1, null, null, null, null, false)
            },
            null,
            new() { Notes = "ban-dau" },
            [],
            "RESOLVED",
            null);

        public List<(string Action, string Key)> Writes { get; } = [];
        public Func<Task<ContractDetail>>? OnWrite;

        public Task<ContractPage> ListAsync(string? search, int page, string? status = null) => throw new NotSupportedException();
        public Task<ContractDetail> ReadAsync(long id) => Task.FromResult(Current);
        public Task<ContractEvidenceLimits> LimitsAsync() => Task.FromResult(new ContractEvidenceLimits(10, 5_000_000, 10_000_000));
        public Task<ContractDetail> WriteAsync(long? id, string action, object input, string key)
        {
            Writes.Add((action, key));
            return OnWrite is not null ? OnWrite() : Task.FromResult(Current);
        }
        public Task<ContractDetail> UploadAsync(long id, long version, string name, string mime, byte[] bytes, string key) => throw new NotSupportedException();
        public Task<byte[]> DownloadAsync(long id, long fileId) => throw new NotSupportedException();
        public Task<string> DepositAsync(long id) => Task.FromResult("ok");
        public Task<string> CheckDepositAsync(long id) => Task.FromResult("ok");
    }

    [Fact]
    public async Task Contract_review_stays_locked_on_unrelated_version_bump_and_clears_when_target_state_matches()
    {
        var api = new FakeContractApi
        {
            OnWrite = () => throw new AuthenticationApiException("timeout", isTimeout: true) { OutcomeUnknown = true }
        };
        var vm = new ContractEditorViewModel(api, session: AdminSession());
        await vm.LoadAsync(1);

        await vm.ReviewAsync("approve");
        Assert.True(vm.OutcomeUnknown);
        var originalKey = Assert.Single(api.Writes).Key;

        // Unrelated concurrent update advances RowVersion but status stays PENDING_REVIEW.
        api.Current = api.Current with { Contract = api.Current.Contract with { RowVersion = 6 } };
        await vm.LoadAsync(1);
        Assert.True(vm.OutcomeUnknown);
        Assert.Contains("cập nhật khác", vm.Message);

        // Delayed write actually commits -> APPROVED satisfies Option A predicate and clears lock!
        api.Current = api.Current with
        {
            Contract = api.Current.Contract with
            {
                RowVersion = 7,
                InternalReview = api.Current.Contract.InternalReview! with { Status = "APPROVED" }
            }
        };
        await vm.LoadAsync(1);
        Assert.False(vm.OutcomeUnknown);
        Assert.Contains("xác nhận kết quả", vm.Message);

        // Original key was never replaced during unchanged/unrelated readbacks.
        Assert.Single(api.Writes);
        Assert.Equal(originalKey, api.Writes[0].Key);
    }

    [Fact]
    public void Staff_ResetPassword_OptionA_handles_uncertainty_and_already_processed_409_without_claiming_recovery()
        => TripPlanningWorkflowTests.Sta(async () =>
        {
            var mode = "uncertain";
            var currentAccounts = new[]
            {
                new StaffAccountResponse(10, "nv01", "ACTIVE", false, null, 4, "NV-000010", "Nguyễn Văn A", "0901234567", "nv01@example.invalid", "Vận hành", "Điều phối", 2)
            };

            var handler = new StubHandler((request, _) =>
            {
                if (request.Method == HttpMethod.Get)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(currentAccounts)
                    });
                }

                if (mode == "uncertain")
                {
                    throw new IOException("connection dropped after commit");
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent("""{"detail":"Thao tác đã được xử lý. Tải lại tài khoản trước khi cấp lại mật khẩu."}""", Encoding.UTF8, "application/json")
                });
            });

            using var http = new HttpClient(handler) { BaseAddress = new("https://fixture.invalid/") };
            var client = new StaffAccountsApiClient(http, AdminSession());
            var view = new StaffAccountsView(client);

            // 1. Timeout/IO during ResetPassword locks with lost-credential guidance.
            await view.ExecuteResetPasswordAsync(currentAccounts[0], Guid.NewGuid());
            Assert.True(view.HasPendingWrite(10));
            Assert.Equal(StaffAccountsView.ResetUncertainMessage, ((TextBlock)view.FindName("Feedback")).Text);

            // 2. Reload with unchanged RowVersion keeps lock.
            await view.ReloadListAsync();
            Assert.True(view.HasPendingWrite(10));

            // 3. Reload with bumped RowVersion clears lock WITH lost-credential warning (so admin can issue a fresh reset).
            currentAccounts = [currentAccounts[0] with { RowVersion = 5 }];
            await view.ReloadListAsync();
            Assert.False(view.HasPendingWrite(10));
            Assert.Contains("không thể xem lại", ((TextBlock)view.FindName("Feedback")).Text);

            // 4. 409 already-processed CommandId shows distinct Option A guidance and locks until reload.
            mode = "conflict";
            await view.ExecuteResetPasswordAsync(currentAccounts[0], Guid.NewGuid());
            Assert.True(view.HasPendingWrite(10));
            Assert.Equal(StaffAccountsView.ResetAlreadyProcessedMessage, ((TextBlock)view.FindName("Feedback")).Text);
        });

    private static void ClickButton(Button button)
        => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [Fact]
    public void DriverActionReasonDialog_guards_double_click_enter_close_during_submit_and_preserves_multiline_reason()
        => TripPlanningWorkflowTests.Sta(async () =>
        {
            var gate = new TaskCompletionSource<ModalSubmitResult>();
            var calls = 0;
            string? captured = null;
            Exception? modalError = null;
            var dialog = new DriverActionReasonDialog(
                "Lý do khóa tài khoản",
                onSubmit: reason =>
                {
                    calls++;
                    captured = reason;
                    return gate.Task;
                });

            var input = (TextBox)dialog.FindName("ReasonInput");
            var confirm = (Button)dialog.FindName("ConfirmReasonButton");
            var cancel = (Button)dialog.FindName("CancelReasonButton");
            var rawReason = "  Dòng 1\nDòng 2  ";

            _ = dialog.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(async () =>
            {
                try
                {
                    input.Text = rawReason;
                    await Idle();
                    ClickButton(confirm);
                    ClickButton(confirm); // Double-click ignored while submitting.
                    ClickButton(confirm); // Repeated Enter/click ignored while submitting.
                    Assert.Equal(1, calls);
                    Assert.False(confirm.IsEnabled);
                    Assert.False(cancel.IsEnabled);

                    // Attempt title-bar close while submitting -> MUST be canceled!
                    dialog.Close();
                    Assert.True(dialog.CloseRequestedDuringSubmit);

                    // Reject with 409 -> dialog stays open and raw text stays intact!
                    gate.SetResult(ModalSubmitResult.Rejected("Hồ sơ đã thay đổi (409)."));
                    await Idle();
                    Assert.Equal(rawReason, input.Text);
                    Assert.True(confirm.IsEnabled);
                    Assert.True(cancel.IsEnabled);

                    // Second submit hits Uncertain -> disables Confirm, keeps text, re-enables Cancel.
                    gate = new TaskCompletionSource<ModalSubmitResult>();
                    ClickButton(confirm);
                    gate.SetResult(ModalSubmitResult.UncertainResult("Chưa xác định kết quả."));
                    await Idle();
                    Assert.True(dialog.OutcomeUnknown);
                    Assert.False(confirm.IsEnabled);
                    Assert.True(cancel.IsEnabled);
                    Assert.Equal(rawReason, input.Text);
                }
                catch (Exception ex)
                {
                    modalError = ex;
                }
                finally
                {
                    dialog.Close();
                }
            }));

            var dialogResult = dialog.ShowDialog();
            if (modalError is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(modalError).Throw();
            }

            Assert.NotEqual(true, dialogResult);
            Assert.Equal("Dòng 1\nDòng 2", captured);
            Assert.Equal(2, calls);
        });

    [Fact]
    public void DriverActionReasonDialog_closes_cleanly_when_confirmed_success_arrives_after_blocked_close()
        => TripPlanningWorkflowTests.Sta(async () =>
        {
            var gate = new TaskCompletionSource<ModalSubmitResult>();
            Exception? modalError = null;
            var dialog = new DriverActionReasonDialog("Xác nhận", onSubmit: _ => gate.Task);
            var input = (TextBox)dialog.FindName("ReasonInput");
            var confirm = (Button)dialog.FindName("ConfirmReasonButton");

            _ = dialog.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(async () =>
            {
                try
                {
                    input.Text = "Khóa khẩn cấp";
                    await Idle();
                    ClickButton(confirm);
                    dialog.Close(); // Blocked while submitting.
                    Assert.True(dialog.CloseRequestedDuringSubmit);
                    gate.SetResult(ModalSubmitResult.Success());
                }
                catch (Exception ex)
                {
                    modalError = ex;
                    gate.TrySetResult(ModalSubmitResult.Rejected("fail"));
                    dialog.Close();
                }
            }));

            var dialogResult = dialog.ShowDialog();
            if (modalError is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(modalError).Throw();
            }

            Assert.True(dialogResult);
        });

    [Fact]
    public void PayrollInputWindow_and_FrameworkCancellationReasonDialog_preserve_input_and_lock_on_uncertainty()
        => TripPlanningWorkflowTests.Sta(async () =>
        {
            var payrollGate = new TaskCompletionSource<ModalSubmitResult>();
            var payrollCalls = 0;
            Exception? modalError = null;
            var payrollDialog = new PayrollInputWindow(
                "Lập nháp",
                "Nhập giờ chuẩn",
                [("Giờ công chuẩn", "176")],
                v => decimal.TryParse(v[0], out _) ? null : "Sai số",
                _ =>
                {
                    payrollCalls++;
                    return payrollGate.Task;
                });

            _ = payrollDialog.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(async () =>
            {
                try
                {
                    var confirm = (Button)payrollDialog.FindName("ConfirmButton");
                    var cancel = (Button)payrollDialog.FindName("CancelButton");
                    ClickButton(confirm);
                    ClickButton(confirm);
                    Assert.Equal(1, payrollCalls);
                    payrollDialog.Close();
                    Assert.True(payrollDialog.CloseRequestedDuringSubmit);

                    payrollGate.SetResult(ModalSubmitResult.UncertainResult("Chưa xác định kết quả."));
                    await Idle();
                    Assert.True(payrollDialog.OutcomeUnknown);
                    Assert.False(confirm.IsEnabled);
                    Assert.True(cancel.IsEnabled);
                }
                catch (Exception ex)
                {
                    modalError = ex;
                }
                finally
                {
                    payrollDialog.Close();
                }
            }));
            var payrollResult = payrollDialog.ShowDialog();
            if (modalError is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(modalError).Throw();
            }
            Assert.NotEqual(true, payrollResult);

            var trip = new TripSummaryResponse(1, "TRIP-1", 1, "REQ-1", "Khách", "ASSIGNED",
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(2), 1, 1, 1);
            var option = new FrameworkCancellation(2, "HDK-1", "ACTIVE", 500_000m);
            var cancelCalls = 0;
            modalError = null;
            var cancelDialog = new FrameworkCancellationReasonDialog(
                trip,
                option,
                _ =>
                {
                    cancelCalls++;
                    return Task.FromResult(ModalSubmitResult.Rejected("Lỗi 409"));
                });

            _ = cancelDialog.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(async () =>
            {
                try
                {
                    var reason = (TextBox)cancelDialog.FindName("ReasonInput");
                    var confirm = (Button)cancelDialog.FindName("ConfirmButton");
                    reason.Text = "  Khách đổi lịch\nChờ ký lại  ";
                    await Idle();
                    ClickButton(confirm);
                    await Idle();
                    Assert.Equal(1, cancelCalls);
                    Assert.Equal("  Khách đổi lịch\nChờ ký lại  ", reason.Text);
                    Assert.True(confirm.IsEnabled);
                }
                catch (Exception ex)
                {
                    modalError = ex;
                }
                finally
                {
                    cancelDialog.Close();
                }
            }));
            var cancelResult = cancelDialog.ShowDialog();
            if (modalError is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(modalError).Throw();
            }
            Assert.NotEqual(true, cancelResult);
        });

    [Fact]
    public void ContractEditorWindow_exposes_RetryPendingWriteButton_for_new_contract_creation_and_reuses_same_key()
        => TripPlanningWorkflowTests.Sta(async () =>
        {
            var api = new FakeContractApi
            {
                OnWrite = () => throw new HttpRequestException("offline")
            };
            var vm = new ContractEditorViewModel(api, session: AdminSession())
            {
                NewQuotationId = 1
            };
            var window = new ContractEditorWindow(vm)
            {
                Opacity = 0,
                ShowActivated = false,
                ShowInTaskbar = false
            };

            try
            {
                window.Show();
                await Idle();
                window.UpdateLayout();

                // Select quotation after Loaded finishes FindQuotesAsync so initial clear does not reset selection.
                vm.NewQuotationId = 1;
                await vm.SaveAsync();
                await Idle();
                window.UpdateLayout();

                var retryButton = (Button)window.FindName("RetryPendingWriteButton");
                var saveButton = (Button)window.FindName("SaveDraftButton");
                var quotePicker = (FrameworkElement)window.FindName("QuotePicker");

                Assert.True(vm.OutcomeUnknown);
                Assert.Equal(Visibility.Visible, retryButton.Visibility);
                Assert.True(retryButton.IsEnabled);
                Assert.False(saveButton.IsEnabled);
                var originalKey = Assert.Single(api.Writes).Key;

                api.OnWrite = () => Task.FromResult(api.Current);
                ClickButton(retryButton);
                await Idle();
                window.UpdateLayout();

                Assert.Equal(2, api.Writes.Count);
                Assert.Equal(originalKey, api.Writes[1].Key);
                Assert.False(vm.OutcomeUnknown);
                Assert.Equal(Visibility.Collapsed, quotePicker.Visibility);
                Assert.Equal(Visibility.Collapsed, retryButton.Visibility);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public void QuotationDetailWindow_exposes_RetryPendingReviewButton_and_reuses_same_key()
        => TripPlanningWorkflowTests.Sta(async () =>
        {
            var api = new FakeQuotationApi
            {
                OnReview = () => throw new IOException("socket dropped")
            };
            var vm = new QuotationListViewModel(api, AdminSession());
            vm.Selected = api.Current.Quotation;
            await vm.LoadDetailAsync();

            var window = new QuotationDetailWindow(vm)
            {
                Opacity = 0,
                ShowActivated = false,
                ShowInTaskbar = false
            };

            try
            {
                window.Show();
                await Idle();
                window.UpdateLayout();

                await vm.ReviewAsync("approve");
                await Idle();
                window.UpdateLayout();

                var recoveryPanel = (FrameworkElement)window.FindName("ReviewRecoveryPanel");
                var retryButton = (Button)window.FindName("RetryPendingReviewButton");
                var approveButton = (Button)window.FindName("ApproveReviewButton");

                Assert.True(vm.HasUncertainReview);
                Assert.Equal(Visibility.Visible, recoveryPanel.Visibility);
                Assert.True(retryButton.IsEnabled);
                Assert.False(approveButton.IsEnabled);
                var originalKey = Assert.Single(api.ReviewCalls).Key;

                api.OnReview = () => Task.FromResult(api.Current with
                {
                    Quotation = api.Current.Quotation with
                    {
                        RowVersion = 9,
                        InternalReview = api.Current.Quotation.InternalReview! with { Status = "APPROVED" }
                    }
                });

                ClickButton(retryButton);
                await Idle();
                window.UpdateLayout();

                Assert.Equal(2, api.ReviewCalls.Count);
                Assert.Equal(originalKey, api.ReviewCalls[1].Key);
                Assert.False(vm.HasUncertainReview);
                Assert.Equal(Visibility.Collapsed, recoveryPanel.Visibility);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public async Task Quotation_reviewing_another_quotation_never_clears_or_overwrites_pending_review_on_first_quotation()
    {
        var api = new FakeQuotationApi();
        api.Other = api.Other with
        {
            Quotation = api.Other.Quotation with
            {
                InternalReview = api.Other.Quotation.InternalReview! with { Status = "PENDING_REVIEW" }
            }
        };

        var vm = new QuotationListViewModel(api, AdminSession());
        vm.Selected = api.Current.Quotation;
        await vm.LoadDetailAsync();

        api.OnReview = () => throw new IOException("connection dropped");
        await vm.ReviewAsync("approve");
        Assert.True(vm.HasUncertainReview);
        var originalKey1 = Assert.Single(api.ReviewCalls).Key;

        // Switching to quote 2 and approving it must NOT clear quote 1's pending review or key.
        vm.Selected = api.Other.Quotation;
        await vm.LoadDetailAsync();
        Assert.False(vm.HasUncertainReview);

        api.OnReview = () => Task.FromResult(api.Other with
        {
            Quotation = api.Other.Quotation with
            {
                RowVersion = 2,
                InternalReview = api.Other.Quotation.InternalReview! with { Status = "APPROVED" }
            }
        });
        await vm.ReviewAsync("approve");
        Assert.Equal("APPROVED", vm.Detail!.Quotation.InternalReview!.Status);

        // Returning to quote 1 preserves lock and exact original key.
        vm.Selected = api.Current.Quotation;
        await vm.LoadDetailAsync();
        Assert.True(vm.HasUncertainReview);

        api.OnReview = () => Task.FromResult(api.Current with
        {
            Quotation = api.Current.Quotation with
            {
                RowVersion = 9,
                InternalReview = api.Current.Quotation.InternalReview! with { Status = "APPROVED" }
            }
        });
        await vm.RetryPendingReviewAsync();
        Assert.False(vm.HasUncertainReview);
        Assert.Equal(3, api.ReviewCalls.Count);
        Assert.Equal(1, api.ReviewCalls[2].Id);
        Assert.Equal(originalKey1, api.ReviewCalls[2].Key);
    }
}
