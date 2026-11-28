-- LOG-31. Forward-only; no fabricated historical milestones or coordinates.
ALTER TABLE public.gps_locations ADD COLUMN sample_id uuid;
CREATE UNIQUE INDEX uq_execution_gps_sample ON public.gps_locations(trip_id,sample_id) WHERE sample_id IS NOT NULL;
ALTER TABLE public.trips
 ADD COLUMN customer_completed_at timestamptz,
 ADD COLUMN work_completed_at timestamptz,
 ADD COLUMN work_end_latitude numeric(9,6),
 ADD COLUMN work_end_longitude numeric(9,6),
 ADD COLUMN work_end_address text,
 ADD COLUMN work_end_source text;
ALTER TABLE public.trip_stops ADD COLUMN skipped_no_cargo boolean NOT NULL DEFAULT false;
ALTER TABLE public.return_handovers
 ADD COLUMN arrived_at timestamptz,
 ADD COLUMN company_address text,
 ADD COLUMN company_latitude numeric(9,6),
 ADD COLUMN company_longitude numeric(9,6),
 ADD COLUMN location_source text;
CREATE UNIQUE INDEX uq_execution_company_handover ON public.return_handovers(trip_id) WHERE company_address IS NOT NULL;
CREATE INDEX ix_execution_work_completed ON public.trips(work_completed_at) WHERE work_completed_at IS NOT NULL;
CREATE INDEX ix_execution_gps_received ON public.gps_locations(trip_id,received_at DESC);
CREATE INDEX ix_execution_outbox_published ON public.gps_realtime_outbox(published_at) WHERE published_at IS NOT NULL;
ALTER TABLE public.trip_stops ADD CONSTRAINT ck_execution_skipped CHECK
 (NOT skipped_no_cargo OR (stop_type='DELIVERY' AND arrived_at IS NULL AND service_started_at IS NULL AND status='FAILED' AND completed_at IS NOT NULL));
ALTER TABLE public.trips ADD CONSTRAINT ck_execution_work_time CHECK
 (work_completed_at IS NULL OR (actual_start_at IS NOT NULL AND customer_completed_at IS NOT NULL
 AND work_completed_at>=customer_completed_at AND customer_completed_at>=actual_start_at));

CREATE FUNCTION public.guard_execution_result() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE v_stop public.trip_stops; v_received_weight numeric; v_delivered_weight numeric;
BEGIN
 SELECT * INTO v_stop FROM public.trip_stops WHERE trip_stop_id=CASE WHEN TG_OP='DELETE' THEN OLD.trip_stop_id ELSE NEW.trip_stop_id END;
 IF v_stop.status IN ('COMPLETED','PARTIAL','FAILED') THEN
  RAISE EXCEPTION USING ERRCODE='P3101',MESSAGE='Processed results cannot be reopened, edited or deleted.';
 END IF;
 IF TG_OP='DELETE' THEN RETURN OLD; END IF;
 IF NEW.result_status<>'PENDING' THEN
  IF NEW.actual_weight_kg IS NULL OR NEW.actual_weight_kg<0 OR NEW.actual_weight_kg>NEW.expected_weight_kg
   OR (NEW.actual_quantity=0)<>(NEW.actual_weight_kg=0) THEN
   RAISE EXCEPTION USING ERRCODE='P3102',MESSAGE='Actual quantity and weight are required and must agree.';
  END IF;
  IF v_stop.stop_type='DELIVERY' THEN
   SELECT r.actual_weight_kg INTO v_received_weight FROM public.stop_cargo_results r
    JOIN public.trip_stops s ON s.trip_stop_id=r.trip_stop_id
    WHERE s.trip_id=v_stop.trip_id AND s.stop_type='PICKUP' AND r.cargo_lot_id=NEW.cargo_lot_id;
   IF NEW.actual_weight_kg>COALESCE(v_received_weight,0) THEN
    RAISE EXCEPTION USING ERRCODE='P3102',MESSAGE='Delivered weight exceeds collected weight.';
   END IF;
  ELSE
   SELECT max(r.actual_weight_kg) INTO v_delivered_weight FROM public.stop_cargo_results r
    JOIN public.trip_stops s ON s.trip_stop_id=r.trip_stop_id
    WHERE s.trip_id=v_stop.trip_id AND s.stop_type='DELIVERY' AND r.cargo_lot_id=NEW.cargo_lot_id;
   IF NEW.actual_weight_kg<COALESCE(v_delivered_weight,0) THEN
    RAISE EXCEPTION USING ERRCODE='P3102',MESSAGE='Collected weight is already used by delivery.';
   END IF;
  END IF;
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_execution_result BEFORE INSERT OR UPDATE OR DELETE ON public.stop_cargo_results
 FOR EACH ROW EXECUTE FUNCTION public.guard_execution_result();

