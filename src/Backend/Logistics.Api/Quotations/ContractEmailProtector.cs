using Logistics.Application.Contracts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
namespace Logistics.Api.Quotations;

public sealed class ContractEmailProtector(IOptions<ContractEmailOptions> options) : IContractEmailProtector
{
    private IDataProtector? _protector;
    private readonly object _gate=new();
    private IDataProtector Provider()
    {
        var c=options.Value;
        if(!c.IsValid||!Path.IsPathFullyQualified(c.KeyRingPath)||!Directory.Exists(c.KeyRingPath)||string.IsNullOrWhiteSpace(c.ApplicationName))
            throw new ContractUnavailableException("Cần keyring hợp đồng bền vững tồn tại và ContractEmail cấu hình hợp lệ; không cố định ký khi không thể lưu job an toàn.");
        lock(_gate)return _protector??=DataProtectionProvider.Create(new DirectoryInfo(c.KeyRingPath),b=>b.SetApplicationName(c.ApplicationName)).CreateProtector("LOG25.ContractEmail.v1");
    }
    public string Protect(string value)
    {try{return Provider().Protect(value);}catch(Exception e)when(e is not ContractUnavailableException and not OutOfMemoryException){throw new ContractUnavailableException("Không mã hóa được payload hợp đồng; kiểm tra keyring.");}}
    public string Unprotect(string value)
    {try{return Provider().Unprotect(value);}catch(Exception e)when(e is not ContractUnavailableException and not OutOfMemoryException){throw new ContractUnavailableException("Không giải mã được payload cũ; cần khôi phục đúng keyring, không tạo nội dung thay thế.");}}
}
