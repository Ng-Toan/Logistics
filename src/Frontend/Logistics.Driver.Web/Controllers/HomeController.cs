using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Logistics.Driver.Web.Models;
using Microsoft.AspNetCore.Authorization;

namespace Logistics.Driver.Web.Controllers;

[Authorize(Policy = "DriverAccess")]
public class HomeController : Controller
{
    public IActionResult Overview() => View();

    public IActionResult Profile() => View();

    public IActionResult Schedule() => View();

    public IActionResult Notifications() => View();

    public IActionResult Index() => View(nameof(Overview));

    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Payroll() => View();

    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult History() => View();

    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    [AllowAnonymous]
    public IActionResult Error()
    {
        return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
    }
}
