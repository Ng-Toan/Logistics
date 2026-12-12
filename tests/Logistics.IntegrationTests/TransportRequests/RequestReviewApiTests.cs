using Logistics.Application.Authentication.Abstractions;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Logistics.IntegrationTests.TransportRequests;

// HTTP/auth/serialization only; PostgreSQL tests separately exercise the actual service.
public sealed class RequestReviewApiTests
{
    private sealed class ReviewSpy : ITransportRequestReviewService
    {
        public long Actor; public int Calls; public bool OutcomeUnknown; public string? Reason;
        public Task<TransportRequestDetailResponse> ApproveAsync(long id,ApproveTransportRequestRequest input,long actor,CancellationToken ct=default)
        { Actor=actor;Calls++;throw new RequestReviewAcknowledgmentException([new("OutsideServiceArea","fixture warning",[7])]); }
        public Task<TransportRequestDetailResponse> RejectAsync(long id,RejectTransportRequestRequest input,long actor,CancellationToken ct=default)
        { Actor=actor;Reason=input.Reason;Calls++;throw new Logistics.Application.Common.Exceptions.ConflictException("fixture conflict"); }
        public Task<TransportRequestSoftDeleteResponse> DeleteDraftAsync(long id,DeleteTransportRequestDraftRequest input,long actor,CancellationToken ct=default)
        { Actor=actor;Calls++;if(OutcomeUnknown)throw new RequestReviewStorageException(true);return Task.FromResult(new TransportRequestSoftDeleteResponse(id,"SYNTHETIC",DateTimeOffset.UtcNow,8)); }
    }

    [Theory]
    [InlineData("approve")] [InlineData("reject")] [InlineData("delete")]
    public async Task RoutesRequireAdminAndValidateInput(string action)
    {
        using var source=new GeoApiTests.GeoFactory(); var spy=new ReviewSpy();
        using var factory=source.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>{s.RemoveAll<ITransportRequestReviewService>();s.AddSingleton<ITransportRequestReviewService>(spy);}));
        using var client=factory.CreateClient();
        Task<HttpResponseMessage> Send(string body="{}") => action=="delete" ? client.DeleteAsync("/api/transport-requests/1")
            : client.PostAsync("/api/transport-requests/1/"+action,new StringContent(body,Encoding.UTF8,"application/json"));
        using var anonymous=await Send();Assert.Equal(HttpStatusCode.Unauthorized,anonymous.StatusCode);
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(source.Driver).Token);
        using var driver=await Send();Assert.Equal(HttpStatusCode.Forbidden,driver.StatusCode);
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(source.Admin).Token);
        using var invalid=await Send();Assert.Equal(HttpStatusCode.BadRequest,invalid.StatusCode);Assert.Equal(0,spy.Calls);
    }

    [Fact]
    public async Task UnknownCommitOutcomeIsExplicitAndDoesNotLeakProviderDetails()
    {
        using var source=new GeoApiTests.GeoFactory(); var spy=new ReviewSpy { OutcomeUnknown=true };
        using var factory=source.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>{s.RemoveAll<ITransportRequestReviewService>();s.AddSingleton<ITransportRequestReviewService>(spy);}));
        using var client=factory.CreateClient();client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(source.Admin).Token);
        using var response=await client.DeleteAsync("/api/transport-requests/1?rowVersion=0");
        Assert.Equal(HttpStatusCode.ServiceUnavailable,response.StatusCode);
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("RequestOutcomeUnknown",json.RootElement.GetProperty("code").GetString());
        Assert.True(json.RootElement.GetProperty("outcomeUnknown").GetBoolean());
        Assert.Equal(1,spy.Calls);
    }

    [Fact]
    public async Task ActorComesFromPrincipalAndWarningIsStructured()
    {
        using var source=new GeoApiTests.GeoFactory(); var spy=new ReviewSpy();
        using var factory=source.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>{s.RemoveAll<ITransportRequestReviewService>();s.AddSingleton<ITransportRequestReviewService>(spy);}));
        using var client=factory.CreateClient();client.DefaultRequestHeaders.Authorization=new("Bearer",factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(source.Admin).Token);
        using var response=await client.PostAsJsonAsync("/api/transport-requests/1/approve",new {rowVersion=0,actorAccountId=999,approvedAt="2000-01-01T00:00:00Z",status="Approved"});
        Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);Assert.Equal(source.Admin.Id,spy.Actor);
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("OutsideWarningAcknowledgmentRequired",json.RootElement.GetProperty("code").GetString());
        Assert.Equal(1,json.RootElement.GetProperty("warnings").GetArrayLength());
        Assert.True(json.RootElement.GetProperty("errors").TryGetProperty("AcknowledgeOutsideWarning",out _));
        using var deleted=await client.DeleteAsync("/api/transport-requests/1?rowVersion=0");
        Assert.Equal(HttpStatusCode.OK,deleted.StatusCode);
        Assert.Equal(8,(await deleted.Content.ReadFromJsonAsync<TransportRequestSoftDeleteResponse>())!.RowVersion);
        using var rejected=await client.PostAsJsonAsync("/api/transport-requests/1/reject",new{rowVersion=0,reason="Lý do kiểm thử"});
        Assert.Equal(HttpStatusCode.Conflict,rejected.StatusCode);
    }

    [Theory]
    [InlineData(4, false)] [InlineData(5, true)] [InlineData(9, true)] [InlineData(10, true)] [InlineData(500, true)] [InlineData(501, false)]
    public async Task RejectionLengthIsValidatedBeforeTheService(int length, bool valid)
        => await CheckReason(" \t" + new string('Á', length) + "\n\u00a0", valid);

    [Theory]
    [InlineData(null, false)] [InlineData("", false)] [InlineData(" \t\n\u00a0", false)]
    [InlineData("1234567890", false)] [InlineData("١٢٣٤٥٦٧٨٩٠", false)]
    [InlineData("----------", false)] [InlineData("😀😀😀😀😀", false)]
    [InlineData("  Thiếu địa chỉ giao hàng  ", true)] [InlineData("Không đủ\nhàng để giao", true)]
    [InlineData("  Trễ hàng  ", true)] [InlineData("  Trễ  ", false)] [InlineData("12345", false)]
    public async Task RejectionRequiresLettersIncludingForDirectHttpCalls(string? reason, bool valid)
        => await CheckReason(reason, valid);

    private static async Task CheckReason(string? reason, bool valid)
    {
        using var source = new GeoApiTests.GeoFactory(); var spy = new ReviewSpy();
        using var factory = source.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        { s.RemoveAll<ITransportRequestReviewService>(); s.AddSingleton<ITransportRequestReviewService>(spy); }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(source.Admin).Token);
        using var response = await client.PostAsJsonAsync("/api/transport-requests/1/reject", new { rowVersion = 0, reason });
        // The spy returns a conflict when validation permits the service call; it never writes data.
        Assert.Equal(valid ? HttpStatusCode.Conflict : HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(valid ? 1 : 0, spy.Calls);
        if (valid) Assert.Equal(reason!.Trim(), spy.Reason);
        else
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True(json.RootElement.GetProperty("errors").TryGetProperty("Reason", out _));
        }
    }
}
