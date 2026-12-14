-- A failed predecessor is terminated work, never successful completion.
-- This boundary is only used when a newer source already has actual completion:
-- missing old position evidence is superseded by that newer real execution.
CREATE FUNCTION public.log39_failed_history_end(p_trip bigint,p_driver bigint)
RETURNS timestamptz LANGUAGE sql STABLE AS $$
 SELECT greatest(t.failed_at,(SELECT e."At" FROM public.log39_failed_endpoint(p_trip,p_driver) e))
 FROM public.trips t
 WHERE t.trip_id=p_trip AND t.status='FAILED'
  AND t.actual_start_at IS NOT NULL AND t.failed_at>=t.actual_start_at AND t.failed_at<=clock_timestamp()
  AND t.failed_by_account_id IS NOT NULL AND t.failure_incident_id IS NOT NULL
  AND t.work_completed_at IS NULL AND t.completed_at IS NULL AND t.current_driver_id IS NULL
  AND NOT EXISTS(SELECT 1 FROM public.trip_assignments a WHERE a.trip_id=p_trip AND a.is_current)
  AND (SELECT count(*) FROM public.trip_assignments a WHERE a.trip_id=p_trip
    AND a.started_at IS NOT NULL AND a.ended_at=t.failed_at)=1
  AND EXISTS(SELECT 1 FROM public.trip_assignments a WHERE a.trip_id=p_trip AND a.driver_id=p_driver
    AND a.started_at=t.actual_start_at AND a.started_at>=a.assigned_at AND a.ended_at=t.failed_at
    AND (a.unassigned_at IS NULL OR a.unassigned_at>=a.ended_at))
$$;

-- The same Driver lock protects C# and direct SQL evidence changes against
-- return start/confirmation and GPS writes. Admin receipt still is not position.
CREATE FUNCTION public.log39_return_history_position_lock() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 PERFORM 1 FROM public.drivers WHERE driver_id=NEW.driver_id FOR UPDATE;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_log39_return_history_handover_lock BEFORE INSERT OR UPDATE ON public.return_handovers
 FOR EACH ROW EXECUTE FUNCTION public.log39_return_history_position_lock();
CREATE TRIGGER trg_log39_return_history_arrival_lock BEFORE INSERT OR UPDATE ON public.failed_trip_depot_arrivals
 FOR EACH ROW EXECUTE FUNCTION public.log39_return_history_position_lock();

CREATE OR REPLACE FUNCTION public.is_current_depot_return_source(p_trip bigint,p_driver bigint)
RETURNS boolean LANGUAGE sql STABLE AS $$
 SELECT EXISTS (
  SELECT 1 FROM public.trips source
  WHERE source.trip_id=p_trip AND source.actual_start_at IS NOT NULL
   AND COALESCE(public.has_actual_completion(p_trip,p_driver),false)
   AND NOT EXISTS (
    SELECT 1 FROM public.trip_assignments a JOIN public.trips t ON t.trip_id=a.trip_id
    LEFT JOIN LATERAL (SELECT public.log39_failed_history_end(t.trip_id,p_driver) AS ended
      WHERE t.status='FAILED') failed ON true
    WHERE a.driver_id=p_driver AND t.trip_id<>p_trip
     AND (a.started_at IS NOT NULL OR t.actual_start_at IS NOT NULL
      OR t.work_completed_at IS NOT NULL OR t.completed_at IS NOT NULL OR t.customer_completed_at IS NOT NULL
      OR EXISTS(SELECT 1 FROM public.trip_stops s WHERE s.trip_id=t.trip_id
       AND (s.status<>'PENDING' OR s.arrived_at IS NOT NULL OR s.service_started_at IS NOT NULL
        OR s.completed_at IS NOT NULL OR s.actual_sequence IS NOT NULL))
      OR EXISTS(SELECT 1 FROM public.stop_cargo_results r JOIN public.trip_stops s ON s.trip_stop_id=r.trip_stop_id
       WHERE s.trip_id=t.trip_id AND (r.actual_quantity IS NOT NULL OR r.actual_weight_kg IS NOT NULL OR r.result_status<>'PENDING')))
     AND (t.actual_start_at IS NULL OR t.actual_start_at>=source.actual_start_at
      OR CASE WHEN t.status='FAILED' THEN failed.ended IS NULL OR failed.ended>source.actual_start_at
         ELSE COALESCE(t.work_completed_at,t.completed_at)>source.actual_start_at
           OR NOT COALESCE(public.has_actual_completion(t.trip_id,p_driver),false) END)
   )
 );
$$;

-- Never pick a new origin for a saved return. Reject a fresh confirmation if
-- intervening real work invalidated its saved source; exact command replay is unchanged.
CREATE FUNCTION public.log39_return_history_current_guard() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF NEW.depot_return_started_at IS NOT NULL AND
   (NEW.depot_return_started_at,NEW.depot_returned_at) IS DISTINCT FROM (OLD.depot_return_started_at,OLD.depot_returned_at) THEN
  PERFORM 1 FROM public.drivers WHERE driver_id=NEW.depot_return_driver_id FOR UPDATE;
  IF NOT public.is_current_depot_return_source(OLD.trip_id,NEW.depot_return_driver_id) THEN
   RAISE EXCEPTION USING ERRCODE='P3109',MESSAGE='Depot return source is missing, ambiguous or superseded by actual work.';
  END IF;
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_log39_return_history_current BEFORE UPDATE ON public.trips
 FOR EACH ROW EXECUTE FUNCTION public.log39_return_history_current_guard();
