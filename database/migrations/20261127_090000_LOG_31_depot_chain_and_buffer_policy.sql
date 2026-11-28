-- LOG-31: preserve existing 60-minute plans; all changed/new plans use policy 2.
ALTER TABLE public.trips
 ADD COLUMN planning_policy_version integer,
 ADD COLUMN depot_return_driver_id bigint REFERENCES public.drivers(driver_id) ON DELETE RESTRICT,
 ADD COLUMN depot_return_started_at timestamptz,
 ADD COLUMN depot_return_estimated_at timestamptz,
 ADD COLUMN depot_returned_at timestamptz,
 ADD COLUMN depot_latitude numeric(9,6),
 ADD COLUMN depot_longitude numeric(9,6),
 ADD COLUMN depot_location_source text,
 ADD COLUMN depot_return_route_seconds double precision;
UPDATE public.trips SET planning_policy_version=1 WHERE planning_snapshot IS NOT NULL;
ALTER TABLE public.trips DROP CONSTRAINT ck_trip_explicit_plan;
ALTER TABLE public.trips ADD CONSTRAINT ck_trip_explicit_plan CHECK (
 (execution_start_at IS NULL AND execution_completion_at IS NULL AND occupied_until IS NULL
  AND planning_basis IS NULL AND planning_snapshot IS NULL AND planning_policy_version IS NULL)
 OR (execution_start_at IS NOT NULL AND execution_completion_at IS NOT NULL AND occupied_until IS NOT NULL
  AND execution_completion_at>execution_start_at AND planning_basis IS NOT NULL AND planning_snapshot IS NOT NULL
  AND planning_policy_version IS NOT NULL AND
  ((planning_policy_version=1 AND occupied_until=execution_completion_at+INTERVAL '60 minutes')
   OR (planning_policy_version=2 AND occupied_until=execution_completion_at+INTERVAL '30 minutes'))));
ALTER TABLE public.trips ADD CONSTRAINT ck_trip_depot_return CHECK (
 (depot_return_started_at IS NULL AND depot_return_driver_id IS NULL AND depot_return_estimated_at IS NULL
  AND depot_returned_at IS NULL AND depot_latitude IS NULL AND depot_longitude IS NULL
  AND depot_location_source IS NULL AND depot_return_route_seconds IS NULL)
 OR (depot_return_started_at IS NOT NULL AND depot_return_driver_id IS NOT NULL AND work_completed_at IS NOT NULL
  AND depot_return_started_at>=work_completed_at AND depot_return_estimated_at IS NOT NULL
  AND depot_return_route_seconds IS NOT NULL AND depot_return_route_seconds>=0
  AND depot_return_route_seconds<'Infinity'::double precision
  AND depot_return_estimated_at=depot_return_started_at+make_interval(secs=>depot_return_route_seconds)
  AND (depot_returned_at IS NULL OR depot_returned_at>=depot_return_started_at)
  AND depot_latitude IS NOT NULL AND depot_latitude BETWEEN -90 AND 90
  AND depot_longitude IS NOT NULL AND depot_longitude BETWEEN -180 AND 180
  AND NOT(depot_latitude=0 AND depot_longitude=0)
  AND depot_location_source IS NOT NULL AND length(btrim(depot_location_source))>0));
CREATE UNIQUE INDEX uq_driver_open_depot_return ON public.trips(depot_return_driver_id)
 WHERE depot_return_started_at IS NOT NULL AND depot_returned_at IS NULL;
ALTER TABLE public.trip_assignments
 ADD COLUMN connection_source_trip_id bigint REFERENCES public.trips(trip_id) ON DELETE RESTRICT,
 ADD COLUMN connection_mode text,
 ADD COLUMN chain_basis text,
 ADD CONSTRAINT ck_assignment_connection CHECK (
  (connection_source_trip_id IS NULL AND connection_mode IS NULL)
  OR (connection_source_trip_id IS NOT NULL AND connection_source_trip_id<>trip_id
   AND connection_mode IS NOT NULL AND connection_mode IN ('Direct','ViaDepot','FromDepot')));
CREATE INDEX ix_assignment_connection_source ON public.trip_assignments(connection_source_trip_id);

CREATE FUNCTION public.guard_log31_plan_policy() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF TG_OP='UPDATE' THEN
  IF (NEW.execution_start_at,NEW.execution_completion_at,NEW.occupied_until,NEW.planning_basis,NEW.planning_snapshot,NEW.planning_policy_version)
   IS NOT DISTINCT FROM (OLD.execution_start_at,OLD.execution_completion_at,OLD.occupied_until,OLD.planning_basis,OLD.planning_snapshot,OLD.planning_policy_version)
  THEN RETURN NEW; END IF;
 END IF;
 IF NEW.planning_snapshot IS NOT NULL AND
   (NEW.planning_policy_version IS DISTINCT FROM 2 OR NEW.occupied_until IS DISTINCT FROM NEW.execution_completion_at+INTERVAL '30 minutes'
    OR (NEW.planning_snapshot->>'PolicyVersion') IS DISTINCT FROM '2'
    OR (NEW.planning_snapshot->>'BufferSeconds')::numeric IS DISTINCT FROM 1800)
 THEN RAISE EXCEPTION USING ERRCODE='P3108',MESSAGE='Changed/new plans require buffer policy 2.'; END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_log31_plan_policy BEFORE INSERT OR UPDATE ON public.trips
 FOR EACH ROW EXECUTE FUNCTION public.guard_log31_plan_policy();

CREATE FUNCTION public.guard_log31_depot_return() RETURNS trigger LANGUAGE plpgsql AS $$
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
CREATE TRIGGER trg_log31_depot_return BEFORE INSERT OR UPDATE ON public.trips
 FOR EACH ROW EXECUTE FUNCTION public.guard_log31_depot_return();

CREATE FUNCTION public.guard_log31_chain_connection() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 PERFORM 1 FROM public.drivers WHERE driver_id=NEW.driver_id FOR UPDATE;
 IF NEW.connection_source_trip_id IS NOT NULL AND NEW.is_current AND
  (NOT EXISTS(SELECT 1 FROM public.trip_assignments a WHERE a.trip_id=NEW.connection_source_trip_id AND a.driver_id=NEW.driver_id)
   OR (NEW.connection_mode='Direct' AND EXISTS(SELECT 1 FROM public.trips t
     WHERE t.trip_id=NEW.connection_source_trip_id AND t.depot_return_started_at IS NOT NULL)))
 THEN RAISE EXCEPTION USING ERRCODE='P3109',MESSAGE='Connection source changed; evaluate again.'; END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_log31_chain_connection BEFORE INSERT OR UPDATE ON public.trip_assignments
 FOR EACH ROW EXECUTE FUNCTION public.guard_log31_chain_connection();
