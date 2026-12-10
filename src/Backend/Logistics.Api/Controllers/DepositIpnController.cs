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
        try
        {
            var fields = Request.Query.ToDictionary(x => x.Key, x => x.Value.ToString());
            result = fields.GetValueOrDefault("vnp_TxnRef")?.StartsWith("F34", StringComparison.Ordinal) == true
                ? await HttpContext.RequestServices.GetRequiredService<Logistics.Infrastructure.Contracts.FinalPaymentGateway>().Apply(fields, false, ct)
                : await payments.ProcessIpnAsync(fields, ct);
        }
        catch (ContractUnavailableException) { result = new("99", "Service unavailable"); }
        catch (Logistics.Application.Common.Exceptions.ConflictException) { result = new("99", "Requires reconciliation"); }
        return Ok(new VnPayIpnResponse(result.RspCode, result.Message));
    }
}
