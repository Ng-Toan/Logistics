using System.Net;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Customers;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Tests;

[Collection("Request Map WPF window")]
public sealed partial class TransportRequestEditorValidationTests
{
    private static void OnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() => { try { action(); } catch (Exception e) { failure = e; } });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static Task OnStaAsync(Func<Task> action)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Exception? failure = null;
                var dispatcher = Dispatcher.CurrentDispatcher;
                dispatcher.InvokeAsync(async () =>
                {
                    try { await action(); }
                    catch (Exception error) { failure = error; }
                    finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
                });
                Dispatcher.Run();
                if (failure is null) completed.SetResult();
                else completed.SetException(failure);
            }
            catch (Exception error) { completed.TrySetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completed.Task;
    }

    private static async Task WaitForIdleAsync(BaseViewModel vm, Func<bool> isBusy)
    {
        if (!isBusy()) return;
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == "IsBusy" && !isBusy()) idle.TrySetResult();
        }
        vm.PropertyChanged += Changed;
        // Keep the original three-second guard on the STA Dispatcher too: neither
        // progress nor the timeout should require an available ThreadPool worker.
        var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timeout.Tick += (_, _) => idle.TrySetException(new TimeoutException("ViewModel did not leave its busy state."));
        timeout.Start();
        try { await idle.Task; }
        finally { timeout.Stop(); vm.PropertyChanged -= Changed; }
    }
    private sealed class Customers : ICustomerApiClient
    {
        public Task<IReadOnlyList<CustomerResponse>> GetListAsync(CancellationToken token = default) => Task.FromResult<IReadOnlyList<CustomerResponse>>(
            [new(1, "CUS000001", "Fixture", "INDIVIDUAL", null, "0901234567", "fixture@example.invalid", DateTimeOffset.UtcNow, true, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)]);
        public Task<CreateCustomerResponse> CreateAsync(CreateCustomerRequest request, CancellationToken token = default) => throw new NotSupportedException();
        public Task<CustomerResponse> UpdateAsync(long id, UpdateCustomerRequest request, CancellationToken token = default) => throw new NotSupportedException();
        public Task SendVerificationEmailAsync(long id, CancellationToken token = default) => throw new NotSupportedException();
        public Task DeactivateAsync(long id, long version, CancellationToken token = default) => throw new NotSupportedException();
    }
    private sealed class Requests : ITransportRequestApiClient
    {
        public Func<CreateTransportRequestDraftRequest, Task<TransportRequestDetailResponse>>? CreateResponse;
        public Func<long, UpdateTransportRequestDraftRequest, Task<TransportRequestDetailResponse>>? UpdateResponse;
        public Func<long, SubmitTransportRequestRequest, Task<TransportRequestDetailResponse>>? SubmitResponse;
        public Func<TransportRequestListQuery, Task<TransportRequestPageResponse>>? PageResponse;
        public Func<long, Task<TransportRequestDetailResponse>>? DetailResponse;
        public Func<CancellationToken, Task<TransportRequestImportResult>>? ImportResponse;
        public Task<TransportRequestImportResult> ImportExcelAsync(string path, CancellationToken token = default)
            => ImportResponse?.Invoke(token) ?? throw new NotSupportedException();
        public int Calls;
        public TaskCompletionSource<TransportRequestDetailResponse>? PendingCreate;
        public Task<IReadOnlyList<TransportRequestSummaryResponse>> GetListAsync(CancellationToken token = default) => throw new NotSupportedException();
        public Task<TransportRequestPageResponse> GetPageAsync(TransportRequestListQuery query, CancellationToken token = default) => PageResponse?.Invoke(query) ?? throw new NotSupportedException();
        public Task<TransportRequestDetailResponse> GetByIdAsync(long id, CancellationToken token = default) => DetailResponse?.Invoke(id) ?? throw new NotSupportedException();
        public Task<TransportRequestDetailResponse> CreateDraftAsync(CreateTransportRequestDraftRequest request, CancellationToken token = default)
        {
            Calls++;
            if (CreateResponse is not null) return CreateResponse(request);
            if (PendingCreate is not null) return PendingCreate.Task;
            throw new AuthenticationApiException("Fixture validation rejected", HttpStatusCode.BadRequest);
        }
        public Task<TransportRequestDetailResponse> UpdateDraftAsync(long id, UpdateTransportRequestDraftRequest request, CancellationToken token = default) => UpdateResponse?.Invoke(id, request) ?? throw new NotSupportedException();
        public Task<TransportRequestDetailResponse> SubmitAsync(long id, SubmitTransportRequestRequest request, CancellationToken token = default) => SubmitResponse?.Invoke(id, request) ?? throw new NotSupportedException();
        public Task<RequestLocationConfirmationResponse> ConfirmLocationAsync(ConfirmRequestLocationRequest request, CancellationToken token = default) => throw new NotSupportedException();
    }
    private static TransportRequestEditorViewModel Editor(Requests requests)
    {
        var vm = new TransportRequestEditorViewModel(requests, new Customers(), new EditorClock());
        vm.InitializeAsync(null, default).GetAwaiter().GetResult(); vm.SelectedCustomerId = 1; return vm;
    }
    [Fact] public void VeryLongFraction_IsNotSilentlyRounded() => OnSta(() =>
    {
        var requests = new Requests(); var vm = Editor(requests);
        vm.AddCargoCommand.Execute(null);
        vm.CargoLots[0].WeightKgText = "1.0000000000000000000000000000000000001";
        vm.SaveCommand.Execute(null);
        Assert.Contains(vm.ValidationMessages, message => message.Contains("thập phân"));
        Assert.Equal(0, requests.Calls);
    });
    [Theory]
    [InlineData("1,5")]
    [InlineData("1.000,50")]
    [InlineData("99999999999999999999999999999999999")]
    public void AmbiguousOrOverflowNumbers_ReportErrorAndDoNotSend(string text) => OnSta(() =>
    {
        var requests = new Requests(); var vm = Editor(requests);
        vm.AddCargoCommand.Execute(null); vm.CargoLots[0].WeightKgText = text;
        vm.SaveCommand.Execute(null);
        Assert.Equal(0, requests.Calls);
        Assert.Contains(vm.ValidationMessages, message => message.Contains("nhập số hợp lệ"));
        Assert.Equal(text, vm.CargoLots[0].WeightKgText);
    });
    [Fact] public void TimezoneUnderflow_IsReportedInsteadOfCrashing() => OnSta(() =>
    {
        var requests = new Requests(); var vm = Editor(requests);
        vm.RequestedPickupText = "0001-01-01 00:00";
        vm.SaveCommand.Execute(null);
        Assert.Equal(0, requests.Calls);
        Assert.Contains(vm.ValidationMessages, message => message.Contains("múi giờ"));
    });
    [Fact] public void KnownApiFailure_PreservesInputAndClearsBusyState() => OnSta(() =>
    {
        var requests = new Requests(); var vm = Editor(requests);
        vm.RequestedPickupText = "2026-10-20 08:30";
        vm.SaveCommand.Execute(null);
        Assert.Equal(1, requests.Calls); Assert.False(vm.IsBusy);
        Assert.Equal("2026-10-20 08:30", vm.RequestedPickupText);
        Assert.True(vm.SaveCommand.CanExecute(null));
    });
    [Fact] public Task SaveAndSubmitWhileBusy_DoNotSendDuplicateOperations() => OnStaAsync(async () =>
    {
        var requests = new Requests { PendingCreate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var vm = Editor(requests);
        vm.SaveCommand.Execute(null);
        Assert.True(vm.IsBusy);
        vm.SaveCommand.Execute(null); vm.SubmitCommand.Execute(null);
        Assert.Equal(1, requests.Calls);
        var idle = WaitForIdleAsync(vm, () => vm.IsBusy);
        requests.PendingCreate.SetException(new AuthenticationApiException("Known failure", HttpStatusCode.BadRequest));
        await idle;
        Assert.False(vm.IsBusy);
    });
}
