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
using Logistics.Api.Realtime;
using Logistics.Application.Realtime;
using Logistics.Infrastructure.Persistence.Migrations;
using Microsoft.AspNetCore.HttpOverrides;
using System.Net;

// Build and publish both package configuration and datasets beside the API assembly.
// A separate maintenance binary can reuse the running backend's configuration directory
// without overwriting its locked assemblies or copying/printing configuration values.
var configurationRoot=AppContext.BaseDirectory;
if(args.Contains("--fulfillment-local-upgrade"))
{
    var rootArgument=Array.IndexOf(args,"--maintenance-config-root");
    if(rootArgument>=0&&rootArgument+1<args.Length)configurationRoot=Path.GetFullPath(args[rootArgument+1]);
}
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = configurationRoot
});
// Hosting's Information-level request-start log includes raw query strings. Public
// quotation links carry bearer secrets; keep request diagnostics at Warning rather
// than logging those tokens. Does not change LOG-20 token/email behavior.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
if(builder.Configuration.GetValue<bool>("maintenance-verify-reads"))builder.Logging.ClearProviders();

// The standalone entry point uses this API's exact configuration stack (including User Secrets),
// but never builds/starts the HTTP host, seeder or hosted services.
if (builder.Configuration["fulfillment-local-upgrade"] is not null&&!builder.Configuration.GetValue<bool>("maintenance-verify-reads"))
{
    Console.WriteLine($"Maintenance environment: {builder.Environment.EnvironmentName}; configuration directory: {builder.Environment.ContentRootPath}");
    var effectiveConnectionProvider=((IConfigurationRoot)builder.Configuration).Providers.Reverse().FirstOrDefault(p=>p.TryGet("ConnectionStrings:DefaultConnection",out _));
    Console.WriteLine($"Connection provider type: {effectiveConnectionProvider?.GetType().Name??"unavailable"}");
    if(builder.Configuration["database-command"] is not null || builder.Configuration["fulfillment-maintenance"] is not null)
    {Console.Error.WriteLine("Chạy local upgrade riêng, không ghép với lệnh migration/maintenance khác.");Environment.ExitCode=2;return;}
    Environment.ExitCode=await Logistics.Infrastructure.TransportRequests.FulfillmentLocalUpgradeCommands.ExecuteAsync(builder.Configuration);
    return;
}
if (builder.Configuration["fulfillment-maintenance"] is not null)
{
    if(builder.Configuration["database-command"] is not null)
    {Console.Error.WriteLine("Chạy migration và maintenance bằng hai lệnh riêng.");Environment.ExitCode=2;return;}
    Environment.ExitCode=await Logistics.Infrastructure.TransportRequests.FulfillmentMaintenanceCommands.ExecuteAsync(builder.Configuration,Console.Out,Console.Error);
    return;
}
if (builder.Configuration["database-command"] is not null)
{
    Environment.ExitCode = MigrationCommands.Execute(builder.Configuration, Console.Out, Console.Error);
    return;
}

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
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<Logistics.Application.Staff.IStaffWorkflowActor, Logistics.Api.Staff.HttpStaffWorkflowActor>();
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddAntiforgery();
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    // The local ngrok tunnel terminates at loopback. Trust only that proxy's
    // client IP, which VNPay requires in vnp_IpAddr (not the ::1 socket peer).
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
    options.ForwardLimit = 1;
    options.KnownProxies.Add(IPAddress.Loopback);
    options.KnownProxies.Add(IPAddress.IPv6Loopback);
});
builder.Services.AddOpenApi();
builder.Services.AddSignalR();
builder.Services.AddScoped<IRealtimeEventPublisher, SignalRRealtimeEventPublisher>();
builder.Services.AddHostedService<GpsRealtimeOutboxWorker>();
builder.Services.AddHostedService<GpsRetentionWorker>();
builder.Services.AddHostedService<DirectAssignmentOutboxWorker>();

