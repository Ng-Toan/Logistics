using System.Data;
using System.Text.RegularExpressions;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.RegularCustomers;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.RegularCustomers;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.Infrastructure.RegularCustomers;

public sealed partial class CustomerOrderTemplateService(
    LogisticsDbContext db,
    IRequestLocationConfirmationService locationConfirmation,
    TimeProvider clock) : ICustomerOrderTemplateService
{
    [GeneratedRegex(@"^\+?[0-9]{9,15}$")]
    private static partial Regex PhoneRegex();

    public async Task<IReadOnlyList<OrderTemplateSummaryResponse>> GetListAsync(
        long customerId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        var exists = await db.Customers.AsNoTracking().AnyAsync(c => c.Id == customerId, cancellationToken);
        if (!exists)
        {
            throw new NotFoundException("Không tìm thấy khách hàng.");
        }

        var query = db.CustomerOrderTemplates
            .AsNoTracking()
            .Include(t => t.DefaultVehicleType)
            .Include(t => t.Stops)
            .Include(t => t.Lots)
            .Where(t => t.CustomerId == customerId);

        if (!includeInactive)
        {
            query = query.Where(t => t.IsActive);
        }

        var items = await query
            .OrderBy(t => t.TemplateName)
            .ThenBy(t => t.Id)
            .ToListAsync(cancellationToken);

        return items.Select(ToSummary).ToList();
    }

    public async Task<OrderTemplateDetailResponse> GetByIdAsync(
        long customerId,
        long templateId,
        bool includeInactive = true,
        CancellationToken cancellationToken = default)
    {
        var query = db.CustomerOrderTemplates
            .AsNoTracking()
            .Include(t => t.DefaultVehicleType)
            .Include(t => t.Stops)
            .Include(t => t.Lots)
            .Where(t => t.Id == templateId && t.CustomerId == customerId);

        if (!includeInactive)
        {
            query = query.Where(t => t.IsActive);
        }

        var template = await query.SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy mẫu vận chuyển.");

        return ToDetail(template);
    }

    public async Task<OrderTemplateDetailResponse> CreateAsync(
        long customerId,
        UpsertOrderTemplateRequest request,
        long actorAccountId,
        CancellationToken cancellationToken = default)
    {
        OrderTemplateValidator.ValidateStructure(request);
        await EnsureRegularActiveCustomerAsync(customerId, cancellationToken);

        if (request.DefaultVehicleTypeId.HasValue)
        {
            await EnsureActiveVehicleTypeAsync(request.DefaultVehicleTypeId.Value, cancellationToken);
        }

        var name = request.TemplateName.Trim();
        var duplicate = await db.CustomerOrderTemplates
            .AnyAsync(t => t.CustomerId == customerId && t.IsActive && t.TemplateName.ToLower() == name.ToLower(), cancellationToken);
        if (duplicate)
        {
            throw new ConflictException("Tên mẫu vận chuyển đã tồn tại cho khách hàng này.");
        }

        var resolvedStops = await ResolveStopsAsync(customerId, request.Stops, cancellationToken);

        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            : null;

        var now = clock.GetUtcNow();
        var template = new CustomerOrderTemplate
        {
            CustomerId = customerId,
            TemplateCode = "TMP-" + Guid.NewGuid().ToString("N"),
            TemplateName = name,
            DefaultVehicleTypeId = request.DefaultVehicleTypeId,
            UseFrameworkAgreementByDefault = request.UseFrameworkAgreementByDefault,
            Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
            IsActive = true,
            CreatedByAccountId = actorAccountId,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.CustomerOrderTemplates.Add(template);
        await SaveWithConstraintMappingAsync(cancellationToken);

        template.TemplateCode = $"TPL{template.Id:D6}";
        await InsertStopsAndLotsAsync(template.Id, resolvedStops, request.Lots, cancellationToken);

        AddAudit(actorAccountId, template.Id, "ORDER_TEMPLATE_CREATED", new { customerId, template.TemplateCode }, now);
        await SaveWithConstraintMappingAsync(cancellationToken);

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return await GetByIdAsync(customerId, template.Id, includeInactive: true, cancellationToken);
    }

    public async Task<OrderTemplateDetailResponse> UpdateAsync(
        long customerId,
        long templateId,
        UpsertOrderTemplateRequest request,
        long actorAccountId,
        CancellationToken cancellationToken = default)
    {
        if (request.RowVersion is null)
        {
            throw new BadRequestException("Thiếu phiên bản mẫu vận chuyển.");
        }

        OrderTemplateValidator.ValidateStructure(request);
        await EnsureRegularActiveCustomerAsync(customerId, cancellationToken);

        if (request.DefaultVehicleTypeId.HasValue)
        {
            await EnsureActiveVehicleTypeAsync(request.DefaultVehicleTypeId.Value, cancellationToken);
        }

        var name = request.TemplateName.Trim();
        var duplicate = await db.CustomerOrderTemplates
            .AnyAsync(t => t.CustomerId == customerId
                && t.Id != templateId
                && t.IsActive
                && t.TemplateName.ToLower() == name.ToLower(), cancellationToken);
        if (duplicate)
        {
            throw new ConflictException("Tên mẫu vận chuyển đã tồn tại cho khách hàng này.");
        }

        var resolvedStops = await ResolveStopsAsync(customerId, request.Stops, cancellationToken, templateId);

        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            : null;

        var now = clock.GetUtcNow();
        var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        string templateCode;

        if (db.Database.IsNpgsql())
        {
            // Force a version-checked parent write so stop-only or lot-only edits always lock and bump row_version.
            int affected;
            try
            {
                affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE public.customer_order_templates
                    SET template_name = {name},
                        default_vehicle_type_id = {request.DefaultVehicleTypeId},
                        use_framework_agreement_by_default = {request.UseFrameworkAgreementByDefault},
                        note = {note},
                        updated_at = CURRENT_TIMESTAMP
                    WHERE template_id = {templateId}
                      AND customer_id = {customerId}
                      AND row_version = {request.RowVersion.Value}
                    """, cancellationToken);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                throw new ConflictException("Tên mẫu vận chuyển đã tồn tại cho khách hàng này.", ex);
            }

            if (affected != 1)
            {
                var exists = await db.CustomerOrderTemplates
                    .AsNoTracking()
                    .AnyAsync(t => t.Id == templateId && t.CustomerId == customerId, cancellationToken);
                throw exists
                    ? new ConflictException("Mẫu vận chuyển đã thay đổi. Vui lòng tải lại trước khi cập nhật.")
                    : new NotFoundException("Không tìm thấy mẫu vận chuyển.");
            }

            templateCode = await db.CustomerOrderTemplates
                .AsNoTracking()
                .Where(t => t.Id == templateId && t.CustomerId == customerId)
                .Select(t => t.TemplateCode)
                .SingleAsync(cancellationToken);

            var existingLots = await db.CustomerOrderTemplateLots
                .Where(l => l.TemplateId == templateId)
                .ToListAsync(cancellationToken);
            if (existingLots.Count > 0)
            {
                db.CustomerOrderTemplateLots.RemoveRange(existingLots);
                await db.SaveChangesAsync(cancellationToken);
            }

            var existingStops = await db.CustomerOrderTemplateStops
                .Where(s => s.TemplateId == templateId)
                .ToListAsync(cancellationToken);
            if (existingStops.Count > 0)
            {
                db.CustomerOrderTemplateStops.RemoveRange(existingStops);
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        else
        {
            var template = await db.CustomerOrderTemplates
                .Include(t => t.Stops)
                .Include(t => t.Lots)
                .SingleOrDefaultAsync(t => t.Id == templateId && t.CustomerId == customerId, cancellationToken)
                ?? throw new NotFoundException("Không tìm thấy mẫu vận chuyển.");

            if (template.RowVersion != request.RowVersion.Value)
            {
                throw new ConflictException("Mẫu vận chuyển đã thay đổi. Vui lòng tải lại trước khi cập nhật.");
            }

            // Delete lots first, then stops, before inserting replacements so composite FKs and UNIQUE(template_id, sequence_number) never collide.
            if (template.Lots.Count > 0)
            {
                db.CustomerOrderTemplateLots.RemoveRange(template.Lots);
                await db.SaveChangesAsync(cancellationToken);
            }

            if (template.Stops.Count > 0)
            {
                db.CustomerOrderTemplateStops.RemoveRange(template.Stops);
                await db.SaveChangesAsync(cancellationToken);
            }

            template.TemplateName = name;
            template.DefaultVehicleTypeId = request.DefaultVehicleTypeId;
            template.UseFrameworkAgreementByDefault = request.UseFrameworkAgreementByDefault;
            template.Note = note;
            template.RowVersion++;
            template.UpdatedAt = now;
            templateCode = template.TemplateCode;
        }

        await InsertStopsAndLotsAsync(templateId, resolvedStops, request.Lots, cancellationToken);

        AddAudit(actorAccountId, templateId, "ORDER_TEMPLATE_UPDATED", new { customerId, TemplateCode = templateCode }, now);
        await SaveWithConstraintMappingAsync(cancellationToken);

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return await GetByIdAsync(customerId, templateId, includeInactive: true, cancellationToken);
    }

    public async Task DeactivateAsync(
        long customerId,
        long templateId,
        long rowVersion,
        long actorAccountId,
        CancellationToken cancellationToken = default)
    {
        var template = await db.CustomerOrderTemplates
            .SingleOrDefaultAsync(t => t.Id == templateId && t.CustomerId == customerId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy mẫu vận chuyển.");

        if (template.RowVersion != rowVersion)
        {
            throw new ConflictException("Mẫu vận chuyển đã thay đổi. Vui lòng tải lại trước khi ngừng sử dụng.");
        }

        if (!template.IsActive)
        {
            return;
        }

        var now = clock.GetUtcNow();
        template.IsActive = false;
        template.UpdatedAt = now;

        AddAudit(actorAccountId, template.Id, "ORDER_TEMPLATE_DEACTIVATED", new { customerId, template.TemplateCode }, now);
        await SaveWithConstraintMappingAsync(cancellationToken);
    }

    private sealed record ResolvedStop(
        Guid ClientKey,
        long? SavedAddressId,
        int SequenceNumber,
        StopType StopType,
        string Address,
        decimal Latitude,
        decimal Longitude,
        DateTimeOffset LocationConfirmedAt,
        string ContactName,
        string ContactPhone,
        string HandlingProvider,
        string? Note);

    private async Task<List<ResolvedStop>> ResolveStopsAsync(
        long customerId,
        IReadOnlyList<OrderTemplateStopInput> stops,
        CancellationToken cancellationToken,
        long? existingTemplateId = null)
    {
        var savedAddressIds = stops
            .Where(s => s.SavedAddressId.HasValue)
            .Select(s => s.SavedAddressId!.Value)
            .Distinct()
            .ToArray();

        var existingStopsMap = existingTemplateId.HasValue
            ? await db.CustomerOrderTemplateStops
                .AsNoTracking()
                .Where(s => s.TemplateId == existingTemplateId.Value && s.Template.CustomerId == customerId)
                .ToDictionaryAsync(s => s.Id, cancellationToken)
            : new Dictionary<long, CustomerOrderTemplateStop>();

        var savedMap = savedAddressIds.Length == 0
            ? new Dictionary<long, CustomerSavedAddress>()
            : await db.CustomerSavedAddresses
                .AsNoTracking()
                .Where(a => a.CustomerId == customerId && a.IsActive && savedAddressIds.Contains(a.Id))
                .ToDictionaryAsync(a => a.Id, cancellationToken);

        var resolved = new List<ResolvedStop>(stops.Count);
        foreach (var stop in stops.OrderBy(s => s.SequenceNumber))
        {
            var stopType = OrderTemplateValidator.ParseStopType(stop.StopType);

            if (stop.SavedAddressId.HasValue)
            {
                if (!savedMap.TryGetValue(stop.SavedAddressId.Value, out var saved))
                {
                    throw new BadRequestException("Địa chỉ đã lưu không tồn tại, đã ngừng sử dụng hoặc không thuộc khách hàng này.");
                }

                var contactName = string.IsNullOrWhiteSpace(stop.ContactName) ? saved.ContactName : stop.ContactName.Trim();
                var contactPhone = string.IsNullOrWhiteSpace(stop.ContactPhone) ? saved.ContactPhone : VietnamContactPhone.Normalize(stop.ContactPhone.Trim());
                if (contactName.Length < 2)
                {
                    throw new BadRequestException("Tên người liên hệ phải có ít nhất 2 ký tự.");
                }

                if (!PhoneRegex().IsMatch(contactPhone))
                {
                    throw new BadRequestException("Số điện thoại người liên hệ không hợp lệ.");
                }

                var handling = string.IsNullOrWhiteSpace(stop.HandlingProvider)
                    ? saved.DefaultHandlingProvider
                    : OrderTemplateValidator.ParseHandlingProvider(stop.HandlingProvider);

                resolved.Add(new ResolvedStop(
                    stop.ClientKey,
                    saved.Id,
                    stop.SequenceNumber,
                    stopType,
                    saved.Address,
                    saved.Latitude,
                    saved.Longitude,
                    saved.LocationConfirmedAt,
                    contactName,
                    contactPhone,
                    handling,
                    string.IsNullOrWhiteSpace(stop.Note) ? saved.Note : stop.Note.Trim()));
            }
            else
            {
                if (stop.Latitude is null || stop.Longitude is null)
                {
                    throw new BadRequestException("Điểm không dùng sổ địa chỉ phải có vĩ độ và kinh độ.");
                }

                var contactName = stop.ContactName.Trim();
                var contactPhone = VietnamContactPhone.Normalize(stop.ContactPhone.Trim());
                if (contactName.Length < 2 || !PhoneRegex().IsMatch(contactPhone))
                {
                    throw new BadRequestException("Tên hoặc số điện thoại người liên hệ không hợp lệ.");
                }

                var handling = OrderTemplateValidator.ParseHandlingProvider(stop.HandlingProvider);

                DateTimeOffset confirmedAt;
                if (string.IsNullOrWhiteSpace(stop.LocationConfirmationToken)
                    && stop.Id.HasValue
                    && existingStopsMap.TryGetValue(stop.Id.Value, out var existingStop)
                    && existingStop.SavedAddressId is null
                    && string.Equals(existingStop.Address.Trim(), stop.Address.Trim(), StringComparison.Ordinal)
                    && existingStop.Latitude == stop.Latitude.Value
                    && existingStop.Longitude == stop.Longitude.Value)
                {
                    confirmedAt = existingStop.LocationConfirmedAt;
                }
                else
                {
                    confirmedAt = locationConfirmation.Validate(new RequestStopInput
                    {
                        ClientKey = stop.ClientKey,
                        StopType = OrderTemplateValidator.ToApiStopType(stopType),
                        SequenceNumber = stop.SequenceNumber,
                        ContactName = contactName,
                        ContactPhone = contactPhone,
                        Address = stop.Address,
                        Latitude = stop.Latitude,
                        Longitude = stop.Longitude,
                        LocationConfirmationToken = stop.LocationConfirmationToken
                    });
                }

                resolved.Add(new ResolvedStop(
                    stop.ClientKey,
                    null,
                    stop.SequenceNumber,
                    stopType,
                    stop.Address.Trim(),
                    stop.Latitude.Value,
                    stop.Longitude.Value,
                    confirmedAt,
                    contactName,
                    contactPhone,
                    handling,
                    string.IsNullOrWhiteSpace(stop.Note) ? null : stop.Note.Trim()));
            }
        }

        return resolved;
    }

    private async Task InsertStopsAndLotsAsync(
        long templateId,
        IReadOnlyList<ResolvedStop> stops,
        IReadOnlyList<OrderTemplateLotInput> lots,
        CancellationToken cancellationToken)
    {
        var stopEntities = new Dictionary<Guid, CustomerOrderTemplateStop>(stops.Count);
        foreach (var s in stops)
        {
            var entity = new CustomerOrderTemplateStop
            {
                TemplateId = templateId,
                SavedAddressId = s.SavedAddressId,
                SequenceNumber = s.SequenceNumber,
                StopType = s.StopType,
                Address = s.Address,
                Latitude = s.Latitude,
                Longitude = s.Longitude,
                LocationConfirmedAt = s.LocationConfirmedAt,
                ContactName = s.ContactName,
                ContactPhone = s.ContactPhone,
                HandlingProvider = s.HandlingProvider,
                Note = s.Note
            };
            db.CustomerOrderTemplateStops.Add(entity);
            stopEntities[s.ClientKey] = entity;
        }

        await db.SaveChangesAsync(cancellationToken);

        foreach (var lot in lots)
        {
            var pickup = stopEntities[lot.PickupStopKey];
            var delivery = stopEntities[lot.DeliveryStopKey];
            db.CustomerOrderTemplateLots.Add(new CustomerOrderTemplateLot
            {
                TemplateId = templateId,
                PickupTemplateStopId = pickup.Id,
                PickupStopType = StopType.Pickup,
                DeliveryTemplateStopId = delivery.Id,
                DeliveryStopType = StopType.Delivery,
                CargoName = lot.CargoName.Trim(),
                Unit = lot.Unit.Trim(),
                Quantity = lot.Quantity!.Value,
                WeightKg = lot.WeightKg!.Value,
                Note = string.IsNullOrWhiteSpace(lot.Note) ? null : lot.Note.Trim()
            });
        }
    }

    private async Task EnsureRegularActiveCustomerAsync(long customerId, CancellationToken cancellationToken)
    {
        var customer = await db.Customers
            .AsNoTracking()
            .Where(c => c.Id == customerId)
            .Select(c => new { c.IsActive, c.IsRegular })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy khách hàng.");

        if (!customer.IsActive)
        {
            throw new ConflictException("Khách hàng đã ngừng sử dụng.");
        }

        if (!customer.IsRegular)
        {
            throw new ConflictException("Chỉ khách quen mới được quản lý mẫu vận chuyển.");
        }
    }

    private async Task EnsureActiveVehicleTypeAsync(long vehicleTypeId, CancellationToken cancellationToken)
    {
        var exists = await db.VehicleTypes
            .AsNoTracking()
            .AnyAsync(v => v.Id == vehicleTypeId && v.IsActive, cancellationToken);
        if (!exists)
        {
            throw new BadRequestException("Loại xe mặc định không tồn tại hoặc đã ngừng sử dụng.");
        }
    }

    private async Task SaveWithConstraintMappingAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ConflictException("Mẫu vận chuyển đã thay đổi. Vui lòng tải lại trước khi thao tác.");
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: "ux_order_templates_customer_name"
        })
        {
            throw new ConflictException("Tên mẫu vận chuyển đã tồn tại cho khách hàng này.");
        }
    }

    private void AddAudit(long actorAccountId, long templateId, string action, object metadata, DateTimeOffset now)
    {
        db.AuditLogs.Add(new AuditLog
        {
            ActorAccountId = actorAccountId,
            ActorType = AuditActorType.Admin,
            EntityType = "CUSTOMER_ORDER_TEMPLATE",
            EntityId = templateId,
            Action = action,
            Description = action,
            Metadata = System.Text.Json.JsonSerializer.SerializeToDocument(metadata),
            CreatedAt = now
        });
    }

    private static OrderTemplateSummaryResponse ToSummary(CustomerOrderTemplate template)
        => new(
            template.Id,
            template.CustomerId,
            template.TemplateCode,
            template.TemplateName,
            template.DefaultVehicleTypeId,
            template.DefaultVehicleType?.Name,
            template.UseFrameworkAgreementByDefault,
            template.Stops.Count,
            template.Lots.Count,
            template.Lots.Sum(l => l.WeightKg),
            template.IsActive,
            template.RowVersion,
            template.CreatedAt,
            template.UpdatedAt);

    private static OrderTemplateDetailResponse ToDetail(CustomerOrderTemplate template)
        => new(
            ToSummary(template),
            template.Note,
            template.Stops
                .OrderBy(s => s.SequenceNumber)
                .Select(s => new OrderTemplateStopResponse(
                    s.Id,
                    s.SavedAddressId,
                    s.SequenceNumber,
                    OrderTemplateValidator.ToApiStopType(s.StopType),
                    s.Address,
                    s.Latitude,
                    s.Longitude,
                    s.LocationConfirmedAt,
                    s.ContactName,
                    s.ContactPhone,
                    s.HandlingProvider,
                    s.Note))
                .ToList(),
            template.Lots
                .OrderBy(l => l.Id)
                .Select(l => new OrderTemplateLotResponse(
                    l.Id,
                    l.PickupTemplateStopId,
                    l.DeliveryTemplateStopId,
                    l.CargoName,
                    l.Unit,
                    l.Quantity,
                    l.WeightKg,
                    l.Note))
                .ToList());
}
