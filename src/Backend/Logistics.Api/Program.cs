using Logistics.Infrastructure;
using Logistics.Api.ExceptionHandling;
using Logistics.Api;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Authentication;
using Logistics.Infrastructure.Geospatial;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using System.Text;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Logistics.Application.Authentication;

// Build and publish both package configuration and datasets beside the API assembly.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});

// Dataset defaults have lower priority than appsettings, local secrets, environment and command-line settings.
builder.Configuration.Sources.Insert(0, new Microsoft.Extensions.Configuration.Json.JsonConfigurationSource
{
    Path = "appsettings.Geospatial.json",
    FileProvider = builder.Environment.ContentRootFileProvider,
    Optional = false,
    ReloadOnChange = false
});

// Add services to the container.

builder.Services.AddControllers();
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddAntiforgery();
builder.Services.AddOpenApi();

builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddGeospatial(builder.Configuration);

var jwtOptions = builder.Configuration
    .GetRequiredSection(JwtOptions.SectionName)
    .Get<JwtOptions>()
    ?? throw new InvalidOperationException("JWT configuration was not found.");

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtOptions.Issuer,
            ValidateAudience = true,
            ValidAudience = jwtOptions.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOptions.SigningKey)),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero,
            NameClaimType = JwtRegisteredClaimNames.UniqueName,
            RoleClaimType = "role"
        };
        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = async context =>
            {
                var accountIdValue = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier)
                    ?? context.Principal?.FindFirstValue(JwtRegisteredClaimNames.Sub);
                if (!long.TryParse(accountIdValue, out var accountId))
                {
                    context.Fail("Access token không có account id hợp lệ.");
                    return;
                }

                var db = context.HttpContext.RequestServices.GetRequiredService<LogisticsDbContext>();
                var account = await db.Accounts.AsNoTracking()
                    .SingleOrDefaultAsync(candidate => candidate.Id == accountId, context.HttpContext.RequestAborted);
                if (account is null || account.Status != AccountStatus.Active)
                {
                    context.Fail("Tài khoản đã bị khóa hoặc không còn tồn tại.");
                    return;
                }

                var credentialStamp = context.Principal?.FindFirstValue(AccountCredentialStamp.ClaimType);
                if (!string.Equals(
                    credentialStamp,
                    AccountCredentialStamp.Compute(account.PasswordHash, jwtOptions.SigningKey),
                    StringComparison.Ordinal))
                {
                    context.Fail("Token đã hết hiệu lực sau khi mật khẩu tài khoản thay đổi.");
                    return;
                }

                var tokenPurpose = context.Principal?.FindFirstValue("token_purpose");
                if (account.MustChangePassword)
                {
                    if (account.TemporaryPasswordExpiresAt <= DateTimeOffset.UtcNow)
                    {
                        context.Fail("Mật khẩu tạm đã hết hạn.");
                        return;
                    }
                    if (tokenPurpose != "password_change")
                    {
                        context.Fail("Tài khoản phải đổi mật khẩu tạm thời.");
                        return;
                    }
                }
                else if (tokenPurpose == "password_change")
                {
                    context.Fail("Token đổi mật khẩu tạm đã hết hiệu lực.");
                }
            }
        };
    });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(AuthorizationPolicies.AccessTokenOnly, policy =>
        policy.RequireAuthenticatedUser().RequireClaim("token_purpose", "access"));
    options.AddPolicy(AuthorizationPolicies.PasswordChangeOnly, policy =>
        policy.RequireAuthenticatedUser()
            .RequireClaim("token_purpose", "password_change")
            .RequireClaim("must_change_password", "true"));
    options.AddPolicy(AuthorizationPolicies.AdminOnly, policy =>
        policy.RequireRole(AccountRole.Admin.ToString()).RequireClaim("token_purpose", "access"));
    options.AddPolicy(AuthorizationPolicies.DriverOnly, policy =>
        policy.RequireRole(AccountRole.Driver.ToString()).RequireClaim("token_purpose", "access"));
});

builder.Services.AddProblemDetails(options =>
{
    options.CustomizeProblemDetails = context =>
    {
        context.ProblemDetails.Extensions["traceId"] =
            context.HttpContext.TraceIdentifier;
    };
});

builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<DevelopmentAdminSeeder>().SeedAsync();
}

app.UseExceptionHandler();
app.UseStatusCodePages();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapHealthChecks("/health");

app.Run();

public partial class Program { }
