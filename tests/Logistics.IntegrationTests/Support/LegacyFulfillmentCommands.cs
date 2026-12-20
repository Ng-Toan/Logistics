using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Logistics.IntegrationTests.Support;

// Explicit old-binary adapter for fixtures that deliberately stop the catalog before this feature.
// Original trip/source locks remain intact. Current-schema fixtures never rewrite commands.
internal sealed class LegacyFulfillmentCommands:DbCommandInterceptor
{
    internal bool Enabled { get; set; }
    internal bool BeforeLog40 { get; set; }
    internal bool BeforeLog42 { get; set; }

    private static readonly Dictionary<string, string> FrameworkColumns = new()
    {
        ["framework_agreement_id"] = "NULL::bigint", ["source_template_id"] = "NULL::bigint",
        ["pricing_vehicle_type_id"] = "NULL::bigint", ["agreed_total_amount"] = "NULL::numeric",
        ["framework_price_basis"] = "NULL::jsonb", ["framework_priced_at"] = "NULL::timestamptz"
    };

    private static string HistoricalRequestInsert(DbCommand command) =>
        Regex.Replace(command.CommandText,
            @"(INSERT INTO (?:public\.)?transport_requests \()([^\r\n]+)(\)\s+VALUES \()([^\r\n]+)(\))",
            match =>
            {
                var columns = match.Groups[2].Value.Split(", ");
                var values = match.Groups[4].Value.Split(", ");
                if (columns.Length != values.Length) throw new InvalidOperationException("Unexpected historical fixture insert.");
                var keep = Enumerable.Range(0, columns.Length).Where(i => !FrameworkColumns.ContainsKey(columns[i])).ToArray();
                foreach (var index in Enumerable.Range(0, columns.Length).Except(keep))
                    if (command.Parameters[values[index].TrimStart('@')].Value is not (null or DBNull))
                        throw new InvalidOperationException("A historical fixture cannot store framework order data.");
                return match.Groups[1].Value + string.Join(", ", keep.Select(i => columns[i])) +
                    match.Groups[3].Value + string.Join(", ", keep.Select(i => values[i])) + match.Groups[5].Value;
            });

    // Supply values absent from historical schemas without altering the upgrade fixture.
    private static string HistoricalColumn(string sql, string column, string value) =>
        Regex.Replace(sql, $@"\b[a-z][a-z0-9]*\.{column}\b", value, RegexOptions.CultureInvariant);
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,CommandEventData data,InterceptionResult<DbDataReader> result,CancellationToken ct=default)
    {
        if(Enabled&&command.CommandText.Contains("public.log33_lock_fulfillment(",StringComparison.Ordinal))command.CommandText="SELECT 0::bigint AS \"Value\"";
        else if(Enabled&&command.CommandText.Contains("public.log33_fulfillment(",StringComparison.Ordinal))
            command.CommandText=$"SELECT jsonb_build_object('requestId',v,'issues',jsonb_build_array('LegacyProgressUnavailable'))::text AS \"Value\" FROM unnest(@{command.Parameters[0].ParameterName}::bigint[]) v";
        else if (command.CommandText.StartsWith("SELECT ", StringComparison.Ordinal))
        {
            var sql = command.CommandText;
            if (BeforeLog40)
            {
                foreach (var (column, value) in FrameworkColumns)
                    sql = HistoricalColumn(sql, column, value);
                sql = Regex.Replace(sql, @"SELECT \* FROM ((?:public\.)?transport_requests) WHERE",
                    match => "SELECT *, " + string.Join(", ", FrameworkColumns.Select(p => $"{p.Value} AS {p.Key}")) +
                        $" FROM {match.Groups[1].Value} WHERE", RegexOptions.CultureInvariant);
                sql = Regex.Replace(sql, @"\b(?:public\.)?customer_framework_agreements\b",
                    "(SELECT NULL::bigint AS agreement_id, NULL::bigint AS customer_id, NULL::text AS status, " +
                    "NULL::timestamptz AS effective_from, NULL::timestamptz AS effective_to WHERE FALSE)",
                    RegexOptions.CultureInvariant);
                sql = HistoricalColumn(sql, "is_regular", "FALSE");
            }
            if (BeforeLog42) sql = HistoricalColumn(sql, "document_branding", "NULL::jsonb");
            command.CommandText = sql;
        }
        else if (BeforeLog40 && command.CommandText.StartsWith("INSERT INTO transport_requests ", StringComparison.Ordinal))
            command.CommandText = HistoricalRequestInsert(command);
        return ValueTask.FromResult(result);
    }
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,CommandEventData data,InterceptionResult<int> result,CancellationToken ct=default)
    {
        if(Enabled&&command.CommandText.Contains("public.log33_sync_fulfillment(",StringComparison.Ordinal))command.CommandText="SELECT 1";
        return ValueTask.FromResult(result);
    }
}
