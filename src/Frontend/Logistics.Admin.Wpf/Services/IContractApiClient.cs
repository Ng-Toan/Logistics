using Logistics.Contracts.Contracts;
namespace Logistics.Admin.Wpf.Services;
public interface IContractApiClient
{
    Task<ContractPage> ListAsync(string? search, int page, string? status = null);
    Task<ContractDetail> ReadAsync(long id);
    Task<ContractEvidenceLimits> LimitsAsync();
    Task<ContractDetail> WriteAsync(long? id,string action,object input,string key);
    Task<ContractDetail> UploadAsync(long id,long rowVersion,string name,string contentType,byte[] bytes,string key);
    Task<byte[]> DownloadAsync(long id,long fileId);
    Task<string> DepositAsync(long id);
    Task<string> CheckDepositAsync(long id);
}
