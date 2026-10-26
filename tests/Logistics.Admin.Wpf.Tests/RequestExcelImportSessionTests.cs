using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Tests;

public sealed class RequestExcelImportSessionTests
{
    private sealed class Api : ITransportRequestApiClient
    {
        public int Calls;
        public Func<CancellationToken, Task<TransportRequestImportResult>> Import { get; set; } = _ => Task.FromResult(new TransportRequestImportResult());
        public Task<TransportRequestImportResult> ImportExcelAsync(string path, CancellationToken ct = default) { Calls++; return Import(ct); }
        public Task<TransportRequestPageResponse> GetPageAsync(TransportRequestListQuery q, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TransportRequestDetailResponse> SubmitAsync(long id, SubmitTransportRequestRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<RequestLocationConfirmationResponse> ConfirmLocationAsync(ConfirmRequestLocationRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TransportRequestSummaryResponse>> GetListAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TransportRequestDetailResponse> GetByIdAsync(long id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TransportRequestDetailResponse> CreateDraftAsync(CreateTransportRequestDraftRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TransportRequestDetailResponse> UpdateDraftAsync(long id, UpdateTransportRequestDraftRequest r, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact] public async Task CancelPickerDoesNotCallApiOrOpenEditor()
    {
        var api = new Api(); var session = new RequestExcelImportSession(api);
        var opened = 0;
        await session.RunAsync(() => null, _ => { opened++; return Task.CompletedTask; });
        Assert.Equal(0, api.Calls); Assert.Equal(0, opened); Assert.False(session.IsBusy);
    }

    [Fact] public async Task DoubleClickAndCanceledLateResultCannotOpenEditorsOrOverrideNewSession()
    {
        var pending = new TaskCompletionSource<TransportRequestImportResult>();
        var api = new Api { Import = _ => pending.Task }; var session = new RequestExcelImportSession(api);
        var opened = 0; var errors = 0; session.AlertRequested += _ => errors++;
        Task Open(TransportRequestImportResult _) { opened++; return Task.CompletedTask; }
        var old = session.RunAsync(() => "old.xlsx", Open);
        await session.RunAsync(() => throw new InvalidOperationException("Double-click must not open picker"), Open);
        Assert.Equal(1, api.Calls); session.Cancel();
        api.Import = _ => Task.FromResult(new TransportRequestImportResult());
        await session.RunAsync(() => "new.xlsx", Open); Assert.Equal(1, opened);
        pending.SetResult(new()); await old;
        Assert.Equal(1, opened); Assert.False(session.IsBusy); Assert.Equal(0, errors);
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task UnusableOrFailedUploadAlertsOnceAndNeverOpensEditor(bool exception)
    {
        var api = new Api { Import = _ => exception ? throw new AuthenticationApiException("File lỗi") : Task.FromResult(new TransportRequestImportResult { CanPopulateForm = false }) };
        var session = new RequestExcelImportSession(api); var alerts = 0; session.AlertRequested += _ => alerts++;
        var opened = 0;
        await session.RunAsync(() => "file.xlsx", _ => { opened++; return Task.CompletedTask; });
        Assert.Equal(1, alerts); Assert.Equal(0, opened); Assert.False(session.IsBusy);
    }

    [Fact] public async Task CancelDuringNetworkDoesNotAlert()
    {
        var api = new Api { Import = async ct => { await Task.Delay(Timeout.Infinite, ct); return new(); } };
        var session = new RequestExcelImportSession(api); var errors = 0; session.AlertRequested += _ => errors++;
        var run = session.RunAsync(() => "file.xlsx", _ => throw new InvalidOperationException());
        session.Cancel(); await run; Assert.Equal(0, errors); Assert.False(session.IsBusy);
    }
}
