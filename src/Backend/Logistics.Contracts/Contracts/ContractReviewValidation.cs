using System.Text;

namespace Logistics.Contracts.Contracts;

public static class ContractReviewValidation
{
 public static string? ReasonError(string? reason)
 {
  var text=reason?.Trim() ?? "";
  if(text.Length==0)return "Vui lòng nhập lý do trả lại.";
  if(text.Length>4000)return "Lý do trả lại tối đa 4000 ký tự.";
  return text.EnumerateRunes().Any(Rune.IsLetter) ? null : "Lý do trả lại phải có ít nhất một chữ cái.";
 }
}
