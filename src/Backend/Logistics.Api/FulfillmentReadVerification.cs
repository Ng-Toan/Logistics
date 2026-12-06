using System.Text.Json;
using Logistics.Application.Contracts;
using Logistics.Application.TransportRequests;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Api;

// Explicit local deployment verification: production read services, real database, read-only transaction.
// This does not start HTTP, workers or seeders and does not claim a browser/WPF authentication check.
internal static class FulfillmentReadVerification
{
    internal static async Task<int> ExecuteAsync(IServiceProvider services,IConfiguration config)
    {
        try
        {
            var directory=config["maintenance-report-directory"];
            if(string.IsNullOrWhiteSpace(directory)||!Path.IsPathFullyQualified(directory)||!File.Exists(Path.Combine(directory,"identity.json")))
                throw new InvalidOperationException("Use the verified backup/report directory.");
            using var identity=JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory,"identity.json")));
            await using var scope=services.CreateAsyncScope();var db=scope.ServiceProvider.GetRequiredService<LogisticsDbContext>();
            await using var tx=await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
            var actual=await db.Database.SqlQuery<string>($"SELECT current_database() AS \"Value\"").SingleAsync();
            if(actual!=identity.RootElement.GetProperty("database").GetString())throw new InvalidOperationException("Actual database differs from backup.");
            var actorName=config["maintenance-admin-username"];
            if(string.IsNullOrWhiteSpace(actorName)||!await db.Accounts.AsNoTracking().AnyAsync(a=>a.Username==actorName&&a.Role==AccountRole.Admin&&a.Status==AccountStatus.Active&&!a.MustChangePassword))
                throw new InvalidOperationException("Explicit Admin is not eligible.");
            var before=await db.TransportRequests.AsNoTracking().OrderBy(r=>r.Id).Select(r=>new{r.Id,r.Status,r.RowVersion}).ToArrayAsync();
            var audits=await db.AuditLogs.CountAsync();
            var reader=scope.ServiceProvider.GetRequiredService<ITransportRequestReadService>();
            var progress=scope.ServiceProvider.GetRequiredService<IRequestFulfillmentService>();
            var contracts=scope.ServiceProvider.GetRequiredService<IContractService>();
            var requests=new List<Logistics.Contracts.TransportRequests.TransportRequestSummaryResponse>();
            for(var page=1;;page++)
            {
                var rows=await reader.GetPageAsync(new(){Page=page,PageSize=100});requests.AddRange(rows.Items);
                if(requests.Count>=rows.TotalCount)break;
            }
            foreach(var request in requests)
            {
                var detail=await reader.GetByIdAsync(request.Id);
                if(request.Status!=detail.Request.Status||request.RowVersion!=detail.Request.RowVersion||request.Fulfillment?.Basis!=detail.Request.Fulfillment?.Basis)
                    throw new InvalidOperationException("Request list/detail mismatch.");
            }
            var summaries=new List<Logistics.Contracts.Contracts.ContractSummary>();
            for(var page=1;;page++)
            {
                var rows=await contracts.ListAsync(null,page,default);summaries.AddRange(rows.Items);
                if(summaries.Count>=rows.TotalCount)break;
            }
            foreach(var contract in summaries)
            {
                var detail=await contracts.ReadAsync(contract.Id,default);var evidence=await progress.ReadAsync(contract.RequestId);
                if(contract.Fulfillment?.Basis!=evidence.Basis||detail.Contract.Fulfillment?.Basis!=evidence.Basis||contract.Fulfillment?.RootStatus!=evidence.RootStatus)
                    throw new InvalidOperationException("Contract list/detail does not match actual fulfillment.");
            }
            var plan=JsonSerializer.Deserialize<Logistics.Contracts.TransportRequests.FulfillmentMaintenancePlan>(await File.ReadAllTextAsync(Path.Combine(directory,"live-preview.json")),new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            var blocked=new List<Logistics.Contracts.TransportRequests.RequestFulfillment>();
            foreach(var family in plan.Families.Where(f=>f.Group=="C"))blocked.Add(await progress.ReadAsync(family.RequestId));
            var after=await db.TransportRequests.AsNoTracking().OrderBy(r=>r.Id).Select(r=>new{r.Id,r.Status,r.RowVersion}).ToArrayAsync();
            if(!before.SequenceEqual(after)||audits!=await db.AuditLogs.CountAsync())throw new InvalidOperationException("Read services changed states/versions/audits.");
            var result=new{database=actual,verifiedAt=DateTimeOffset.UtcNow,scope="Production API read services using real local DB; no HTTP/authentication/WPF claim",noReadWrites=true,
                requests=requests.Select(r=>new{r.Id,r.RequestCode,r.Status,r.RowVersion,rootStatus=r.Fulfillment?.RootStatus,execution=r.Fulfillment?.ExecutionProgressCode,issues=r.Fulfillment?.Issues}),
                contracts=summaries.Select(c=>new{c.Id,c.Number,c.RequestId,c.RequestCode,legalStatus=c.Status,c.IsCurrent,rootStatus=c.Fulfillment?.RootStatus,execution=c.Fulfillment?.ExecutionProgressCode,warning=c.Fulfillment?.NeedsStatusReconciliation,canAssessFinalCollection=c.CanAssessFinalCollection,issues=c.Fulfillment?.Issues}),
                blockedFamilies=blocked.Select(p=>new{p.RootRequestCode,p.RootStatus,p.Issues,lines=p.RootLines.Select(l=>new{l.LotId,l.Quantity,l.WeightKg,l.DeliveredQuantity,l.DeliveredWeightKg,l.RemainingQuantity,l.RemainingWeightKg,l.UncollectedQuantity,l.UncollectedWeightKg,l.OnVehicleQuantity,l.OnVehicleWeightKg,l.AtWarehouseQuantity,l.AtWarehouseWeightKg,l.OrganizedQuantity,l.OrganizedWeightKg}),executions=p.Executions})};
            await tx.RollbackAsync();
            await using var file=new FileStream(Path.Combine(directory,"production-read-services-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+".json"),FileMode.CreateNew,FileAccess.Write,FileShare.None);
            await JsonSerializer.SerializeAsync(file,result,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true});
            Console.WriteLine($"Production read services verified: {requests.Count} requests, {summaries.Count} contracts; no request/version/audit writes. HTTP/WPF remain separate checks.");return 0;
        }
        catch(Exception e)
        {Console.Error.WriteLine($"Read verification stopped ({e.GetType().Name}); no raw SQL/configuration/credentials printed.");return 1;}
    }
}
