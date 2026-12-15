-- Keep the original LOG-39 migration immutable. Location confirmation is not cargo handover.
CREATE TABLE public.failed_trip_depot_arrivals (
 trip_id bigint PRIMARY KEY REFERENCES public.trips(trip_id) ON DELETE RESTRICT,
 driver_id bigint NOT NULL REFERENCES public.drivers(driver_id) ON DELETE RESTRICT,
 confirmed_at timestamptz NOT NULL,
 latitude numeric(10,7) NOT NULL CHECK(latitude BETWEEN -90 AND 90),
 longitude numeric(10,7) NOT NULL CHECK(longitude BETWEEN -180 AND 180),
 address text NOT NULL CHECK(length(btrim(address))>0),
 location_source text NOT NULL CHECK(length(btrim(location_source))>0)
);

CREATE FUNCTION public.log39_empty_failed_trip(p_trip bigint,p_driver bigint) RETURNS boolean LANGUAGE sql STABLE AS $$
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
  HAVING sum(CASE WHEN s.stop_type='PICKUP' THEN coalesce(r.actual_quantity,0) WHEN s.stop_type='DELIVERY' THEN -coalesce(r.actual_quantity,0) ELSE 0 END)<>0
   OR sum(CASE WHEN s.stop_type='PICKUP' THEN coalesce(r.actual_weight_kg,0) WHEN s.stop_type='DELIVERY' THEN -coalesce(r.actual_weight_kg,0) ELSE 0 END)<>0)
$$;
CREATE FUNCTION public.log39_depot_arrival_guard() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF TG_OP<>'INSERT' THEN
  RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Actual arrival evidence is immutable.';
 END IF;
 IF NOT public.log39_empty_failed_trip(NEW.trip_id,NEW.driver_id)
  OR NOT EXISTS(SELECT 1 FROM public.trips WHERE trip_id=NEW.trip_id AND failed_at<=NEW.confirmed_at)
  OR NEW.confirmed_at>clock_timestamp() THEN
  RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Arrival requires the failed trip performer, no cargo and a valid actual time.';
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_log39_depot_arrival BEFORE INSERT OR UPDATE OR DELETE ON public.failed_trip_depot_arrivals
 FOR EACH ROW EXECUTE FUNCTION public.log39_depot_arrival_guard();

CREATE FUNCTION public.log39_failed_endpoint(p_trip bigint,p_driver bigint)
 RETURNS TABLE("At" timestamptz,"Latitude" numeric,"Longitude" numeric,"Address" text) LANGUAGE sql STABLE AS $$
 SELECT e.at,e.lat,e.lon,e.address FROM (
  SELECT h.handed_over_at AS at,h.company_latitude AS lat,h.company_longitude AS lon,h.company_address AS address
   FROM public.return_handovers h JOIN public.trips t USING(trip_id)
   WHERE h.trip_id=p_trip AND h.driver_id=p_driver AND t.status='FAILED'
    AND h.status IN('HANDED_OVER','CONFIRMED') AND h.handed_over_at>=t.failed_at
    AND h.handed_over_at<=clock_timestamp() AND h.company_latitude BETWEEN -90 AND 90
    AND h.company_longitude BETWEEN -180 AND 180 AND nullif(btrim(h.location_source),'') IS NOT NULL
    AND nullif(btrim(h.company_address),'') IS NOT NULL
  UNION ALL
  SELECT a.confirmed_at,a.latitude,a.longitude,a.address FROM public.failed_trip_depot_arrivals a
   WHERE a.trip_id=p_trip AND a.driver_id=p_driver AND a.confirmed_at<=clock_timestamp()
 ) e ORDER BY e.at DESC LIMIT 1
$$;
CREATE OR REPLACE FUNCTION public.log39_driver_departure_ready(p_driver bigint,p_trip bigint) RETURNS boolean LANGUAGE sql STABLE AS $$
 SELECT COALESCE((SELECT t.status<>'FAILED' OR EXISTS(SELECT 1 FROM public.log39_failed_endpoint(t.trip_id,p_driver))
  FROM public.trip_assignments a JOIN public.trips t USING(trip_id)
  WHERE a.driver_id=p_driver AND a.trip_id<>p_trip AND a.started_at IS NOT NULL
  ORDER BY COALESCE(t.work_completed_at,t.failed_at,a.ended_at,a.started_at) DESC,a.trip_assignment_id DESC LIMIT 1),true)
$$;

