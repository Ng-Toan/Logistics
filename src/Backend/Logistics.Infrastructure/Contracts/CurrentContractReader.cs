using System.Data;
using Logistics.Application.Contracts;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
namespace Logistics.Infrastructure.Contracts;

public sealed class CurrentContractReader(LogisticsDbContext db) : ICurrentContractReader
{
    public async Task<CurrentContractResolution> ReadAsync(long requestId, CancellationToken cancellationToken)
    {
        // One consistent snapshot for the read. Mutating Part 2 callers must additionally
        // lock Request first and recheck in their transaction before changing aggregates.
        await using var tx = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken) : null;
        if (tx is not null && db.Database.IsNpgsql())
        {
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", cancellationToken);
        }
        var pointer = await db.CurrentContractRecords.AsNoTracking().Where(x => x.RequestId == requestId)
            .Select(x => (long?)x.ContractId).SingleOrDefaultAsync(cancellationToken);
        var rows = await db.Contracts.AsNoTracking().Where(x => x.RequestId == requestId)
            .Select(x => new ContractIdentity(x.Id, x.Status, x.AcceptedAt)).ToListAsync(cancellationToken);
        var result = ContractFoundationRules.Resolve(pointer, rows);
        if (tx is not null) await tx.CommitAsync(cancellationToken);
        return result;
    }
}
