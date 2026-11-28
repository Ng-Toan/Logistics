using Logistics.Driver.Web.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddControllersWithViews(options => options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute()));
builder.Services.AddHttpClient<DriverAuthApiClient>(client =>
{
    var baseUrl = builder.Configuration["Api:BaseUrl"]
        ?? throw new InvalidOperationException("Api:BaseUrl chưa được cấu hình.");
    client.BaseAddress = new Uri(baseUrl, UriKind.Absolute);
});
builder.Services.AddSingleton<DriverGpsClient>();
builder.Services.AddHttpClient<DriverExecutionClient>(client =>
{
    client.BaseAddress = new Uri(builder.Configuration["Api:BaseUrl"] ?? throw new InvalidOperationException("Api:BaseUrl chưa được cấu hình."));
    client.Timeout = TimeSpan.FromSeconds(30);
});
builder.Services.AddHttpClient("DriverGps", c => c.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "Logistics.Driver.Session";
        options.Cookie.HttpOnly = true;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.LoginPath = "/account/login";
        options.AccessDeniedPath = "/account/change-temporary-password";
        options.SlidingExpiration = false;
        options.EventsType = typeof(DriverCookieEvents);
    });
builder.Services.AddScoped<DriverCookieEvents>();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<DriverSessionStore>();
builder.Services.AddAuthorization(options => options.AddPolicy("DriverAccess", policy =>
    policy.RequireAuthenticatedUser().RequireClaim("driver_session", "full")));

var app = builder.Build();
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}
app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.MapStaticAssets();
app.MapControllerRoute(name: "default", pattern: "{controller=Home}/{action=Index}/{id?}")
    .WithStaticAssets();
app.Run();

namespace Logistics.Driver.Web { public sealed class DriverWebMarker { } }