-- The common manifest entry point must reject invalidated stock confirmations too.
ALTER FUNCTION public.log33_warehouse_manifest_ready(bigint) RENAME TO log39_manifest_before_stock_reconfirmation;
CREATE FUNCTION public.log33_warehouse_manifest_ready(p_request bigint) RETURNS boolean LANGUAGE sql VOLATILE AS $$
 SELECT public.log39_manifest_before_stock_reconfirmation(p_request)
  AND NOT EXISTS(SELECT 1 FROM public.cargo_lots WHERE request_id=p_request
   AND supplement_source='UNCOLLECTED' AND supplier_stock_confirmed_at IS NULL)
$$;

CREATE OR REPLACE FUNCTION public.prevent_late_request_cancellation() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
DECLARE
    v_request_id bigint;
    v_parent_id bigint;
    v_visited bigint[] := ARRAY[]::bigint[];
BEGIN
    IF NEW.status = 'CANCELLED'
       AND OLD.status IS DISTINCT FROM 'CANCELLED' THEN

        IF NEW.cancelled_at IS NULL
           OR NEW.cancellation_reason IS NULL
           OR length(trim(NEW.cancellation_reason)) = 0 THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1011',
                MESSAGE = 'Hủy yêu cầu phải có thời điểm và lý do.';
        END IF;

        -- LOG-39: cancelling an untouched original-source DRAFT releases only its reservation.
        -- It does not cancel the root, its signed contract, a ready request or any actual work.
        IF OLD.status='DRAFT' AND NEW.request_type='REDELIVERY'
           AND EXISTS(SELECT 1 FROM public.cargo_lots WHERE request_id=NEW.request_id)
           AND NOT EXISTS(SELECT 1 FROM public.cargo_lots WHERE request_id=NEW.request_id AND supplement_source IS DISTINCT FROM 'UNCOLLECTED')
           AND EXISTS(SELECT 1 FROM public.trips WHERE request_id=NEW.parent_request_id AND status='FAILED')
           AND NOT EXISTS(SELECT 1 FROM public.contracts WHERE request_id=NEW.request_id AND accepted_at IS NOT NULL)
           AND NOT EXISTS(SELECT 1 FROM public.trips t WHERE t.request_id=NEW.request_id AND (t.actual_start_at IS NOT NULL OR EXISTS(SELECT 1 FROM public.trip_assignments a WHERE a.trip_id=t.trip_id AND (a.is_current OR a.started_at IS NOT NULL))))
        THEN RETURN NEW; END IF;
        -- LOG-33: cancelling an unstarted warehouse-redelivery reservation does not cancel its signed root contract.
        -- NORMAL and UNCOLLECTED retain the released contract cutoff.
        IF NEW.request_type='REDELIVERY'
           AND EXISTS(SELECT 1 FROM public.cargo_lots WHERE request_id=NEW.request_id)
           AND NOT EXISTS(SELECT 1 FROM public.cargo_lots WHERE request_id=NEW.request_id AND supplement_source IS DISTINCT FROM 'WAREHOUSE_RETURN')
           AND NOT EXISTS(SELECT 1 FROM public.contracts WHERE request_id=NEW.request_id AND accepted_at IS NOT NULL)
           AND NOT EXISTS(SELECT 1 FROM public.trips t WHERE t.request_id=NEW.request_id AND (t.actual_start_at IS NOT NULL OR EXISTS(SELECT 1 FROM public.trip_assignments a WHERE a.trip_id=t.trip_id AND (a.is_current OR a.started_at IS NOT NULL))))
        THEN RETURN NEW; END IF;
        v_request_id := NEW.request_id;

        -- Xét yêu cầu hiện tại và các yêu cầu cha.
        LOOP
            IF v_request_id = ANY(v_visited) THEN
                RAISE EXCEPTION
                    'Liên kết yêu cầu cha bị vòng lặp.';
            END IF;

            v_visited := array_append(v_visited, v_request_id);

            IF EXISTS (
                SELECT 1
                FROM public.contracts
                WHERE request_id = v_request_id
                  AND accepted_at IS NOT NULL
            ) THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1010',
                    MESSAGE =
                    'Không được hủy sau khi khách chấp thuận hợp đồng.';
            END IF;

            -- Dùng parent mới của dòng đang cập nhật.
            IF v_request_id = NEW.request_id THEN
                v_parent_id := NEW.parent_request_id;
            ELSE
                SELECT parent_request_id
                INTO v_parent_id
                FROM public.transport_requests
                WHERE request_id = v_request_id;

                IF NOT FOUND THEN
                    RAISE EXCEPTION 'Không tìm thấy yêu cầu cha.';
                END IF;
            END IF;

            EXIT WHEN v_parent_id IS NULL;
            v_request_id := v_parent_id;
        END LOOP;
    END IF;

    RETURN NEW;
END;
$$;
