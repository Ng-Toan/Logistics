using Logistics.Infrastructure;
using Logistics.Api.ExceptionHandling;
using Logistics.Api;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using System.Text;
using Logistics.Api.Realtime;
using Logistics.Application.Realtime;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

builder.Services.AddControllers();
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();
builder.Services.AddSignalR();
builder.Services.AddScoped<IRealtimeEventPublisher, SignalRRealtimeEventPublisher>();
builder.Services.AddHostedService<GpsRealtimeOutboxWorker>();
builder.Services.AddHostedService<OfferRealtimeOutboxWorker>();
builder.Services.AddCors(options => options.AddPolicy("DriverWeb", policy => policy
    .WithOrigins("http://localhost:5094", "https://localhost:7049")
    .AllowAnyHeader().AllowAnyMethod().AllowCredentials()));

builder.Services.AddInfrastructure(builder.Configuration);

var jwtOptions = builder.Configuration
    .GetRequiredSection(JwtOptions.SectionName)
    .Get<JwtOptions>()
    ?? throw new InvalidOperationException("JWT configuration was not found.");

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                // Browser WebSockets cannot set Authorization headers. Accept the token only for this Hub.
                if (context.HttpContext.Request.Path.StartsWithSegments("/hubs/logistics") &&
                    !string.IsNullOrWhiteSpace(context.Request.Query["access_token"]))
                    context.Token = context.Request.Query["access_token"];
                return Task.CompletedTask;
            }
        };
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
            NameClaimType = System.Security.Claims.ClaimTypes.Name,
            RoleClaimType = System.Security.Claims.ClaimTypes.Role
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
app.UseCors("DriverWeb");

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapHub<LogisticsHub>("/hubs/logistics");
app.MapHealthChecks("/health");

app.Run();
