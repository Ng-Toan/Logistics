using System.Text.Encodings.Web;
using Logistics.Application.Abstractions.Email;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Staff;
using Logistics.Infrastructure.Staff;
using Logistics.Application.Customers;
using Logistics.Contracts.Customers;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.Infrastructure.Customers;

public sealed class CustomerService : ICustomerService
{
    private readonly LogisticsDbContext _dbContext;
    private readonly CustomerVerificationTokenGenerator _tokenGenerator;
    private readonly CustomerEmailVerificationOptions _verificationOptions;
    private readonly TimeProvider _timeProvider;
    private readonly IEmailSender _emailSender;
    private readonly IStaffWorkflowActor? _actor;
    private readonly Logistics.Application.Settings.ISystemSettingsReader? _settings;

    public CustomerService(
        LogisticsDbContext dbContext,
        CustomerVerificationTokenGenerator tokenGenerator,
        IOptions<CustomerEmailVerificationOptions> verificationOptions,
        TimeProvider timeProvider,
        IEmailSender emailSender,
        IStaffWorkflowActor? actor = null, Logistics.Application.Settings.ISystemSettingsReader? settings = null)
    {
        _dbContext = dbContext;
        _tokenGenerator = tokenGenerator;
        _verificationOptions = verificationOptions.Value;
        _timeProvider = timeProvider;
        _emailSender = emailSender;
        _actor = actor;
        _settings = settings;
    }

    public async Task<IReadOnlyList<CustomerResponse>> GetListAsync(
        CancellationToken cancellationToken = default)
    {
        var customers = await _dbContext.Customers
            .AsNoTracking()
            .OrderByDescending(customer => customer.CreatedAt)
            .ThenByDescending(customer => customer.Id)
            .ToListAsync(cancellationToken);

        return customers.Select(ToResponse).ToList();
    }

    public async Task<CustomerResponse> GetByIdAsync(
        long id,
        CancellationToken cancellationToken = default)
    {
        var customer = await _dbContext.Customers
            .AsNoTracking()
            .SingleOrDefaultAsync(
                customer => customer.Id == id,
                cancellationToken);

        if (customer is null)
        {
            throw new NotFoundException("Không tìm thấy khách hàng.");
        }

        return ToResponse(customer);
    }

    public async Task<CustomerResponse> CreateAsync(
        CreateCustomerRequest request,
        CancellationToken cancellationToken = default)
    {
        if (CustomerValidation.EmailError(request.Email) is {} emailError)
            throw new ValidationException(new Dictionary<string,string[]> { ["Email"] = [emailError] });
        if (CustomerValidation.PhoneError(request.Phone) is {} phoneError)
            throw new ValidationException(new Dictionary<string,string[]> { ["Phone"] = [phoneError] });
        var email = request.Email.Trim().ToLowerInvariant();

        var emailExists = await _dbContext.Customers.AnyAsync(
            customer => customer.Email.ToLower() == email,
            cancellationToken);

        if (emailExists)
        {
            throw new ConflictException("Email đã được sử dụng.");
        }

        var type = request.CustomerType switch
        {
            "INDIVIDUAL" => CustomerType.Individual,
            "BUSINESS" => CustomerType.Business,
            _ => throw new BadRequestException(
                "Loại khách hàng không hợp lệ.")
        };

        var taxCode = string.IsNullOrWhiteSpace(request.TaxCode)
            ? null
            : request.TaxCode.Trim();

        if (taxCode is not null)
        {
            var taxCodeExists = await _dbContext.Customers.AnyAsync(
                customer => customer.TaxCode == taxCode,
                cancellationToken);

            if (taxCodeExists)
            {
                throw new ConflictException("Mã số thuế đã được sử dụng.");
            }
        }

        var codeNumber = await _dbContext.Database
            .SqlQueryRaw<long>(
                """SELECT nextval('public.customer_code_seq') AS "Value" """)
            .SingleAsync(cancellationToken);

        var customer = new Customer
        {
            CreatedByAccountId = _actor?.AccountId,
            CustomerCode = $"CUS{codeNumber:D6}",
            CustomerName = request.CustomerName.Trim(),
            Type = type,
            TaxCode = taxCode,
            Phone = CustomerValidation.NormalizePhone(request.Phone),
            Email = email,
            EmailVerifiedAt = null,
            IsActive = true
        };

        await using var transaction = _actor?.AccountId is not null && _dbContext.Database.CurrentTransaction is null
            ? await _dbContext.Database.BeginTransactionAsync(cancellationToken) : null;
        _dbContext.Customers.Add(customer);

        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception)
            when (exception.InnerException is PostgresException
            {
                SqlState: PostgresErrorCodes.UniqueViolation
            } postgresException)
        {
            _dbContext.Entry(customer).State = EntityState.Detached;

            var message = postgresException.ConstraintName switch
            {
                "ux_customers_email" => "Email đã được sử dụng.",
                "ux_customers_tax" => "Mã số thuế đã được sử dụng.",
                "ux_customers_code" => "Mã khách hàng bị trùng.",
                _ => "Thông tin khách hàng bị trùng."
            };

            throw new ConflictException(message);
        }

