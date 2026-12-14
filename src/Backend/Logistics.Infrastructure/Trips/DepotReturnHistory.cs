using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Trips;

// Version every input to history validation, including SQL-owned failure fields
// and evidence written without touching the selected trip's rowVersion.
internal static class DepotReturnHistory
{
    internal static async Task<string> ReadBasisAsync(LogisticsDbContext db,long driver,CancellationToken ct)
    {
        var history=await db.Database.SqlQuery<string>($"""
            SELECT COALESCE(jsonb_agg(jsonb_build_object(
              'trip',to_jsonb(t),
              'assignments',(SELECT jsonb_agg(to_jsonb(a) ORDER BY a.trip_assignment_id) FROM public.trip_assignments a WHERE a.trip_id=t.trip_id),
              'stops',(SELECT jsonb_agg(to_jsonb(s) ORDER BY s.trip_stop_id) FROM public.trip_stops s WHERE s.trip_id=t.trip_id),
              'expected',(SELECT jsonb_agg(to_jsonb(s) ORDER BY s.request_stop_id) FROM public.request_stops s WHERE s.request_id=t.request_id),
              'results',(SELECT jsonb_agg(to_jsonb(r) ORDER BY r.stop_cargo_result_id) FROM public.stop_cargo_results r JOIN public.trip_stops s USING(trip_stop_id) WHERE s.trip_id=t.trip_id),
              'handover',(SELECT to_jsonb(h) FROM public.return_handovers h WHERE h.trip_id=t.trip_id)
            ) ORDER BY t.trip_id),'[]'::jsonb)::text AS "Value"
            FROM public.trips t WHERE EXISTS(SELECT 1 FROM public.trip_assignments a WHERE a.trip_id=t.trip_id AND a.driver_id={driver})
            """).SingleAsync(ct);
        // Pre-LOG39 upgrade fixtures have neither Failed trips nor the arrival table.
        if(!await db.TripAssignments.AnyAsync(a=>a.DriverId==driver&&a.Trip.Status==TripStatus.Failed,ct))return history;
        var arrivals=await db.Database.SqlQuery<string>($"""
            SELECT COALESCE(jsonb_agg(to_jsonb(e) ORDER BY e.trip_id),'[]'::jsonb)::text AS "Value"
            FROM public.failed_trip_depot_arrivals e WHERE EXISTS(
              SELECT 1 FROM public.trip_assignments a WHERE a.trip_id=e.trip_id AND a.driver_id={driver})
            """).SingleAsync(ct);
        return history+arrivals;
    }
}
