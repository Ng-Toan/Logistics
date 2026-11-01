using Logistics.Contracts.Contracts;
namespace Logistics.Application.Contracts;
// Keep the application API; UI and server share pure validation rules.
public static class ContractInputValidation
{
 public static bool IsEvidenceName(string? name)=>ContractTermsValidation.IsEvidenceName(name);
 public static IReadOnlyDictionary<string,string[]> Validate(ContractTermsInput? input,bool forExport=false,string? customerType=null)=>ContractTermsValidation.Validate(input,forExport,customerType);
 public static ContractTermsInput Normalize(ContractTermsInput input)=>ContractTermsValidation.Normalize(input);
}