        await _dbContext.Entry(customer).ReloadAsync(cancellationToken);
        StaffScope.Audit(_dbContext, _actor, _timeProvider.GetUtcNow(), "CUSTOMER", customer.Id, "CUSTOMER_CREATED",
            new { afterVersion = customer.RowVersion, customer.IsActive });
        await _dbContext.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);

        return ToResponse(customer);
    }

    public async Task<CustomerResponse> UpdateAsync(
    long id,
    UpdateCustomerRequest request,
    CancellationToken cancellationToken = default)
    {
        if (CustomerValidation.EmailError(request.Email) is {} emailError)
            throw new ValidationException(new Dictionary<string,string[]> { ["Email"] = [emailError] });
        if (request.RowVersion is null)
        {
            throw new BadRequestException(
                "Thiếu phiên bản hồ sơ khách hàng.");
        }

        await using var transaction =
            await _dbContext.Database.BeginTransactionAsync(
                System.Data.IsolationLevel.ReadCommitted,
                cancellationToken);

        // Cùng khóa Customer với luồng gửi lại và xác minh.
        var customers = await _dbContext.Customers
            .FromSqlInterpolated($"""
            SELECT *
            FROM public.customers
            WHERE customer_id = {id}
            FOR UPDATE
            """)
            .ToListAsync(cancellationToken);

        var customer = customers.SingleOrDefault();

        if (customer is null)
        {
            throw new NotFoundException("Không tìm thấy khách hàng.");
        }

        if (customer.RowVersion != request.RowVersion.Value)
        {
            throw new ConflictException(
                "Hồ sơ đã thay đổi. Hãy tải lại trước khi cập nhật.");
        }

        var phoneChanged = CustomerValidation.PhoneChanged(customer.Phone, request.Phone);
        if (phoneChanged && CustomerValidation.PhoneError(request.Phone) is {} phoneError)
            throw new ValidationException(new Dictionary<string,string[]> { ["Phone"] = [phoneError] });

        var email = request.Email.Trim().ToLowerInvariant();

        var emailExists = await _dbContext.Customers.AnyAsync(
            other => other.Id != id && other.Email.ToLower() == email,
            cancellationToken);

        if (emailExists)
        {
            throw new ConflictException("Email đã được sử dụng.");
        }

        var type = request.CustomerType switch
        {
            "INDIVIDUAL" => CustomerType.Individual,
            "BUSINESS" => CustomerType.Business,
            _ => throw new BadRequestException(
                "Loại khách hàng không hợp lệ.")
        };

        var taxCode = string.IsNullOrWhiteSpace(request.TaxCode)
            ? null
            : request.TaxCode.Trim();

        if (taxCode is not null)
        {
            var taxCodeExists = await _dbContext.Customers.AnyAsync(
                other => other.Id != id && other.TaxCode == taxCode,
                cancellationToken);

            if (taxCodeExists)
            {
                throw new ConflictException("Mã số thuế đã được sử dụng.");
            }
        }

        var emailChanged = !string.Equals(
            customer.Email,
            email,
            StringComparison.OrdinalIgnoreCase);

        customer.CustomerName = request.CustomerName.Trim();
        customer.Type = type;
        customer.TaxCode = taxCode;
        if (phoneChanged) customer.Phone = CustomerValidation.NormalizePhone(request.Phone);
        customer.Email = email;

        if (request.IsActive.HasValue)
        {
            customer.IsActive = request.IsActive.Value;
        }

        var previousIsRegular = customer.IsRegular;
        if (request.IsRegular.HasValue)
        {
            if (!request.IsRegular.Value && customer.IsRegular)
            {
                var hasActiveAgreement = await _dbContext.CustomerFrameworkAgreements
                    .AnyAsync(a => a.CustomerId == id && a.Status == FrameworkAgreementStatus.Active, cancellationToken);
                if (hasActiveAgreement)
                {
                    throw new ConflictException(
                        "Không thể tắt cờ khách quen khi khách hàng còn hợp đồng nguyên tắc đang hoạt động.");
                }
            }

            customer.IsRegular = request.IsRegular.Value;
        }

        if (emailChanged)
        {
            customer.EmailVerifiedAt = null;

            var now = _timeProvider.GetUtcNow();

            await _dbContext.CustomerEmailVerificationTokens
                .Where(token =>
                    token.CustomerId == id
                    && token.UsedAt == null
                    && token.InvalidatedAt == null)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(
                        token => token.InvalidatedAt,
                        (DateTimeOffset?)now),
                    cancellationToken);
        }

        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            await _dbContext.Entry(customer).ReloadAsync(cancellationToken);
            if (previousIsRegular != customer.IsRegular)
            {
                StaffScope.Audit(
                    _dbContext,
                    _actor,
                    _timeProvider.GetUtcNow(),
                    "CUSTOMER",
                    customer.Id,
                    "CUSTOMER_REGULAR_CHANGED",
                    new { before = previousIsRegular, after = customer.IsRegular });
                await _dbContext.SaveChangesAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ConflictException(
                "Hồ sơ đã thay đổi. Hãy tải lại trước khi cập nhật.");
        }
        catch (DbUpdateException exception)
            when (exception.InnerException is PostgresException { SqlState: "P1401" })
        {
            throw new ConflictException(
                "Không thể tắt cờ khách quen khi khách hàng còn hợp đồng nguyên tắc đang hoạt động.");
        }
        catch (DbUpdateException exception)
            when (exception.InnerException is PostgresException
            {
                SqlState: PostgresErrorCodes.UniqueViolation
            } postgresException)
        {
            var message = postgresException.ConstraintName switch
            {
                "ux_customers_email" => "Email đã được sử dụng.",
                "ux_customers_tax" => "Mã số thuế đã được sử dụng.",
                _ => "Thông tin khách hàng bị trùng."
            };

            throw new ConflictException(message);
        }

        return ToResponse(customer);
    }

    public async Task DeactivateAsync(
        long id,
        long rowVersion,
        CancellationToken cancellationToken = default)
    {
        var customer = await _dbContext.Customers.SingleOrDefaultAsync(
            customer => customer.Id == id,
            cancellationToken);

        if (customer is null)
        {
            throw new NotFoundException("Không tìm thấy khách hàng.");
        }

        if (customer.RowVersion != rowVersion)
        {
            throw new ConflictException(
                "Hồ sơ đã thay đổi. Hãy tải lại trước khi ngừng sử dụng.");
        }

        if (!customer.IsActive)
        {
            return;
        }

        customer.IsActive = false;

        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ConflictException(
                "Hồ sơ đã thay đổi. Hãy tải lại trước khi ngừng sử dụng.");
        }
    }

    public async Task SendVerificationEmailAsync(
        long id,
        CancellationToken cancellationToken = default)
    {
        var (customer, token) = await CreateVerificationTokenAsync(
            id, cancellationToken);

        var encodedToken = Uri.EscapeDataString(token);
        var baseUrl = _verificationOptions.VerificationUrl;

        var acceptUrl = HtmlEncoder.Default.Encode(
            $"{baseUrl}?token={encodedToken}&decision=ACCEPT");

        var rejectUrl = HtmlEncoder.Default.Encode(
            $"{baseUrl}?token={encodedToken}&decision=REJECT");

        var customerName = HtmlEncoder.Default.Encode(
            customer.CustomerName);

        var lifetimeHours = _verificationOptions.TokenLifetimeHours;

        var htmlBody = $"""
            <h2>Xác nhận địa chỉ email — Logistics</h2>
            <p>Xin chào {customerName},</p>
            <p>
                Bạn có đồng ý xác nhận địa chỉ email này
                cho hồ sơ khách hàng Logistics không?
            </p>
            <p>
                <a href="{acceptUrl}"
                   style="display:inline-block;padding:12px 20px;
                          background:#167847;color:#ffffff;
                          text-decoration:none;border-radius:6px;">
                    Đồng ý
                </a>
                &nbsp;
                <a href="{rejectUrl}"
                   style="display:inline-block;padding:12px 20px;
                          background:#b42318;color:#ffffff;
                          text-decoration:none;border-radius:6px;">
                    Từ chối
                </a>
            </p>
            <p>Liên kết có hiệu lực trong {lifetimeHours} giờ.</p>
            <p>
                Nếu từ chối, email vẫn chưa được xác minh.
                Bạn có thể liên hệ Admin để được gửi liên kết mới.
            </p>
            """;

        await _emailSender.SendAsync(
            customer.Email,
            "Logistics - Xác nhận địa chỉ email",
            htmlBody,
            cancellationToken);
    }

    public async Task<CustomerEmailVerificationResult>
        ProcessEmailVerificationAsync(
            CustomerEmailVerificationDecisionRequest request,
            CancellationToken cancellationToken = default)
    {
        if (request.Decision is not ("ACCEPT" or "REJECT"))
        {
            throw new BadRequestException("Lựa chọn không hợp lệ.");
        }

        if (string.IsNullOrWhiteSpace(request.Token))
        {
            return CustomerEmailVerificationResult.InvalidToken;
        }

        var tokenHash = _tokenGenerator.ComputeHash(request.Token);

        await using var transaction =
            await _dbContext.Database.BeginTransactionAsync(
                System.Data.IsolationLevel.ReadCommitted,
                cancellationToken);

        // Xác định Customer cần khóa, chưa thay đổi dữ liệu.
        var tokenOwner = await _dbContext.CustomerEmailVerificationTokens
            .AsNoTracking()
            .Where(token => token.TokenHash == tokenHash)
            .Select(token => new { token.CustomerId })
            .SingleOrDefaultAsync(cancellationToken);

        if (tokenOwner is null)
        {
            return CustomerEmailVerificationResult.InvalidToken;
        }

        // Cùng khóa Customer như luồng gửi lại email.
        var customers = await _dbContext.Customers
            .FromSqlInterpolated($"""
                SELECT *
                FROM public.customers
                WHERE customer_id = {tokenOwner.CustomerId}
                FOR UPDATE
                """)
            .ToListAsync(cancellationToken);

        var customer = customers.SingleOrDefault();

        if (customer is null)
        {
            return CustomerEmailVerificationResult.InvalidToken;
        }

        // Đọc lại trạng thái token sau khi lấy khóa.
        var token = await _dbContext.CustomerEmailVerificationTokens
            .SingleOrDefaultAsync(
                item => item.TokenHash == tokenHash,
                cancellationToken);

        if (token is null || token.InvalidatedAt.HasValue)
        {
            return CustomerEmailVerificationResult.InvalidToken;
        }

        if (token.UsedAt.HasValue)
        {
            return CustomerEmailVerificationResult.AlreadyUsed;
        }

        if (!string.Equals(
            token.Email,
            customer.Email,
            StringComparison.OrdinalIgnoreCase))
        {
            return CustomerEmailVerificationResult.InvalidToken;
        }

        if (!customer.IsActive)
        {
            return CustomerEmailVerificationResult.CustomerInactive;
        }

        if (customer.EmailVerifiedAt.HasValue)
        {
            return CustomerEmailVerificationResult.AlreadyVerified;
        }

        var now = _timeProvider.GetUtcNow();

        if (now >= token.ExpiresAt)
        {
            return CustomerEmailVerificationResult.ExpiredToken;
        }

        CustomerEmailVerificationResult result;

        if (request.Decision == "ACCEPT")
        {
            customer.EmailVerifiedAt = now;
            token.UsedAt = now;

            result = CustomerEmailVerificationResult.Verified;
        }
        else
        {
            token.InvalidatedAt = now;

            result = CustomerEmailVerificationResult.Declined;
        }

        await _dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return result;
    }

    private async Task<(Customer Customer, string Token)>
        CreateVerificationTokenAsync(
            long customerId,
            CancellationToken cancellationToken)
    {
        await using var transaction =
            await _dbContext.Database.BeginTransactionAsync(
                System.Data.IsolationLevel.ReadCommitted,
                cancellationToken);

        var customers = await _dbContext.Customers
            .FromSqlInterpolated($"""
                SELECT *
                FROM public.customers
                WHERE customer_id = {customerId}
                FOR UPDATE
                """)
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        var customer = customers.SingleOrDefault();

        if (customer is null)
        {
            throw new NotFoundException("Không tìm thấy khách hàng.");
        }

        if (!customer.IsActive)
        {
            throw new BadRequestException("Khách hàng đã ngừng sử dụng.");
        }

        if (customer.EmailVerifiedAt.HasValue)
        {
            throw new ConflictException(
                "Email khách hàng đã được xác minh.");
        }

        var now = _timeProvider.GetUtcNow();

        await _dbContext.CustomerEmailVerificationTokens
            .Where(token =>
                token.CustomerId == customerId
                && token.UsedAt == null
                && token.InvalidatedAt == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(
                    token => token.InvalidatedAt,
                    (DateTimeOffset?)now),
                cancellationToken);

        var generatedToken = _tokenGenerator.Generate();

        var verificationToken = new CustomerEmailVerificationToken
        {
            CustomerId = customer.Id,
            Email = customer.Email,
            TokenHash = generatedToken.TokenHash,
            CreatedAt = now,
            ExpiresAt = now.AddHours(
                _settings is null ? _verificationOptions.TokenLifetimeHours : (await _settings.ReadAsync(cancellationToken)).CustomerEmailVerificationHours)
        };

        _dbContext.CustomerEmailVerificationTokens.Add(
            verificationToken);

        await _dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return (customer, generatedToken.Token);
    }

    public async Task EnsureEligibleForRequestAsync(
    long customerId,
    CancellationToken cancellationToken = default)
    {
        var customer = await _dbContext.Customers
            .AsNoTracking()
            .Where(item => item.Id == customerId)
            .Select(item => new
            {
                item.IsActive,
                item.EmailVerifiedAt
            })
            .SingleOrDefaultAsync(cancellationToken);

        if (customer is null)
        {
            throw new NotFoundException("Không tìm thấy khách hàng.");
        }

        if (!customer.IsActive)
        {
            throw new BadRequestException(
                "Khách hàng đã ngừng sử dụng, không được tạo yêu cầu.");
        }

        if (!customer.EmailVerifiedAt.HasValue)
        {
            throw new BadRequestException(
                "Phải xác minh email khách hàng trước khi tạo yêu cầu, "
                + "kể cả yêu cầu nháp.");
        }
    }

    private static CustomerResponse ToResponse(Customer customer)
    {
        var customerType = customer.Type switch
        {
            CustomerType.Individual => "INDIVIDUAL",
            CustomerType.Business => "BUSINESS",
            _ => throw new InvalidOperationException(
                "Loại khách hàng không được hỗ trợ.")
        };

        return new CustomerResponse(
            customer.Id,
            customer.CustomerCode,
            customer.CustomerName,
            customerType,
            customer.TaxCode,
            customer.Phone,
            customer.Email,
            customer.EmailVerifiedAt,
            customer.IsActive,
            customer.RowVersion,
            customer.CreatedAt,
            customer.UpdatedAt,
            customer.IsRegular);
    }
}
