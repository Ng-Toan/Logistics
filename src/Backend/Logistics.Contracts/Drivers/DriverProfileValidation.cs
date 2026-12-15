using System.ComponentModel.DataAnnotations;
using System.Net.Mail;
using System.Text;
using System.Text.RegularExpressions;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Contracts.Drivers;

public static class DriverProfileValidation
{
 public static DateOnly Today(TimeProvider clock)=>DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(TimeSpan.FromHours(7)).DateTime);
 public static string NormalizePhone(string? phone)=>VietnamContactPhone.Normalize(phone);
 public static string? NewDriverVehicleError(long? vehicleTypeId)=>vehicleTypeId is >0?null:"Vui lòng chọn loại xe trước khi tạo tài xế.";
 public static string? NameError(string? input)
 {
  var text=input?.Trim()??"";
  if(text.Length==0)return "Vui lòng nhập họ và tên tài xế.";
  if(text.Length is <2 or >200)return "Họ và tên cần từ 2 đến 200 ký tự.";
  return text.EnumerateRunes().Any(Rune.IsLetter)&&!text.Any(char.IsControl)?null:"Họ và tên phải có chữ cái, không được chỉ nhập số hoặc ký hiệu.";
 }
 public static string? PhoneError(string? input)
 {
  if(string.IsNullOrWhiteSpace(input))return "Vui lòng nhập số điện thoại tài xế.";
  var number=NormalizePhone(input);
  return Regex.IsMatch(number,@"\A0[35789][0-9]{8}\z")||number.StartsWith("02",StringComparison.Ordinal)&&VietnamContactPhone.IsValid(number)
   ?null:"Nhập số điện thoại Việt Nam: di động 10 số hoặc cố định 11 số; chấp nhận +84 thay số 0 đầu.";
 }
 public static string? EmailError(string? input,bool creating)
 {
  var text=input?.Trim()??"";
  if(text.Length==0)return "Vui lòng nhập email liên lạc.";
  var max=creating?100:255;
  if(text.Length>max)return $"Email liên lạc tối đa {max} ký tự.";
  if(text.Any(char.IsWhiteSpace)||text.Contains('"')||!MailAddress.TryCreate(text,out var email)||!string.Equals(email.Address,text,StringComparison.OrdinalIgnoreCase))
   return "Email liên lạc không đúng định dạng.";
  return text[..text.LastIndexOf('@')].Length>=5?null:"Phần trước @ của email cần ít nhất 5 ký tự.";
 }
 public static string? LicenseError(string? input)=>Regex.IsMatch(input?.Trim()??"",@"\A[0-9]{12}\z")
  ?null:"Số giấy phép lái xe cần đúng 12 chữ số.";
 public static string? ReasonError(string? input,int maxLength=500)
 {
  var text=input?.Trim()??"";
  if(text.Length==0)return "Vui lòng nhập lý do.";
  if(text.Length>maxLength)return $"Lý do tối đa {maxLength} ký tự.";
  if(text.Any(c=>char.IsControl(c)&&c is not ('\r' or '\n' or '\t')))return "Lý do chứa ký tự không hợp lệ.";
  return text.EnumerateRunes().Any(Rune.IsLetter)?null:"Lý do phải có ít nhất một chữ cái, không được chỉ nhập số hoặc ký hiệu.";
 }
 public static string? ExpiryError(DateOnly expiry,DateOnly today,DateOnly? previousExpiry=null)
 {
  if(expiry==default)return "Vui lòng chọn ngày hết hạn giấy phép lái xe.";
  return expiry<today&&expiry!=previousExpiry?"Ngày hết hạn mới phải từ hôm nay trở đi.":null;
 }
 public static IReadOnlyDictionary<string,string[]> Validate(string? name,string? phone,string? email,string? license,bool creating)
 {
  Dictionary<string,string[]> errors=[];
  void Add(string field,string? message){if(message is not null)errors[field]=[message];}
  Add("FullName",NameError(name));Add("Phone",PhoneError(phone));Add("Email",EmailError(email,creating));Add("LicenseNumber",LicenseError(license));
  return errors;
 }
 public static IEnumerable<ValidationResult> Results(IReadOnlyDictionary<string,string[]> errors)
  =>errors.SelectMany(pair=>pair.Value.Select(message=>new ValidationResult(message,[pair.Key])));
}
