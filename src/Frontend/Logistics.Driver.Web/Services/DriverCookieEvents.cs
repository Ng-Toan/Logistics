using System.Security.Claims;
using Logistics.Contracts.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Logistics.Driver.Web.Services;

public sealed class DriverCookieEvents(DriverAuthApiClient api, DriverSessionStore sessions) : CookieAuthenticationEvents
{
    public const string SessionId = "driver_session_id";

    public override async Task ValidatePrincipal(CookieValidatePrincipalContext context)
    {
        var id = context.Principal?.FindFirstValue(SessionId);
        if (context.Principal?.FindFirstValue(ClaimTypes.Role) != "Driver" ||
            !sessions.TryGet(id, out var session) || session is null ||
            session.MustChangePassword != context.Principal.HasClaim("driver_session", "password_change"))
        {
            context.RejectPrincipal();
            return;
        }
        if (session.MustChangePassword) return;

        await session.Gate.WaitAsync(context.HttpContext.RequestAborted);
        try
        {
            if (session.AccessExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(1))
            {
                if (session.RefreshToken is null) { Reject(); return; }
                var renewed = await api.RefreshAsync(session.RefreshToken, context.HttpContext.RequestAborted);
                if (renewed.Role != "Driver" || renewed.MustChangePassword || renewed.RefreshToken is null ||
                    renewed.RefreshTokenExpiresAt is null) { Reject(); return; }
                session.Update(renewed);
                sessions.Renew(id!, session);
                context.Properties.ExpiresUtc = renewed.RefreshTokenExpiresAt;
                context.ShouldRenew = true;
            }
            if (!await api.IsActiveDriverAsync(session.AccessToken, context.HttpContext.RequestAborted)) Reject();
        }
        catch (HttpRequestException) { Reject(); }
        catch (DriverApiException) { Reject(); }
        finally { session.Gate.Release(); }

        void Reject()
        {
            sessions.Remove(id);
            context.RejectPrincipal();
        }
    }

    public static AuthenticationProperties CreateProperties(LoginResponse session) => new()
    {
        IsPersistent = false,
        ExpiresUtc = session.MustChangePassword ? session.AccessTokenExpiresAt : session.RefreshTokenExpiresAt
    };
}
