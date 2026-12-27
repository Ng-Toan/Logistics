using Logistics.Contracts.Trips;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Trips;

internal sealed partial class TripExecutionService
{
    private sealed record Recording(string Source, long? Actor, string? Name, string? Reason, DateTimeOffset? At);
    private sealed record BatchRecordingRow(long HandoverId, string Source, long? Actor, string? Name, string? Reason, DateTimeOffset? At);

    private Task<Recording> RecordingAsync(long id, CancellationToken ct) =>
        db.Database.SqlQuery<Recording>($"""
            SELECT coalesce(to_jsonb(h)->>'recorded_source','DRIVER') AS "Source",
                   (to_jsonb(h)->>'recorded_by_account_id')::bigint AS "Actor",
                   a.username AS "Name",
                   to_jsonb(h)->>'recorded_reason' AS "Reason",
                   (to_jsonb(h)->>'recorded_at')::timestamptz AS "At"
            FROM public.return_handovers h
            LEFT JOIN public.accounts a ON a.account_id = (to_jsonb(h)->>'recorded_by_account_id')::bigint
            WHERE h.return_handover_id = {id}
            """).SingleAsync(ct);

    private async Task<IReadOnlyDictionary<long, Recording>> RecordingManyAsync(long[] handoverIds, CancellationToken ct)
    {
        if (handoverIds.Length == 0)
        {
            return new Dictionary<long, Recording>();
        }

        if (!db.Database.IsNpgsql())
        {
            return handoverIds.ToDictionary(
                id => id,
                _ => new Recording("DRIVER", null, null, null, null));
        }

        var rows = await db.Database.SqlQuery<BatchRecordingRow>($"""
            SELECT h.return_handover_id AS "HandoverId",
                   coalesce(to_jsonb(h)->>'recorded_source','DRIVER') AS "Source",
                   (to_jsonb(h)->>'recorded_by_account_id')::bigint AS "Actor",
                   a.username AS "Name",
                   to_jsonb(h)->>'recorded_reason' AS "Reason",
                   (to_jsonb(h)->>'recorded_at')::timestamptz AS "At"
            FROM public.return_handovers h
            LEFT JOIN public.accounts a ON a.account_id = (to_jsonb(h)->>'recorded_by_account_id')::bigint
            WHERE h.return_handover_id = ANY({handoverIds})
            """).ToArrayAsync(ct);

        return rows.ToDictionary(
            r => r.HandoverId,
            r => new Recording(r.Source, r.Actor, r.Name, r.Reason, r.At));
    }
    private async Task RecordHandoverActorAsync(long handover,long? actor,string? reason,DateTimeOffset at,CancellationToken ct)
    {
        // Old-prefix fixtures retain legacy reads/writes; Admin operations require the new migration.
        if(actor is null&&!await db.Database.SqlQuery<bool>($"SELECT to_jsonb(h)?'recorded_source' AS \"Value\" FROM public.return_handovers h WHERE return_handover_id={handover}").SingleAsync(ct))return;
        var source=actor is null?"DRIVER":"ADMIN";
        var note=reason?.Trim();DateTimeOffset? recordedAt=actor is null?null:at;
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.return_handovers SET recorded_source={source},recorded_by_account_id={actor},recorded_reason={note},recorded_at={recordedAt} WHERE return_handover_id={handover}",ct);
        var entity=await db.ReturnHandovers.SingleAsync(h=>h.Id==handover,ct);await db.Entry(entity).ReloadAsync(ct);
    }
}