CREATE FUNCTION public.guard_execution_attachment() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE v_kind text; v_id bigint; v_frozen boolean;
BEGIN
 v_kind=CASE WHEN TG_OP='DELETE' THEN OLD.entity_type ELSE NEW.entity_type END;
 v_id=CASE WHEN TG_OP='DELETE' THEN OLD.entity_id ELSE NEW.entity_id END;
 IF TG_OP='UPDATE' AND (OLD.entity_type<>NEW.entity_type OR OLD.entity_id<>NEW.entity_id) THEN
  RAISE EXCEPTION USING ERRCODE='P3103',MESSAGE='Evidence cannot be relinked.';
 END IF;
 IF v_kind='TRIP_STOP' THEN
  SELECT status IN ('COMPLETED','PARTIAL','FAILED') INTO v_frozen FROM public.trip_stops WHERE trip_stop_id=v_id FOR UPDATE;
 ELSIF v_kind='RETURN_HANDOVER' THEN
  SELECT status<>'PENDING' INTO v_frozen FROM public.return_handovers WHERE return_handover_id=v_id FOR UPDATE;
 ELSE IF TG_OP='DELETE' THEN RETURN OLD; ELSE RETURN NEW; END IF;
 END IF;
 IF v_frozen IS NULL OR v_frozen THEN RAISE EXCEPTION USING ERRCODE='P3103',MESSAGE='Evidence target is missing or frozen.'; END IF;
 IF TG_OP='DELETE' THEN RETURN OLD; END IF;
 IF NEW.content_type NOT IN ('image/jpeg','image/png') OR NEW.file_size_bytes>5000000
  OR (SELECT count(*) FROM public.attachments a WHERE a.entity_type=v_kind AND a.entity_id=v_id AND a.attachment_id<>NEW.attachment_id)>=10
  OR (SELECT COALESCE(sum(a.file_size_bytes),0) FROM public.attachments a WHERE a.entity_type=v_kind AND a.entity_id=v_id AND a.attachment_id<>NEW.attachment_id)+NEW.file_size_bytes>10000000
 THEN RAISE EXCEPTION USING ERRCODE='P3103',MESSAGE='Evidence limits exceeded.'; END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_execution_attachment BEFORE INSERT OR UPDATE OR DELETE ON public.attachments
 FOR EACH ROW EXECUTE FUNCTION public.guard_execution_attachment();

CREATE FUNCTION public.guard_execution_stop() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF OLD.status IN ('COMPLETED','PARTIAL','FAILED') AND NEW IS DISTINCT FROM OLD THEN
  RAISE EXCEPTION USING ERRCODE='P3104',MESSAGE='Processed stop is immutable.';
 END IF;
 IF NEW.status IN ('COMPLETED','PARTIAL','FAILED') AND OLD.status NOT IN ('COMPLETED','PARTIAL','FAILED') THEN
  IF EXISTS(SELECT 1 FROM public.cargo_lots c JOIN public.trips t ON t.request_id=c.request_id
    WHERE t.trip_id=NEW.trip_id AND (CASE WHEN NEW.stop_type='PICKUP' THEN c.pickup_stop_id ELSE c.delivery_stop_id END)=NEW.request_stop_id
     AND NOT EXISTS(SELECT 1 FROM public.stop_cargo_results r WHERE r.trip_stop_id=NEW.trip_stop_id AND r.cargo_lot_id=c.cargo_lot_id AND r.result_status<>'PENDING'))
   OR (EXISTS(SELECT 1 FROM public.stop_cargo_results r WHERE r.trip_stop_id=NEW.trip_stop_id AND r.actual_quantity>0)
       AND NOT EXISTS(SELECT 1 FROM public.attachments a WHERE a.entity_type='TRIP_STOP' AND a.entity_id=NEW.trip_stop_id))
   OR (NEW.skipped_no_cargo AND EXISTS(SELECT 1 FROM public.stop_cargo_results r WHERE r.trip_stop_id=NEW.trip_stop_id AND (r.actual_quantity<>0 OR r.actual_weight_kg<>0)))
   THEN RAISE EXCEPTION USING ERRCODE='P3104',MESSAGE='Stop results or required evidence are incomplete.'; END IF;
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_execution_stop BEFORE UPDATE ON public.trip_stops FOR EACH ROW EXECUTE FUNCTION public.guard_execution_stop();

