using Logistics.Application.Common.Exceptions;
using Logistics.Application.Incidents;
using Logistics.Application.Notifications;
using Logistics.Contracts.Incidents;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Notifications;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Trips;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;

namespace Logistics.Infrastructure.Incidents;

internal sealed class IncidentService(
    LogisticsDbContext db,
    TimeProvider clock,
    ExecutionFileStore files,
    INotificationWriter? notifications = null) : IIncidentService
{
    public async Task<IReadOnlyList<IncidentResponse>> ListAsync(long actorId, CancellationToken cancellationToken)
    {
        await using var snapshot = await Logistics.Infrastructure.TransportRequests.RequestFulfillmentService.ReadSnapshotAsync(db, cancellationToken);
        var actor = await ActorAsync(actorId, cancellationToken);
        var query = db.Incidents.AsNoTracking().AsQueryable();
        if (actor.Role == AccountRole.Staff)
        {
            query = query.Where(i => i.Trip.Request.CreatedByAccountId == actorId && i.Trip.Request.DeletedAt == null);
        }

        if (actor.Role == AccountRole.Driver)
        {
            var driverId = await DriverIdAsync(actorId, cancellationToken);
            query = query.Where(item => item.RelatedDriverId == driverId || item.ReportedByAccountId == actorId);
        }

        var items = await query
            .OrderByDescending(item => item.ReportedAt)
            .ThenByDescending(item => item.Id)
            .ToListAsync(cancellationToken);

        IReadOnlyList<IncidentResponse> result = items.Count == 0
            ? []
            : await ToResponsesAsync(items, cancellationToken);

        if (snapshot is not null)
        {
            await snapshot.CommitAsync(cancellationToken);
        }

        return result;
    }

    public async Task<IncidentResponse> GetAsync(long actorId, long incidentId, CancellationToken cancellationToken)
    {
        var actor = await ActorAsync(actorId, cancellationToken);
        var incident = await db.Incidents.AsNoTracking().SingleOrDefaultAsync(item => item.Id == incidentId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy báo cáo sự cố.");
        await CheckAccessAsync(actor, incident, cancellationToken);
        return await ToResponseAsync(incident, cancellationToken);
    }

    public async Task<IncidentResponse> CreateAsync(long actorId, IncidentCreateRequest request, CancellationToken cancellationToken)
    {
        var actor = await ActorAsync(actorId, cancellationToken);
        if (actor.Role == AccountRole.Staff) throw new ForbiddenException("Nhân viên chỉ được xem sự cố.");
        var description = ValidateDescription(request.Description);
        var type = ParseType(request.Type);
        var continuation = ValidateChoice(request.Continuation, ["CAN_CONTINUE", "CANNOT_CONTINUE", "UNKNOWN"], "khả năng tiếp tục");
        var injuries = type == IncidentType.Accident
            ? ValidateChoice(request.Injuries, ["YES", "NO", "UNKNOWN"], "tình trạng người bị thương")
            : null;
        if (type != IncidentType.Accident && request.Injuries is not null)
            throw new BadRequestException("Thông tin người bị thương chỉ áp dụng cho tai nạn hoặc va chạm.");
        if (request.RequestId == Guid.Empty || request.TripId <= 0)
            throw new BadRequestException("Chuyến hoặc mã yêu cầu không hợp lệ.");
        if (type == IncidentType.StopIssue && request.TripStopId is null)
            throw new BadRequestException("Hãy chọn điểm lấy hoặc giao liên quan.");
        if ((request.Latitude is not null || request.Longitude is not null || request.LocationRecordedAt is not null)
            && (request.Latitude is not (>= -90 and <= 90) || request.Longitude is not (>= -180 and <= 180)
                || request.LocationRecordedAt is null || (request.Latitude == 0 && request.Longitude == 0)
                || request.LocationRecordedAt > clock.GetUtcNow().AddMinutes(1)))
            throw new BadRequestException("Vị trí hoặc thời điểm ghi nhận không hợp lệ.");
        var latitude = request.Latitude is { } lat ? decimal.Round(lat, 6) : (decimal?)null;
        var longitude = request.Longitude is { } lon ? decimal.Round(lon, 6) : (decimal?)null;
        var positionTime = request.LocationRecordedAt?.ToUniversalTime();
        if (positionTime is { } recordedAt) positionTime = recordedAt.AddTicks(-(recordedAt.Ticks % 10));
        if (latitude == 0 && longitude == 0) throw new BadRequestException("Vị trí không hợp lệ.");

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var trip = (await db.Trips.FromSqlInterpolated($"SELECT * FROM public.trips WHERE trip_id = {request.TripId} FOR UPDATE")
            .ToListAsync(cancellationToken)).SingleOrDefault() ?? throw new NotFoundException("Không tìm thấy chuyến.");
        if (trip.CurrentDriverId is { } currentDriver)
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.drivers WHERE driver_id = {currentDriver} FOR SHARE", cancellationToken);
        await LockIdentityAsync(actorId, cancellationToken);
        actor = await ActorAsync(actorId, cancellationToken);
        await LockRequestAsync("create", actorId, request.RequestId, cancellationToken);

        var previous = await db.Incidents.SingleOrDefaultAsync(item => item.ReportedByAccountId == actorId
            && item.CreationRequestId == request.RequestId, cancellationToken);
        if (previous is not null)
        {
            if (previous.TripId != request.TripId || previous.TripStopId != request.TripStopId || previous.IncidentType != type
                || previous.Description != description || previous.ContinuationStatus != continuation || previous.InjuryStatus != injuries
                || previous.Latitude != latitude || previous.Longitude != longitude || previous.LocationRecordedAt != positionTime)
                throw new ConflictException("Mã gửi đã được dùng cho nội dung khác.");
            await transaction.CommitAsync(cancellationToken);
            return await ToResponseAsync(previous, cancellationToken);
        }

        if (trip.Status != TripStatus.InProgress || trip.ActualStartAt is null || trip.WorkCompletedAt is not null || trip.CurrentDriverId is null)
            throw new ConflictException("Chỉ báo sự cố cho chuyến đang thực hiện và có tài xế hiện tại.");
        if (!await db.TripAssignments.AnyAsync(assignment => assignment.TripId == trip.Id
                && assignment.DriverId == trip.CurrentDriverId && assignment.IsCurrent && assignment.EndedAt == null, cancellationToken))
            throw new ConflictException("Phân công tài xế hiện tại không hợp lệ. Hãy tải lại chuyến.");
        if (actor.Role == AccountRole.Driver && await DriverIdAsync(actorId, cancellationToken) != trip.CurrentDriverId)
            throw new ForbiddenException("Tài xế không được báo sự cố cho chuyến này.");
        if (request.TripStopId is { } stopId && !await db.TripStops.AnyAsync(stop => stop.Id == stopId && stop.TripId == trip.Id, cancellationToken))
            throw new BadRequestException("Điểm liên quan không thuộc chuyến.");
        if (!request.ConfirmAdditional && await db.Incidents.AnyAsync(item => item.TripId == trip.Id
                && item.Status != IncidentStatus.Resolved, cancellationToken))
            throw new ConflictException("Chuyến đã có sự cố đang xử lý. Hãy kiểm tra trước khi xác nhận tạo thêm.");

        var incident = new Incident
        {
            TripId = trip.Id, TripStopId = request.TripStopId, ReportedByAccountId = actorId,
            RelatedDriverId = trip.CurrentDriverId, IncidentType = type, Severity = IncidentSeverity.Medium,
            Status = IncidentStatus.Open, Description = description, ContinuationStatus = continuation,
            InjuryStatus = injuries, CreationRequestId = request.RequestId, ReportedAt = clock.GetUtcNow(),
            Latitude = latitude, Longitude = longitude, LocationRecordedAt = positionTime
        };
        db.Incidents.Add(incident);
        await db.SaveChangesAsync(cancellationToken);
        AddAudit(actor, incident.Id, "INCIDENT_CREATED", "Tạo báo cáo sự cố.");
        var writer = notifications ?? new NotificationWriter(db, clock);
        var notifTitle = continuation == "CANNOT_CONTINUE"
            ? $"Sự cố không thể tiếp tục: {trip.TripCode}"
            : $"Báo cáo sự cố mới: {trip.TripCode}";
        await writer.AddForActiveAdminsAsync(
            NotificationType.Incident,
            notifTitle,
            $"{trip.TripCode}: {description}",
            "TRIP",
            trip.Id,
            cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await ToResponseAsync(incident, cancellationToken);
    }

    public async Task<IncidentResponse> AddUpdateAsync(long actorId, long incidentId, IncidentUpdateRequest request, CancellationToken cancellationToken)
    {
        var actor = await ActorAsync(actorId, cancellationToken);
        if (actor.Role == AccountRole.Staff) throw new ForbiddenException("Nhân viên chỉ được xem sự cố.");
        var description = ValidateDescription(request.Description);
        if (request.RequestId == Guid.Empty) throw new BadRequestException("Mã yêu cầu không hợp lệ.");
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var incident = await LockIncidentAsync(incidentId, cancellationToken);
        await LockIdentityAsync(actorId, cancellationToken);
        actor = await ActorAsync(actorId, cancellationToken);
        await CheckAccessAsync(actor, incident, cancellationToken);
        await LockRequestAsync("update", actorId, request.RequestId, cancellationToken);
        var previous = await db.IncidentUpdates.SingleOrDefaultAsync(item => item.AuthorAccountId == actorId && item.RequestId == request.RequestId, cancellationToken);
        if (previous is not null)
        {
            if (previous.IncidentId != incidentId || previous.Description != description)
                throw new ConflictException("Mã gửi đã được dùng cho nội dung khác.");
            await transaction.CommitAsync(cancellationToken);
            return await ToResponseAsync(incident, cancellationToken);
        }
        if (incident.Status == IncidentStatus.Resolved) throw new ConflictException("Sự cố đã đóng. Hãy tạo báo cáo mới nếu cần.");
        if (incident.RowVersion != request.RowVersion) throw new ConflictException("Sự cố đã thay đổi. Hãy tải lại trước khi bổ sung.");
        db.IncidentUpdates.Add(new IncidentUpdate { IncidentId = incidentId, AuthorAccountId = actorId,
            RequestId = request.RequestId, Description = description, CreatedAt = clock.GetUtcNow() });
        await BumpVersionAsync(incidentId, cancellationToken);
        AddAudit(actor, incidentId, "INCIDENT_UPDATED", "Bổ sung thông tin sự cố.");
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await GetAsync(actorId, incidentId, cancellationToken);
    }

    public Task<IncidentResponse> AcceptAsync(long actorId, long incidentId, IncidentTransitionRequest request, CancellationToken cancellationToken)
        => TransitionAsync(actorId, incidentId, request, false, cancellationToken);

    public Task<IncidentResponse> ResolveAsync(long actorId, long incidentId, IncidentTransitionRequest request, CancellationToken cancellationToken)
        => TransitionAsync(actorId, incidentId, request, true, cancellationToken);

    public async Task<IncidentAttachmentResponse> UploadAsync(long actorId, long incidentId, string name, string contentType, byte[] bytes, CancellationToken cancellationToken)
    {
        var actor = await ActorAsync(actorId, cancellationToken);
        if (actor.Role == AccountRole.Staff) throw new ForbiddenException("Nhân viên chỉ được xem sự cố.");
        var before = await db.Incidents.AsNoTracking().SingleOrDefaultAsync(item => item.Id == incidentId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy báo cáo sự cố.");
        await CheckAccessAsync(actor, before, cancellationToken);
        if (before.Status == IncidentStatus.Resolved) throw new ConflictException("Sự cố đã đóng, không thể thêm ảnh.");
        await files.ValidateAsync(name, contentType, bytes, cancellationToken);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var incident = await LockIncidentAsync(incidentId, cancellationToken);
        await LockIdentityAsync(actorId, cancellationToken);
        actor = await ActorAsync(actorId, cancellationToken);
        await CheckAccessAsync(actor, incident, cancellationToken);
        if (incident.Status == IncidentStatus.Resolved) throw new ConflictException("Sự cố đã đóng, không thể thêm ảnh.");
        var current = await db.Attachments.Where(item => item.EntityType == AttachmentEntityType.Incident && item.EntityId == incidentId).ToListAsync(cancellationToken);
        var duplicate = current.SingleOrDefault(item => item.FileHash == hash);
        if (duplicate is not null) { await transaction.CommitAsync(cancellationToken); return ToAttachment(duplicate); }
        if (current.Count >= 10 || current.Sum(item => item.FileSizeBytes) + bytes.Length > 10_000_000)
            throw new BadRequestException("Mỗi báo cáo tối đa 10 ảnh, tổng 10.000.000 byte.");
        using var pending = await files.PutPendingAsync(bytes, cancellationToken);
        var attachment = new Attachment { EntityType = AttachmentEntityType.Incident, EntityId = incidentId,
            UploadedByAccountId = actorId, FileName = name, ContentType = contentType, StoragePath = pending.Key,
            FileHash = hash, FileSizeBytes = bytes.Length, CreatedAt = clock.GetUtcNow() };
        db.Attachments.Add(attachment);
        await BumpVersionAsync(incidentId, cancellationToken);
        AddAudit(actor, incidentId, "INCIDENT_ATTACHMENT_ADDED", "Thêm ảnh vào hồ sơ sự cố.");
        await db.SaveChangesAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        // Once COMMIT is attempted, an exception/cancellation may mean only that
        // its acknowledgement was lost. Keep the file for reconciliation; deleting
        // it could break a committed attachment. Pre-commit failures dispose only
        // this operation's file, independently of the database rollback.
        pending.Retain();
        await transaction.CommitAsync(cancellationToken);
        return ToAttachment(attachment);
    }

    public async Task<(byte[] Bytes, IncidentAttachmentResponse File)> DownloadAsync(long actorId, long incidentId, long fileId, CancellationToken cancellationToken)
    {
        await GetAsync(actorId, incidentId, cancellationToken);
        var attachment = await db.Attachments.AsNoTracking().SingleOrDefaultAsync(item => item.Id == fileId
            && item.EntityType == AttachmentEntityType.Incident && item.EntityId == incidentId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy ảnh sự cố.");
        var bytes = await files.ReadAsync(attachment.StoragePath, attachment.FileSizeBytes, attachment.FileHash, cancellationToken);
        return (bytes, ToAttachment(attachment));
    }

    private async Task<IncidentResponse> TransitionAsync(long actorId, long incidentId, IncidentTransitionRequest request, bool resolve, CancellationToken cancellationToken)
    {
        var actor = await ActorAsync(actorId, cancellationToken);
        if (actor.Role != AccountRole.Admin) throw new ForbiddenException("Chỉ Admin được xử lý sự cố.");
        var resolution = resolve ? ValidateDescription(request.Resolution) : null;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var incident = await LockIncidentAsync(incidentId, cancellationToken);
        await LockIdentityAsync(actorId, cancellationToken);
        actor = await ActorAsync(actorId, cancellationToken);
        if (actor.Role != AccountRole.Admin) throw new ForbiddenException("Chỉ Admin được xử lý sự cố.");
        if (incident.RowVersion != request.RowVersion) throw new ConflictException("Sự cố đã thay đổi. Hãy tải lại trước khi xử lý.");
        var expected = resolve ? IncidentStatus.InProgress : IncidentStatus.Open;
        if (incident.Status != expected) throw new ConflictException("Trạng thái sự cố không phù hợp với thao tác.");
        var now = clock.GetUtcNow();
        await db.Incidents.Where(item => item.Id == incidentId).ExecuteUpdateAsync(setters => setters
            .SetProperty(item => item.Status, resolve ? IncidentStatus.Resolved : IncidentStatus.InProgress)
            .SetProperty(item => item.Resolution, resolution)
            .SetProperty(item => item.ResolvedAt, resolve ? now : (DateTimeOffset?)null)
            .SetProperty(item => item.RowVersion, item => item.RowVersion + 1), cancellationToken);
        AddAudit(actor, incidentId, resolve ? "INCIDENT_RESOLVED" : "INCIDENT_ACCEPTED", resolve ? resolution! : "Tiếp nhận sự cố.");
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await GetAsync(actorId, incidentId, cancellationToken);
    }

    private async Task<Account> ActorAsync(long actorId, CancellationToken ct)
    {
        var actor = await db.Accounts.AsNoTracking().SingleOrDefaultAsync(item => item.Id == actorId, ct);
        if (actor is null || actor.Status != AccountStatus.Active || actor.MustChangePassword || actor.Role is not (AccountRole.Admin or AccountRole.Driver or AccountRole.Staff))
            throw new ForbiddenException("Tài khoản không có quyền sử dụng sự cố.");
        return actor;
    }

    private async Task<long> DriverIdAsync(long accountId, CancellationToken ct)
    {
        var id = await db.Drivers.Where(item => item.AccountId == accountId && item.EmploymentStatus == DriverEmploymentStatus.Active)
            .Select(item => item.Id).SingleOrDefaultAsync(ct);
        if (id == 0) throw new ForbiddenException("Tài xế không còn hoạt động.");
        return id;
    }

    private async Task CheckAccessAsync(Account actor, Incident incident, CancellationToken ct)
    {
        if (actor.Role == AccountRole.Admin) return;
        if (actor.Role == AccountRole.Staff)
        {
            if (!await db.Trips.AnyAsync(t => t.Id == incident.TripId
                && t.Request.CreatedByAccountId == actor.Id && t.Request.DeletedAt == null, ct))
                throw new NotFoundException("Không tìm thấy sự cố trong phạm vi.");
            return;
        }
        var driverId = await DriverIdAsync(actor.Id, ct);
        if (incident.RelatedDriverId != driverId && incident.ReportedByAccountId != actor.Id)
            throw new ForbiddenException("Bạn không có quyền xem sự cố này.");
    }

    private async Task<Incident> LockIncidentAsync(long id, CancellationToken ct)
        => (await db.Incidents.FromSqlInterpolated($"SELECT * FROM public.incidents WHERE incident_id = {id} FOR UPDATE")
            .AsNoTracking().ToListAsync(ct)).SingleOrDefault() ?? throw new NotFoundException("Không tìm thấy báo cáo sự cố.");

    private async Task LockIdentityAsync(long actorId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.drivers WHERE account_id = {actorId} FOR SHARE", ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.accounts WHERE account_id = {actorId} FOR SHARE", ct);
    }

    private Task<int> LockRequestAsync(string operation, long actorId, Guid requestId, CancellationToken ct)
    {
        var key = $"log35:{operation}:{actorId}:{requestId:N}";
        return db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
    }

    private Task<int> BumpVersionAsync(long id, CancellationToken ct)
        => db.Incidents.Where(item => item.Id == id).ExecuteUpdateAsync(setters => setters
            .SetProperty(item => item.RowVersion, item => item.RowVersion + 1), ct);

    private async Task<IncidentResponse> ToResponseAsync(Incident item, CancellationToken ct) =>
        (await ToResponsesAsync([item], ct))[0];

    private async Task<IReadOnlyList<IncidentResponse>> ToResponsesAsync(IReadOnlyList<Incident> items, CancellationToken ct)
    {
        if (items.Count == 0)
        {
            return [];
        }

        var incidentIds = items.Select(i => i.Id).ToArray();
        var tripIds = items.Select(i => i.TripId).Distinct().ToArray();
        var driverIds = items
            .Where(i => i.RelatedDriverId.HasValue)
            .Select(i => i.RelatedDriverId!.Value)
            .Distinct()
            .ToArray();
        var stopIds = items
            .Where(i => i.TripStopId.HasValue)
            .Select(i => i.TripStopId!.Value)
            .Distinct()
            .ToArray();
        var reporterIds = items
            .Where(i => i.ReportedByAccountId.HasValue)
            .Select(i => i.ReportedByAccountId!.Value)
            .Distinct()
            .ToArray();

        var tripCodesById = await db.Trips.AsNoTracking()
            .Where(trip => tripIds.Contains(trip.Id))
            .Select(trip => new { trip.Id, trip.TripCode })
            .ToDictionaryAsync(x => x.Id, x => x.TripCode, ct);

        var driverNamesById = driverIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.Drivers.AsNoTracking()
                .Where(driver => driverIds.Contains(driver.Id))
                .Select(driver => new { driver.Id, driver.FullName })
                .ToDictionaryAsync(x => x.Id, x => x.FullName, ct);

        var stopAddressesById = stopIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.TripStops.AsNoTracking()
                .Where(stop => stopIds.Contains(stop.Id))
                .Select(stop => new { stop.Id, stop.Address })
                .ToDictionaryAsync(x => x.Id, x => x.Address, ct);

        var creatorRolesById = reporterIds.Length == 0
            ? new Dictionary<long, AccountRole>()
            : await db.Accounts.AsNoTracking()
                .Where(account => reporterIds.Contains(account.Id))
                .Select(account => new { account.Id, account.Role })
                .ToDictionaryAsync(x => x.Id, x => x.Role, ct);

        var updatesByIncidentId = (await db.IncidentUpdates.AsNoTracking()
            .Where(update => incidentIds.Contains(update.IncidentId))
            .OrderBy(update => update.CreatedAt)
            .ThenBy(update => update.Id)
            .Select(update => new
            {
                update.IncidentId,
                Response = new IncidentUpdateResponse(update.Id, update.AuthorAccountId, update.Description, update.CreatedAt)
            })
            .ToListAsync(ct))
            .GroupBy(x => x.IncidentId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<IncidentUpdateResponse>)g.Select(x => x.Response).ToList());

        var attachmentsByIncidentId = (await db.Attachments.AsNoTracking()
            .Where(file => file.EntityType == AttachmentEntityType.Incident && incidentIds.Contains(file.EntityId))
            .OrderBy(file => file.Id)
            .Select(file => new
            {
                file.EntityId,
                Response = new IncidentAttachmentResponse(file.Id, file.FileName, file.ContentType, file.FileSizeBytes)
            })
            .ToListAsync(ct))
            .GroupBy(x => x.EntityId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<IncidentAttachmentResponse>)g.Select(x => x.Response).ToList());

        var responses = new List<IncidentResponse>(items.Count);
        foreach (var item in items)
        {
            var tripCode = tripCodesById[item.TripId];
            var driverName = item.RelatedDriverId is { } dId && driverNamesById.TryGetValue(dId, out var dn) ? dn : null;
            var stopAddress = item.TripStopId is { } sId && stopAddressesById.TryGetValue(sId, out var sa) ? sa : null;
            var creatorRole = item.ReportedByAccountId is { } rId && creatorRolesById.TryGetValue(rId, out var role) ? role.ToString() : null;
            var updates = updatesByIncidentId.TryGetValue(item.Id, out var loadedUpdates) ? loadedUpdates : [];
            var attachments = attachmentsByIncidentId.TryGetValue(item.Id, out var loadedAttachments) ? loadedAttachments : [];

            responses.Add(new IncidentResponse(
                item.Id,
                item.TripId,
                tripCode,
                item.RelatedDriverId,
                driverName,
                item.TripStopId,
                stopAddress,
                item.ReportedByAccountId,
                creatorRole,
                TypeName(item.IncidentType),
                item.Status.ToString(),
                item.Description,
                item.ContinuationStatus,
                item.InjuryStatus,
                item.Latitude,
                item.Longitude,
                item.LocationRecordedAt,
                item.Resolution,
                item.ReportedAt,
                item.ResolvedAt,
                item.RowVersion,
                updates,
                attachments));
        }

        return responses;
    }

    private static IncidentAttachmentResponse ToAttachment(Attachment attachment)
        => new(attachment.Id, attachment.FileName, attachment.ContentType, attachment.FileSizeBytes);

    private void AddAudit(Account actor, long incidentId, string action, string description)
        => db.AuditLogs.Add(new AuditLog { ActorAccountId = actor.Id,
            ActorType = actor.Role == AccountRole.Admin ? AuditActorType.Admin : AuditActorType.Driver,
            Action = action, EntityType = "INCIDENT", EntityId = incidentId, Description = description, CreatedAt = clock.GetUtcNow() });

    private static string ValidateDescription(string? value)
    {
        var text = value?.Trim();
        if (string.IsNullOrWhiteSpace(text) || text.Length > 4000)
            throw new BadRequestException("Nội dung phải có từ 1 đến 4.000 ký tự.");
        return text;
    }

    private static string ValidateChoice(string? value, string[] choices, string field)
        => value is not null && choices.Contains(value) ? value : throw new BadRequestException($"Hãy chọn {field} hợp lệ.");

    private static IncidentType ParseType(string type) => type switch
    {
        "TRAFFIC" => IncidentType.Traffic,
        "VEHICLE_BREAKDOWN" => IncidentType.VehicleBreakdown,
        "ACCIDENT" => IncidentType.Accident,
        "STOP_ISSUE" => IncidentType.StopIssue,
        "OTHER" => IncidentType.Other,
        _ => throw new BadRequestException("Loại sự cố không hợp lệ.")
    };

    private static string TypeName(IncidentType type) => type switch
    {
        IncidentType.Traffic => "TRAFFIC", IncidentType.VehicleBreakdown => "VEHICLE_BREAKDOWN",
        IncidentType.Accident => "ACCIDENT", IncidentType.StopIssue => "STOP_ISSUE",
        IncidentType.DeliveryFailed => "DELIVERY_FAILED", IncidentType.Other => "OTHER",
        _ => type.ToString()
    };
}
