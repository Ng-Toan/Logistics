using System.Text.RegularExpressions;
using Logistics.Application.Contracts;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
namespace Logistics.Infrastructure.Contracts;

public sealed record ContractOrphanCandidate(string StorageKey,long Bytes,DateTimeOffset CreatedAt,string Disposition);

// Read-only reconciliation. Unknown commit outcomes MUST NOT cause immediate file
// deletion. Candidates are private, retained and require an operator to stop writers,
// back up and recheck references before quarantining/removing anything. No startup job.
public sealed partial class ContractOrphanInventory(LogisticsDbContext db,IOptions<ContractStorageOptions> options,TimeProvider clock)
{
 public async Task<IReadOnlyList<ContractOrphanCandidate>> ReadAsync(CancellationToken ct)
 {
  var root=options.Value.RootPath;
  if(!Path.IsPathFullyQualified(root)||!Directory.Exists(root))throw new ContractUnavailableException("Chưa có thư mục storage riêng để đối soát.");
  List<ContractOrphanCandidate> candidates=[];
  foreach(var path in Directory.EnumerateFiles(root,"*.bin",SearchOption.TopDirectoryOnly))
  {
   ct.ThrowIfCancellationRequested();var file=new FileInfo(path);
   if(file.LinkTarget is not null||!Key().IsMatch(file.Name)||file.CreationTimeUtc>clock.GetUtcNow().UtcDateTime.AddHours(-24))continue;
   if(!await db.ContractDocumentFileRecords.AsNoTracking().AnyAsync(f=>f.StorageKey==file.Name,ct))
    candidates.Add(new(file.Name,file.Length,new DateTimeOffset(file.CreationTimeUtc),"RETAINED_NEEDS_OPERATOR_RECHECK"));
   if(candidates.Count==200)break;
  }
  return candidates;
 }
 [GeneratedRegex(@"\A[0-9a-f]{32}\.bin\z")]private static partial Regex Key();
}
