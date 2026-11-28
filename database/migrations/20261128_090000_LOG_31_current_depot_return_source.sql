-- LOG-31 forward guard: a completed historical job does not become the current
-- location again when its successor's assignment ends. No operational data is rewritten.
CREATE FUNCTION public.is_current_depot_return_source(p_trip bigint, p_driver bigint)
RETURNS boolean LANGUAGE sql STABLE AS $$
 SELECT EXISTS (
  SELECT 1 FROM public.trips source
  WHERE source.trip_id=p_trip AND source.actual_start_at IS NOT NULL
   AND COALESCE(public.has_actual_completion(p_trip,p_driver),false)
   AND NOT EXISTS (
    SELECT 1 FROM public.trip_assignments a JOIN public.trips t ON t.trip_id=a.trip_id
    WHERE a.driver_id=p_driver AND t.trip_id<>p_trip
     AND (a.started_at IS NOT NULL OR t.actual_start_at IS NOT NULL
      OR t.work_completed_at IS NOT NULL OR t.completed_at IS NOT NULL OR t.customer_completed_at IS NOT NULL
      OR EXISTS(SELECT 1 FROM public.trip_stops s WHERE s.trip_id=t.trip_id
       AND (s.status<>'PENDING' OR s.arrived_at IS NOT NULL OR s.service_started_at IS NOT NULL
        OR s.completed_at IS NOT NULL OR s.actual_sequence IS NOT NULL))
      OR EXISTS(SELECT 1 FROM public.stop_cargo_results r JOIN public.trip_stops s ON s.trip_stop_id=r.trip_stop_id
       WHERE s.trip_id=t.trip_id AND (r.actual_quantity IS NOT NULL OR r.actual_weight_kg IS NOT NULL OR r.result_status<>'PENDING')))
     AND (t.actual_start_at IS NULL OR t.actual_start_at>=source.actual_start_at
      OR COALESCE(t.work_completed_at,t.completed_at)>source.actual_start_at
      OR NOT COALESCE(public.has_actual_completion(t.trip_id,p_driver),false))
   )
 );
$$;

CREATE OR REPLACE FUNCTION public.guard_log31_depot_return() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF TG_OP='INSERT' THEN
  IF NEW.depot_return_started_at IS NULL THEN RETURN NEW; END IF;
  RAISE EXCEPTION USING ERRCODE='P3109',MESSAGE='Depot return requires existing completed work.';
 END IF;
 IF (NEW.depot_return_started_at,NEW.depot_return_estimated_at,NEW.depot_returned_at,NEW.depot_return_driver_id,
  NEW.depot_latitude,NEW.depot_longitude,NEW.depot_location_source,NEW.depot_return_route_seconds)
 IS NOT DISTINCT FROM (OLD.depot_return_started_at,OLD.depot_return_estimated_at,OLD.depot_returned_at,OLD.depot_return_driver_id,
  OLD.depot_latitude,OLD.depot_longitude,OLD.depot_location_source,OLD.depot_return_route_seconds) THEN RETURN NEW; END IF;
 IF OLD.depot_return_started_at IS NOT NULL AND
  ((NEW.depot_return_started_at,NEW.depot_return_estimated_at,NEW.depot_return_driver_id,NEW.depot_latitude,
    NEW.depot_longitude,NEW.depot_location_source,NEW.depot_return_route_seconds)
   IS DISTINCT FROM (OLD.depot_return_started_at,OLD.depot_return_estimated_at,OLD.depot_return_driver_id,OLD.depot_latitude,
    OLD.depot_longitude,OLD.depot_location_source,OLD.depot_return_route_seconds)
   OR OLD.depot_returned_at IS NOT NULL)
 THEN RAISE EXCEPTION USING ERRCODE='P3109',MESSAGE='Depot return evidence is immutable.'; END IF;
 PERFORM 1 FROM public.drivers WHERE driver_id=NEW.depot_return_driver_id FOR UPDATE;
 -- Recheck after the same Driver lock used by departure/completion. Confirmation
 -- retains an already saved origin and route; it never selects a new endpoint.
 IF OLD.depot_return_started_at IS NULL AND NOT public.is_current_depot_return_source(OLD.trip_id,NEW.depot_return_driver_id)
 THEN RAISE EXCEPTION USING ERRCODE='P3109',MESSAGE='Historical trip is no longer the current depot return source; reload current work.'; END IF;
 IF NEW.depot_return_started_at IS NULL OR NEW.depot_return_started_at>clock_timestamp()
  OR NEW.depot_returned_at>clock_timestamp() OR OLD.work_completed_at IS NULL
  OR OLD.work_end_source NOT LIKE 'TripStop:%'
  OR NOT public.has_actual_completion(OLD.trip_id,NEW.depot_return_driver_id)
  OR public.company_work_unresolved(OLD.trip_id)
  OR NOT EXISTS(SELECT 1 FROM public.trip_assignments a WHERE a.trip_id=OLD.trip_id
    AND a.driver_id=NEW.depot_return_driver_id AND NOT a.is_current AND a.ended_at=OLD.work_completed_at)
  OR EXISTS(SELECT 1 FROM public.trip_assignments a JOIN public.trips t ON t.trip_id=a.trip_id
    WHERE a.driver_id=NEW.depot_return_driver_id AND a.trip_id<>OLD.trip_id AND a.is_current
    AND (t.actual_start_at IS NOT NULL OR (a.connection_source_trip_id=OLD.trip_id AND a.connection_mode='Direct')))
 THEN RAISE EXCEPTION USING ERRCODE='P3109',MESSAGE='Depot return owner, completed work or chain is invalid.'; END IF;
 RETURN NEW;
END $$;

-- The reverse SQL write must also serialize with a return start. An unstarted
-- future assignment is allowed; departure must wait until the saved return ends.
CREATE FUNCTION public.guard_log31_departure_during_return() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF NEW.actual_start_at IS NOT NULL AND NEW.actual_start_at IS DISTINCT FROM OLD.actual_start_at THEN
  PERFORM d.driver_id FROM public.drivers d WHERE EXISTS(
   SELECT 1 FROM public.trip_assignments a WHERE a.trip_id=NEW.trip_id AND a.driver_id=d.driver_id AND a.is_current)
   ORDER BY d.driver_id FOR UPDATE OF d;
  IF EXISTS(SELECT 1 FROM public.trip_assignments a JOIN public.trips t ON t.depot_return_driver_id=a.driver_id
   WHERE a.trip_id=NEW.trip_id AND a.is_current AND t.trip_id<>NEW.trip_id
    AND t.depot_return_started_at IS NOT NULL AND t.depot_returned_at IS NULL)
  THEN RAISE EXCEPTION USING ERRCODE='P3109',MESSAGE='Confirm the saved depot return before departing for another job.'; END IF;
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_log31_departure_during_return BEFORE UPDATE OF actual_start_at ON public.trips
 FOR EACH ROW EXECUTE FUNCTION public.guard_log31_departure_during_return();
