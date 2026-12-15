-- Recording receipt of cargo is independent from locating the performing driver.
ALTER TABLE public.return_handovers
 ADD COLUMN recorded_source text NOT NULL DEFAULT 'DRIVER',
 ADD COLUMN recorded_by_account_id bigint NULL REFERENCES public.accounts(account_id) ON DELETE RESTRICT,
 ADD COLUMN recorded_reason text NULL,
 ADD COLUMN recorded_at timestamptz NULL,
 ADD CONSTRAINT ck_handover_recording CHECK(
  (recorded_source='DRIVER' AND recorded_by_account_id IS NULL AND recorded_reason IS NULL AND recorded_at IS NULL)
  OR (recorded_source='ADMIN' AND recorded_by_account_id IS NOT NULL AND recorded_at IS NOT NULL
      AND recorded_reason IS NOT NULL AND length(btrim(recorded_reason)) BETWEEN 1 AND 2000));

CREATE FUNCTION public.log39_handover_recording_guard() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF TG_OP='UPDATE' THEN
  IF (NEW.recorded_source,NEW.recorded_by_account_id,NEW.recorded_reason,NEW.recorded_at)
    IS NOT DISTINCT FROM (OLD.recorded_source,OLD.recorded_by_account_id,OLD.recorded_reason,OLD.recorded_at) THEN RETURN NEW; END IF;
  IF OLD.status<>'PENDING' THEN
   RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='The handover recorder is immutable after handover.';
  END IF;
 END IF;
 IF NEW.recorded_source='ADMIN' AND NOT EXISTS(
  SELECT 1 FROM public.trips t JOIN public.accounts a ON a.account_id=NEW.recorded_by_account_id
   WHERE t.trip_id=NEW.trip_id AND t.status='FAILED' AND a.role='ADMIN' AND a.status='ACTIVE'
    AND NOT a.must_change_password AND NEW.recorded_at>=t.failed_at AND NEW.recorded_at<=clock_timestamp()) THEN
  RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Admin recording requires a failed trip, active Admin and actual time.';
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_log39_handover_recording BEFORE INSERT OR UPDATE ON public.return_handovers
 FOR EACH ROW EXECUTE FUNCTION public.log39_handover_recording_guard();

CREATE OR REPLACE FUNCTION public.log39_failed_endpoint(p_trip bigint,p_driver bigint)
 RETURNS TABLE("At" timestamptz,"Latitude" numeric,"Longitude" numeric,"Address" text) LANGUAGE sql STABLE AS $$
 SELECT e.at,e.lat,e.lon,e.address FROM (
  SELECT h.handed_over_at AS at,h.company_latitude AS lat,h.company_longitude AS lon,h.company_address AS address
   FROM public.return_handovers h JOIN public.trips t USING(trip_id)
   WHERE h.trip_id=p_trip AND h.driver_id=p_driver AND t.status='FAILED' AND h.recorded_source='DRIVER'
    AND h.status IN('HANDED_OVER','CONFIRMED') AND h.handed_over_at>=t.failed_at
    AND h.handed_over_at<=clock_timestamp() AND h.company_latitude BETWEEN -90 AND 90
    AND h.company_longitude BETWEEN -180 AND 180 AND nullif(btrim(h.location_source),'') IS NOT NULL
    AND nullif(btrim(h.company_address),'') IS NOT NULL
  UNION ALL
  SELECT a.confirmed_at,a.latitude,a.longitude,a.address FROM public.failed_trip_depot_arrivals a
   WHERE a.trip_id=p_trip AND a.driver_id=p_driver AND a.confirmed_at<=clock_timestamp()
 ) e ORDER BY e.at DESC LIMIT 1
$$;

CREATE OR REPLACE FUNCTION public.log39_empty_failed_trip(p_trip bigint,p_driver bigint) RETURNS boolean LANGUAGE sql STABLE AS $$
 SELECT EXISTS(SELECT 1 FROM public.trips t JOIN public.trip_assignments a USING(trip_id)
  WHERE t.trip_id=p_trip AND t.status='FAILED' AND a.driver_id=p_driver
   AND a.started_at IS NOT NULL AND a.ended_at=t.failed_at
   AND NOT EXISTS(SELECT 1 FROM public.trip_assignments later
     WHERE later.driver_id=p_driver AND later.trip_id<>p_trip AND later.started_at>=t.failed_at))
 AND NOT EXISTS(
  SELECT 1 FROM public.cargo_lots c JOIN public.trips t ON t.request_id=c.request_id
  LEFT JOIN public.stop_cargo_results r ON r.cargo_lot_id=c.cargo_lot_id
  LEFT JOIN public.trip_stops s ON s.trip_stop_id=r.trip_stop_id AND s.trip_id=t.trip_id
  WHERE t.trip_id=p_trip GROUP BY c.cargo_lot_id
  HAVING sum(CASE WHEN s.stop_type='PICKUP' THEN coalesce(r.actual_quantity,0) WHEN s.stop_type='DELIVERY' THEN -coalesce(r.actual_quantity,0) ELSE 0 END)
    <>coalesce((SELECT sum(i.quantity) FROM public.return_handover_items i JOIN public.return_handovers h USING(return_handover_id)
       WHERE h.trip_id=p_trip AND i.cargo_lot_id=c.cargo_lot_id AND h.status IN('HANDED_OVER','CONFIRMED')),0)
   OR sum(CASE WHEN s.stop_type='PICKUP' THEN coalesce(r.actual_weight_kg,0) WHEN s.stop_type='DELIVERY' THEN -coalesce(r.actual_weight_kg,0) ELSE 0 END)
    <>coalesce((SELECT sum(i.weight_kg) FROM public.return_handover_items i JOIN public.return_handovers h USING(return_handover_id)
       WHERE h.trip_id=p_trip AND i.cargo_lot_id=c.cargo_lot_id AND h.status IN('HANDED_OVER','CONFIRMED')),0))
$$;
