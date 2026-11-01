using Logistics.Contracts.Contracts;
using Logistics.Contracts.Quotations;
namespace Logistics.Application.Contracts;

public static class ContractSnapshotValidator
{
 public const int CurrentSchemaVersion = 4;
 public static IReadOnlyDictionary<string, string[]> Validate(ContractSnapshotData? value)
 {
  Dictionary<string,string[]> errors = [];
  void Error(string field, string text) => errors[field] = [text];
  if (value is null) { Error("Snapshot", "Thiếu snapshot."); return errors; }
  if (value.RequestId <= 0 || value.QuotationId <= 0 || value.QuotationVersion <= 0 || value.ContractVersion <= 0)
   Error("Identity", "Request, báo giá và phiên bản phải hợp lệ.");
  foreach(var (party,name) in new[] { (value.Customer,"Customer"), (value.Issuer,"Issuer") }) {
   if (party is null || string.IsNullOrWhiteSpace(party.Name) || string.IsNullOrWhiteSpace(party.Address))
    Error(name, "Thiếu tên/địa chỉ bên tham gia đã được xác minh.");
   if (name=="Issuer" && QuotationValidation.PhoneError(party?.Phone, false) is { } phoneError)
    Error(name + ".Phone", phoneError);
   if (name=="Customer" && (party?.Phone?.Length>20 || party?.Phone?.Any(char.IsControl)==true))
    Error("Customer.Phone", "Số điện thoại lịch sử vượt giới hạn hoặc chứa ký tự điều khiển.");
  }
  if(value.Customer?.CustomerType is not ("INDIVIDUAL" or "BUSINESS"))
   Error("Customer.CustomerType", "Snapshot thiếu loại khách hợp lệ; cần đối soát, không suy ra từ hồ sơ hiện tại.");
  if(value.Customer?.CustomerType=="BUSINESS" && !Logistics.Contracts.Customers.CustomerValidation.IsBusinessTaxCode(value.Customer.TaxCode))
   Error("Customer.TaxCode", "Khách hàng doanh nghiệp cần mã số thuế gồm 10 hoặc 13 chữ số.");
  if (value.Customer?.CustomerId is null or <= 0) Error("Customer.CustomerId", "Thiếu định danh Customer.");
  var stops = value.Stops ?? []; var cargo = value.CargoLots ?? []; var charges = value.Charges ?? [];
  if (stops.Count == 0 || stops.Any(s => s is null || s.Id <= 0 || s.Sequence <= 0 || string.IsNullOrWhiteSpace(s.Address)
       || s.Type is not ("PICKUP" or "DELIVERY") || s.Latitude is null or < -90 or > 90 || s.Longitude is null or < -180 or > 180)
       || stops.Where(s => s is not null).Select(s => s.Id).Distinct().Count() != stops.Count
       || stops.Where(s => s is not null).Select(s => s.Sequence).Distinct().Count() != stops.Count)
   Error("Stops", "Điểm cần định danh/thứ tự duy nhất, loại, địa chỉ và tọa độ hợp lệ.");
  if (cargo.Count == 0 || cargo.Any(c => c is null || c.Id <= 0 || c.Quantity <= 0 || string.IsNullOrWhiteSpace(c.Name) || string.IsNullOrWhiteSpace(c.Unit)
      || !stops.Any(s => s is not null && s.Id == c.PickupStopId && s.Type == "PICKUP")
      || !stops.Any(s => s is not null && s.Id == c.DeliveryStopId && s.Type == "DELIVERY"))
      || cargo.Where(c => c is not null).Select(c => c.Id).Distinct().Count() != cargo.Count)
   Error("CargoLots", "Lô phải liên kết đúng định danh điểm lấy/giao.");
  decimal total = 0;
  for (var i=0; i<charges.Count; i++) {
   var c = charges[i];
   if (c is null || string.IsNullOrWhiteSpace(c.Description) || c.Description.Length > 250 || c.Quantity <= 0 || c.UnitPrice < 0
       || !Exact(c.Quantity,3,99999999999.999m) || !QuotationMoney.IsWholeVnd(c.UnitPrice)) {
    Error($"Charges[{i}]", "Mô tả/số lượng/đơn giá không hợp lệ."); continue;
   }
   try {
    if (c.Amount != QuotationMoney.LineAmount(c.Quantity,c.UnitPrice) || !QuotationMoney.IsWholeVnd(c.Amount))
     Error($"Charges[{i}].Amount", "Thành tiền phải đúng quy tắc làm tròn báo giá.");
    total = checked(total + c.Amount);
   } catch (OverflowException) { Error($"Charges[{i}]", "Tiền vượt giới hạn."); }
  }
  if (charges.Count == 0) Error("Charges", "Thiếu dòng phí.");
  var a = value.Amounts;
  if (a is null || total <= 0 || a.TotalAmount != total || !QuotationMoney.IsWholeVnd(a.TotalAmount)
      || a.DepositPercentage <= 0 || a.DepositPercentage >= 100 || !Exact(a.DepositPercentage,2,99.99m)
      || a.DepositAmount != ContractBusinessPolicy.CalculateDeposit(a.TotalAmount, a.DepositPercentage).Deposit
      || a.RemainingAmount != a.TotalAmount - a.DepositAmount)
   Error("Amounts", "Tổng/cọc/còn lại phải khớp dữ liệu nghiệp vụ và precision.");
  if (string.IsNullOrWhiteSpace(value.ApprovedLegalTerms) || string.IsNullOrWhiteSpace(value.LegalTermsVersion))
   Error("LegalTerms", "Cần nội dung và phiên bản điều khoản được duyệt trước khi xuất PDF; không tự sinh.");
  if (value.DepositTerms is not { DeadlineHours: 48, StartsFrom: "FIRST_RECORDED_CONTRACT_EMAIL_SUCCESS", StopsEffectAfterUnpaidExpiry: true })
   Error("DepositTerms", "Snapshot cần điều khoản 48 giờ từ email thành công đầu và ngừng hiệu lực khi quá hạn chưa thanh toán sau đối soát.");
  return errors;
 }
 private static bool Exact(decimal value,int scale,decimal max) => value >= 0 && value <= max && decimal.Round(value,scale) == value;
}
