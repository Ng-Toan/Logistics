using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.TransportRequests;
using System.IO;
using System.Net.Http.Json;
using System.Net.Http;
using System.Net;
using System.Text.Json;

namespace Logistics.Admin.Wpf.Tests;

public sealed partial class TransportRequestApiClientTests
{
    private sealed class Session(bool signedIn = true) : IAuthenticationSession
    {
        public long? AccountId => 1; public string? Username => "fixture"; public string? Role => "ADMIN";
        public string? AccessToken => signedIn ? "fixture-access-token" : null;
        public DateTimeOffset? AccessTokenExpiresAt => null; public string? RefreshToken => null;
        public DateTimeOffset? RefreshTokenExpiresAt => null; public bool IsAuthenticated => signedIn;
        public void Set(LoginResponse response) => throw new NotSupportedException();
        public void Update(CurrentUserResponse user) => throw new NotSupportedException();
        public void Clear() => throw new NotSupportedException();
    }
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> action) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        { Calls++; return action(request); }
    }
    private static ITransportRequestApiClient Client(Handler handler, bool signedIn = true)
    {
        var type = typeof(ITransportRequestApiClient).Assembly.GetType("Logistics.Admin.Wpf.Services.TransportRequestApiClient", true)!;
        return (ITransportRequestApiClient)Activator.CreateInstance(type,
            new HttpClient(handler) { BaseAddress = new Uri("https://fixture.example.invalid/") }, new Session(signedIn))!;
    }
    [Fact]
    public async Task Pagination_EncodesSearchAndUsesBearer()
    {
        var handler = new Handler(request =>
        {
            Assert.Equal("fixture-access-token", request.Headers.Authorization!.Parameter);
            Assert.Contains("page=2", request.RequestUri!.Query);
            Assert.Contains("A%26B", request.RequestUri.Query);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new TransportRequestPageResponse([], 40, 2, 25)) });
        });
        Assert.Equal(40, (await Client(handler).GetPageAsync(new() { Page = 2, Search = "A&B" })).TotalCount);
    }
    [Fact]
    public async Task Validation_PreservesAllFieldMessages()
    {
        var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        { Content = JsonContent.Create(new { errors = new Dictionary<string, string[]> { ["Stops[0].Address"] = ["Địa chỉ thiếu", "Địa chỉ quá ngắn"] } }) }));
        var error = await Assert.ThrowsAsync<AuthenticationApiException>(() => Client(handler).CreateDraftAsync(new()));
        Assert.Equal(2, error.ValidationErrors!["Stops[0].Address"].Length);
    }
    [Theory]
    [InlineData(401)] [InlineData(403)] [InlineData(404)] [InlineData(409)] [InlineData(500)]
    public async Task ApiErrors_KeepStatusAndDoNotRetry(int status)
    {
        var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        { Content = JsonContent.Create(new { detail = "Thông báo an toàn từ API" }) }));
        var error = await Assert.ThrowsAsync<AuthenticationApiException>(() => Client(handler).SubmitAsync(1, new() { RowVersion = 1 }));
        Assert.Equal((HttpStatusCode)status, error.StatusCode); Assert.Equal(1, handler.Calls);
    }
    [Fact]
    public async Task LostConnection_DoesNotAutomaticallyCreateAgain()
    {
        var handler = new Handler(_ => throw new HttpRequestException("transport fixture"));
        var error = await Assert.ThrowsAsync<AuthenticationApiException>(() => Client(handler).CreateDraftAsync(new()));
        Assert.Null(error.StatusCode); Assert.Equal(1, handler.Calls);
    }
    [Fact]
    public async Task UnsignedSession_DoesNotSendRequest()
    {
        var handler = new Handler(_ => throw new InvalidOperationException("Must not send"));
        await Assert.ThrowsAsync<AuthenticationApiException>(() => Client(handler, false).GetPageAsync(new()));
        Assert.Equal(0, handler.Calls);
    }
}

public sealed partial class TransportRequestApiClientTests
{
    private static string UploadFixture() { var path = Path.Combine(Path.GetTempPath(), "log28-" + Guid.NewGuid() + ".xlsx"); File.WriteAllBytes(path, [1, 2, 3, 4]); return path; }

