using System.Data;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Customers;
using Logistics.Application.Geospatial;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.Infrastructure.TransportRequests;

public sealed class TransportRequestReviewService(LogisticsDbContext db,
    ITransportRequestReadService readService, ICustomerService customerService,
    IServiceAreaValidator areaValidator, TimeProvider clock) : ITransportRequestReviewService
{
    public Task<TransportRequestDetailResponse> ApproveAsync(long id, ApproveTransportRequestRequest input,
        long actorAccountId, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<TransportRequestReviewWarning> warnings = [];
        return ExecuteAsync(id, input, actorAccountId, TransportRequestStatus.PendingReview,
            "REQUEST_APPROVED", null, async (request, now) =>
            {
                await db.Customers.FromSqlInterpolated($"SELECT * FROM public.customers WHERE customer_id={request.CustomerId} FOR SHARE")
                    .AsNoTracking().ToListAsync(cancellationToken);
                await customerService.EnsureEligibleForRequestAsync(request.CustomerId, cancellationToken);
                await db.Entry(request).Collection(r => r.Stops).LoadAsync(cancellationToken);
                await db.Entry(request).Collection(r => r.CargoLots).LoadAsync(cancellationToken);
                var errors = TransportRequestReviewRules.ValidateApproval(request);
                if (errors.Count > 0) throw new ValidationException(errors);
                var outside = new List<long>();
                foreach (var stop in request.Stops)
                {
                    var area = areaValidator.Validate(new GeoCoordinate((double)stop.Latitude, (double)stop.Longitude));
                    if (!area.IsInServiceArea.HasValue) throw new GeoProviderException(GeoFailure.ServiceAreaUnavailable);
                    if (!area.IsInServiceArea.Value) outside.Add(stop.Id);
                }
                warnings = TransportRequestReviewRules.Warnings(request, now, outside);
                if (outside.Count > 0 && !input.AcknowledgeOutsideWarning)
                    throw new RequestReviewAcknowledgmentException(warnings);
                // Preserve an explicit pre-existing override; never manufacture an override/reason.
                if (request.GeographicStatus != GeographicStatus.Overridden)
                    request.GeographicStatus = outside.Count > 0 ? GeographicStatus.OutsideWarning : GeographicStatus.InArea;
                request.TotalWeightKg = request.CargoLots.Sum(l => l.WeightKg);
                request.TotalVolumeM3 = request.CargoLots.Sum(l => l.VolumeM3 ?? 0m);
                request.Status = TransportRequestStatus.Approved;
                request.ApprovedAt = now;
                request.ApprovedByAccountId = actorAccountId;
            }, async request => (await readService.GetByIdAsync(request.Id, cancellationToken)) with { ReviewWarnings = warnings },
            cancellationToken, () => new { acknowledgeOutsideWarning = input.AcknowledgeOutsideWarning,
                outsideStopIds = warnings.Where(w => w.Code == "OutsideServiceArea").SelectMany(w => w.StopIds).ToArray() });
    }

    public Task<TransportRequestDetailResponse> RejectAsync(long id, RejectTransportRequestRequest input,
        long actorAccountId, CancellationToken cancellationToken = default)
        => ExecuteAsync(id, input, actorAccountId, TransportRequestStatus.PendingReview,
            "REQUEST_REJECTED", input.Reason, (request, now) =>
            {
                request.Status = TransportRequestStatus.Rejected;
                request.RejectedAt = now;
                request.RejectedByAccountId = actorAccountId;
                request.RejectionReason = input.Reason;
                return Task.CompletedTask;
            }, request => readService.GetByIdAsync(request.Id, cancellationToken), cancellationToken);

    public Task<TransportRequestSoftDeleteResponse> DeleteDraftAsync(long id, DeleteTransportRequestDraftRequest input,
        long actorAccountId, CancellationToken cancellationToken = default)
        => ExecuteAsync(id, input, actorAccountId, TransportRequestStatus.Draft,
            "REQUEST_DRAFT_SOFT_DELETED", null, async (request, now) =>
            {
                await EnsureNoDependenciesAsync(id, cancellationToken);
                var origins = await db.CargoLots.Where(c => c.RequestId == id && c.OriginCargoLotId != null)
                    .Select(c => c.OriginCargoLotId!.Value).Distinct().Order().ToArrayAsync(cancellationToken);
                if (origins.Length > 0)
                {
                    var locked = await db.CargoLots.FromSqlInterpolated($"SELECT * FROM public.cargo_lots WHERE cargo_lot_id=ANY({origins}) ORDER BY cargo_lot_id FOR UPDATE")
                        .AsNoTracking().ToListAsync(cancellationToken);
                    if (locked.Count != origins.Length) throw new ConflictException("Nguồn lô hàng đã thay đổi. Hãy tải lại.");
                }
                // Root lock is still held. No sibling-owner locks and no reservation counter edits.
                await EnsureNoDependenciesAsync(id, cancellationToken);
                request.DeletedAt = now;
                request.DeletedByAccountId = actorAccountId;
            }, request => Task.FromResult(new TransportRequestSoftDeleteResponse(request.Id,
                request.RequestCode, request.DeletedAt!.Value, request.RowVersion)), cancellationToken);

    private async Task EnsureNoDependenciesAsync(long id, CancellationToken token)
    {
        if (await db.Trips.AnyAsync(t => t.RequestId == id, token)
            || await db.Quotations.AnyAsync(q => q.RequestId == id, token)
            || await db.Contracts.AnyAsync(c => c.RequestId == id, token)
            || await db.TransportRequests.AnyAsync(r => r.ParentRequestId == id, token)
            || await db.CargoLots.AnyAsync(c => c.OriginCargoLotId != null
                && db.CargoLots.Any(o => o.Id == c.OriginCargoLotId && o.RequestId == id), token))
            throw new ConflictException("Bản nháp đã có chuyến, chứng từ tài chính hoặc đã làm nguồn bổ sung. Cần kiểm tra dữ liệu trước khi xóa.");
    }

    private async Task<T> ExecuteAsync<T>(long id, TransportRequestVersionRequest input, long actor,
        TransportRequestStatus expectedStatus, string action, string? reason,
        Func<TransportRequest, DateTimeOffset, Task> mutate, Func<TransportRequest, Task<T>> response,
        CancellationToken token, Func<object>? decisionMetadata = null)
    {
        var errors = TransportRequestReviewRules.ValidateAction(input).ToDictionary(p => p.Key, p => p.Value);
        if (id <= 0) errors["Id"] = ["Mã định danh yêu cầu không hợp lệ."];
        if (errors.Count > 0) throw new ValidationException(errors);
        if (actor <= 0) throw new UnauthorizedAccessException("Không có định danh Admin hợp lệ.");
        var commitAttempted = false;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout='5s'", token);
            var request = (await db.TransportRequests.FromSqlInterpolated(
                $"SELECT * FROM public.transport_requests WHERE request_id={id} AND deleted_at IS NULL FOR UPDATE")
                .ToListAsync(token)).SingleOrDefault() ?? throw new NotFoundException("Không tìm thấy yêu cầu vận chuyển.");
            await db.Entry(request).ReloadAsync(token);
            var account = (await db.Accounts.FromSqlInterpolated($"SELECT * FROM public.accounts WHERE account_id={actor} FOR SHARE")
                .AsNoTracking().ToListAsync(token)).SingleOrDefault();
            if (account is null || account.Role != AccountRole.Admin || account.Status != AccountStatus.Active
                || account.MustChangePassword || account.LockoutEndAt > clock.GetUtcNow())
                throw new ForbiddenException("Tài khoản Admin không còn đủ quyền thực hiện thao tác.");
            if (request.Status != expectedStatus || request.RowVersion != input.RowVersion)
                throw new ConflictException("Yêu cầu đã thay đổi hoặc không còn ở trạng thái phù hợp. Hãy tải lại trước khi thao tác.");
            var before = request.Status;
            var beforeVersion = request.RowVersion;
            var now = clock.GetUtcNow();
            await mutate(request, now);
            await db.SaveChangesAsync(token); // Trigger supplies the version; never increment in application code.
            db.AuditLogs.Add(new AuditLog
            {
                ActorAccountId = actor, ActorType = AuditActorType.Admin, Action = action,
                EntityType = "TRANSPORT_REQUEST", EntityId = id, Description = "Xử lý yêu cầu vận chuyển.",
                Reason = reason, CreatedAt = now,
                Metadata = JsonSerializer.SerializeToDocument(new
                {
                    beforeStatus = before.ToString(), afterStatus = request.Status.ToString(),
                    beforeVersion, afterVersion = request.RowVersion, deleted = request.DeletedAt.HasValue,
                    decision = decisionMetadata?.Invoke()
                })
            });
            await db.SaveChangesAsync(token);
            var result = await response(request); // Any response projection failure rolls back both writes.
            commitAttempted = true;
            await tx.CommitAsync(token);
            return result;
        }
        catch (DbUpdateConcurrencyException)
        { throw new ConflictException("Yêu cầu đã thay đổi trong lúc xử lý. Hãy tải lại."); }
        catch (Exception e) when (SqlError(e) is "40P01" or "55P03" or "40001")
        { throw new ConflictException("Thao tác cạnh tranh đã được hủy. Hãy tải lại trước khi thử tiếp."); }
        catch (Exception e) when (SqlError(e) is string code &&
            (code is "23503" or "23001" or "23514" or "23502" or "23505" or "P0001" || code.StartsWith("P1", StringComparison.Ordinal)))
        { throw new ConflictException("Dữ liệu hoặc điều kiện xử lý đã thay đổi. Thao tác đã được hủy; hãy tải lại."); }
        catch (Exception e) when (e is NpgsqlException || e.InnerException is NpgsqlException)
        { throw new RequestReviewStorageException(commitAttempted); }
        catch (OperationCanceledException) when (commitAttempted)
        { throw new RequestReviewStorageException(true); }
    }

    private static string? SqlError(Exception error)
        => (error as PostgresException ?? error.InnerException as PostgresException)?.SqlState;
}
