using System.ComponentModel.DataAnnotations;
using Logistics.Contracts.Drivers;

namespace Logistics.UnitTests.Drivers;

public sealed class DriverProfileValidationTests
{
 [Theory][InlineData(null,false)][InlineData(0L,false)][InlineData(-1L,false)][InlineData(10L,true)]
 public void New_driver_requires_a_vehicle_type(long? id,bool valid)=>Assert.Equal(valid,DriverProfileValidation.NewDriverVehicleError(id) is null);
 [Theory][InlineData(null,false)][InlineData("",false)][InlineData("123123",false)][InlineData("--- !!!",false)]
 [InlineData("Kiểm tra hồ sơ 2026",true)][InlineData("Á",true)][InlineData("Lý do\0sai",false)]
 public void Account_action_reason_requires_letters(string? text,bool valid)=>Assert.Equal(valid,DriverProfileValidation.ReasonError(text) is null);
 [Theory][InlineData(500,true)][InlineData(501,false)]
 public void Account_reason_preserves_length_limit(int length,bool valid)=>Assert.Equal(valid,DriverProfileValidation.ReasonError(new string('Á',length)) is null);
 [Theory][InlineData(null,false)][InlineData("",false)][InlineData("123123",false)][InlineData("A",false)]
 [InlineData("Án",true)][InlineData("Trần Minh 2",true)][InlineData("Anh\0Nam",false)]
 public void Name_requires_two_characters_and_a_letter(string? name,bool valid)=>Assert.Equal(valid,DriverProfileValidation.NameError(name) is null);
 [Theory][InlineData("0901234567",true)][InlineData("+84901234567",true)][InlineData("+84 901 234 567",true)]
 [InlineData("02438221234",true)][InlineData("+842838221234",true)][InlineData("123123123",false)][InlineData("+44901234567",false)]
 [InlineData("0401234567",false)][InlineData("09012345678",false)][InlineData("+840901234567",false)][InlineData(null,false)]
 public void Phone_requires_vietnam_number(string? number,bool valid)=>Assert.Equal(valid,DriverProfileValidation.PhoneError(number) is null);
 [Theory][InlineData("a@example.invalid",false)][InlineData("abcd@example.invalid",false)][InlineData("abcde@example.invalid",true)]
 [InlineData("a1234@gmail.com",true)][InlineData("abcde",false)][InlineData("a bcd@gmail.com",false)][InlineData("",false)]
 public void Email_requires_five_characters_before_at(string email,bool valid)=>Assert.Equal(valid,DriverProfileValidation.EmailError(email,true) is null);
 [Theory][InlineData("123456789012",true)][InlineData(" 012345678901 ",true)][InlineData("123123",false)][InlineData("1234567890123",false)]
 [InlineData("ABCDEFGHIJKL",false)][InlineData("１２３４５６７８９０１２",false)]
 public void License_requires_twelve_ascii_digits(string number,bool valid)=>Assert.Equal(valid,DriverProfileValidation.LicenseError(number) is null);
 [Fact]public void Expiry_checks_today_and_preserves_only_the_unchanged_expired_date()
 {
  var today=new DateOnly(2030,1,2);var old=today.AddDays(-20);
  Assert.Null(DriverProfileValidation.ExpiryError(today,today));Assert.Null(DriverProfileValidation.ExpiryError(today.AddYears(1),today));
  Assert.NotNull(DriverProfileValidation.ExpiryError(old,today));Assert.Null(DriverProfileValidation.ExpiryError(old,today,old));
  Assert.NotNull(DriverProfileValidation.ExpiryError(old.AddDays(1),today,old));Assert.NotNull(DriverProfileValidation.ExpiryError(default,today));
 }
 private sealed class Clock : TimeProvider{public override DateTimeOffset GetUtcNow()=>DateTimeOffset.Parse("2030-01-01T17:01:00Z");}
 [Fact]public void Today_is_based_on_vietnam_time()=>Assert.Equal(new DateOnly(2030,1,2),DriverProfileValidation.Today(new Clock()));
 [Fact]public void Normalization_keeps_input_and_leading_zero()
 {
  const string input=" +84 901 234 567 ";Assert.Equal("0901234567",DriverProfileValidation.NormalizePhone(input));
  Assert.Equal(" +84 901 234 567 ",input);
 }
 [Fact]public void Api_models_use_the_shared_profile_validation()
 {
  var request=new CreateDriverRequest{FullName="123123",Phone="123123",Email="a@gmail.com",LicenseNumber="123123",LicenseExpiresAt=DateOnly.MaxValue};
  List<ValidationResult> errors=[];Assert.False(Validator.TryValidateObject(request,new(request),errors,true));
  foreach(var name in new[]{"FullName","Phone","Email","LicenseNumber","VehicleTypeId"})Assert.Contains(errors,e=>e.MemberNames.Contains(name));
 }
}
