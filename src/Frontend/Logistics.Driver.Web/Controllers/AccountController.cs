using System.Net;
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
        catch (HttpRequestException) { ModelState.AddModelError(string.Empty, "Không kết nối được máy chủ. Vui lòng thử lại."); }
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
        catch (HttpRequestException) { ModelState.AddModelError(string.Empty, "Không kết nối được máy chủ. Vui lòng thử lại."); }
        return View(form);
    }

    [Authorize(Policy = "DriverAccess")]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    [HttpGet("change-password")]
    public IActionResult ChangePassword()
    {
        if (!User.HasClaim("driver_session", "full"))
        {
            return Forbid();
        }

        return View(new ChangeOwnPasswordForm());
    }

    [Authorize(Policy = "DriverAccess")]
    [ValidateAntiForgeryToken]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    [HttpPost("change-password")]
    public async Task<IActionResult> ChangePassword(ChangeOwnPasswordForm form, CancellationToken cancellationToken)
    {
        if (!User.HasClaim("driver_session", "full"))
        {
            return Forbid();
        }

        if (form.NewPassword != form.ConfirmNewPassword)
        {
            ModelState.AddModelError(nameof(form.ConfirmNewPassword), "Xác nhận mật khẩu không khớp.");
        }

        if (!ModelState.IsValid)
        {
            return View(form);
        }

        var sessionId = User.FindFirstValue(DriverCookieEvents.SessionId);
        if (!sessions.TryGet(sessionId, out var current) || current is null || current.MustChangePassword)
        {
            return Challenge();
        }

        try
        {
            await current.Gate.WaitAsync(cancellationToken);
            try
            {
                if (!sessions.TryGet(sessionId, out var latest) || latest is null || latest.MustChangePassword)
                {
                    return Challenge();
                }

                await api.ChangePasswordNoContentAsync(latest.AccessToken, new ChangePasswordRequest
                {
                    CurrentPassword = form.CurrentPassword,
                    NewPassword = form.NewPassword,
                    ConfirmNewPassword = form.ConfirmNewPassword
                }, cancellationToken);
            }
            finally
            {
                current.Gate.Release();
            }

            sessions.Remove(sessionId);
            await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            TempData["Notice"] = "Đổi mật khẩu thành công. Vui lòng đăng nhập lại bằng mật khẩu mới.";
            return RedirectToAction(nameof(Login));
        }
        catch (DriverApiException error) when ((int)error.StatusCode < 500 && error.Message == DriverPasswordPolicy.ErrorMessage)
        {
            ModelState.AddModelError(nameof(form.NewPassword), error.SafeMessage);
            return View(form);
        }
        catch (DriverApiException error) when (error.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            ModelState.AddModelError(string.Empty, error.SafeMessage);
            return View(form);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or DriverApiException)
        {
            sessions.Remove(sessionId);
            await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            TempData["Notice"] = "Chưa xác định được kết quả đổi mật khẩu do gián đoạn kết nối hoặc lỗi máy chủ. Phiên hiện tại đã được đóng để bảo mật — vui lòng không gửi lại ngay mà hãy thử đăng nhập lại bằng mật khẩu mới (hoặc mật khẩu cũ nếu chưa đổi).";
            return RedirectToAction(nameof(Login));
        }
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
            : "Đã xóa phiên trên trình duyệt; máy chủ chưa xác nhận thu hồi phiên. Vui lòng thử lại khi dịch vụ hoạt động.";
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
