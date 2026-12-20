using Logistics.Domain.Entities;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.IntegrationTests.Persistence;
using Logistics.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Logistics.Infrastructure.Settings;
using Npgsql;

namespace Logistics.IntegrationTests.Settings;

public sealed class SystemSettingsPostgreSqlTests
{
    [DbUpFact]
    public async Task FreshBootstrapStoresDefaultsRejectsSecondRowAndPersistsAuditAtomically() {
        using var owned=new DatabaseMigrationTests.OwnedDatabase();var catalog=new MigrationCatalog();
        owned.Run(catalog,MigrationOperation.Bootstrap);
        Assert.Equal(1L,owned.Scalar("SELECT count(*) FROM public.system_settings"));
        Assert.Empty(owned.Run(catalog,MigrationOperation.Migrate).Pending);
        Assert.Equal(PostgresErrorCodes.CheckViolation,Assert.Throws<PostgresException>(()=>owned.Execute("INSERT INTO public.system_settings(id) VALUES(2)")).SqlState);
        await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(owned.ConnectionString).Options);
        var account=new Account {Username="log42-fixture",PasswordHash=new string('x',80),Role=Logistics.Domain.Enums.AccountRole.Admin,MustChangePassword=false};db.Accounts.Add(account);await db.SaveChangesAsync();
        using var cache=new MemoryCache(new MemoryCacheOptions());var service=new SystemSettingsService(db,cache,TimeProvider.System,NullLogger<SystemSettingsService>.Instance);
        var defaults=await service.ReadForAdminAsync(default);Assert.Equal(7,defaults.Values.DefaultQuotationValidityDays);
        var changed=await service.UpdateAsync(new(defaults.Values with {CompanyName="Công ty kiểm thử PG",GpsStaleSeconds=180},defaults.Version),account.Id,default);
        Assert.Equal(2,changed.Version);Assert.Single(await db.AuditLogs.ToListAsync());
        await using var other=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(owned.ConnectionString).Options);
        using var otherCache=new MemoryCache(new MemoryCacheOptions());var otherService=new SystemSettingsService(other,otherCache,TimeProvider.System,NullLogger<SystemSettingsService>.Instance);
        await Assert.ThrowsAsync<Logistics.Application.Common.Exceptions.ConflictException>(()=>otherService.UpdateAsync(new(new(){CompanyName="Ghi đè không hợp lệ"},1),account.Id,default));
        Assert.Single(await other.AuditLogs.ToListAsync());
    }
    [DbUpFact]
    public void UpgradeAddsOnlySettingsAndOptionalBrandingWithoutChangingHistoricalQuotes() {
        using var owned=new DatabaseMigrationTests.OwnedDatabase();var catalog=new MigrationCatalog();
        const string settingsMigration = "20261218_120000_LOG_42_system_settings.sql";
        var preSettings = catalog.Scripts.TakeWhile(s => s.Name != settingsMigration).ToArray();
        Assert.Equal(settingsMigration, catalog.Scripts[preSettings.Length].Name);
        var previous = new MigrationCatalog(preSettings, catalog.ExpectedLegacySchemaHash);
        var throughSettings = new MigrationCatalog(catalog.Scripts.Take(preSettings.Length + 1), catalog.ExpectedLegacySchemaHash);
        owned.Run(previous,MigrationOperation.Bootstrap);
        owned.Execute("""
            INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at)
            VALUES ('LOG42-LEGACY','Synthetic upgrade customer','INDIVIDUAL','0901234567','upgrade-log42@example.invalid',CURRENT_TIMESTAMP);
            INSERT INTO public.transport_requests(request_code,customer_id,source_type,status,approved_at)
            SELECT 'LOG42-LEGACY',customer_id,'MANUAL','APPROVED',CURRENT_TIMESTAMP FROM public.customers WHERE customer_code='LOG42-LEGACY';
            INSERT INTO public.quotations(quotation_number,request_id,version_number,subtotal_amount,total_amount,valid_until)
            SELECT 'LOG42-LEGACY',request_id,1,100,100,CURRENT_TIMESTAMP+interval '7 days' FROM public.transport_requests WHERE request_code='LOG42-LEGACY';
            """);
        var oldQuote=owned.Scalar("SELECT to_jsonb(q)::text FROM public.quotations q WHERE quotation_number='LOG42-LEGACY'");
        var before=owned.Scalar("SELECT count(*) FROM logistics_migrations.history");
        owned.Run(throughSettings,MigrationOperation.Migrate);
        Assert.Equal(oldQuote,owned.Scalar("SELECT (to_jsonb(q)-'document_branding')::text FROM public.quotations q WHERE quotation_number='LOG42-LEGACY'"));
        Assert.Equal((long)before!+1,owned.Scalar("SELECT count(*) FROM logistics_migrations.history"));
        Assert.Equal(true,owned.Scalar("SELECT is_nullable='YES' AND data_type='jsonb' FROM information_schema.columns WHERE table_schema='public' AND table_name='quotations' AND column_name='document_branding'"));
        Assert.Equal("{}",owned.Scalar("SELECT payload::text FROM public.system_settings"));
        Assert.Empty(owned.Run(catalog,MigrationOperation.Migrate).Pending);
        Assert.Equal(oldQuote,owned.Scalar("SELECT (to_jsonb(q)-'document_branding')::text FROM public.quotations q WHERE quotation_number='LOG42-LEGACY'"));
    }
}
