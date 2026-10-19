using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Logistics.Driver.Web.Models;
using Microsoft.AspNetCore.Authorization;

namespace Logistics.Driver.Web.Controllers;

[Authorize(Policy = "DriverAccess")]
public class HomeController(IConfiguration configuration) : Controller
{
    public IActionResult Overview() => View();

    public IActionResult Profile() => View();

    public IActionResult Index()
    {
        ViewData["ApiBaseUrl"] = configuration["Api:BaseUrl"];
        return View();
    }

    public IActionResult Privacy()
    {
        return View();
    }

    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    [AllowAnonymous]
    public IActionResult Error()
    {
        return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
    }
}
