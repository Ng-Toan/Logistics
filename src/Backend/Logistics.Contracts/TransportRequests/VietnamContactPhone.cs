using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;

namespace Logistics.Contracts.TransportRequests;

// Request contacts only. Structural validation, not carrier allocation or proof of ownership.
public static class VietnamContactPhone
{
    public const string Message = "Nhập số Việt Nam: di động 10 số hoặc cố định 11 số (kèm mã vùng), bắt đầu 0 hoặc +84.";
    public static string Normalize(string? value)
    {
        var compact = new string((value ?? "").Trim().Where(c => c is not (' ' or '\u00a0' or '-' or '.' or '(' or ')')).ToArray());
        return compact.StartsWith("+84", StringComparison.Ordinal) ? "0" + compact[3..] : compact;
    }
    public static bool IsValid(string? value)
    {
        var number=Normalize(value);
        if(Regex.IsMatch(number,@"\A0[3-5789][0-9]{8}\z")) return true;
        if(!Regex.IsMatch(number,@"\A02[0-9]{9}\z")) return false;
        // 24/28 have an eight-digit subscriber; other structural area codes have seven.
        var subscriber=number.StartsWith("024",StringComparison.Ordinal) || number.StartsWith("028",StringComparison.Ordinal) ? 3 : 4;
        return number[subscriber] is >= '2' and <= '9';
    }
}

public sealed class VietnamContactPhoneAttribute : ValidationAttribute
{
    public VietnamContactPhoneAttribute() : base(VietnamContactPhone.Message) { }
    public override bool IsValid(object? value) => value is null || value is string text && (text.Length == 0 || VietnamContactPhone.IsValid(text));
}
