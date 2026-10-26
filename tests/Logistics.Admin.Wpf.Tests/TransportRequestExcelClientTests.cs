using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Tests;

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
