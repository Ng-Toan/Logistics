using System.Text.Json;
using Logistics.Application.Contracts;
using Logistics.Domain.Entities;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure.Contracts;

public sealed class ContractEmailProcessor(LogisticsDbContext db,IContractEmailProtector protector,
    IContractDepositGateway payment,IContractEmailTransport transport,IOptions<ContractEmailOptions> options,TimeProvider clock)
{
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    private async Task<ContractEmailJob?> Locked(ContractEmailJob claim,CancellationToken ct)
    {
        var rid=await db.Contracts.AsNoTracking().Where(c=>c.Id==claim.ContractId).Select(c=>c.RequestId).SingleAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.transport_requests WHERE request_id={rid} FOR UPDATE",ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.contracts WHERE contract_id={claim.ContractId} FOR UPDATE",ct);
        var job=await db.ContractEmailJobs.FromSqlInterpolated($"SELECT * FROM public.contract_email_jobs WHERE id={claim.Id} FOR UPDATE").SingleAsync(ct);
        return job.State=="PROCESSING"&&job.WorkerId==claim.WorkerId&&job.Generation==claim.Generation?job:null;
    }
    public async Task<bool> RunOneAsync(CancellationToken ct)
    {
        if(!options.Value.Enabled)return false;
        if(!options.Value.IsValid)throw new ContractUnavailableException("Cấu hình lease/timeout email hợp đồng không hợp lệ.");
        await RecoverAsync(ct);var now=clock.GetUtcNow();ContractEmailJob? claim;
        await using(var tx=await db.Database.BeginTransactionAsync(ct))
        {
            claim=(await db.ContractEmailJobs.FromSqlInterpolated($"SELECT * FROM public.contract_email_jobs WHERE state='PENDING' AND available_at<={now} ORDER BY id LIMIT 1 FOR UPDATE SKIP LOCKED").ToArrayAsync(ct)).SingleOrDefault();
            if(claim is null)return false;
            claim.State="PROCESSING";claim.WorkerId=Guid.NewGuid();claim.Generation++;claim.LeaseUntil=now.AddSeconds(options.Value.LeaseSeconds);claim.AttemptCount++;claim.CycleAttempt++;
            await db.SaveChangesAsync(ct);
            db.ContractEmailAttempts.Add(new(){JobId=claim.Id,Number=claim.AttemptCount,WorkerId=claim.WorkerId.Value,Generation=claim.Generation,StartedAt=now});
            await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);db.ChangeTracker.Clear();
        }
        ContractTransportResult result;DateTimeOffset? success=null;
        try
        {
            var payload=JsonSerializer.Deserialize<ContractEmailPayload>(protector.Unprotect(claim.ProtectedPayload),Json)??throw new ContractUnavailableException("Payload không hợp lệ.");
            if(payload.ContractId!=claim.ContractId)throw new ContractUnavailableException("Payload sai phiên bản.");
            var recipientValid=await db.Contracts.AsNoTracking().AnyAsync(c=>c.Id==claim.ContractId&&c.Status==Logistics.Domain.Enums.ContractStatus.Active
                &&c.Request.Customer.IsActive&&c.Request.Customer.EmailVerifiedAt!=null&&c.Request.Customer.Email==payload.Recipient,ct);
            if(!recipientValid)throw new ContractRecipientChangedException();
            string link;
            if(claim.ProtectedLink is not null)link=protector.Unprotect(claim.ProtectedLink);
            else
            {
                // Outside DB transactions. Adapter must implement get-or-create, no rotate/start.
                var response=await payment.GetOrCreateAsync(claim.ContractId,ct);
                if(response.ContractId!=claim.ContractId||!ContractEmailPolicy.IsSystemPaymentUrl(response.Url,options.Value.PaymentPublicOrigin))throw new ContractUnavailableException("Adapter trả link sai hợp đồng/nguồn trang thanh toán hệ thống; không nhận URL VNPay trực tiếp.");
                link=response.Url;
                await using var tx=await db.Database.BeginTransactionAsync(ct);var owned=await Locked(claim,ct);
                if(owned is null||owned.LeaseUntil<=clock.GetUtcNow())return true;
                owned.ProtectedLink??=protector.Protect(link);await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);db.ChangeTracker.Clear();
            }
            if(!ContractEmailPolicy.IsSystemPaymentUrl(link,options.Value.PaymentPublicOrigin))throw new ContractUnavailableException("Origin trang thanh toán thiếu hoặc không khớp link đã cố định.");
            // Fence just before external send. Expired/old workers never begin a new send.
            var valid=await db.ContractEmailJobs.AsNoTracking().AnyAsync(j=>j.Id==claim.Id&&j.State=="PROCESSING"&&j.Generation==claim.Generation&&j.WorkerId==claim.WorkerId&&j.LeaseUntil>clock.GetUtcNow().AddSeconds(options.Value.SmtpTimeoutSeconds),ct);
            if(!valid){result=new("FAILED","LEASE_TOO_SHORT",true);}
            else
            {
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(options.Value.SmtpTimeoutSeconds));
                result=await transport.SendAsync(payload,link,timeout.Token);
                if(result.State=="SENT")success=clock.GetUtcNow();
            }
        }
        catch(ContractRecipientChangedException){result=new("FAILED","RECIPIENT_CHANGED_OR_UNVERIFIED");}
        catch(ContractDepositGatewayException e){result=new("FAILED","PAYMENT_LINK_UNAVAILABLE",e.Transient);}
        catch(ContractUnavailableException){result=new("FAILED","CONFIGURATION_OR_PAYMENT_ADAPTER");}
        catch(Exception e)when(e is not OutOfMemoryException){result=new("UNKNOWN","EXTERNAL_OUTCOME_UNKNOWN");}
        // Durable transport journal precedes updating business metadata. If this write
        // itself fails, no success is invented: expired claim becomes Unknown.
        await JournalAsync(claim,result,success,CancellationToken.None);
        await FinishAsync(claim,result,success,CancellationToken.None);return true;
    }
    private async Task JournalAsync(ContractEmailJob claim,ContractTransportResult result,DateTimeOffset? success,CancellationToken ct)
    {
        await using var tx=await db.Database.BeginTransactionAsync(ct);var job=await Locked(claim,ct);
        if(job is null)
        {
            db.AuditLogs.Add(new(){ActorType=Logistics.Domain.Enums.AuditActorType.System,Action="CONTRACT_EMAIL_LATE_RESULT",Description="Kết quả worker cũ được giữ để đối soát; không thay quyền claim hoặc tự ghi deadline.",EntityType="CONTRACT",EntityId=claim.ContractId,CreatedAt=clock.GetUtcNow(),Metadata=JsonSerializer.SerializeToDocument(new{JobId=claim.Id,claim.Generation,result.State,TransportSuccessAt=success},Json)});
            await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);db.ChangeTracker.Clear();return;
        }
        var attempt=await db.ContractEmailAttempts.SingleAsync(a=>a.JobId==claim.Id&&a.Number==claim.AttemptCount,ct);
        attempt.TransportSuccessAt=success;attempt.Outcome=result.State;attempt.ErrorCode=result.ErrorCode;attempt.TransientFailure=result.Transient;attempt.CompletedAt=clock.GetUtcNow();
        await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);db.ChangeTracker.Clear();
    }
    private async Task FinishAsync(ContractEmailJob claim,ContractTransportResult result,DateTimeOffset? success,CancellationToken ct)
    {
        await using var tx=await db.Database.BeginTransactionAsync(ct);var job=await Locked(claim,ct);
        if(job is null){await tx.RollbackAsync(ct);db.ChangeTracker.Clear();return;}
        if(result.State=="SENT"&&success is not null)
        {
            var contract=await db.Contracts.AsNoTracking().SingleAsync(c=>c.Id==job.ContractId,ct);
            if(contract.SentAt is null)
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET sent_at={success.Value},deposit_due_at={success.Value.AddHours(48)} WHERE contract_id={job.ContractId} AND sent_at IS NULL",ct);
            job.FirstSentAt??=contract.SentAt??success;job.State="SENT";job.ErrorCode=null;
        }
        else
        {
            var delay=result.State=="UNKNOWN"?null:ContractEmailPolicy.RetryDelay(job.CycleAttempt,result.Transient);
            job.State=delay.HasValue?"PENDING":result.State;job.ErrorCode=result.ErrorCode;
            if(delay.HasValue)job.AvailableAt=clock.GetUtcNow().Add(delay.Value);
        }
        job.WorkerId=null;job.LeaseUntil=null;await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);db.ChangeTracker.Clear();
    }
    public async Task RecoverAsync(CancellationToken ct)
    {
        var expired=await db.ContractEmailJobs.AsNoTracking().Where(j=>j.State=="PROCESSING"&&j.LeaseUntil<=clock.GetUtcNow()).Take(50).ToArrayAsync(ct);
        foreach(var claim in expired)
        {
            var attempt=await db.ContractEmailAttempts.AsNoTracking().SingleAsync(a=>a.JobId==claim.Id&&a.Number==claim.AttemptCount,ct);
            var decision=ContractEmailPolicy.Recover(attempt.Outcome,attempt.CompletedAt is not null,attempt.TransportSuccessAt,attempt.ErrorCode,attempt.TransientFailure);
            if(decision.CloseAttempt)await JournalAsync(claim,decision.Result,null,ct);
            await FinishAsync(claim,decision.Result,decision.SuccessAt,ct);
        }
    }
}
