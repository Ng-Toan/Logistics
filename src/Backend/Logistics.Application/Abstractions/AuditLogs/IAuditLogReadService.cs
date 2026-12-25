using Logistics.Contracts.AuditLogs;

namespace Logistics.Application.Abstractions.AuditLogs;

public interface IAuditLogReadService
{
    Task<AuditLogPageResponse> GetPageAsync(
        AuditLogQuery query,
        CancellationToken cancellationToken = default);

    Task<AuditLogDetailResponse?> GetByIdAsync(
        long id,
        CancellationToken cancellationToken = default);
}
