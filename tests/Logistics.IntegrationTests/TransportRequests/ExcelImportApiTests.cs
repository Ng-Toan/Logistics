using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Application.TransportRequests;
using Logistics.Application.Authentication.Abstractions;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Infrastructure.Persistence;
using Logistics.IntegrationTests.Geospatial;
using Logistics.Tests.Shared;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Logistics.IntegrationTests.TransportRequests;

// Real HTTP/authentication/controller/parser/customer guard; isolated EF InMemory, no PostgreSQL claims.
public sealed class ExcelImportApiTests
{
    private const string Url = "/api/transport-requests/import/excel";
    private static MultipartFormDataContent File(byte[] bytes, string name = "request.xlsx", string field = "file")
    {
        var body = new MultipartFormDataContent();
        body.Add(new ByteArrayContent(bytes), field, name); return body;
    }
    private static byte[] Valid()
    { using var book = ExcelWorkbooks.Valid(); using var stream = ExcelWorkbooks.Save(book); return stream.ToArray(); }
    private static HttpClient Admin(GeoApiTests.GeoFactory factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(factory.Admin));
        return client;
    }

    [Fact]
    public async Task OnlyAdminWithFullAccessCanImport()
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = factory.CreateClient();
        foreach (var (token, expected) in new (string? Token, HttpStatusCode Status)[]
        {
            (null, HttpStatusCode.Unauthorized), ("invalid", HttpStatusCode.Unauthorized),
            (factory.Token(factory.Driver), HttpStatusCode.Forbidden),
            (factory.Token(factory.Admin, passwordChangeOnly: true), HttpStatusCode.Unauthorized)
        })
        {
            client.DefaultRequestHeaders.Authorization = token is null ? null : new AuthenticationHeaderValue("Bearer", token);
            using var body = File(Valid()); using var response = await client.PostAsync(Url, body);
            Assert.Equal(expected, response.StatusCode);
        }
    }

    [Theory][InlineData("eligible")][InlineData("unverified")][InlineData("inactive")][InlineData("missing")][InlineData("wrongCase")]
    public async Task ResolveIsExactAndReadOnly_AndDoesNotClaimDataIsReadyToSave(string state)
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = Admin(factory);
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
        if (state != "missing")
        {
            db.Customers.Add(new Customer { Id = 991, CustomerCode = state == "wrongCase" ? "kh-test" : "KH-TEST",
                CustomerName = "Khách kiểm thử", Email = "fixture@example.invalid", Phone = "0901234567",
                IsActive = state != "inactive", EmailVerifiedAt = state == "unverified" ? null : DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        var count = db.Customers.Count(); using var body = File(Valid());
        using var response = await client.PostAsync(Url, body); Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<TransportRequestImportResult>())!;
        Assert.True(result.CanPopulateForm); Assert.True(result.RequiresReview); Assert.Equal("Excel", result.Source);
        Assert.Equal("KH-TEST", result.CustomerCode);
        if (state == "eligible") { Assert.Equal(991, result.Customer!.Id); Assert.False(result.HasErrors); }
        else { Assert.Null(result.Customer); Assert.Contains(result.Issues, i => i.Code == "CustomerNotEligible"); }
        Assert.Equal(count, db.Customers.Count()); Assert.Empty(db.TransportRequests); Assert.Empty(db.RequestStops); Assert.Empty(db.CargoLots);
        Assert.Empty(db.Suppliers);
        Assert.Equal(0, factory.Providers.Calls); Assert.Equal(0, factory.Providers.AreaCalls);
    }

    [Fact]
    public async Task DataErrorsReturnOtherRowsAndFieldLocations()
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = Admin(factory);
        using var book = ExcelWorkbooks.Valid(); book.Worksheet("Lô hàng").Cell(2, 9).Value = "G99";
        using var stream = ExcelWorkbooks.Save(book); using var body = File(stream.ToArray());
        using var response = await client.PostAsync(Url, body); Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<TransportRequestImportResult>())!;
        Assert.Equal(2, result.CargoLots.Count); Assert.Null(result.CargoLots[0].DeliveryStopKey);
        Assert.NotNull(result.CargoLots[1].DeliveryStopKey);
        Assert.Contains(result.Issues, i => i.Code == "UnresolvedStop" && i.Row == 2 && i.Column == "Mã điểm giao");
    }

    [Theory][InlineData("corrupt", 400)][InlineData("extension", 400)][InlineData("oversized", 413)]
    [InlineData("multiple", 400)][InlineData("wrongField", 400)][InlineData("empty", 400)]
    public async Task FileFailuresUseSafeHttpErrors(string kind, int status)
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = Admin(factory);
        var bytes = kind == "oversized" ? new byte[5 * 1024 * 1024 + 1] : kind == "corrupt" ? new byte[] { 1, 2, 3 } : kind == "empty" ? [] : Valid();
        using var body = File(bytes, kind == "extension" ? "request.xls" : "request.xlsx", kind == "wrongField" ? "other" : "file");
        if (kind == "multiple") body.Add(new ByteArrayContent(Valid()), "file", "second.xlsx");
        using var response = await client.PostAsync(Url, body); Assert.Equal((HttpStatusCode)status, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync(); Assert.DoesNotContain("StackTrace", text);
        Assert.DoesNotContain("System.IO", text);
        if (kind is "corrupt" or "empty" or "extension" or "oversized")
        {
            using var json = JsonDocument.Parse(text); Assert.False(json.RootElement.GetProperty("canPopulateForm").GetBoolean());
            Assert.NotEmpty(json.RootElement.GetProperty("code").GetString()!);
        }
    }

    [Theory][InlineData("FixedForm")][InlineData("OCR")][InlineData("2")][InlineData("")]
    public async Task UnsupportedCreateSourceIsRejectedBeforeTransaction(string source)
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = Admin(factory);
        using var response = await client.PostAsJsonAsync("/api/transport-requests", new CreateTransportRequestDraftRequest { CustomerId = 1, SourceType = source });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(json.RootElement.GetProperty("errors").TryGetProperty("SourceType", out _));
    }

    [Theory][InlineData("Manual")][InlineData("Excel")]
    public async Task BothSourcesStillRequireCoordinatesWhenSaving(string source)
    {
        using var factory = new GeoApiTests.GeoFactory(); using var client = Admin(factory);
        using var response = await client.PostAsJsonAsync("/api/transport-requests", new CreateTransportRequestDraftRequest
        {
            SourceType = source, CustomerId = 1, Stops = [new RequestStopInput { ClientKey = Guid.NewGuid(), StopType = "PICKUP",
                SequenceNumber = 1, ContactName = "Liên hệ", ContactPhone = "0901234567", Address = "Địa chỉ lấy" }]
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync(); Assert.Contains("Latitude", text); Assert.Contains("Longitude", text);
    }

    private sealed class CanceledImport : ITransportRequestExcelImportService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<TransportRequestImportResult> ImportAsync(Stream file, CancellationToken cancellationToken = default)
        { Started.SetResult(); await Task.Delay(Timeout.Infinite, cancellationToken); throw new InvalidOperationException(); }
    }

    [Fact]
    public async Task RequestCancellationFlowsToImportWithoutWrites()
    {
        using var source = new GeoApiTests.GeoFactory();
        var importer = new CanceledImport();
        using var factory = source.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        { s.RemoveAll<ITransportRequestExcelImportService>(); s.AddSingleton<ITransportRequestExcelImportService>(importer); }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(source.Admin).Token);
        using var body = File(Valid()); using var cancel = new CancellationTokenSource();
        var response = client.PostAsync(Url, body, cancel.Token);
        await importer.Started.Task.WaitAsync(TimeSpan.FromSeconds(10)); cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => response);
        using var scope = factory.Services.CreateScope();
        Assert.Empty(scope.ServiceProvider.GetRequiredService<LogisticsDbContext>().TransportRequests);
    }
}
