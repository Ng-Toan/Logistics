using Logistics.Application.TransportRequests;
using Logistics.Infrastructure.TransportRequests;
using Logistics.Application.Customers;
using Logistics.Infrastructure.Customers;
using Logistics.Application.Abstractions.Email;
using Logistics.Infrastructure.Email;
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
using Logistics.Application.Realtime;
using Logistics.Infrastructure.Realtime;
using Logistics.Application.Abstractions.Schedules;
using Logistics.Infrastructure.Schedules;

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
        services.AddOptions<DriverAccountOptions>()
            .Bind(configuration.GetSection(DriverAccountOptions.SectionName))
            .Validate(options => options.TemporaryPasswordHours > 0,
                "DriverAccounts:TemporaryPasswordHours must be positive.")
            .ValidateOnStart();
        services.AddScoped<IWorkScheduleReadService, WorkScheduleReadService>();
        services.AddScoped<IWorkScheduleWriteService, WorkScheduleWriteService>();
        services.AddScoped<TemporaryPasswordExpiryService>();
        services.AddHostedService<TemporaryPasswordExpiryWorker>();
        services.AddSingleton<IJwtTokenService, JwtTokenService>();
        services.AddSingleton<IPasswordHasher, AspNetPasswordHasher>();
        services.AddSingleton<IRefreshTokenGenerator, RefreshTokenGenerator>();
        services.AddScoped<DevelopmentAdminSeeder>();
        services.AddScoped<IRealtimeTripService, RealtimeTripService>();
        services.AddScoped<IAssignmentOfferLifecycle, AssignmentOfferLifecycle>();
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<IEmailSender, SmtpEmailSender>();
        services.AddScoped<ICustomerService, CustomerService>();
        services.AddScoped<ITransportRequestReadService, TransportRequestReadService>();
        services.AddScoped<ITransportRequestReviewService, TransportRequestReviewService>();
        services.AddScoped<ITransportRequestWriteService, TransportRequestWriteService>();
        services.AddScoped<TransportRequestExcelParser>();
        services.AddScoped<ITransportRequestExcelImportService, TransportRequestExcelImportService>();
        services.AddScoped<IRequestLocationConfirmationService, RequestLocationConfirmationService>();

        services.AddOptions<JwtOptions>()
            .Bind(configuration.GetSection(JwtOptions.SectionName))
            .Validate(options => !string.IsNullOrWhiteSpace(options.Issuer), "Jwt:Issuer is required.")
            .Validate(options => !string.IsNullOrWhiteSpace(options.Audience), "Jwt:Audience is required.")
            .Validate(options => options.SigningKey.Length >= 32, "Jwt:SigningKey must contain at least 32 characters.")
            .Validate(options => options.AccessTokenMinutes > 0 && options.PasswordChangeTokenMinutes > 0 && options.RefreshTokenDays > 0, "JWT lifetimes must be positive.")
            .ValidateOnStart();
        services.AddOptions<SmtpOptions>()
    .Bind(configuration.GetSection(SmtpOptions.SectionName))
    .Validate(options => !string.IsNullOrWhiteSpace(options.Host),
        "Smtp:Host is required.")
    .Validate(options => options.Port is > 0 and <= 65535,
        "Smtp:Port must be between 1 and 65535.")
    .Validate(options => !string.IsNullOrWhiteSpace(options.Username),
        "Smtp:Username is required.")
    .Validate(options => !string.IsNullOrWhiteSpace(options.Password),
        "Smtp:Password is required.")
    .Validate(options => !string.IsNullOrWhiteSpace(options.FromEmail),
        "Smtp:FromEmail is required.")
    .ValidateOnStart();
        services.AddSingleton<CustomerVerificationTokenGenerator>();
        services.AddOptions<CustomerEmailVerificationOptions>()
            .Bind(configuration.GetSection(
                CustomerEmailVerificationOptions.SectionName))
            .Validate(options => options.TokenLifetimeHours > 0,
                "CustomerEmailVerification:TokenLifetimeHours must be positive.")
            .Validate(options =>
                Uri.TryCreate(
                    options.VerificationUrl,
                    UriKind.Absolute,
                    out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp
                    || uri.Scheme == Uri.UriSchemeHttps),
                "CustomerEmailVerification:VerificationUrl must be an HTTP or HTTPS URL.")
            .ValidateOnStart();
        return services;
    }
}
