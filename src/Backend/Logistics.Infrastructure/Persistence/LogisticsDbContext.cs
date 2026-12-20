using Logistics.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;

namespace Logistics.Infrastructure.Persistence;

public sealed class LogisticsDbContext
    : DbContext
{
    public LogisticsDbContext(
        DbContextOptions<LogisticsDbContext> options)
        : base(options)
    {
    }

    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<StaffProfile> StaffProfiles => Set<StaffProfile>();
    public DbSet<StaffNotificationRead> StaffNotificationReads => Set<StaffNotificationRead>();
    public DbSet<SystemSettings> SystemSettings => Set<SystemSettings>();

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<IdempotencyRequest> IdempotencyRequests => Set<IdempotencyRequest>();
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<CustomerEmailVerificationToken> CustomerEmailVerificationTokens => Set<CustomerEmailVerificationToken>();
    public DbSet<CustomerFrameworkAgreement> CustomerFrameworkAgreements => Set<CustomerFrameworkAgreement>();
    public DbSet<CustomerSavedAddress> CustomerSavedAddresses => Set<CustomerSavedAddress>();
    public DbSet<CustomerOrderTemplate> CustomerOrderTemplates => Set<CustomerOrderTemplate>();
    public DbSet<CustomerOrderTemplateStop> CustomerOrderTemplateStops => Set<CustomerOrderTemplateStop>();
    public DbSet<CustomerOrderTemplateLot> CustomerOrderTemplateLots => Set<CustomerOrderTemplateLot>();
    public DbSet<Supplier> Suppliers => Set<Supplier>();
    public DbSet<VehicleType> VehicleTypes => Set<VehicleType>();
    public DbSet<Driver> Drivers => Set<Driver>();
    public DbSet<WorkSchedule> WorkSchedules => Set<WorkSchedule>();
    public DbSet<WorkScheduleEntry> WorkScheduleEntries => Set<WorkScheduleEntry>();
    public DbSet<CompanyCalendar> CompanyCalendar => Set<CompanyCalendar>();
    public DbSet<TransportRequest> TransportRequests => Set<TransportRequest>();
    public DbSet<RequestStop> RequestStops => Set<RequestStop>();
    public DbSet<CargoLot> CargoLots => Set<CargoLot>();
    public DbSet<ImportBatch> ImportBatches => Set<ImportBatch>();
    public DbSet<ImportRow> ImportRows => Set<ImportRow>();
    public DbSet<PricingRule> PricingRules => Set<PricingRule>();
    public DbSet<Quotation> Quotations => Set<Quotation>();
    public DbSet<QuotationEmailOutbox> QuotationEmailOutbox => Set<QuotationEmailOutbox>();
    public DbSet<QuotationEmailAttempt> QuotationEmailAttempts => Set<QuotationEmailAttempt>();
    public DbSet<QuotationChargeItem> QuotationChargeItems => Set<QuotationChargeItem>();
    public DbSet<QuotationResponse> QuotationResponses => Set<QuotationResponse>();
    public DbSet<CurrentContract> CurrentContractRecords => Set<CurrentContract>();
    public DbSet<ContractEmailJob> ContractEmailJobs => Set<ContractEmailJob>();
    public DbSet<ContractEmailAttempt> ContractEmailAttempts => Set<ContractEmailAttempt>();
    public DbSet<ContractSnapshot> ContractSnapshotRecords => Set<ContractSnapshot>();
    public DbSet<ContractDocumentSet> ContractDocumentSetRecords => Set<ContractDocumentSet>();
    public DbSet<ContractDocumentFile> ContractDocumentFileRecords => Set<ContractDocumentFile>();
    public DbSet<ContractSigningRecord> ContractSigningRecordRecords => Set<ContractSigningRecord>();
    public DbSet<ContractPdfExport> ContractPdfExportRecords => Set<ContractPdfExport>();
    public DbSet<Contract> Contracts => Set<Contract>();
    public DbSet<ContractDepositLink> ContractDepositLinks => Set<ContractDepositLink>();
    public DbSet<ContractResponse> ContractResponses => Set<ContractResponse>();
    public DbSet<EmailDeliveryLog> EmailDeliveryLogs => Set<EmailDeliveryLog>();
    public DbSet<PaymentTransaction> PaymentTransactions => Set<PaymentTransaction>();
    public DbSet<PaymentCallbackLog> PaymentCallbackLogs => Set<PaymentCallbackLog>();
    public DbSet<EmailActionToken> EmailActionTokens => Set<EmailActionToken>();
    public DbSet<PaymentAdjustment> PaymentAdjustments => Set<PaymentAdjustment>();
    public DbSet<Trip> Trips => Set<Trip>();
    public DbSet<TripStop> TripStops => Set<TripStop>();
    public DbSet<StopCargoResult> StopCargoResults => Set<StopCargoResult>();
    public DbSet<AssignmentOffer> AssignmentOffers => Set<AssignmentOffer>();
    public DbSet<OfferRealtimeOutbox> OfferRealtimeOutbox => Set<OfferRealtimeOutbox>();
    public DbSet<TripAssignment> TripAssignments => Set<TripAssignment>();
    public DbSet<RoutePlan> RoutePlans => Set<RoutePlan>();
    public DbSet<RoutePlanStop> RoutePlanStops => Set<RoutePlanStop>();
    public DbSet<GpsLocation> GpsLocations => Set<GpsLocation>();
    public DbSet<GpsRealtimeOutbox> GpsRealtimeOutbox => Set<GpsRealtimeOutbox>();
    public DbSet<Incident> Incidents => Set<Incident>();
    public DbSet<IncidentUpdate> IncidentUpdates => Set<IncidentUpdate>();
    public DbSet<Attachment> Attachments => Set<Attachment>();
    public DbSet<ReturnHandover> ReturnHandovers => Set<ReturnHandover>();
    public DbSet<ReturnHandoverItem> ReturnHandoverItems => Set<ReturnHandoverItem>();
    public DbSet<TripReconciliation> TripReconciliations => Set<TripReconciliation>();
    public DbSet<TripExpense> TripExpenses => Set<TripExpense>();
    public DbSet<PayrollPeriod> PayrollPeriods => Set<PayrollPeriod>();
    public DbSet<PayrollItem> PayrollItems => Set<PayrollItem>();
    public DbSet<PayrollSegment> PayrollSegments => Set<PayrollSegment>();
    public DbSet<DispatchRecommendation> DispatchRecommendations => Set<DispatchRecommendation>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        base.ConfigureConventions(configurationBuilder);

        // The SQL initializer defines indexes explicitly, including partial unique indexes.
        configurationBuilder.Conventions.Remove(typeof(ForeignKeyIndexConvention));
    }

    protected override void OnModelCreating(
        ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.ApplyConfigurationsFromAssembly(
            typeof(LogisticsDbContext).Assembly);
    }
}
