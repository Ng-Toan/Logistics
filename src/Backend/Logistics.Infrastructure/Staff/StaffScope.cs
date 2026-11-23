using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Staff;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;

namespace Logistics.Infrastructure.Staff;

internal static class StaffScope
{
    public static bool IsStaff(this IStaffWorkflowActor? actor) => actor?.Role == AccountRole.Staff;

    public static IQueryable<TransportRequest> ForStaff(this IQueryable<TransportRequest> source, IStaffWorkflowActor? actor)
    {
        if (!actor.IsStaff()) return source;
        var id = RequireAccountId(actor);
        return source.Where(r => r.CreatedByAccountId == id && r.DeletedAt == null);
    }

    public static void RequireRequest(this IStaffWorkflowActor? actor, TransportRequest? request)
    {
        if (actor.IsStaff() && (request is null || request.DeletedAt is not null
            || request.CreatedByAccountId != RequireAccountId(actor)))
            throw new NotFoundException("Không tìm thấy yêu cầu vận chuyển trong phạm vi.");
    }

    public static void RequireAuthor(this IStaffWorkflowActor? actor, long? authorId)
    {
        if (actor.IsStaff() && authorId != RequireAccountId(actor))
            throw new ForbiddenException("Chỉ được sửa hoặc gửi duyệt bản nháp do chính mình soạn.");
    }

    private static long RequireAccountId(IStaffWorkflowActor? actor) =>
        actor?.AccountId ?? throw new ForbiddenException("Không xác định được tài khoản đang thao tác.");

    public static void Audit(LogisticsDbContext db, IStaffWorkflowActor? actor, DateTimeOffset now,
        string entity, long id, string action, object? metadata = null, string? reason = null, long? fallbackAccountId = null)
    {
        var activeActorId = actor?.Role is AccountRole.Admin or AccountRole.Staff ? actor.AccountId : null;
        if ((activeActorId ?? fallbackAccountId) is not { } accountId)
            return;

        db.AuditLogs.Add(new AuditLog
        {
            ActorAccountId = accountId,
            ActorType = actor.IsStaff() ? AuditActorType.Staff : AuditActorType.Admin,
            EntityType = entity, EntityId = id, Action = action, Description = action, CreatedAt = now,
            Metadata = metadata is null ? null : JsonSerializer.SerializeToDocument(metadata),
            Reason = reason
        });
    }
}