CREATE FUNCTION public.guard_work_completion() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE v_remaining numeric; v_handover public.return_handovers; v_last public.trip_stops;
BEGIN
 IF OLD.work_completed_at IS NOT NULL AND
  (NEW.work_completed_at,NEW.work_end_latitude,NEW.work_end_longitude,NEW.work_end_address,NEW.work_end_source,NEW.customer_completed_at)
   IS DISTINCT FROM (OLD.work_completed_at,OLD.work_end_latitude,OLD.work_end_longitude,OLD.work_end_address,OLD.work_end_source,OLD.customer_completed_at)
 THEN RAISE EXCEPTION USING ERRCODE='P3105',MESSAGE='Work completion evidence is immutable.'; END IF;
 IF NEW.work_completed_at IS NOT NULL AND OLD.work_completed_at IS NULL THEN
  IF NEW.work_completed_at>clock_timestamp() OR NEW.status<>'AWAITING_RECONCILIATION'
   OR NOT EXISTS(SELECT 1 FROM public.trip_stops s WHERE s.trip_id=NEW.trip_id)
   OR EXISTS(SELECT 1 FROM public.trip_stops s WHERE s.trip_id=NEW.trip_id AND (s.status NOT IN ('COMPLETED','PARTIAL','FAILED') OR s.completed_at IS NULL))
   OR EXISTS(SELECT 1 FROM public.request_stops rs WHERE rs.request_id=NEW.request_id AND NOT EXISTS(SELECT 1 FROM public.trip_stops s WHERE s.trip_id=NEW.trip_id AND s.request_stop_id=rs.request_stop_id))
  THEN RAISE EXCEPTION USING ERRCODE='P3105',MESSAGE='Work still has unresolved stops.'; END IF;
  SELECT COALESCE(sum(CASE WHEN s.stop_type='PICKUP' THEN r.actual_quantity ELSE -r.actual_quantity END),0)
   INTO v_remaining FROM public.stop_cargo_results r JOIN public.trip_stops s ON s.trip_stop_id=r.trip_stop_id WHERE s.trip_id=NEW.trip_id;
  IF v_remaining>0 THEN
   SELECT * INTO v_handover FROM public.return_handovers WHERE trip_id=NEW.trip_id AND company_address IS NOT NULL;
   IF v_handover.status NOT IN ('HANDED_OVER','CONFIRMED') OR v_handover.handed_over_at<>NEW.work_completed_at
     OR v_handover.arrived_at IS NULL OR v_handover.company_address IS DISTINCT FROM NEW.work_end_address
     OR v_handover.arrived_at>v_handover.handed_over_at
     OR v_handover.company_latitude IS DISTINCT FROM NEW.work_end_latitude OR v_handover.company_longitude IS DISTINCT FROM NEW.work_end_longitude
     OR NEW.work_end_source IS DISTINCT FROM (CASE WHEN v_handover.location_source IS NULL THEN NULL ELSE 'Company:'||v_handover.location_source END)
     OR (SELECT COALESCE(sum(quantity),0) FROM public.return_handover_items WHERE return_handover_id=v_handover.return_handover_id)<>v_remaining
     OR NOT EXISTS(SELECT 1 FROM public.attachments WHERE entity_type='RETURN_HANDOVER' AND entity_id=v_handover.return_handover_id)
   THEN RAISE EXCEPTION USING ERRCODE='P3105',MESSAGE='Company handover must finish before work ends.'; END IF;
  ELSE
   SELECT * INTO v_last FROM public.trip_stops WHERE trip_id=NEW.trip_id AND arrived_at IS NOT NULL AND NOT skipped_no_cargo ORDER BY actual_sequence DESC NULLS LAST LIMIT 1;
   IF v_last.trip_stop_id IS NULL OR NEW.work_end_latitude IS DISTINCT FROM v_last.latitude OR NEW.work_end_longitude IS DISTINCT FROM v_last.longitude
     OR NEW.work_end_source IS DISTINCT FROM 'TripStop:'||v_last.trip_stop_id
   THEN RAISE EXCEPTION USING ERRCODE='P3105',MESSAGE='End location must be the last recorded actual visit.'; END IF;
  END IF;
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_work_completion BEFORE UPDATE ON public.trips FOR EACH ROW EXECUTE FUNCTION public.guard_work_completion();

