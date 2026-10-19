using Logistics.Contracts.Realtime;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace Logistics.Driver.Web.Services;

// The browser only talks to Driver Web. The Backend access token stays in the server session.
public sealed class DriverGpsClient(IConfiguration configuration)
{
    public async Task<DriverLocationUpdated> SendAsync(string accessToken, DriverLocationRequest location,
        CancellationToken cancellationToken)
    {
        var baseUrl = configuration["Api:BaseUrl"]
            ?? throw new InvalidOperationException("Api:BaseUrl chưa được cấu hình.");
        var hubUrl = new Uri(new Uri(baseUrl, UriKind.Absolute), "hubs/logistics");
        await using var connection = new HubConnectionBuilder()
            .WithUrl(hubUrl, options => options.AccessTokenProvider = () => Task.FromResult<string?>(accessToken))
            .Build();
        await connection.StartAsync(cancellationToken);
        return await connection.InvokeAsync<DriverLocationUpdated>("SendLocation", location, cancellationToken);
    }
}
