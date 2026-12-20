using System.Data;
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

public sealed class CustomerSavedAddressService(
    LogisticsDbContext db,
    IRequestLocationConfirmationService locationConfirmation,
    TimeProvider clock) : ICustomerSavedAddressService
{
    public async Task<IReadOnlyList<SavedAddressResponse>> GetListAsync(
        long customerId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        var exists = await db.Customers.AsNoTracking().AnyAsync(c => c.Id == customerId, cancellationToken);
        if (!exists)
        {
            throw new NotFoundException("Không tìm thấy khách hàng.");
        }

        var query = db.CustomerSavedAddresses
            .AsNoTracking()
            .Where(a => a.CustomerId == customerId);

        if (!includeInactive)
        {
            query = query.Where(a => a.IsActive);
        }

        var addresses = await query
            .OrderBy(a => a.Label)
            .ThenBy(a => a.Id)
            .ToListAsync(cancellationToken);

        return addresses.Select(ToResponse).ToList();
    }

    public async Task<SavedAddressResponse> CreateAsync(
        long customerId,
        UpsertSavedAddressRequest request,
        long actorAccountId,
        CancellationToken cancellationToken = default)
    {
        await EnsureRegularActiveCustomerAsync(customerId, cancellationToken);
        var confirmedAt = ValidateLocationToken(request);
        var handlingProvider = OrderTemplateValidator.ParseHandlingProvider(request.DefaultHandlingProvider);
        var defaultStopType = ParseOptionalStopType(request.DefaultStopType);

        var label = request.Label.Trim();
        var duplicate = await db.CustomerSavedAddresses
            .AnyAsync(a => a.CustomerId == customerId && a.IsActive && a.Label.ToLower() == label.ToLower(), cancellationToken);
        if (duplicate)
        {
            throw new ConflictException("Nhãn địa chỉ đã tồn tại trong sổ địa chỉ của khách hàng.");
        }

        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            : null;

        var now = clock.GetUtcNow();
        var entity = new CustomerSavedAddress
        {
            CustomerId = customerId,
            Label = label,
            DefaultStopType = defaultStopType,
            Address = request.Address.Trim(),
            Latitude = request.Latitude!.Value,
            Longitude = request.Longitude!.Value,
            LocationConfirmedAt = confirmedAt,
            ContactName = request.DefaultContactName.Trim(),
            ContactPhone = request.DefaultContactPhone.Trim(),
            DefaultHandlingProvider = handlingProvider,
            Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
            IsActive = true,
            CreatedByAccountId = actorAccountId,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.CustomerSavedAddresses.Add(entity);
        await SaveWithConstraintMappingAsync(cancellationToken);

        AddAudit(actorAccountId, entity.Id, "SAVED_ADDRESS_CREATED", new { customerId, entity.Label }, now);
        await db.SaveChangesAsync(cancellationToken);

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return ToResponse(entity);
    }

    public async Task<SavedAddressResponse> UpdateAsync(
        long customerId,
        long addressId,
        UpsertSavedAddressRequest request,
        long actorAccountId,
        CancellationToken cancellationToken = default)
    {
        if (request.RowVersion is null)
        {
            throw new BadRequestException("Thiếu phiên bản địa chỉ đã lưu.");
        }

        await EnsureRegularActiveCustomerAsync(customerId, cancellationToken);
        var entity = await db.CustomerSavedAddresses
            .SingleOrDefaultAsync(a => a.Id == addressId && a.CustomerId == customerId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy địa chỉ đã lưu.");

        if (entity.RowVersion != request.RowVersion.Value)
        {
            throw new ConflictException("Địa chỉ đã lưu đã thay đổi. Vui lòng tải lại trước khi cập nhật.");
        }

        var confirmedAt = ValidateLocationToken(request);
        var handlingProvider = OrderTemplateValidator.ParseHandlingProvider(request.DefaultHandlingProvider);
        var defaultStopType = ParseOptionalStopType(request.DefaultStopType);

        var label = request.Label.Trim();
        var duplicate = await db.CustomerSavedAddresses
            .AnyAsync(a => a.CustomerId == customerId
                && a.Id != addressId
                && a.IsActive
                && a.Label.ToLower() == label.ToLower(), cancellationToken);
        if (duplicate)
        {
            throw new ConflictException("Nhãn địa chỉ đã tồn tại trong sổ địa chỉ của khách hàng.");
        }

        var now = clock.GetUtcNow();
        entity.Label = label;
        entity.DefaultStopType = defaultStopType;
        entity.Address = request.Address.Trim();
        entity.Latitude = request.Latitude!.Value;
        entity.Longitude = request.Longitude!.Value;
        entity.LocationConfirmedAt = confirmedAt;
        entity.ContactName = request.DefaultContactName.Trim();
        entity.ContactPhone = request.DefaultContactPhone.Trim();
        entity.DefaultHandlingProvider = handlingProvider;
        entity.Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        entity.UpdatedAt = now;

        AddAudit(actorAccountId, entity.Id, "SAVED_ADDRESS_UPDATED", new { customerId, entity.Label }, now);
        await SaveWithConstraintMappingAsync(cancellationToken);

        return ToResponse(entity);
    }

    public async Task DeactivateAsync(
        long customerId,
        long addressId,
        long rowVersion,
        long actorAccountId,
        CancellationToken cancellationToken = default)
    {
        var entity = await db.CustomerSavedAddresses
            .SingleOrDefaultAsync(a => a.Id == addressId && a.CustomerId == customerId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy địa chỉ đã lưu.");

        if (entity.RowVersion != rowVersion)
        {
            throw new ConflictException("Địa chỉ đã lưu đã thay đổi. Vui lòng tải lại trước khi ngừng sử dụng.");
        }

        if (!entity.IsActive)
        {
            return;
        }

        var now = clock.GetUtcNow();
        entity.IsActive = false;
        entity.UpdatedAt = now;

        AddAudit(actorAccountId, entity.Id, "SAVED_ADDRESS_DEACTIVATED", new { customerId, entity.Label }, now);
        await SaveWithConstraintMappingAsync(cancellationToken);
    }

    public async Task<RequestLocationConfirmationResponse> IssueLocationConfirmationAsync(
        long customerId,
        long addressId,
        Guid clientKey,
        CancellationToken cancellationToken = default)
    {
        if (clientKey == Guid.Empty)
        {
            throw new BadRequestException("ClientKey không được để trống.");
        }

        var entity = await db.CustomerSavedAddresses
            .AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == addressId && a.CustomerId == customerId && a.IsActive, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy địa chỉ đã lưu đang hoạt động của khách hàng.");

        return locationConfirmation.Confirm(new ConfirmRequestLocationRequest
        {
            ClientKey = clientKey,
            Address = entity.Address,
            Latitude = entity.Latitude,
            Longitude = entity.Longitude
        });
    }

    private DateTimeOffset ValidateLocationToken(UpsertSavedAddressRequest request)
    {
        if (request.Latitude is null || request.Longitude is null)
        {
            throw new BadRequestException("Vui lòng chọn tọa độ địa chỉ trên bản đồ.");
        }

        return locationConfirmation.Validate(new RequestStopInput
        {
            ClientKey = request.ClientKey,
            StopType = "PICKUP",
            SequenceNumber = 1,
            ContactName = request.DefaultContactName,
            ContactPhone = request.DefaultContactPhone,
            Address = request.Address,
            Latitude = request.Latitude,
            Longitude = request.Longitude,
            LocationConfirmationToken = request.LocationConfirmationToken
        });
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
            throw new ConflictException("Chỉ khách quen mới được quản lý sổ địa chỉ.");
        }
    }

    private static StopType? ParseOptionalStopType(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return OrderTemplateValidator.ParseStopType(value);
    }

    private async Task SaveWithConstraintMappingAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ConflictException("Địa chỉ đã lưu đã thay đổi. Vui lòng tải lại trước khi thao tác.");
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: "ux_saved_addresses_customer_label"
        })
        {
            throw new ConflictException("Nhãn địa chỉ đã tồn tại trong sổ địa chỉ của khách hàng.");
        }
    }

    private void AddAudit(long actorAccountId, long addressId, string action, object metadata, DateTimeOffset now)
    {
        db.AuditLogs.Add(new AuditLog
        {
            ActorAccountId = actorAccountId,
            ActorType = AuditActorType.Admin,
            EntityType = "CUSTOMER_SAVED_ADDRESS",
            EntityId = addressId,
            Action = action,
            Description = action,
            Metadata = System.Text.Json.JsonSerializer.SerializeToDocument(metadata),
            CreatedAt = now
        });
    }

    private static SavedAddressResponse ToResponse(CustomerSavedAddress address)
        => new(
            address.Id,
            address.CustomerId,
            address.Label,
            address.Address,
            address.Latitude,
            address.Longitude,
            address.LocationConfirmedAt,
            address.ContactName,
            address.ContactPhone,
            address.DefaultHandlingProvider,
            address.Note,
            address.IsActive,
            address.RowVersion,
            address.CreatedAt,
            address.UpdatedAt,
            address.DefaultStopType.HasValue ? OrderTemplateValidator.ToApiStopType(address.DefaultStopType.Value) : null);
}