-- Preserve the historical LOG-30 validator for records without new work evidence.
ALTER FUNCTION public.has_actual_completion(bigint,bigint) RENAME TO has_actual_completion_log30;
CREATE FUNCTION public.has_actual_completion(p_trip bigint,p_driver bigint) RETURNS boolean LANGUAGE sql STABLE AS $$
 SELECT CASE WHEN t.work_completed_at IS NULL THEN public.has_actual_completion_log30(p_trip,p_driver)
 ELSE t.actual_start_at IS NOT NULL AND t.work_completed_at>=t.actual_start_at AND t.work_completed_at<=CURRENT_TIMESTAMP
  AND t.work_end_latitude BETWEEN -90 AND 90 AND t.work_end_longitude BETWEEN -180 AND 180
  AND t.work_end_source IS NOT NULL
  AND (SELECT count(*) FROM public.trip_assignments a WHERE a.trip_id=t.trip_id
    AND a.started_at>=a.assigned_at AND a.started_at<=t.work_completed_at AND a.ended_at=t.work_completed_at)=1
  AND EXISTS(SELECT 1 FROM public.trip_assignments a WHERE a.trip_id=t.trip_id AND a.driver_id=p_driver
    AND a.started_at>=a.assigned_at AND a.started_at<=t.work_completed_at AND a.ended_at=t.work_completed_at)
  AND NOT EXISTS(SELECT 1 FROM public.trip_stops s WHERE s.trip_id=t.trip_id AND (s.status NOT IN ('COMPLETED','PARTIAL','FAILED') OR s.completed_at IS NULL))
 END FROM public.trips t WHERE t.trip_id=p_trip;
$$;
CREATE TRIGGER trg_lock_work_execution BEFORE UPDATE OF work_completed_at,work_end_latitude,work_end_longitude ON public.trips
 FOR EACH ROW EXECUTE FUNCTION public.lock_execution_evidence_drivers();

CREATE FUNCTION public.guard_company_handover() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF OLD.company_address IS NULL THEN IF TG_OP='DELETE' THEN RETURN OLD; ELSE RETURN NEW; END IF; END IF;
 IF TG_OP='DELETE' THEN RAISE EXCEPTION USING ERRCODE='P3103',MESSAGE='Company handover history cannot be deleted.'; END IF;
 IF (NEW.arrived_at,NEW.company_address,NEW.company_latitude,NEW.company_longitude,NEW.location_source)
  IS DISTINCT FROM (OLD.arrived_at,OLD.company_address,OLD.company_latitude,OLD.company_longitude,OLD.location_source)
  OR (OLD.status IN ('HANDED_OVER','CONFIRMED') AND NEW.status NOT IN ('HANDED_OVER','CONFIRMED'))
 THEN RAISE EXCEPTION USING ERRCODE='P3103',MESSAGE='Recorded company location and arrival are immutable.'; END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_company_handover BEFORE UPDATE OR DELETE ON public.return_handovers
 FOR EACH ROW EXECUTE FUNCTION public.guard_company_handover();
CREATE FUNCTION public.guard_company_handover_items() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE v_id bigint;
BEGIN
 v_id=CASE WHEN TG_OP='DELETE' THEN OLD.return_handover_id ELSE NEW.return_handover_id END;
 IF EXISTS(SELECT 1 FROM public.return_handovers WHERE return_handover_id=v_id AND company_address IS NOT NULL AND status<>'PENDING')
 THEN RAISE EXCEPTION USING ERRCODE='P3103',MESSAGE='Handed-over company quantities are immutable.'; END IF;
 IF TG_OP='DELETE' THEN RETURN OLD; ELSE RETURN NEW; END IF;
END $$;
CREATE TRIGGER trg_company_handover_items BEFORE INSERT OR UPDATE OR DELETE ON public.return_handover_items
 FOR EACH ROW EXECUTE FUNCTION public.guard_company_handover_items();
