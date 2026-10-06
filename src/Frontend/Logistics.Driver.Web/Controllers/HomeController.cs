using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Logistics.Driver.Web.Models;

namespace Logistics.Driver.Web.Controllers;

public class HomeController(IConfiguration configuration) : Controller
{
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
    public IActionResult Error()
    {
        return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
    }
}
