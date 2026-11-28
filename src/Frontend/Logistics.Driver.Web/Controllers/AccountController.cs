using System.Security.Claims;
using Logistics.Contracts.Authentication;
using Logistics.Driver.Web.Models;
using Logistics.Driver.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Driver.Web.Controllers;

[Route("account")]
public sealed class AccountController(DriverAuthApiClient api, DriverSessionStore sessions) : Controller
{
    [AllowAnonymous]
    [HttpGet("login")]
    public IActionResult Login()
    {
        if (User.HasClaim("driver_session", "full")) return RedirectToAction("Overview", "Home");
        if (User.HasClaim("driver_session", "password_change")) return RedirectToAction(nameof(ChangeTemporaryPassword));
        return View(new DriverLoginForm());
    }

    [AllowAnonymous]
    [HttpPost("login")]
    public async Task<IActionResult> Login(DriverLoginForm form, CancellationToken cancellationToken)
    {
        if (User.HasClaim("driver_session", "full")) return RedirectToAction("Overview", "Home");
        if (User.HasClaim("driver_session", "password_change")) return RedirectToAction(nameof(ChangeTemporaryPassword));
        if (!ModelState.IsValid) return View(form);
        try
        {
            var session = await api.LoginAsync(form.Username.Trim(), form.Password, cancellationToken);
            if (session.Role != "Driver" || (session.MustChangePassword == (session.RefreshToken is not null)))
            {
                ModelState.AddModelError(string.Empty, "Phiên Driver không hợp lệ.");
                return View(form);
            }
            sessions.Remove(User.FindFirstValue(DriverCookieEvents.SessionId));
            await SignInDriverAsync(session);
            return session.MustChangePassword
                ? RedirectToAction(nameof(ChangeTemporaryPassword))
                : RedirectToAction("Overview", "Home");
        }
        catch (DriverApiException error) { ModelState.AddModelError(string.Empty, error.SafeMessage); }
        catch (HttpRequestException) { ModelState.AddModelError(string.Empty, "Không kết nối được Backend. Vui lòng thử lại."); }
        return View(form);
    }

    [Authorize]
    [HttpGet("change-temporary-password")]
    public IActionResult ChangeTemporaryPassword()
    {
        if (User.HasClaim("driver_session", "full")) return RedirectToAction("Overview", "Home");
        return View(new TemporaryPasswordForm());
    }

    [Authorize]
    [HttpPost("change-temporary-password")]
    public async Task<IActionResult> ChangeTemporaryPassword(TemporaryPasswordForm form, CancellationToken cancellationToken)
    {
        if (!User.HasClaim("driver_session", "password_change")) return Forbid();
        if (form.NewPassword != form.ConfirmNewPassword)
            ModelState.AddModelError(nameof(form.ConfirmNewPassword), "Xác nhận mật khẩu không khớp.");
        if (!ModelState.IsValid) return View(form);
        try
        {
            if (!sessions.TryGet(User.FindFirstValue(DriverCookieEvents.SessionId), out var current) ||
                current is null || !current.MustChangePassword) return Challenge();
            var session = await api.ChangeTemporaryPasswordAsync(current.AccessToken, new ChangePasswordRequest
            {
                CurrentPassword = form.CurrentPassword,
                NewPassword = form.NewPassword,
                ConfirmNewPassword = form.ConfirmNewPassword
            }, cancellationToken);
            if (session.Role != "Driver" || session.MustChangePassword || session.RefreshToken is null)
            {
                ModelState.AddModelError(string.Empty, "Phiên Driver sau khi đổi mật khẩu không hợp lệ.");
                return View(form);
            }
            sessions.Remove(User.FindFirstValue(DriverCookieEvents.SessionId));
            await SignInDriverAsync(session);
            TempData["Notice"] = "Đổi mật khẩu thành công.";
            return RedirectToAction("Overview", "Home");
        }
        catch (DriverApiException error) when (error.Message == DriverPasswordPolicy.ErrorMessage)
        {
            ModelState.AddModelError(nameof(form.NewPassword), error.SafeMessage);
        }
        catch (DriverApiException error) { ModelState.AddModelError(string.Empty, error.SafeMessage); }
        catch (HttpRequestException) { ModelState.AddModelError(string.Empty, "Không kết nối được Backend. Vui lòng thử lại."); }
        return View(form);
    }

    [Authorize]
    [HttpGet("logout")]
    public IActionResult LogoutGet()
    {
        Response.Headers.Allow = "POST";
        return StatusCode(StatusCodes.Status405MethodNotAllowed);
    }

    [Authorize]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        var id = User.FindFirstValue(DriverCookieEvents.SessionId);
        var revoked = false;
        if (sessions.TryGet(id, out var session) && session?.RefreshToken is not null)
        {
            try
            {
                await session.Gate.WaitAsync(cancellationToken);
                try { await api.LogoutAsync(session.AccessToken, session.RefreshToken!, cancellationToken); }
                finally { session.Gate.Release(); }
                revoked = true;
            }
            catch (HttpRequestException) { }
            catch (DriverApiException) { }
        }
        else revoked = true; // Password-change tickets have no refresh token to revoke.

        sessions.Remove(id);
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        TempData["Notice"] = revoked
            ? "Đã đăng xuất."
            : "Đã xóa phiên trên trình duyệt; Backend chưa xác nhận thu hồi phiên. Vui lòng thử lại khi dịch vụ hoạt động.";
        return RedirectToAction(nameof(Login));
    }

    private Task SignInDriverAsync(LoginResponse session)
    {
        var id = sessions.Add(session);
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, session.AccountId.ToString()),
            new Claim(ClaimTypes.Name, session.Username),
            new Claim(ClaimTypes.Role, "Driver"),
            new Claim("driver_session", session.MustChangePassword ? "password_change" : "full"),
            new Claim(DriverCookieEvents.SessionId, id)
        };
        return HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)),
            DriverCookieEvents.CreateProperties(session));
    }
}
