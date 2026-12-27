using System.Security.Claims;
using Logistics.Contracts.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Logistics.Driver.Web.Services;

public sealed class DriverCookieEvents(
    DriverAuthApiClient api,
    DriverSessionStore sessions,
    IHostApplicationLifetime? appLifetime = null) : CookieAuthenticationEvents
{
    public const string SessionId = "driver_session_id";
    private static readonly TimeSpan RefreshTimeout = TimeSpan.FromSeconds(15);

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
        if (session.MustChangePassword)
        {
            return;
        }

        var callerAborted = context.HttpContext.RequestAborted;
        await session.Gate.WaitAsync(callerAborted);
        try
        {
            if (!sessions.TryGet(id, out _))
            {
                context.RejectPrincipal();
                return;
            }

            if (session.AccessExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(1))
            {
                if (session.RefreshToken is null)
                {
                    Reject();
                    return;
                }

                var stopping = appLifetime?.ApplicationStopping ?? CancellationToken.None;
                using var refreshTimeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                refreshTimeout.CancelAfter(RefreshTimeout);

                LoginResponse renewed;
                try
                {
                    renewed = await api.RefreshAsync(session.RefreshToken, refreshTimeout.Token);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException) when (refreshTimeout.IsCancellationRequested)
                {
                    Reject();
                    return;
                }

                if (renewed.Role != "Driver" || renewed.MustChangePassword || renewed.RefreshToken is null ||
                    renewed.RefreshTokenExpiresAt is null)
                {
                    Reject();
                    return;
                }

                session.Update(renewed);
                sessions.Renew(id!, session);
                context.Properties.ExpiresUtc = renewed.RefreshTokenExpiresAt;
                context.ShouldRenew = true;

                // Preserve the rotated session even if the triggering client aborted mid-refresh.
                callerAborted.ThrowIfCancellationRequested();
            }

            if (!await api.IsActiveDriverAsync(session.AccessToken, callerAborted))
            {
                Reject();
            }
        }
        catch (OperationCanceledException) when (callerAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException)
        {
            Reject();
        }
        catch (DriverApiException)
        {
            Reject();
        }
        finally
        {
            session.Gate.Release();
        }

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
