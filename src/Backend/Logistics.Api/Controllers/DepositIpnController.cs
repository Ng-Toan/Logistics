using Logistics.Application.Contracts;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

public sealed record VnPayIpnResponse(
    [property: JsonPropertyName("RspCode")] string RspCode,
    [property: JsonPropertyName("Message")] string Message);

[ApiController, AllowAnonymous, Route("api/deposit/vnpay/ipn")]
public sealed class DepositIpnController(IDepositPaymentService payments) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        DepositCallbackResult result;
        try { result = await payments.ProcessIpnAsync(Request.Query.ToDictionary(x => x.Key, x => x.Value.ToString()), ct); }
        catch (ContractUnavailableException) { result = new("99", "Service unavailable"); }
        return Ok(new VnPayIpnResponse(result.RspCode, result.Message));
    }
}
