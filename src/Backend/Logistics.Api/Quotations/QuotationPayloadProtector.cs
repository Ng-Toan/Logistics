using Logistics.Application.Quotations;
using Logistics.Infrastructure.Email;
using Logistics.Infrastructure.Quotations;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace Logistics.Api.Quotations;

// Own provider/app discriminator: does not reconfigure common antiforgery/LOG-20 protection.
public sealed class QuotationPayloadProtector(IOptions<QuotationDeliveryOptions> options, IOptions<SmtpOptions> smtp)
    : IQuotationPayloadProtector
{
    private IDataProtector? _protector;
    private readonly object _gate = new();
    public void EnsureReady()
    {
        var config = options.Value;
        if (!config.IsValid)
            throw new QuotationDeliveryUnavailableException("QuotationDelivery chưa hợp lệ; kiểm tra Enabled, HTTPS URL, giới hạn người nhận và thời gian gửi.");
        if (!Path.IsPathFullyQualified(config.KeyRingPath))
            throw new QuotationDeliveryUnavailableException("QuotationDelivery:KeyRingPath phải là đường dẫn tuyệt đối ngoài repository.");
        if (!Directory.Exists(config.KeyRingPath))
            throw new QuotationDeliveryUnavailableException("Không truy cập được thư mục QuotationDelivery:KeyRingPath; tạo thư mục và kiểm tra quyền trước khi chạy API.");
        SmtpOptions mail;
        try { mail = smtp.Value; }
        catch (OptionsValidationException)
        { throw new QuotationDeliveryUnavailableException("SMTP hiện có chưa cấu hình hợp lệ; chưa phát hành/gửi email báo giá."); }
        if (string.IsNullOrWhiteSpace(mail.Host) || string.IsNullOrWhiteSpace(mail.Username)
            || string.IsNullOrWhiteSpace(mail.Password) || string.IsNullOrWhiteSpace(mail.FromEmail)
            || mail.Port is < 1 or > 65535)
            throw new QuotationDeliveryUnavailableException("SMTP hiện có chưa sẵn sàng; chưa phát hành/gửi email báo giá.");
    }
    private IDataProtector Protector()
    {
        EnsureReady();
        lock (_gate)
            return _protector ??= DataProtectionProvider.Create(new DirectoryInfo(options.Value.KeyRingPath),
                b => b.SetApplicationName(options.Value.ApplicationName)).CreateProtector("LOG25.QuotationEmail.v1");
    }
    public string Protect(string payload)
    {
        try { return Protector().Protect(payload); }
        catch (QuotationDeliveryUnavailableException) { throw; }
        catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException)
        { throw new QuotationDeliveryUnavailableException("Không bảo vệ được payload email. Kiểm tra quyền/keyring bền vững."); }
    }
    public string Unprotect(string payload)
    {
        try { return Protector().Unprotect(payload); }
        catch (QuotationDeliveryUnavailableException) { throw; }
        catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException)
        { throw new QuotationDeliveryUnavailableException("Không giải mã được payload email cũ. Cần khôi phục keyring; không tạo token mới."); }
    }
}
