using System.Security.Claims;
using System.Security.Cryptography;
using Logistics.Application.Contracts;
using Logistics.Application.Quotations;
using Logistics.Application.Staff;
using Logistics.Contracts.Staff;
using Logistics.Contracts.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Logistics.Api.Controllers;

[ApiController,Route("api/contracts")]
public sealed class ContractsController(IContractService service,IQuotationCommandRunner commands,
    IContractEvidenceContentInspector inspector,IOptions<ContractBusinessOptions> business,IContractDepositGateway deposit,
    IDepositPaymentService depositPayments) : ControllerBase
{
    private long Actor()=>long.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier)??User.FindFirstValue("sub"),out var id)&&id>0?id:throw new UnauthorizedAccessException();
    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpPost("{id:long:min(1)}/internal-review/submit")]
    public Task<ContractDetail> SubmitReview(long id, InternalReviewVersionRequest input,
        [FromServices] IInternalReviewService reviews, CancellationToken ct)
        => commands.RunAsync(Actor(), "POST", $"/api/contracts/{id}/internal-review/submit", Key(), input,
            _ => reviews.ReviewContractAsync(id, input.RowVersion, InternalReviewAction.Submit, null, ct), ct);

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/internal-review/approve")]
    public Task<ContractDetail> ApproveReview(long id, InternalReviewVersionRequest input,
        [FromServices] IInternalReviewService reviews, CancellationToken ct)
        => commands.RunAsync(Actor(), "POST", $"/api/contracts/{id}/internal-review/approve", Key(), input,
            _ => reviews.ReviewContractAsync(id, input.RowVersion, InternalReviewAction.Approve, null, ct), ct);

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/internal-review/return")]
    public Task<ContractDetail> ReturnReview(long id, ReturnInternalReviewRequest input,
        [FromServices] IInternalReviewService reviews, CancellationToken ct)
    {
        if(ContractReviewValidation.ReasonError(input.Reason) is { } error)
            throw new Logistics.Application.Common.Exceptions.ValidationException(
                new Dictionary<string,string[]> { [nameof(input.Reason)]=[error] });
        return commands.RunAsync(Actor(), "POST", $"/api/contracts/{id}/internal-review/return", Key(), input,
            _ => reviews.ReviewContractAsync(id, input.RowVersion, InternalReviewAction.Return, input.Reason.Trim(), ct), ct);
    }

    private string Key() => Request.Headers["Idempotency-Key"].ToString();
    private Task<ContractDetail> Run(long? id,string action,object input,Func<Task<ContractDetail>> command,CancellationToken ct)
        =>commands.RunAsync(Actor(),"POST",id.HasValue?$"/api/contracts/{id}/{action}":"/api/contracts",Key(),input,_=>command(),ct);
    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpGet]
    public Task<ContractPage> List([FromQuery] string? search, [FromQuery] int page = 1,
        [FromQuery] string? status = null, CancellationToken ct = default) => service.ListAsync(search, page, ct, status);
    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpGet("{id:long:min(1)}")]public Task<ContractDetail> Detail(long id,CancellationToken ct)=>service.ReadAsync(id,ct);
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpGet("limits")]public ContractEvidenceLimits Limits()=>new(business.Value.MaxEvidenceFiles,business.Value.MaxEvidenceFileBytes,business.Value.MaxEvidenceTotalBytes);
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpGet("storage/orphans")]
    public Task<IReadOnlyList<Logistics.Infrastructure.Contracts.ContractOrphanCandidate>> Orphans(
        [FromServices] Logistics.Infrastructure.Contracts.ContractOrphanInventory inventory,CancellationToken ct)=>inventory.ReadAsync(ct);
    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpGet("{id:long:min(1)}/deposit")]public async Task<ContractDepositState> Deposit(long id,CancellationToken ct)
    {
        var detail=await service.ReadAsync(id,ct);var result=await deposit.ReadAsync(id,ct);
        if(result.ContractId!=id||result.DueAt!=detail.Contract.DepositDueAt)throw new ContractUnavailableException("Adapter trả sai hợp đồng hoặc không dùng cùng mốc hạn cọc đã lưu.");return result;
    }
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/deposit/check")]
    public async Task<ContractDepositState> CheckDeposit(long id,CancellationToken ct)
    {
        await service.ReadAsync(id,ct);
        return await depositPayments.CheckResultAsync(id,ct);
    }
    private static void ValidateTerms(ContractTermsInput input){var errors=ContractInputValidation.Validate(input);if(errors.Count>0)throw new Logistics.Application.Common.Exceptions.ValidationException(errors);}
    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpPost]public Task<ContractDetail> Create(CreateContractInput input,CancellationToken ct){ValidateTerms(input.Terms);return Run(null,"",input,()=>service.CreateAsync(input,Actor(),ct),ct);}
    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpPost("{id:long:min(1)}/draft")]public Task<ContractDetail> Update(long id,UpdateContractInput input,CancellationToken ct){ValidateTerms(input.Terms);return Run(id,"draft",input,()=>service.UpdateAsync(id,input,Actor(),ct),ct);}
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/revisions")]public Task<ContractDetail> Revise(long id,ContractVersionInput input,CancellationToken ct)=>Run(id,"revisions",input,()=>service.ReviseAsync(id,input,Actor(),ct),ct);
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/reject")]public Task<ContractDetail> Reject(long id,ContractRejectionInput input,CancellationToken ct)=>Run(id,"reject",input,()=>service.RejectAsync(id,input,Actor(),ct),ct);
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/export")]public Task<ContractDetail> Export(long id,ContractVersionInput input,CancellationToken ct)=>service.ExportAsync(id,input,Actor(),Key(),ct);
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/resend")]public Task<ContractDetail> Resend(long id,ContractResendInput input,CancellationToken ct)=>Run(id,"resend",input,()=>service.ResendAsync(id,input,Actor(),ct),ct);
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/sign")]
    public async Task<ContractDetail> Sign(long id,ContractSigningInput input,CancellationToken ct)
    {
        // All storage IO/content parsing before the DB transaction. RowVersion + current
        // are checked again by the command, so add/delete/reorder races cannot activate.
        var before=await service.ReadAsync(id,ct);
        foreach(var f in before.Files.Where(f=>before.Contract.Status=="PENDING_CONFIRMATION"&&f.Purpose=="SIGNED_EVIDENCE"))
        {
            var content=await service.DownloadAsync(id,f.Id,ct);
            var errors=await ContractEvidencePolicy.ValidateAsync([new(1,content.Name,content.ContentType,content.Bytes)],business.Value,inspector,ct);
            if(errors.Count>0)throw new Logistics.Application.Common.Exceptions.ValidationException(errors);
        }
        return await Run(id,"sign",input,()=>service.SignAsync(id,input,Actor(),ct),ct);
    }
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/evidence"),RequestSizeLimit(5_200_000),RequestFormLimits(MultipartBodyLengthLimit=5_200_000)]
    public async Task<ContractDetail> Upload(long id,[FromForm]long rowVersion,[FromForm]IFormFile file,CancellationToken ct)
    {
        if(file is null)throw new Logistics.Application.Common.Exceptions.BadRequestException("Thiếu file.");
        await using var stream=file.OpenReadStream();using var buffer=new MemoryStream();var block=new byte[65536];int count;
        while((count=await stream.ReadAsync(block,ct))>0){if(buffer.Length+count>business.Value.MaxEvidenceFileBytes)throw new ContractFileTooLargeException("File vượt giới hạn byte cho phép.");await buffer.WriteAsync(block.AsMemory(0,count),ct);}
        return await service.AddEvidenceAsync(id,new(rowVersion),new(1,file.FileName,file.ContentType,buffer.ToArray()),Actor(),Key(),ct);
    }
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/evidence/{fileId:long:min(1)}/delete")]
    public Task<ContractDetail> Delete(long id,long fileId,ContractVersionInput input,CancellationToken ct)=>Run(id,$"evidence/{fileId}/delete",input,()=>service.DeleteEvidenceAsync(id,fileId,input,Actor(),ct),ct);
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("{id:long:min(1)}/evidence/order")]
    public Task<ContractDetail> Order(long id,ContractFileOrderInput input,CancellationToken ct)=>Run(id,"evidence/order",input,()=>service.ReorderAsync(id,input,Actor(),ct),ct);
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpGet("{id:long:min(1)}/files/{fileId:long:min(1)}")]
    public async Task<IActionResult> Download(long id,long fileId,CancellationToken ct)
    {
        var result=await service.DownloadAsync(id,fileId,ct);Response.Headers.CacheControl="no-store";Response.Headers["X-Content-Type-Options"]="nosniff";
        return File(result.Bytes,result.ContentType,result.Name);
    }
}
