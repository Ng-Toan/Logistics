using Logistics.Application.Quotations;
using Logistics.Infrastructure.Quotations;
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
using Logistics.Application.Trips;
using Logistics.Infrastructure.Trips;

namespace Logistics.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration,
        bool validateSmtpOnStart = true)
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
        services.AddScoped<Settings.SystemSettingsService>();
        services.AddScoped<Settings.SettingsPreviewService>();
        services.AddScoped<Logistics.Application.Settings.ISystemSettingsReader>(sp => sp.GetRequiredService<Settings.SystemSettingsService>());
        services.AddScoped<Logistics.Application.Dashboard.IDashboardReadService, Logistics.Infrastructure.Dashboard.DashboardReadService>();
        services.AddScoped<Logistics.Infrastructure.Dashboard.DashboardInsightsReader>();
        services.AddScoped<Logistics.Infrastructure.Reports.AdoNetReportReader>();
        services.AddScoped<Logistics.Application.Reports.IReportReadService, Logistics.Infrastructure.Reports.ReportReadService>();
        services.AddSingleton<Logistics.Application.Reports.IReportExporter, Logistics.Infrastructure.Reports.Exporters.ExcelReportExporter>();
        services.AddSingleton<Logistics.Application.Reports.IReportExporter, Logistics.Infrastructure.Reports.Exporters.CsvReportExporter>();
        services.AddSingleton<Logistics.Application.Reports.IReportExporter, Logistics.Infrastructure.Reports.Exporters.PdfReportExporter>();
        services.AddSingleton<Logistics.Application.Reports.ReportExporterRegistry>();
        services.AddScoped<Logistics.Infrastructure.Notifications.OperationalAlertReader>();
        services.AddScoped<Logistics.Application.Notifications.INotificationReadService, Logistics.Infrastructure.Notifications.NotificationReadService>();
        services.AddScoped<Logistics.Application.Notifications.INotificationInboxService, Logistics.Infrastructure.Notifications.NotificationInboxService>();
        services.AddScoped<Logistics.Application.Notifications.INotificationWriter, Logistics.Infrastructure.Notifications.NotificationWriter>();
        services.AddScoped<Logistics.Application.Abstractions.AuditLogs.IAuditLogReadService, Logistics.Infrastructure.AuditLogs.AuditLogReadService>();
        services.AddScoped<IAuthenticationService, AuthenticationService>();
        services.AddOptions<Logistics.Application.Staff.StaffWorkflowOptions>().Bind(configuration.GetSection("StaffWorkflow"));
        services.AddScoped<Logistics.Application.Staff.IStaffAccountService, Logistics.Infrastructure.Staff.StaffAccountService>();
        services.AddScoped<Logistics.Application.Staff.IStaffWorkspaceService, Logistics.Infrastructure.Staff.StaffWorkspaceService>();
        services.AddScoped<Logistics.Application.Staff.IStaffCustomerLookup, Logistics.Infrastructure.Staff.StaffCustomerLookup>();
        services.AddScoped<Logistics.Application.Staff.IInternalReviewService, Logistics.Infrastructure.Staff.InternalReviewService>();
        services.AddScoped<IDriverManagementService, DriverManagementService>();
        services.AddOptions<DriverAccountOptions>()
            .Bind(configuration.GetSection(DriverAccountOptions.SectionName))
            .Validate(options => options.TemporaryPasswordHours > 0,
                "DriverAccounts:TemporaryPasswordHours must be positive.")
            .ValidateOnStart();
        services.AddScoped<IWorkScheduleReadService, WorkScheduleReadService>();
        services.AddScoped<IWorkScheduleWriteService, WorkScheduleWriteService>();
        services.AddScoped<ITripManagementService, TripManagementService>();
        services.AddScoped<ITripOperationsService, TripOperationsService>();
        services.AddScoped<ITripExecutionService, TripExecutionService>();
        services.AddScoped<Logistics.Application.Incidents.IIncidentService, Logistics.Infrastructure.Incidents.IncidentService>();
        services.AddMemoryCache();
        services.AddSingleton<ExecutionFileStore>();
        services.AddOptions<ExecutionStorageOptions>().Bind(configuration.GetSection("TripExecutionStorage"));
        services.AddOptions<CompanyHandoverOptions>().Bind(configuration.GetSection("CompanyHandover"));
        services.AddOptions<GpsSimulationOptions>().Bind(configuration.GetSection("GpsSimulation"));
        services.AddScoped<TripPlanningService>();
        services.AddScoped<ITripPlanningService>(sp => sp.GetRequiredService<TripPlanningService>());
        services.AddScoped<TemporaryPasswordExpiryService>();
        services.AddHostedService<TemporaryPasswordExpiryWorker>();
        services.AddSingleton<IJwtTokenService, JwtTokenService>();
        services.AddSingleton<IPasswordHasher, AspNetPasswordHasher>();
        services.AddSingleton<IRefreshTokenGenerator, RefreshTokenGenerator>();
        services.AddScoped<DevelopmentAdminSeeder>();
        services.AddScoped<IRealtimeTripService, RealtimeTripService>();
        services.AddScoped<ISimulationMonitoringService, SimulationMonitoringService>();
        services.AddScoped<Logistics.Application.Trips.IDirectAssignmentService, Logistics.Infrastructure.Trips.DirectAssignmentService>();
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<IEmailSender, SmtpEmailSender>();
        services.AddScoped<ICustomerService, CustomerService>();
        services.AddScoped<Logistics.Application.RegularCustomers.IFrameworkAgreementService, Logistics.Infrastructure.RegularCustomers.FrameworkAgreementService>();
        services.AddScoped<Logistics.Application.RegularCustomers.ICustomerSavedAddressService, Logistics.Infrastructure.RegularCustomers.CustomerSavedAddressService>();
        services.AddScoped<Logistics.Application.RegularCustomers.ICustomerOrderTemplateService, Logistics.Infrastructure.RegularCustomers.CustomerOrderTemplateService>();
        services.AddScoped<ITransportRequestReadService, TransportRequestReadService>();
        services.AddScoped<Logistics.Infrastructure.Contracts.FinalPaymentGateway>();
        services.AddScoped<IRequestFulfillmentService, RequestFulfillmentService>();
        services.AddScoped<IRequestFulfillmentMaintenance, RequestFulfillmentMaintenanceService>();
        services.AddScoped<Logistics.Application.Contracts.ICurrentContractReader, Logistics.Infrastructure.Contracts.CurrentContractReader>();
        services.AddScoped<Logistics.Application.Contracts.IContractService, Logistics.Infrastructure.Contracts.ContractService>();
        services.AddSingleton<Logistics.Application.Contracts.IContractEvidenceContentInspector, Logistics.Infrastructure.Contracts.ContractEvidenceInspector>();
        services.AddSingleton<Logistics.Application.Contracts.IContractPdfRenderer, Logistics.Infrastructure.Contracts.ContractPdfRenderer>();
        services.AddSingleton<Logistics.Application.Contracts.IContractFileStore, Logistics.Infrastructure.Contracts.ContractFileStore>();
        services.AddScoped<Logistics.Infrastructure.Contracts.ContractDepositGateway>();
        services.AddScoped<Logistics.Application.Contracts.IContractDepositGateway>(p => p.GetRequiredService<Logistics.Infrastructure.Contracts.ContractDepositGateway>());
        services.AddSingleton<Logistics.Infrastructure.Contracts.DepositRecoveryCursor>();
        services.AddScoped<Logistics.Application.Contracts.IDepositPaymentService, Logistics.Infrastructure.Contracts.DepositPaymentService>();
        services.AddScoped<Logistics.Application.Contracts.ITripDepositGuard, Logistics.Infrastructure.Contracts.TripDepositGuard>();
        services.AddHttpClient<Logistics.Infrastructure.Contracts.VnPayQueryClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("LogisticsQueryDr/1.0");
        });
        services.AddOptions<Logistics.Infrastructure.Contracts.VnPayOptions>()
            .Bind(configuration.GetSection(Logistics.Infrastructure.Contracts.VnPayOptions.Section));
        services.AddOptions<Logistics.Infrastructure.Contracts.DepositExpiryOptions>()
            .Bind(configuration.GetSection(Logistics.Infrastructure.Contracts.DepositExpiryOptions.Section))
            .Validate(options => options.IsValid, "DepositExpiry:PollSeconds must be between 30 and 3600.")
            .ValidateOnStart();
        services.AddScoped<Logistics.Application.Contracts.IContractEmailTransport, Logistics.Infrastructure.Contracts.ContractEmailTransport>();
        services.AddScoped<Logistics.Infrastructure.Contracts.ContractEmailProcessor>();
        services.AddScoped<Logistics.Infrastructure.Contracts.ContractOrphanInventory>();
        services.AddOptions<Logistics.Infrastructure.Contracts.ContractStorageOptions>().Bind(configuration.GetSection(Logistics.Infrastructure.Contracts.ContractStorageOptions.Section));
        services.AddOptions<Logistics.Application.Contracts.ContractEmailOptions>().Bind(configuration.GetSection(Logistics.Application.Contracts.ContractEmailOptions.Section));
        services.AddScoped<Logistics.Application.Contracts.IContractPriceRevisionGuard, Logistics.Infrastructure.Contracts.ContractPriceRevisionGuard>();
        services.AddOptions<Logistics.Application.Contracts.ContractBusinessOptions>()
            .Bind(configuration.GetSection(Logistics.Application.Contracts.ContractBusinessOptions.Section))
            .Validate(options => options.IsValid, "ContractBusiness limits or deposit configuration are invalid.");
        services.AddScoped<IQuotationReadService, QuotationReadService>();
        services.AddScoped<IQuotationDraftService, QuotationDraftService>();
        services.AddScoped<QuotationPricingService>();
        services.AddScoped<Logistics.Infrastructure.Payroll.DriverPayrollService>();
        services.AddScoped<IQuotationRevisionService, QuotationRevisionService>();
        services.AddScoped<IQuotationPublicReplyService, QuotationPublicReplyService>();
        services.AddScoped<IQuotationCommandRunner, QuotationCommandRunner>();
        services.AddScoped<IQuotationDispatchService, QuotationDispatchService>();
        services.AddScoped<QuotationOutboxProcessor>();
        services.AddOptions<QuotationDeliveryOptions>().Bind(configuration.GetSection(QuotationDeliveryOptions.Section));
        services.AddScoped<ITransportRequestReviewService, TransportRequestReviewService>();
        services.AddScoped<TransportRequestWriteService>();
        services.AddScoped<ITransportRequestWriteService>(sp => sp.GetRequiredService<TransportRequestWriteService>());
        services.AddScoped<ICoordinatedDraftWriter>(sp => sp.GetRequiredService<TransportRequestWriteService>());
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
        var smtpOptions = services.AddOptions<SmtpOptions>()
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
        "Smtp:FromEmail is required.");
        // Development can run non-email modules while SMTP is not configured.
        // Validation remains attached and Production retains fail-fast startup.
        if (validateSmtpOnStart) smtpOptions.ValidateOnStart();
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