builder.Services.AddCors(options => options.AddPolicy("DriverWeb", policy => policy
    .WithOrigins("http://localhost:5094", "https://localhost:7049")
    .AllowAnyHeader().AllowAnyMethod().AllowCredentials()));

builder.Services.AddInfrastructure(builder.Configuration, validateSmtpOnStart: !builder.Environment.IsDevelopment());
Logistics.Infrastructure.AiAssistant.AiAssistantRegistration.AddAiAssistant(builder.Services, builder.Configuration);
builder.Services.AddSingleton<Logistics.Application.Quotations.IQuotationPayloadProtector, Logistics.Api.Quotations.QuotationPayloadProtector>();
builder.Services.AddHostedService<Logistics.Api.Quotations.QuotationOutboxWorker>();
builder.Services.AddSingleton<Logistics.Application.Contracts.IContractEmailProtector, Logistics.Api.Quotations.ContractEmailProtector>();
builder.Services.AddHostedService<Logistics.Api.Quotations.ContractEmailWorker>();
builder.Services.AddHostedService<Logistics.Api.Quotations.DepositExpiryWorker>();
builder.Services.AddGeospatial(builder.Configuration);
Logistics.Api.Quotations.Log25Acceptance.Configure(builder);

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
            OnMessageReceived = context =>
            {
                // Browser WebSockets cannot set Authorization headers. Accept query tokens only for this hub.
                var path = context.Request.Path;
                if ((path.Equals(new PathString("/hubs/logistics")) || path.Equals(new PathString("/hubs/logistics/negotiate"))) &&
                    !string.IsNullOrWhiteSpace(context.Request.Query["access_token"]))
                    context.Token = context.Request.Query["access_token"];
                return Task.CompletedTask;
            },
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
                var staffEnabled = context.HttpContext.RequestServices
                    .GetRequiredService<Microsoft.Extensions.Options.IOptions<Logistics.Application.Staff.StaffWorkflowOptions>>().Value.Enabled;
                if (!string.Equals(context.Principal?.FindFirstValue("role"), account.Role.ToString(), StringComparison.Ordinal)
                    || (account.Role == AccountRole.Staff && !staffEnabled))
                {
                    context.Fail("Vai trò tài khoản không còn hợp lệ.");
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
    options.AddPolicy(AuthorizationPolicies.AdminOrStaff, policy =>
        policy.RequireRole(nameof(AccountRole.Admin), nameof(AccountRole.Staff)).RequireClaim("token_purpose", "access"));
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

if(app.Configuration.GetValue<bool>("maintenance-verify-reads"))
{
    Environment.ExitCode=await Logistics.Api.FulfillmentReadVerification.ExecuteAsync(app.Services,app.Configuration);
    await app.DisposeAsync();return;
}

// Explicit local configuration check may create a Development directory, but
// exits before migrations, initialization, seeders, workers and the HTTP host.
if (app.Configuration.GetValue<bool>("check-local-configuration"))
{
    Environment.ExitCode = Logistics.Api.Quotations.QuotationLocalConfiguration.Check(app) ? 0 : 1;
    await app.DisposeAsync();
    return;
}
if (app.Environment.IsDevelopment())
    Logistics.Api.Quotations.QuotationLocalConfiguration.Check(app);

// Build does not start hosted services. Finish migration before the seeder and Run/StartAsync.
if (DatabaseMigrationRunner.ShouldMigrateOnStartup(app.Configuration, app.Environment))
    new DatabaseMigrationRunner(new MigrationCatalog()).Run(app.Configuration, MigrationOperation.Migrate, Console.WriteLine);

await Logistics.Api.Quotations.Log25Acceptance.InitializeAsync(app);

if (app.Environment.IsDevelopment())
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<DevelopmentAdminSeeder>().SeedAsync();
}

app.UseExceptionHandler();
app.UseForwardedHeaders();
app.UseStatusCodePages();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();
app.UseCors("DriverWeb");

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapHub<LogisticsHub>("/hubs/logistics");
app.MapHealthChecks("/health");

app.Run();

public partial class Program { }
