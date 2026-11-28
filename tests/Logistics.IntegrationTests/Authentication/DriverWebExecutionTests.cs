extern alias DriverWeb;
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;

namespace Logistics.IntegrationTests.Authentication;

public sealed partial class DriverWebAuthTests
{
    [Theory][InlineData("start")][InlineData("depot-return-start")][InlineData("depot-return-confirm")]
    public async Task ExecutionProxyRequiresCookieAndCsrfAndKeepsBackendTokenOnServer(string operation)
    {
        var backend=new FakeBackend();using var f=CreateFactory(backend);using var client=CreateClient(f);
        Assert.Equal(HttpStatusCode.Redirect,(await client.GetAsync("/driver-data/execution")).StatusCode);
        await LoginFullAsync(client);
        var page=await client.GetStringAsync("/Home/Overview");
        Assert.DoesNotContain("accessToken",page);Assert.DoesNotContain("refreshToken",page);
        Assert.Equal(HttpStatusCode.OK,(await client.GetAsync("/driver-data/execution")).StatusCode);
        var input=new {rowVersion=1,commandId=Guid.NewGuid()};
        Assert.Equal(HttpStatusCode.BadRequest,(await client.PostAsJsonAsync($"/driver-data/execution/31/{operation}",input)).StatusCode);
        Assert.False(backend.Calls.ContainsKey($"/api/trip-execution/31/{operation}"));
        var token=Regex.Match(page,"name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        using var request=new HttpRequestMessage(HttpMethod.Post,$"/driver-data/execution/31/{operation}"){Content=JsonContent.Create(input)};
        request.Headers.Add("RequestVerificationToken",token);
        Assert.Equal(HttpStatusCode.OK,(await client.SendAsync(request)).StatusCode);
        Assert.Equal(1,backend.Calls[$"/api/trip-execution/31/{operation}"]);
    }
}
