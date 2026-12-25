using Logistics.Application.Abstractions.AuditLogs;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.AuditLogs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/audit-logs")]
[Authorize(Policy = AuthorizationPolicies.AdminOnly)]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class AuditLogsController(IAuditLogReadService auditLogReadService) : ControllerBase
{
    [HttpGet]
    public Task<AuditLogPageResponse> GetPage(
        [FromQuery] DateOnly? fromDate = null,
        [FromQuery] DateOnly? toDate = null,
        [FromQuery] string? actorType = null,
        [FromQuery] string? action = null,
        [FromQuery] string? entityType = null,
        [FromQuery] string? search = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = AuditLogQueryConstants.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        var query = new AuditLogQuery(
            fromDate,
            toDate,
            actorType,
            action,
            entityType,
            search,
            page,
            pageSize);
        return auditLogReadService.GetPageAsync(query, cancellationToken);
    }

    [HttpGet("{id:long}")]
    public async Task<AuditLogDetailResponse> GetById(
        long id,
        CancellationToken cancellationToken = default)
    {
        var detail = await auditLogReadService.GetByIdAsync(id, cancellationToken);
        if (detail is null)
        {
            throw new NotFoundException("Không tìm thấy bản ghi nhật ký.");
        }

        return detail;
    }
}
