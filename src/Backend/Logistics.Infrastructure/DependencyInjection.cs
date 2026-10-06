using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Logistics.Application.Abstractions.Persistence;
using Logistics.Application.Authentication;
using Logistics.Application.Authentication.Abstractions;
using Logistics.Infrastructure.Authentication;
using Logistics.Application.Abstractions.Drivers;
using Logistics.Infrastructure.Drivers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("Connection string 'DefaultConnection' was not found.");

        services.AddDbContext<LogisticsDbContext>(options =>
        {
            options.UseNpgsql(connectionString);
        });

        services
            .AddHealthChecks()
            .AddDbContextCheck<LogisticsDbContext>(
                name: "postgresql");

        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddScoped<IAuthenticationService, AuthenticationService>();
        services.AddScoped<IDriverManagementService, DriverManagementService>();
        services.AddScoped<TemporaryPasswordExpiryService>();
        services.AddHostedService<TemporaryPasswordExpiryWorker>();
        services.AddSingleton<IJwtTokenService, JwtTokenService>();
        services.AddSingleton<IPasswordHasher, AspNetPasswordHasher>();
        services.AddSingleton<IRefreshTokenGenerator, RefreshTokenGenerator>();
        services.AddScoped<DevelopmentAdminSeeder>();
        services.AddSingleton(TimeProvider.System);

        services.AddOptions<JwtOptions>()
            .Bind(configuration.GetSection(JwtOptions.SectionName))
            .Validate(options => !string.IsNullOrWhiteSpace(options.Issuer), "Jwt:Issuer is required.")
            .Validate(options => !string.IsNullOrWhiteSpace(options.Audience), "Jwt:Audience is required.")
            .Validate(options => options.SigningKey.Length >= 32, "Jwt:SigningKey must contain at least 32 characters.")
            .Validate(options => options.AccessTokenMinutes > 0 && options.PasswordChangeTokenMinutes > 0 && options.RefreshTokenDays > 0, "JWT lifetimes must be positive.")
            .ValidateOnStart();

        return services;
    }
}
