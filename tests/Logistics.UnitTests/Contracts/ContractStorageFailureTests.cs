using System.Security.Cryptography;
using Logistics.Application.Contracts;
using Logistics.Infrastructure.Contracts;
using Microsoft.Extensions.Options;
namespace Logistics.UnitTests.Contracts;
public sealed class ContractStorageFailureTests
{
 [Fact]public async Task Locked_document_is_storage_unavailable_without_leaking_path_or_modifying_bytes()
 {
  var root=Path.Combine(Path.GetTempPath(),"log25-storage-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
  var key=Guid.NewGuid().ToString("N")+".bin";var path=Path.Combine(root,key);var bytes="SYNTHETIC STORAGE BYTES"u8.ToArray();await File.WriteAllBytesAsync(path,bytes);
  try
  {
   var store=new ContractFileStore(Options.Create(new ContractStorageOptions{RootPath=root}));
   using(var exclusive=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.None))
   {
    var error=await Assert.ThrowsAsync<ContractUnavailableException>(()=>store.ReadAsync(key,bytes.Length,Convert.ToHexStringLower(SHA256.HashData(bytes)),default));
    Assert.DoesNotContain(root,error.Message);
   }
   Assert.Equal(bytes,await File.ReadAllBytesAsync(path));
  }
  finally{File.Delete(path);Directory.Delete(root);}
 }
}