    [Fact]
    public async Task ExcelUploadUsesOneFilePartAndDisposesBody()
    {
        var path = UploadFixture(); HttpContent? sent = null;
        try
        {
            var handler = new Handler(async request =>
            {
                Assert.Equal("/api/transport-requests/import/excel", request.RequestUri!.AbsolutePath);
                Assert.Equal("fixture-access-token", request.Headers.Authorization!.Parameter);
                var multipart = Assert.IsType<MultipartFormDataContent>(request.Content); sent = multipart;
                var file = Assert.Single(multipart);
                Assert.Equal("file", file.Headers.ContentDisposition!.Name!.Trim('"'));
                Assert.Equal(Path.GetFileName(path), file.Headers.ContentDisposition.FileName!.Trim('"'));
                Assert.Equal(new byte[] { 1, 2, 3, 4 }, await file.ReadAsByteArrayAsync());
                File.Delete(path); // The source file is already closed before HTTP begins.
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new TransportRequestImportResult()) };
            });
            var result = await Client(handler).ImportExcelAsync(path); Assert.True(result.CanPopulateForm);
            Assert.Equal(1, handler.Calls);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => sent!.ReadAsByteArrayAsync());
        }
        finally { File.Delete(path); }
    }

    [Theory][InlineData(400)][InlineData(401)][InlineData(403)][InlineData(413)][InlineData(500)]
    public async Task ExcelUploadReportsSafeErrorsWithoutRetry(int code)
    {
        var path = UploadFixture();
        try
        {
            var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)code)
            { Content = JsonContent.Create(new { detail = "Không sử dụng được file Excel." }) }));
            var error = await Assert.ThrowsAsync<AuthenticationApiException>(() => Client(handler).ImportExcelAsync(path));
            Assert.Equal((HttpStatusCode)code, error.StatusCode); Assert.Equal(1, handler.Calls);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ExcelCancellationIsPropagatedAndOversizeNeverUploads()
    {
        var path = UploadFixture();
        try
        {
            var handler = new Handler(_ => throw new InvalidOperationException("Must not upload"));
            using var cancel = new CancellationTokenSource(); cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(handler).ImportExcelAsync(path, cancel.Token));
            File.WriteAllBytes(path, new byte[5 * 1024 * 1024 + 1]);
            await Assert.ThrowsAsync<AuthenticationApiException>(() => Client(handler).ImportExcelAsync(path));
            Assert.Equal(0, handler.Calls);
        }
        finally { File.Delete(path); }
    }

    private sealed class ExcelRefresh : IAuthenticationApiClient
    {
        public int Calls;
        public Task<LoginResponse> RefreshAsync(string r, string? deviceName = null, CancellationToken ct = default)
        { Calls++; return Task.FromResult(new LoginResponse(1, "fixture", "Admin", "new-access", DateTimeOffset.UtcNow.AddMinutes(10), "new-refresh", DateTimeOffset.UtcNow.AddDays(1), false)); }
        public Task<LoginResponse> LoginAdminAsync(LoginRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<LoginResponse> ChangeTemporaryPasswordAsync(ChangePasswordRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ChangePasswordAsync(ChangePasswordRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task LogoutAsync(string r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CurrentUserResponse> GetCurrentUserAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Theory][InlineData("{}")][InlineData("not-json")]
    [InlineData("{\"source\":\"Excel\",\"canPopulateForm\":true,\"rawValues\":{},\"stops\":null,\"cargoLots\":[],\"issues\":[]}")]
    public async Task ExcelInvalidHttpSuccessIsNotTreatedAsAnEmptyEditor(string body)
    {
        var path = UploadFixture();
        try
        {
            var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }));
            await Assert.ThrowsAsync<AuthenticationApiException>(() => Client(handler).ImportExcelAsync(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Excel401Refresh_RecreatesSameFileBytesEvenIfFileChangesDuringRequest()
    {
        var path = UploadFixture();
        try
        {
            var session = (IAuthenticationSession)Activator.CreateInstance(typeof(ITransportRequestApiClient).Assembly
                .GetType("Logistics.Admin.Wpf.Services.AuthenticationSession", true)!)!;
            session.Set(new(1, "fixture", "Admin", "old-access", DateTimeOffset.UtcNow.AddMinutes(10), "old-refresh", DateTimeOffset.UtcNow.AddDays(1), false));
            var auth = new ExcelRefresh(); var count = 0;
            var handler = new Handler(async request =>
            {
                var file = Assert.Single(Assert.IsType<MultipartFormDataContent>(request.Content));
                Assert.Equal(new byte[] { 1, 2, 3, 4 }, await file.ReadAsByteArrayAsync());
                if (++count == 1)
                { File.WriteAllBytes(path, [9, 9]); return new HttpResponseMessage(HttpStatusCode.Unauthorized); }
                Assert.Equal("new-access", request.Headers.Authorization!.Parameter);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new TransportRequestImportResult()) };
            });
            using var http = new HttpClient(new AuthenticatedHttpHandler(new(session, auth)) { InnerHandler = handler }) { BaseAddress = new("https://fixture.example.invalid/") };
            var type = typeof(ITransportRequestApiClient).Assembly.GetType("Logistics.Admin.Wpf.Services.TransportRequestApiClient", true)!;
            var api = (ITransportRequestApiClient)Activator.CreateInstance(type, http, session)!;
            await api.ImportExcelAsync(path); Assert.Equal(2, count); Assert.Equal(1, auth.Calls);
        }
        finally { File.Delete(path); }
    }
}

public sealed partial class TransportRequestApiClientTests
{
    [Theory][InlineData("approve")][InlineData("reject")][InlineData("delete")]
    public async Task ReviewRoutesCaptureVersionAndForbidReplay(string action)
    {
        var handler=new Handler(async request=>
        {
            Assert.True(request.Options.TryGetValue(new HttpRequestOptionsKey<bool>("Logistics.Auth.NoReplay"),out var noReplay)&&noReplay);
            Assert.Equal(action=="delete"?HttpMethod.Delete:HttpMethod.Post,request.Method);
            Assert.Equal(action=="delete"?"/api/transport-requests/71":"/api/transport-requests/71/"+action,request.RequestUri!.AbsolutePath);
            if(action=="delete")Assert.Equal("?rowVersion=8",request.RequestUri.Query);
            else
            {
                using var json=JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                Assert.Equal(8,json.RootElement.GetProperty("rowVersion").GetInt64());
                if(action=="approve")Assert.True(json.RootElement.GetProperty("acknowledgeOutsideWarning").GetBoolean());
                else Assert.Equal("Lý do",json.RootElement.GetProperty("reason").GetString());
            }
            return new(HttpStatusCode.Conflict){Content=JsonContent.Create(new{detail="Đã thay đổi"})};
        });
        var client=Client(handler);
        await Assert.ThrowsAsync<AuthenticationApiException>(async()=>
        {if(action=="approve")await client.ApproveAsync(71,new(){RowVersion=8,AcknowledgeOutsideWarning=true});else if(action=="reject")await client.RejectAsync(71,new(){RowVersion=8,Reason=" Lý do "});else await client.DeleteDraftAsync(71,8);});
        Assert.Equal(1,handler.Calls);
    }
    [Theory][InlineData(400)][InlineData(401)][InlineData(403)][InlineData(404)][InlineData(409)][InlineData(503)]
    public async Task ReviewErrorsPreserveStructuredDataWithoutRetry(int status)
    {
        var handler=new Handler(_=>Task.FromResult(new HttpResponseMessage((HttpStatusCode)status){Content=JsonContent.Create(new{code="OutsideWarningAcknowledgmentRequired",outcomeUnknown=status==503,warnings=new[]{new TransportRequestReviewWarning("OutsideServiceArea","Cảnh báo mới",[12])},errors=new Dictionary<string,string[]>{{"Reason",["Lý do thiếu"]}}})}));
        var error=await Assert.ThrowsAsync<AuthenticationApiException>(()=>Client(handler).ApproveAsync(1,new(){RowVersion=3}));
        Assert.Equal((HttpStatusCode)status,error.StatusCode);Assert.Single(error.Warnings);Assert.Equal(status==503,error.OutcomeUnknown);Assert.Equal("Lý do thiếu",error.ValidationErrors!["Reason"][0]);Assert.Equal(1,handler.Calls);
    }
    [Fact]public async Task ReviewLostResponseIsUnknownAndNeverRetried()
    {
        var handler=new Handler(_=>throw new HttpRequestException("synthetic disconnect"));
        var error=await Assert.ThrowsAsync<AuthenticationApiException>(()=>Client(handler).DeleteDraftAsync(1,2));Assert.True(error.OutcomeUnknown);Assert.Equal(1,handler.Calls);
    }
}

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
