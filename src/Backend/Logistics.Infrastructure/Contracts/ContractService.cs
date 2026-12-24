using System.Security.Cryptography;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Staff;
using Logistics.Infrastructure.Staff;
using Logistics.Application.Contracts;
using Logistics.Application.Quotations;
using Logistics.Contracts.Contracts;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Logistics.Infrastructure.TransportRequests;

namespace Logistics.Infrastructure.Contracts;

public sealed record ContractDocumentSnapshot(ContractSnapshotData Data, ContractTermsInput Terms);

public sealed class ContractService(LogisticsDbContext db, ICurrentContractReader current, IQuotationCommandRunner commands,
    IContractFileStore files, IContractEvidenceContentInspector inspector, IContractPdfRenderer renderer,
    IContractEmailProtector protector, IOptions<ContractBusinessOptions> business, TimeProvider clock, IStaffWorkflowActor? actorContext = null, IOptions<StaffWorkflowOptions>? staffWorkflow = null,
    Logistics.Application.Settings.ISystemSettingsReader? settings = null) : IContractService
{
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    private static string State(ContractStatus status)=>status switch {ContractStatus.PendingConfirmation=>"PENDING_CONFIRMATION",ContractStatus.RevisionRequested=>"REVISION_REQUESTED",ContractStatus.ExpiredUnpaidDeposit=>"EXPIRED_UNPAID_DEPOSIT",_=>status.ToString().ToUpperInvariant()};
    private async Task<ContractSummary> Summary(Contract c,CancellationToken ct)
    {
        return (await Summaries([c],ct)).Single();
    }
    private async Task<IReadOnlyList<ContractSummary>> Summaries(Contract[] contracts,CancellationToken ct)
    {
        if(contracts.Length==0)return [];
        var ids=contracts.Select(c=>c.Id).ToArray();
        var labels=await db.Contracts.AsNoTracking().Where(c=>ids.Contains(c.Id)).Select(c=>new{c.Id,RequestCode=c.Request.RequestCode,Customer=c.Request.Customer.CustomerName,Quotation=c.Quotation.QuotationNumber,Selected=db.CurrentContractRecords.Any(x=>x.ContractId==c.Id)}).ToDictionaryAsync(c=>c.Id,ct);
        var paid = await FinalPaymentGateway.ValidReceipts(db.PaymentTransactions.AsNoTracking())
            .Where(p => p.ContractId != null && ids.Contains(p.ContractId.Value))
            .GroupBy(p => p.ContractId!.Value)
            .Select(g => new { Id = g.Key, Amount = g.Sum(p => p.PaidAmount ?? 0) })
            .ToDictionaryAsync(p => p.Id, p => p.Amount, ct);
        var progress=await RequestFulfillmentService.LoadAsync(db,contracts.Select(c=>c.RequestId).Distinct().ToArray(),actorContext,ct);
        return contracts.Select(c=>{
            var label=labels[c.Id];return new ContractSummary(c.Id,c.ContractNumber,c.RequestId,label.RequestCode,c.QuotationId,label.Quotation,label.Customer,
                c.VersionNumber,State(c.Status),c.TotalAmount,c.DepositAmount,c.RemainingAmount,c.RowVersion,label.Selected,c.AcceptedAt,c.SentAt,c.DepositDueAt)
                {InternalReview=InternalReviewRules.Summary(c),Fulfillment=progress.GetValueOrDefault(c.RequestId),ValidPaidAmount=paid.GetValueOrDefault(c.Id)};
        }).ToArray();
    }
    public async Task<ContractPage> ListAsync(string? search, int page, CancellationToken ct, string? status = null)
    {
        if(page<1 || page>1_000_000 || search?.Length>250)throw new BadRequestException("Phân trang/từ khóa không hợp lệ.");
        await using var snapshot=await RequestFulfillmentService.ReadSnapshotAsync(db,ct);
        var query = ScopedContracts();
        var text = search?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(text))
            query = db.Database.IsNpgsql()
                ? query.Where(c => EF.Functions.Collate(c.ContractNumber, "pg_c_utf8").ToLower().Contains(text)
                    || EF.Functions.Collate(c.Request.RequestCode, "pg_c_utf8").ToLower().Contains(text)
                    || EF.Functions.Collate(c.Request.Customer.CustomerName, "pg_c_utf8").ToLower().Contains(text))
                : query.Where(c => c.ContractNumber.ToLower().Contains(text)
                    || c.Request.RequestCode.ToLower().Contains(text) || c.Request.Customer.CustomerName.ToLower().Contains(text));
        if (status?.StartsWith("REVIEW_", StringComparison.Ordinal) == true)
        {
            if (!Enum.TryParse<InternalReviewStatus>(status[7..], out var review) || !Enum.IsDefined(review))
                throw new BadRequestException("Trạng thái duyệt nội bộ không hợp lệ.");
            query = query.Where(c => c.InternalReviewStatus == review);
        }
        else if (!string.IsNullOrWhiteSpace(status))
        {
            var wanted = status.Trim();
            var state = Enum.GetValues<ContractStatus>().FirstOrDefault(value =>
                string.Equals(State(value), wanted, StringComparison.OrdinalIgnoreCase));
            if (state == default) throw new BadRequestException("Trạng thái hợp đồng không hợp lệ.");
            query = query.Where(c => c.Status == state);
        }
        var count=await query.CountAsync(ct);var rows=await query.OrderByDescending(c=>c.Id).Skip((page-1)*25).Take(25).ToArrayAsync(ct);
        return new(await Summaries(rows,ct),count,page,25);
    }
    public async Task<ContractDetail> ReadAsync(long id,CancellationToken ct)
    {
        await using var readSnapshot=await RequestFulfillmentService.ReadSnapshotAsync(db,ct);
        var c=await ScopedContracts().SingleOrDefaultAsync(c=>c.Id==id,ct)??throw new NotFoundException("Không tìm thấy hợp đồng.");
        var snap=await db.ContractSnapshotRecords.AsNoTracking().SingleOrDefaultAsync(s=>s.ContractId==id,ct);
        ContractDocumentSnapshot? document=null;
        if(snap is not null){try{document=snap.Payload.RootElement.Deserialize<ContractDocumentSnapshot>(Json);}catch(JsonException){}}
        var resolution=await current.ReadAsync(c.RequestId,ct);
        var rows=await (from f in db.ContractDocumentFileRecords.AsNoTracking() join s in db.ContractDocumentSetRecords.AsNoTracking() on f.SetId equals s.Id
            where f.ContractId==id orderby s.Id,f.Position select new ContractFileInfo(f.Id,f.OriginalName,f.ContentType,f.ByteLength,f.Position,f.Sha256,s.Purpose)).ToArrayAsync(ct);
        var job=await db.ContractEmailJobs.AsNoTracking().SingleOrDefaultAsync(j=>j.ContractId==id,ct);
        return new(await Summary(c,ct),document?.Data,document?.Terms,rows,
            resolution.State==CurrentContractState.NeedsReview || document?.Data is null || c.Status==ContractStatus.Draft && (snap?.SchemaVersion!=ContractSnapshotValidator.CurrentSchemaVersion || document.Data.Customer?.CustomerType is not ("INDIVIDUAL" or "BUSINESS"))?"NEEDS_REVIEW":resolution.State.ToString().ToUpperInvariant(),
            job is null?null:new(job.State,job.AttemptCount,job.ErrorCode,job.FirstSentAt,job.State=="UNKNOWN"));
    }
    private IQueryable<Contract> ScopedContracts()
    {
        var source = db.Contracts.AsNoTracking();
        if (!actorContext.IsStaff()) return source;
        var requestIds = db.TransportRequests.ForStaff(actorContext).Select(r => r.Id);
        return source.Where(c => requestIds.Contains(c.RequestId));
    }

    private static void Terms(ContractTermsInput input,bool export=false,string? customerType=null)
    {var errors=ContractInputValidation.Validate(input,export,customerType);if(errors.Count>0)throw new ValidationException(errors);}
    private async Task RequireActor(long actor,CancellationToken ct, bool allowStaff = false)
    {
        var staff = allowStaff && actorContext.IsStaff() && actorContext?.AccountId == actor
            && staffWorkflow?.Value.Enabled == true;
        var role = staff ? AccountRole.Staff : AccountRole.Admin;
        if (!await db.Accounts.AnyAsync(a => a.Id == actor && a.Role == role && a.Status == AccountStatus.Active, ct))
            throw new ForbiddenException("Tài khoản không có quyền thao tác hợp đồng.");
        if(db.Database.CurrentTransaction is null)throw new InvalidOperationException("Command hợp đồng cần transaction/idempotency runner.");
    }
    private async Task<Contract> Lock(long id,long version,long actor,CancellationToken ct,ContractStatus allowed, bool allowStaff = false)
    {
        await RequireActor(actor,ct,allowStaff);
        var found=await ScopedContracts().SingleOrDefaultAsync(c=>c.Id==id,ct)??throw new NotFoundException("Không tìm thấy hợp đồng.");
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.transport_requests WHERE request_id={found.RequestId} FOR UPDATE",ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.quotations WHERE quotation_id={found.QuotationId} FOR UPDATE",ct);
        var c=await db.Contracts.FromSqlInterpolated($"SELECT * FROM public.contracts WHERE contract_id={id} FOR UPDATE").AsNoTracking().SingleAsync(ct);
        if(c.Status!=ContractStatus.Active)
        {
            var request=await db.TransportRequests.AsNoTracking().SingleAsync(r=>r.Id==c.RequestId,ct);
            actorContext.RequireRequest(request);
            if(request.DeletedAt is not null||request.Status!=TransportRequestStatus.Approved||request.RequestType!=TransportRequestType.Normal)
                throw new ConflictException("Yêu cầu không còn NORMAL/APPROVED hoặc đã bị xóa.");
            var customer=await db.Customers.FromSqlInterpolated($"SELECT * FROM public.customers WHERE customer_id={request.CustomerId} FOR SHARE").AsNoTracking().SingleOrDefaultAsync(ct);
            if(QuotationDraftRules.ValidateCustomer(customer).Count>0)throw new ConflictException("Customer không còn hoạt động hoặc chưa xác minh email.");
        }
        var selected=await current.ReadAsync(c.RequestId,ct);
        if(selected.State!=CurrentContractState.Resolved||selected.ContractId!=id||c.RowVersion!=version||c.Status!=allowed)
            throw new ConflictException("Bản không còn hiện hành, RowVersion cũ hoặc trạng thái không cho phép; tải lại dữ liệu.");
        return c;
    }
    private async Task<ContractSnapshot> Snapshot(long id,CancellationToken ct)
        =>await db.ContractSnapshotRecords.SingleOrDefaultAsync(s=>s.ContractId==id,ct)??throw new ConflictException("Thiếu snapshot lịch sử; cần đối soát, không tự tạo lại từ dữ liệu mới.");
    internal static ContractDocumentSnapshot Decode(ContractSnapshot row)
    {
        try
        {
            return row.Payload.RootElement.Deserialize<ContractDocumentSnapshot>(Json) is {Data:{Customer:not null,Issuer:not null},Terms:not null} value
                ?value:throw new ConflictException("Snapshot chưa đủ cấu trúc; cần đối soát.");
        }
        catch(JsonException){throw new ConflictException("Snapshot lịch sử không đúng cấu trúc; cần đối soát, không tự thay dữ liệu.");}
    }
    internal static void RequireIssuable(ContractDocumentSnapshot document)
    {
        var errors = ContractSnapshotValidator.Validate(document.Data).ToDictionary(p => p.Key, p => p.Value);
        foreach (var error in ContractInputValidation.Validate(document.Terms, true, document.Data.Customer.CustomerType))
            errors[error.Key] = error.Value;
        if (errors.Count > 0) throw new ValidationException(errors);
    }
    private void Audit(long id,long actor,string action,string? reason=null)=>db.AuditLogs.Add(new(){ActorAccountId=actor,ActorType=actorContext.IsStaff()?AuditActorType.Staff:AuditActorType.Admin,Action=action,Description=action,EntityType="CONTRACT",EntityId=id,Reason=reason,CreatedAt=clock.GetUtcNow()});

    public async Task<ContractDetail> CreateAsync(CreateContractInput input,long actor,CancellationToken ct)
    {
        Terms(input.Terms);await RequireActor(actor,ct,allowStaff: true);
        var quote=await db.Quotations.AsNoTracking().SingleOrDefaultAsync(q=>q.Id==input.QuotationId,ct)??throw new NotFoundException("Không tìm thấy báo giá.");
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.transport_requests WHERE request_id={quote.RequestId} FOR UPDATE",ct);
        quote=await db.Quotations.FromSqlInterpolated($"SELECT * FROM public.quotations WHERE quotation_id={quote.Id} FOR UPDATE").AsNoTracking().SingleAsync(ct);
        var request=await db.TransportRequests.AsNoTracking().Include(r=>r.Customer).SingleAsync(r=>r.Id==quote.RequestId,ct);
        actorContext.RequireRequest(request);
        var selected=await current.ReadAsync(quote.RequestId,ct);
        if(selected.State!=CurrentContractState.None)throw new ConflictException("Yêu cầu có hợp đồng hiện hành hoặc dữ liệu lịch sử cần đối soát.");
        if(!ContractLifecycleRules.CanCreateFrom(quote,quote.RequestId,quote.TotalAmount))throw new ConflictException("Chỉ tạo từ báo giá ACCEPTED đúng yêu cầu và tổng tiền.");
        if(request.DeletedAt is not null||request.Status!=TransportRequestStatus.Approved||request.RequestType!=TransportRequestType.Normal||!request.Customer.IsActive||request.Customer.EmailVerifiedAt is null)
            throw new ConflictException("Yêu cầu/Customer không còn đủ điều kiện tạo hợp đồng.");
        var terms=ContractInputValidation.Normalize(input.Terms);
        var customerType=request.Customer.Type switch { CustomerType.Individual=>"INDIVIDUAL",CustomerType.Business=>"BUSINESS",_=>throw new ConflictException("Loại Customer chưa hợp lệ.") };
        if(customerType=="INDIVIDUAL")terms=terms with {CustomerRepresentative=request.Customer.CustomerName,CustomerTitle=""};
        var version=checked((await db.Contracts.Where(c=>c.RequestId==quote.RequestId).Select(c=>(int?)c.VersionNumber).MaxAsync(ct)??0)+1);
        var configured = settings is null ? null : await settings.ReadAsync(ct);
        var money=ContractBusinessPolicy.CalculateDeposit(quote.TotalAmount,configured?.DefaultDepositPercentage ?? business.Value.DepositPercentage);
        var stops=await db.RequestStops.AsNoTracking().Where(s=>s.RequestId==quote.RequestId).OrderBy(s=>s.SequenceNumber).ToArrayAsync(ct);
        var cargo=await db.CargoLots.AsNoTracking().Where(c=>c.RequestId==quote.RequestId).ToArrayAsync(ct);
        var charges=await db.QuotationChargeItems.AsNoTracking().Where(c=>c.QuotationId==quote.Id).OrderBy(c=>c.SequenceNumber).ToArrayAsync(ct);
        var data=new ContractSnapshotData(quote.RequestId,quote.Id,quote.VersionNumber,version,
            new(request.Customer.Id,request.Customer.CustomerName,terms.CustomerAddress,request.Customer.TaxCode,request.Customer.Email,request.Customer.Phone,customerType),
            new(null,terms.IssuerName,terms.IssuerAddress,terms.IssuerTaxCode,null,terms.IssuerPhone),
            stops.Select(s=>new SnapshotStop(s.Id,s.StopType==StopType.Pickup?"PICKUP":"DELIVERY",s.SequenceNumber,s.Address,s.Latitude,s.Longitude)).ToArray(),
            cargo.Select(c=>new SnapshotCargo(c.Id,c.CargoName,c.PickupStopId,c.DeliveryStopId,c.Quantity,c.Unit)).ToArray(),
            charges.Select(c=>new SnapshotCharge(c.Description,c.Quantity,c.UnitPrice,c.Amount)).ToArray(),
            new(money.Total,money.Percentage,money.Deposit,money.Remaining),terms.LegalTerms,terms.LegalTermsVersion,new(48,"FIRST_RECORDED_CONTRACT_EMAIL_SUCCESS",true))
        { PricingBasis = Logistics.Infrastructure.Quotations.QuotationPricingService.ReadBasis(quote.RoutePriceBasisJson),
            CompanyLogoBytes = configured?.LogoBytes, CompanyLogoContentType = configured?.LogoContentType,
            CompanyEmail = configured?.CompanyEmail };
        return await Insert(quote.Id,data,terms,actor,ct);
    }
    private async Task<ContractDetail> Insert(long quote,ContractSnapshotData data,ContractTermsInput terms,long actor,CancellationToken ct)
    {
        var id=await db.Database.SqlQueryRaw<long>("SELECT nextval(pg_get_serial_sequence('public.contracts','contract_id')) AS \"Value\"").SingleAsync(ct);
        var number=$"CON-{id:000000}";var now=clock.GetUtcNow();var m=data.Amounts;
        var payload=JsonSerializer.Serialize(new ContractDocumentSnapshot(data,terms),Json);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO public.contracts(contract_id,contract_number,request_id,quotation_id,version_number,status,customer_snapshot,total_amount,deposit_percentage,deposit_amount,remaining_amount,created_at,created_by_account_id)
            OVERRIDING SYSTEM VALUE VALUES ({id},{number},{data.RequestId},{quote},{data.ContractVersion},'DRAFT',CAST({payload} AS jsonb),{m.TotalAmount},{m.DepositPercentage},{m.DepositAmount},{m.RemainingAmount},{now},{actor})
            """,ct);
        db.ContractSnapshotRecords.Add(new(){ContractId=id,SchemaVersion=ContractSnapshotValidator.CurrentSchemaVersion,Payload=JsonDocument.Parse(payload)});
        db.CurrentContractRecords.Add(new(){RequestId=data.RequestId,ContractId=id});Audit(id,actor,"CONTRACT_DRAFT_CREATED");
        await db.SaveChangesAsync(ct);return await ReadAsync(id,ct);
    }
    public async Task<ContractDetail> UpdateAsync(long id,UpdateContractInput input,long actor,CancellationToken ct)
    {
        Terms(input.Terms);
        var contract = await Lock(id,input.RowVersion,actor,ct,ContractStatus.Draft,allowStaff: true);
        actorContext.RequireAuthor(contract.CreatedByAccountId);
        ContractLifecycleRules.RequireDraftEdit(contract);
        var beforeReview = InternalReviewRules.Code(contract.InternalReviewStatus);
        InternalReviewRules.PrepareEdit(contract);
        var snap=await Snapshot(id,ct);if(snap.FrozenAt.HasValue)throw new ConflictException("Snapshot đã cố định.");
        var old=Decode(snap);var terms=ContractInputValidation.Normalize(input.Terms);
        if(snap.SchemaVersion!=ContractSnapshotValidator.CurrentSchemaVersion || old.Data.Customer.CustomerType is not ("INDIVIDUAL" or "BUSINESS"))throw new ConflictException("Nháp lịch sử thiếu loại khách; cần đối soát, không tự cập nhật snapshot.");
        if(old.Data.Customer.CustomerType=="INDIVIDUAL")terms=terms with {CustomerRepresentative=old.Data.Customer.Name,CustomerTitle=""};
        var updated=old.Data with { Customer=old.Data.Customer with {Address=terms.CustomerAddress},Issuer=old.Data.Issuer with {Name=terms.IssuerName,Address=terms.IssuerAddress,TaxCode=terms.IssuerTaxCode,Phone=terms.IssuerPhone},ApprovedLegalTerms=terms.LegalTerms,LegalTermsVersion=terms.LegalTermsVersion };
        var payload=JsonSerializer.Serialize(new ContractDocumentSnapshot(updated,terms),Json);snap.Payload=JsonDocument.Parse(payload);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE public.contracts SET customer_snapshot=CAST({payload} AS jsonb),
                internal_review_status={InternalReviewRules.Code(contract.InternalReviewStatus)},
                internal_review_submitted_by={contract.InternalReviewSubmittedBy},
                internal_review_submitted_at={contract.InternalReviewSubmittedAt},
                internal_review_decided_by={contract.InternalReviewDecidedBy},
                internal_review_decided_at={contract.InternalReviewDecidedAt},
                internal_review_return_reason={contract.InternalReviewReturnReason}
            WHERE contract_id={id}
            """, ct);
        await db.SaveChangesAsync(ct);
        var result = await ReadAsync(id, ct);
        StaffScope.Audit(db, actorContext, clock.GetUtcNow(), "CONTRACT", id, "CONTRACT_DRAFT_UPDATED",
            new { contract.VersionNumber, beforeVersion = input.RowVersion, afterVersion = result.Contract.RowVersion,
                status = result.Contract.Status, beforeReview, afterReview = InternalReviewRules.Code(contract.InternalReviewStatus) },
            fallbackAccountId: actor);
        await db.SaveChangesAsync(ct);
        return result;
    }
    public async Task<ContractDetail> ReviseAsync(long id,ContractVersionInput input,long actor,CancellationToken ct)
    {
        var c=await Lock(id,input.RowVersion,actor,ct,ContractStatus.PendingConfirmation);
        if(c.AcceptedAt.HasValue||await db.ContractSigningRecordRecords.AnyAsync(r=>r.ContractId==id,ct))throw new ConflictException("Đã có bản ghi ký; không thay thế.");
        var old=Decode(await Snapshot(id,ct));
        if(old.Data.Customer.CustomerType is not ("INDIVIDUAL" or "BUSINESS"))throw new ConflictException("Snapshot lịch sử thiếu loại khách; cần đối soát trước khi tạo phiên bản mới.");
        var version=checked((await db.Contracts.Where(x=>x.RequestId==c.RequestId).MaxAsync(x=>x.VersionNumber,ct))+1);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET status='SUPERSEDED' WHERE contract_id={id}",ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM public.current_contracts WHERE request_id={c.RequestId}",ct);
        Audit(id,actor,"CONTRACT_REPLACED_WITHOUT_PRICE_CHANGE");
        return await Insert(c.QuotationId,old.Data with {ContractVersion=version},old.Terms,actor,ct);
    }
    public async Task<ContractDetail> RejectAsync(long id,ContractRejectionInput input,long actor,CancellationToken ct)
    {
        var c=await Lock(id,input.RowVersion,actor,ct,ContractStatus.PendingConfirmation);
        var errors=ContractLifecycleRules.ValidateRejection(c,actor,input.Reason);if(errors.Count>0)throw new ValidationException(errors);
        var snap=Decode(await Snapshot(id,ct));
        db.ContractResponses.Add(new(){ContractId=id,ResponseType=CustomerResponseType.Rejected,CustomerComment=input.Reason.Trim(),RespondedEmail=snap.Data.Customer.Email??"",RecordedBy=actor,RespondedAt=clock.GetUtcNow()});
        await db.SaveChangesAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET status='REJECTED' WHERE contract_id={id}",ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM public.current_contracts WHERE request_id={c.RequestId}",ct);
        Audit(id,actor,"CONTRACT_REJECTION_RECORDED",input.Reason.Trim());await db.SaveChangesAsync(ct);return await ReadAsync(id,ct);
    }
    public async Task<ContractDetail> ExportAsync(long id,ContractVersionInput input,long actor,string key,CancellationToken ct)
    {
        // Read and render outside a transaction; recheck current/version in the final command.
        var before=await ReadAsync(id,ct);
        if(before.Contract.Status!="DRAFT"||before.Contract.RowVersion!=input.RowVersion||before.Snapshot is null||before.Terms is null)
            return await commands.RunAsync<ContractDetail>(actor,"POST",$"/api/contracts/{id}/export",key,input,
                _=>throw new ConflictException("Chỉ xuất nháp hiện hành có snapshot; không tạo PDF thay thế."),ct);
        if(staffWorkflow?.Value.Enabled == true && before.Contract.InternalReview?.Status != "APPROVED")
            throw new ConflictException("Phiên bản này phải được Admin duyệt nội bộ trước khi xuất PDF để ký.");
        if(before.Resolution=="NEEDS_REVIEW")throw new ConflictException("Nháp cần đối soát snapshot/loại khách trước khi xuất PDF; không tự sửa dữ liệu lịch sử.");
        RequireIssuable(new(before.Snapshot, before.Terms));
        var bytes=await renderer.RenderAsync(before.Contract.Number,before.Snapshot,before.Terms,ct);
        if(bytes.Length is <=0 or >20_000_000)throw new ContractUnavailableException("PDF xuất không hợp lệ hoặc vượt giới hạn.");
        var storage=await files.PutAsync(bytes,ct);var hash=Convert.ToHexStringLower(SHA256.HashData(bytes));
        return await commands.RunAsync(actor,"POST",$"/api/contracts/{id}/export",key,input,async _=>{
            var contract = await Lock(id,input.RowVersion,actor,ct,ContractStatus.Draft);
            if (staffWorkflow?.Value.Enabled == true) InternalReviewRules.RequireApproved(contract.InternalReviewStatus);
            var snap=await Snapshot(id,ct);var now=clock.GetUtcNow();
            var set=new ContractDocumentSet{ContractId=id,Purpose="EXPORTED_FOR_SIGNATURE",CreatedBy=actor,CreatedAt=now};
            db.ContractDocumentSetRecords.Add(set);await db.SaveChangesAsync(ct);
            var file=new ContractDocumentFile{SetId=set.Id,ContractId=id,Position=1,StorageKey=storage,OriginalName=before.Contract.Number+".pdf",ContentType="application/pdf",ByteLength=bytes.Length,Sha256=hash,UploadedBy=actor,UploadedAt=now};
            db.ContractDocumentFileRecords.Add(file);await db.SaveChangesAsync(ct);
            set.FrozenAt=now;set.FrozenBy=actor;snap.FrozenAt=now;snap.FrozenBy=actor;await db.SaveChangesAsync(ct);
            db.ContractPdfExportRecords.Add(new(){ContractId=id,DocumentFileId=file.Id,ExportedBy=actor,ExportedAt=now});await db.SaveChangesAsync(ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET status='PENDING_CONFIRMATION' WHERE contract_id={id}",ct);
            var exported = await ReadAsync(id, ct);
            StaffScope.Audit(db, actorContext, now, "CONTRACT", id, "CONTRACT_PDF_FIXED",
                new { contract.VersionNumber, beforeVersion = input.RowVersion, afterVersion = exported.Contract.RowVersion,
                    beforeStatus = State(contract.Status), afterStatus = exported.Contract.Status }, fallbackAccountId: actor);
            await db.SaveChangesAsync(ct);
            return exported;
        },ct);
    }
    public async Task<ContractDetail> AddEvidenceAsync(long id,ContractVersionInput input,ContractEvidenceFile file,long actor,string key,CancellationToken ct)
    {
        if(!ContractInputValidation.IsEvidenceName(file.OriginalName))throw new BadRequestException("Tên file không hợp lệ.");
        var errors=await ContractEvidencePolicy.ValidateAsync([file with {Position=1}],business.Value,inspector,ct);if(errors.Count>0)throw new ValidationException(errors);
        var storage=await files.PutAsync(file.Bytes,ct);var hash=Convert.ToHexStringLower(SHA256.HashData(file.Bytes.Span));
        var command=new{input.RowVersion,file.OriginalName,file.ContentType,Hash=hash,Length=file.Bytes.Length};
        return await commands.RunAsync(actor,"POST",$"/api/contracts/{id}/evidence",key,command,async _=>{
            await Lock(id,input.RowVersion,actor,ct,ContractStatus.PendingConfirmation);
            var sets=await db.ContractDocumentSetRecords.Where(s=>s.ContractId==id&&s.Purpose=="SIGNED_EVIDENCE").ToArrayAsync(ct);
            if(sets.Length>1||sets.Any(s=>s.FrozenAt.HasValue))throw new ConflictException("Bộ bằng chứng cần đối soát hoặc đã cố định.");
            var set=sets.SingleOrDefault();if(set is null){set=new(){ContractId=id,Purpose="SIGNED_EVIDENCE",CreatedAt=clock.GetUtcNow(),CreatedBy=actor};db.ContractDocumentSetRecords.Add(set);await db.SaveChangesAsync(ct);}
            var existing=await db.ContractDocumentFileRecords.Where(f=>f.SetId==set.Id).ToArrayAsync(ct);
            if(existing.Length+1>business.Value.MaxEvidenceFiles||existing.Sum(f=>f.ByteLength)+file.Bytes.Length>business.Value.MaxEvidenceTotalBytes)throw new ContractFileTooLargeException("Vượt số file hoặc tổng dung lượng bằng chứng cho hợp đồng.");
            db.ContractDocumentFileRecords.Add(new(){ContractId=id,SetId=set.Id,Position=existing.Length+1,StorageKey=storage,OriginalName=file.OriginalName,ContentType=file.ContentType.ToLowerInvariant(),ByteLength=file.Bytes.Length,Sha256=hash,UploadedAt=clock.GetUtcNow(),UploadedBy=actor});
            await Touch(id,actor,"CONTRACT_EVIDENCE_ADDED",ct);return await ReadAsync(id,ct);
        },ct);
    }
    public async Task<ContractDetail> DeleteEvidenceAsync(long id,long fileId,ContractVersionInput input,long actor,CancellationToken ct)
    {
        await Lock(id,input.RowVersion,actor,ct,ContractStatus.PendingConfirmation);
        var file=await db.ContractDocumentFileRecords.SingleOrDefaultAsync(f=>f.Id==fileId&&f.ContractId==id,ct)??throw new NotFoundException("Không tìm thấy file của phiên bản này.");
        var set=await db.ContractDocumentSetRecords.SingleAsync(s=>s.Id==file.SetId,ct);if(set.Purpose!="SIGNED_EVIDENCE"||set.FrozenAt.HasValue)throw new ConflictException("Chỉ xóa bằng chứng chưa cố định.");
        db.ContractDocumentFileRecords.Remove(file);await db.SaveChangesAsync(ct);
        var remaining=await db.ContractDocumentFileRecords.Where(f=>f.SetId==set.Id).OrderBy(f=>f.Position).ToArrayAsync(ct);
        for(var i=0;i<remaining.Length;i++)remaining[i].Position=100+i;
        await db.SaveChangesAsync(ct);
        for(var i=0;i<remaining.Length;i++)remaining[i].Position=i+1;
        await Touch(id,actor,"CONTRACT_EVIDENCE_REMOVED",ct);return await ReadAsync(id,ct);
    }
    public async Task<ContractDetail> ReorderAsync(long id,ContractFileOrderInput input,long actor,CancellationToken ct)
    {
        await Lock(id,input.RowVersion,actor,ct,ContractStatus.PendingConfirmation);
        var rows=await (from f in db.ContractDocumentFileRecords join s in db.ContractDocumentSetRecords on f.SetId equals s.Id where f.ContractId==id&&s.Purpose=="SIGNED_EVIDENCE"&&s.FrozenAt==null select f).ToArrayAsync(ct);
        if(input.FileIds is null||input.FileIds.Count!=rows.Length||!input.FileIds.Order().SequenceEqual(rows.Select(f=>f.Id).Order()))throw new BadRequestException("Danh sách phải chứa đúng mỗi ID bằng chứng một lần.");
        // Positive disjoint positions avoid immediate unique-index conflicts during swaps.
        for(var i=0;i<rows.Length;i++)rows[i].Position=100+i;await db.SaveChangesAsync(ct);
        for(var i=0;i<input.FileIds.Count;i++)rows.Single(f=>f.Id==input.FileIds[i]).Position=i+1;
        await Touch(id,actor,"CONTRACT_EVIDENCE_REORDERED",ct);return await ReadAsync(id,ct);
    }
    public async Task<ContractDetail> SignAsync(long id,ContractSigningInput input,long actor,CancellationToken ct)
    {
        var c=await Lock(id,input.RowVersion,actor,ct,ContractStatus.PendingConfirmation);var now=clock.GetUtcNow();
        if(!input.PagesAndSignaturesConfirmed||input.CompletedSigningAt>now)throw new BadRequestException("Cần xác nhận đủ trang/chữ ký; thời điểm ký không ở tương lai.");
        var exported=await db.ContractPdfExportRecords.Where(e=>e.ContractId==id).Select(e=>(DateTimeOffset?)e.ExportedAt).MaxAsync(ct);
        if(exported is null||!ContractLifecycleRules.IsSigningTimeValid(input.CompletedSigningAt,exported.Value,now))throw new BadRequestException("Thời điểm hoàn tất ký không thể trước phút xuất PDF cố định hoặc ở tương lai.");
        var snapshot=Decode(await Snapshot(id,ct));
        var customer=await db.Customers.SingleAsync(x=>x.Id==snapshot.Data.Customer.CustomerId,ct);
        if(!customer.IsActive||customer.EmailVerifiedAt is null||!string.Equals(customer.Email,snapshot.Data.Customer.Email,StringComparison.OrdinalIgnoreCase))throw new ConflictException("Email Customer đã thay đổi/chưa xác minh; cần đối soát trước ký, không đổi người nhận âm thầm.");
        var set=await db.ContractDocumentSetRecords.SingleOrDefaultAsync(s=>s.ContractId==id&&s.Purpose=="SIGNED_EVIDENCE",ct)??throw new BadRequestException("Chưa có bộ bằng chứng.");
        var evidence=await db.ContractDocumentFileRecords.Where(f=>f.SetId==set.Id).OrderBy(f=>f.Position).ToArrayAsync(ct);
        // File transfer/decoding is performed before this command by the controller's
        // signing preflight; final DB transaction checks identity, metadata and bounds.
        if(evidence.Length is <1 || evidence.Length>business.Value.MaxEvidenceFiles||evidence.Any(f=>f.Position is null||f.ByteLength>business.Value.MaxEvidenceFileBytes)||evidence.Sum(f=>f.ByteLength)>business.Value.MaxEvidenceTotalBytes
            ||!evidence.Select(f=>f.Position!.Value).SequenceEqual(Enumerable.Range(1,evidence.Length)))throw new BadRequestException("Bằng chứng chưa đủ hoặc sai thứ tự/giới hạn.");
        var payload=new ContractEmailPayload(id,c.ContractNumber,c.VersionNumber,snapshot.Data.Customer.Email!,c.TotalAmount,c.DepositAmount,input.CompletedSigningAt.ToUniversalTime(),evidence.Select(f=>new ContractEmailFile(f.StorageKey,f.OriginalName,f.ContentType,f.ByteLength,f.Sha256)).ToArray());
        payload=ContractMimeMessage.Freeze(payload);
        var encrypted=protector.Protect(JsonSerializer.Serialize(payload,Json));
        set.FrozenAt=now;set.FrozenBy=actor;await db.SaveChangesAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET accepted_at={input.CompletedSigningAt.ToUniversalTime()} WHERE contract_id={id}",ct);
        db.ContractSigningRecordRecords.Add(new(){ContractId=id,EvidenceSetId=set.Id,RecordedBy=actor,RecordedAt=now,CompletedSigningAt=input.CompletedSigningAt.ToUniversalTime(),PagesAndSignaturesConfirmed=true});await db.SaveChangesAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET status='ACTIVE' WHERE contract_id={id}",ct);
        db.ContractEmailJobs.Add(new(){ContractId=id,ProtectedPayload=encrypted,CreatedAt=now,AvailableAt=now});
        Audit(id,actor,"CONTRACT_SIGNING_RECORDED");await db.SaveChangesAsync(ct);return await ReadAsync(id,ct);
    }
    public async Task<ContractDetail> ResendAsync(long id,ContractResendInput input,long actor,CancellationToken ct)
    {
        await Lock(id,input.RowVersion,actor,ct,ContractStatus.Active);
        var job=await db.ContractEmailJobs.FromSqlInterpolated($"SELECT * FROM public.contract_email_jobs WHERE contract_id={id} FOR UPDATE").SingleOrDefaultAsync(ct)??throw new ConflictException("Thiếu công việc email; không tự tạo lại lịch sử ký.");
        if(job.State is "PENDING" or "PROCESSING")throw new ConflictException("Email đang chờ/xử lý.");
        if(job.State=="UNKNOWN"&&!input.ConfirmPossibleDuplicate)throw new BadRequestException("Kết quả SMTP chưa rõ; cần xác nhận nguy cơ email trùng trước khi gửi lại.");
        job.State="PENDING";job.CycleAttempt=0;job.AvailableAt=clock.GetUtcNow();job.ErrorCode=null;
        await Touch(id,actor,"CONTRACT_EMAIL_RESEND_REQUESTED",ct);return await ReadAsync(id,ct);
    }
    public async Task<ContractDownload> DownloadAsync(long id,long fileId,CancellationToken ct)
    {
        var file=await db.ContractDocumentFileRecords.AsNoTracking().SingleOrDefaultAsync(f=>f.Id==fileId&&f.ContractId==id,ct)??throw new NotFoundException("Không tìm thấy file thuộc hợp đồng này.");
        return new(await files.ReadAsync(file.StorageKey,file.ByteLength,file.Sha256,ct),file.ContentType,file.OriginalName);
    }
    private async Task Touch(long id,long actor,string action,CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.contracts SET updated_at={clock.GetUtcNow()} WHERE contract_id={id}",ct);
        Audit(id,actor,action);await db.SaveChangesAsync(ct);
    }
}
