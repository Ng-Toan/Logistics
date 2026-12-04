using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Logistics.IntegrationTests.Support;

// Explicit old-binary adapter for fixtures that deliberately stop the catalog before this feature.
// Original trip/source locks remain intact. Current-schema fixtures never rewrite commands.
internal sealed class LegacyFulfillmentCommands:DbCommandInterceptor
{
    internal bool Enabled { get; set; }
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,CommandEventData data,InterceptionResult<DbDataReader> result,CancellationToken ct=default)
    {
        if(Enabled&&command.CommandText.Contains("public.log33_lock_fulfillment(",StringComparison.Ordinal))command.CommandText="SELECT 0::bigint AS \"Value\"";
        else if(Enabled&&command.CommandText.Contains("public.log33_fulfillment(",StringComparison.Ordinal))
            command.CommandText=$"SELECT jsonb_build_object('requestId',v,'issues',jsonb_build_array('LegacyProgressUnavailable'))::text AS \"Value\" FROM unnest(@{command.Parameters[0].ParameterName}::bigint[]) v";
        return ValueTask.FromResult(result);
    }
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,CommandEventData data,InterceptionResult<int> result,CancellationToken ct=default)
    {
        if(Enabled&&command.CommandText.Contains("public.log33_sync_fulfillment(",StringComparison.Ordinal))command.CommandText="SELECT 1";
        return ValueTask.FromResult(result);
    }
}
