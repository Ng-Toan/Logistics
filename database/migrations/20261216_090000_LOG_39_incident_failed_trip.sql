-- LOG-39: explicit administrative termination; never infer failure from an incident.
-- Failure timestamps are distinct from customer/work completion and carry no location claim.
ALTER TABLE public.trips
 ADD COLUMN failed_at timestamptz,
 ADD COLUMN failed_by_account_id bigint REFERENCES public.accounts(account_id) ON DELETE RESTRICT,
 ADD COLUMN failure_incident_id bigint REFERENCES public.incidents(incident_id) ON DELETE RESTRICT,
 DROP CONSTRAINT trips_status_check;
ALTER TABLE public.trips ADD CONSTRAINT trips_status_check CHECK
 (((status)::text = ANY ((ARRAY['WAITING_ASSIGNMENT'::character varying, 'ASSIGNED'::character varying, 'IN_PROGRESS'::character varying, 'PAUSED'::character varying, 'AWAITING_RECONCILIATION'::character varying, 'COMPLETED'::character varying, 'FAILED'::character varying])::text[])));
ALTER TABLE public.trips ADD CONSTRAINT ck_trip_failure CHECK (
 (status<>'FAILED' AND failed_at IS NULL AND failed_by_account_id IS NULL AND failure_incident_id IS NULL)
 OR (status='FAILED' AND failed_at IS NOT NULL AND failed_by_account_id IS NOT NULL AND failure_incident_id IS NOT NULL
  AND actual_start_at IS NOT NULL AND failed_at>=actual_start_at AND work_completed_at IS NULL AND completed_at IS NULL));

CREATE FUNCTION public.log39_failure_guard() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF TG_OP='INSERT' THEN
  IF NEW.status='FAILED' THEN RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Failure requires an existing in-progress trip.'; END IF;
  RETURN NEW;
 END IF;
 IF OLD.status='FAILED' THEN
  IF (to_jsonb(NEW)-ARRAY['row_version','updated_at','current_driver_id'])
    IS DISTINCT FROM (to_jsonb(OLD)-ARRAY['row_version','updated_at','current_driver_id'])
    OR NEW.current_driver_id IS NOT NULL THEN
   RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Failed trip termination is immutable; use separate handover evidence.';
  END IF;
 ELSIF NEW.status='FAILED' THEN
  IF OLD.status<>'IN_PROGRESS' OR OLD.actual_start_at IS NULL OR OLD.work_completed_at IS NOT NULL OR OLD.completed_at IS NOT NULL
    OR NEW.failed_at>clock_timestamp() OR NEW.failed_at<OLD.actual_start_at
    OR NOT EXISTS(SELECT 1 FROM public.accounts WHERE account_id=NEW.failed_by_account_id AND role='ADMIN' AND status='ACTIVE' AND NOT must_change_password)
    OR NOT EXISTS(SELECT 1 FROM public.incidents WHERE incident_id=NEW.failure_incident_id AND trip_id=OLD.trip_id AND continuation_status='CANNOT_CONTINUE')
    OR (SELECT count(*) FROM public.trip_assignments WHERE trip_id=OLD.trip_id AND driver_id=OLD.current_driver_id AND is_current AND started_at IS NOT NULL AND ended_at IS NULL)<>1
    OR (NEW.actual_start_at,NEW.customer_completed_at,NEW.work_completed_at,NEW.completed_at)
      IS DISTINCT FROM (OLD.actual_start_at,OLD.customer_completed_at,OLD.work_completed_at,OLD.completed_at) THEN
   RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Failure requires Admin, current started assignment and same-trip CANNOT_CONTINUE incident.';
  END IF;
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_log39_failure BEFORE INSERT OR UPDATE ON public.trips FOR EACH ROW EXECUTE FUNCTION public.log39_failure_guard();

CREATE FUNCTION public.log39_assignment_guard() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE t public.trips;
BEGIN
 SELECT * INTO t FROM public.trips WHERE trip_id=NEW.trip_id FOR UPDATE;
 IF t.status='FAILED' AND (NEW.is_current OR NEW.started_at IS NULL OR NEW.ended_at IS DISTINCT FROM t.failed_at
   OR TG_OP='INSERT') THEN RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Failed trips cannot be assigned or reopened.'; END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_log39_assignment BEFORE INSERT OR UPDATE ON public.trip_assignments FOR EACH ROW EXECUTE FUNCTION public.log39_assignment_guard();

-- A failure must end its assignment in the same transaction, including direct SQL writes.
CREATE FUNCTION public.log39_failure_assignment_final() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF EXISTS(SELECT 1 FROM public.trips t WHERE t.trip_id=NEW.trip_id AND t.status='FAILED'
    AND (t.current_driver_id IS NOT NULL OR EXISTS(SELECT 1 FROM public.trip_assignments a WHERE a.trip_id=t.trip_id AND a.is_current)
     OR (SELECT count(*) FROM public.trip_assignments a WHERE a.trip_id=t.trip_id AND a.started_at IS NOT NULL AND a.ended_at=t.failed_at)<>1)) THEN
  RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Failed trip must end exactly its performing assignment.';
 END IF;
 RETURN NULL;
END $$;
CREATE CONSTRAINT TRIGGER trg_log39_failure_assignment_final AFTER UPDATE ON public.trips
 DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION public.log39_failure_assignment_final();

CREATE FUNCTION public.log39_stop_guard() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE id bigint;
BEGIN
 IF TG_TABLE_NAME='trip_stops' THEN id:=NEW.trip_id;
 ELSE SELECT trip_id INTO id FROM public.trip_stops WHERE trip_stop_id=NEW.trip_stop_id; END IF;
 PERFORM 1 FROM public.trips WHERE trip_id=id FOR UPDATE;
 IF EXISTS(SELECT 1 FROM public.trips WHERE trip_id=id AND status='FAILED') THEN
  RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Failed trips do not accept further pickup or delivery results.';
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_log39_stop BEFORE INSERT OR UPDATE ON public.trip_stops FOR EACH ROW EXECUTE FUNCTION public.log39_stop_guard();
CREATE TRIGGER trg_log39_result BEFORE INSERT OR UPDATE ON public.stop_cargo_results FOR EACH ROW EXECUTE FUNCTION public.log39_stop_guard();

CREATE FUNCTION public.log39_incident_basis_guard() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF EXISTS(SELECT 1 FROM public.trips WHERE failure_incident_id=OLD.incident_id)
  AND (NEW.trip_id,NEW.continuation_status) IS DISTINCT FROM (OLD.trip_id,OLD.continuation_status) THEN
  RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='The failure incident basis cannot be changed.';
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_log39_incident_basis BEFORE UPDATE ON public.incidents FOR EACH ROW EXECUTE FUNCTION public.log39_incident_basis_guard();

-- Valid administrative failure is operational termination, not evidence of delivery.
-- Remaining onboard cargo must still pass the existing company handover/confirmation.
CREATE FUNCTION public.log39_failed_operations_done(p_trip bigint) RETURNS boolean LANGUAGE sql STABLE AS $$
 SELECT t.status='FAILED' AND t.failed_at>=t.actual_start_at AND t.failed_at<=clock_timestamp()
  AND t.failed_by_account_id IS NOT NULL AND t.failure_incident_id IS NOT NULL AND t.current_driver_id IS NULL
  AND NOT EXISTS(SELECT 1 FROM public.trip_assignments a WHERE a.trip_id=t.trip_id AND a.is_current)
  AND NOT EXISTS(SELECT 1 FROM public.cargo_lots c WHERE c.request_id=t.request_id AND (
    (SELECT COALESCE(sum(CASE WHEN s.stop_type='PICKUP' THEN r.actual_quantity ELSE -r.actual_quantity END),0)
      FROM public.stop_cargo_results r JOIN public.trip_stops s USING(trip_stop_id) WHERE s.trip_id=t.trip_id AND r.cargo_lot_id=c.cargo_lot_id)
      <> (SELECT COALESCE(sum(i.quantity),0) FROM public.return_handover_items i JOIN public.return_handovers h USING(return_handover_id)
          WHERE h.trip_id=t.trip_id AND h.status='CONFIRMED' AND h.confirmed_at IS NOT NULL AND i.cargo_lot_id=c.cargo_lot_id)
    OR (SELECT COALESCE(sum(CASE WHEN s.stop_type='PICKUP' THEN r.actual_weight_kg ELSE -r.actual_weight_kg END),0)
      FROM public.stop_cargo_results r JOIN public.trip_stops s USING(trip_stop_id) WHERE s.trip_id=t.trip_id AND r.cargo_lot_id=c.cargo_lot_id)
      <> (SELECT COALESCE(sum(public.log33_source_weight(i.return_handover_item_id)),0) FROM public.return_handover_items i JOIN public.return_handovers h USING(return_handover_id)
          WHERE h.trip_id=t.trip_id AND h.status='CONFIRMED' AND h.confirmed_at IS NOT NULL AND i.cargo_lot_id=c.cargo_lot_id)))
 FROM public.trips t WHERE t.trip_id=p_trip;
$$;

-- Extend the shared fulfillment evidence calculator; preserve its lineage and balance checks.
CREATE OR REPLACE FUNCTION public.log33_fulfillment_evidence(p_requests bigint[]) RETURNS TABLE(request_id bigint,payload jsonb)
LANGUAGE sql VOLATILE AS $$
 WITH RECURSIVE
 selected AS (SELECT r.* FROM public.transport_requests r WHERE r.request_id=ANY(p_requests)),
 up AS (
  SELECT r.request_id AS selected_id,r.request_id,r.parent_request_id,r.request_type,r.customer_id,
   r.customer_id AS owner,ARRAY[r.request_id] AS path,false AS cycle FROM selected r
  UNION ALL
  SELECT u.selected_id,r.request_id,r.parent_request_id,r.request_type,r.customer_id,u.owner,u.path||r.request_id,r.request_id=ANY(u.path)
  FROM up u JOIN public.transport_requests r ON r.request_id=u.parent_request_id WHERE NOT u.cycle
 ), resolved AS (
  SELECT selected_id,CASE WHEN bool_or(cycle OR customer_id<>owner OR (request_type='NORMAL' AND parent_request_id IS NOT NULL)
    OR (request_type='REDELIVERY' AND parent_request_id IS NULL)) THEN NULL
   ELSE min(request_id) FILTER(WHERE request_type='NORMAL' AND parent_request_id IS NULL) END AS root_id
  FROM up GROUP BY selected_id
 ), roots AS (SELECT DISTINCT root_id FROM resolved WHERE root_id IS NOT NULL),
 family AS (
  SELECT root_id,root_id AS id FROM roots
  UNION
  SELECT f.root_id,r.request_id FROM family f JOIN public.transport_requests r ON r.parent_request_id=f.id
 ), family_rows AS MATERIALIZED (
  SELECT f.root_id,r.*,t.trip_id,t.trip_code,t.status AS trip_status,t.actual_start_at,t.work_completed_at,
   t.completed_at,t.completed_by_account_id,t.row_version AS trip_version,
   (t.status='ASSIGNED' AND t.actual_start_at IS NULL AND EXISTS(SELECT 1 FROM public.trip_assignments a WHERE a.trip_id=t.trip_id AND a.driver_id=t.current_driver_id AND a.is_current AND a.started_at IS NULL AND a.ended_at IS NULL AND a.unassigned_at IS NULL)) AS dispatched,
   (t.actual_start_at IS NOT NULL OR t.work_completed_at IS NOT NULL OR EXISTS(
     SELECT 1 FROM public.trip_assignments a WHERE a.trip_id=t.trip_id AND a.started_at IS NOT NULL)
    OR EXISTS(SELECT 1 FROM public.stop_cargo_results v JOIN public.trip_stops s USING(trip_stop_id)
     WHERE s.trip_id=t.trip_id AND v.result_status<>'PENDING')) AS has_work
  FROM family f JOIN public.transport_requests r ON r.request_id=f.id LEFT JOIN public.trips t USING(request_id)
 ), effective AS MATERIALIZED (
  SELECT * FROM family_rows WHERE (deleted_at IS NULL AND status<>'CANCELLED') OR has_work
 ), lots AS MATERIALIZED (
  SELECT c.*,f.root_id,f.actual_start_at,f.trip_id,f.trip_status FROM public.cargo_lots c JOIN effective f USING(request_id)
 ), evidence AS MATERIALIZED (
  SELECT c.cargo_lot_id,
   COALESCE(sum(v.actual_quantity) FILTER(WHERE s.stop_type='PICKUP' AND s.request_stop_id=c.pickup_stop_id
    AND s.status IN('COMPLETED','PARTIAL','FAILED') AND s.completed_at IS NOT NULL AND v.result_status<>'PENDING'
    AND v.expected_quantity=c.quantity AND v.expected_weight_kg=c.weight_kg),0) AS picked_q,
   COALESCE(sum(v.actual_weight_kg) FILTER(WHERE s.stop_type='PICKUP' AND s.request_stop_id=c.pickup_stop_id
    AND s.status IN('COMPLETED','PARTIAL','FAILED') AND s.completed_at IS NOT NULL AND v.result_status<>'PENDING'
    AND v.expected_quantity=c.quantity AND v.expected_weight_kg=c.weight_kg),0) AS picked_w,
   COALESCE(sum(v.actual_quantity) FILTER(WHERE s.stop_type='DELIVERY' AND s.request_stop_id=c.delivery_stop_id
    AND s.status IN('COMPLETED','PARTIAL','FAILED') AND s.completed_at IS NOT NULL AND v.result_status<>'PENDING'
    AND v.expected_quantity=c.quantity AND v.expected_weight_kg=c.weight_kg),0) AS delivered_q,
   COALESCE(sum(v.actual_weight_kg) FILTER(WHERE s.stop_type='DELIVERY' AND s.request_stop_id=c.delivery_stop_id
    AND s.status IN('COMPLETED','PARTIAL','FAILED') AND s.completed_at IS NOT NULL AND v.result_status<>'PENDING'
    AND v.expected_quantity=c.quantity AND v.expected_weight_kg=c.weight_kg),0) AS delivered_w,
   count(*) FILTER(WHERE s.stop_type='DELIVERY' AND s.request_stop_id=c.delivery_stop_id AND s.completed_at IS NOT NULL
    AND s.status IN('COMPLETED','PARTIAL','FAILED') AND v.result_status<>'PENDING'
    AND v.actual_quantity IS NOT NULL AND v.actual_weight_kg IS NOT NULL AND v.expected_quantity=c.quantity AND v.expected_weight_kg=c.weight_kg) AS delivery_count,
   count(*) FILTER(WHERE s.stop_type='PICKUP' AND s.request_stop_id=c.pickup_stop_id AND s.completed_at IS NOT NULL
    AND s.status IN('COMPLETED','PARTIAL','FAILED') AND v.result_status<>'PENDING' AND v.actual_quantity IS NOT NULL
    AND v.actual_weight_kg IS NOT NULL AND v.expected_quantity=c.quantity AND v.expected_weight_kg=c.weight_kg) AS pickup_count,
   COALESCE(bool_or(s.status IN('COMPLETED','PARTIAL','FAILED') AND (v.stop_cargo_result_id IS NULL
    OR v.result_status='PENDING' OR v.actual_quantity IS NULL OR v.actual_weight_kg IS NULL OR s.completed_at IS NULL
    OR v.expected_quantity<>c.quantity OR v.expected_weight_kg<>c.weight_kg OR v.actual_quantity<0 OR v.actual_weight_kg<0 OR ((v.actual_quantity=0)<>(v.actual_weight_kg=0))
    OR v.actual_quantity>c.quantity OR v.actual_weight_kg>c.weight_kg)),false) AS bad
  FROM lots c LEFT JOIN public.trip_stops s ON s.trip_id=c.trip_id AND s.request_stop_id IN(c.pickup_stop_id,c.delivery_stop_id)
  LEFT JOIN public.stop_cargo_results v ON v.trip_stop_id=s.trip_stop_id AND v.cargo_lot_id=c.cargo_lot_id GROUP BY c.cargo_lot_id
 ), warehouse AS MATERIALIZED (
  SELECT i.cargo_lot_id,sum(i.quantity) AS q,COALESCE(sum(public.log33_source_weight(i.return_handover_item_id)),0) AS w,
   bool_or(public.log33_source_weight(i.return_handover_item_id) IS NULL) AS unknown_weight
  FROM public.return_handover_items i JOIN public.return_handovers h USING(return_handover_id) JOIN lots c USING(cargo_lot_id)
  WHERE h.trip_id=c.trip_id AND h.status IN('HANDED_OVER','CONFIRMED') AND h.handed_over_at IS NOT NULL GROUP BY i.cargo_lot_id
 ), claims AS MATERIALIZED (
  SELECT origin_cargo_lot_id,
   COALESCE(sum(quantity) FILTER(WHERE supplement_source='UNCOLLECTED'),0) AS uq,
   COALESCE(sum(weight_kg) FILTER(WHERE supplement_source='UNCOLLECTED'),0) AS uw,
   COALESCE(sum(quantity) FILTER(WHERE supplement_source='WAREHOUSE_RETURN'),0) AS wq,
   COALESCE(sum(weight_kg) FILTER(WHERE supplement_source='WAREHOUSE_RETURN'),0) AS ww
  FROM lots WHERE origin_cargo_lot_id IS NOT NULL GROUP BY origin_cargo_lot_id
 ), anchors AS (
  SELECT c.* FROM lots c WHERE c.request_id=c.root_id OR c.request_id=ANY(p_requests)
 ), paths AS (
  SELECT a.request_id AS scope_id,a.cargo_lot_id AS anchor,a.cargo_lot_id AS id,ARRAY[a.cargo_lot_id] AS path,false AS cycle,
   COALESCE(a.supplement_source='WAREHOUSE_RETURN',false) AS pickup_depot FROM anchors a
  UNION ALL
  SELECT p.scope_id,p.anchor,c.cargo_lot_id,p.path||c.cargo_lot_id,c.cargo_lot_id=ANY(p.path),
   COALESCE(c.supplement_source='WAREHOUSE_RETURN' OR (c.supplement_source='UNCOLLECTED' AND p.pickup_depot),false)
  FROM paths p JOIN lots c ON c.origin_cargo_lot_id=p.id WHERE NOT p.cycle
 ), lot_sources AS (
  SELECT p.id,bool_or(p.pickup_depot) AS pickup_depot FROM paths p JOIN lots c ON c.cargo_lot_id=p.id
  WHERE p.scope_id=c.root_id GROUP BY p.id
 ), quantities AS MATERIALIZED (
  SELECT p.scope_id,p.anchor,
   sum(e.delivered_q) AS dq,sum(e.delivered_w) AS dw,
   sum(CASE WHEN c.request_id=c.root_id OR ((e.pickup_count=1 OR c.trip_status='FAILED') AND NOT src.pickup_depot) THEN c.quantity-e.picked_q-COALESCE(o.uq,0) ELSE 0 END) AS uq,
   sum(CASE WHEN c.request_id=c.root_id OR ((e.pickup_count=1 OR c.trip_status='FAILED') AND NOT src.pickup_depot) THEN c.weight_kg-e.picked_w-COALESCE(o.uw,0) ELSE 0 END) AS uw,
   sum(e.picked_q-e.delivered_q-COALESCE(w.q,0)) AS vq,sum(e.picked_w-e.delivered_w-COALESCE(w.w,0)) AS vw,
   sum(COALESCE(w.q,0)-COALESCE(o.wq,0)+CASE WHEN c.request_id<>c.root_id AND (e.pickup_count=1 OR c.trip_status='FAILED') AND src.pickup_depot THEN c.quantity-e.picked_q-COALESCE(o.uq,0) ELSE 0 END) AS wq,
   sum(COALESCE(w.w,0)-COALESCE(o.ww,0)+CASE WHEN c.request_id<>c.root_id AND (e.pickup_count=1 OR c.trip_status='FAILED') AND src.pickup_depot THEN c.weight_kg-e.picked_w-COALESCE(o.uw,0) ELSE 0 END) AS ww,
   sum(CASE WHEN c.request_id<>c.root_id AND e.pickup_count=0 AND c.trip_status IS DISTINCT FROM 'FAILED' THEN c.quantity-COALESCE(o.uq,0) ELSE 0 END) AS oq,
   sum(CASE WHEN c.request_id<>c.root_id AND e.pickup_count=0 AND c.trip_status IS DISTINCT FROM 'FAILED' THEN c.weight_kg-COALESCE(o.uw,0) ELSE 0 END) AS ow,
   bool_or(p.cycle OR e.bad OR e.delivery_count>1 OR e.pickup_count>1 OR COALESCE(w.unknown_weight,false)) AS bad
  FROM paths p JOIN lots c ON c.cargo_lot_id=p.id JOIN evidence e USING(cargo_lot_id) JOIN lot_sources src ON src.id=c.cargo_lot_id
  LEFT JOIN warehouse w USING(cargo_lot_id) LEFT JOIN claims o ON o.origin_cargo_lot_id=c.cargo_lot_id GROUP BY p.scope_id,p.anchor
 ), lines AS MATERIALIZED (
  SELECT a.request_id AS scope_id,a.cargo_lot_id,
   q.bad OR q.dq>a.quantity OR q.dw>a.weight_kg OR ((a.quantity-q.dq=0)<>(a.weight_kg-q.dw=0))
    OR ((q.uq=0)<>(q.uw=0)) OR ((q.vq=0)<>(q.vw=0)) OR ((q.wq=0)<>(q.ww=0)) OR ((q.oq=0)<>(q.ow=0))
    OR least(q.uq,q.uw,q.vq,q.vw,q.wq,q.ww,q.oq,q.ow)<0
    OR q.uq+q.vq+q.wq+q.oq<>a.quantity-q.dq OR q.uw+q.vw+q.ww+q.ow<>a.weight_kg-q.dw AS bad,
   q.dq=a.quantity AND q.dw=a.weight_kg AS done,
   jsonb_build_object('lotId',a.cargo_lot_id,'cargoCode',a.cargo_code,'cargoName',a.cargo_name,'unit',a.unit,
    'quantity',a.quantity,'weightKg',a.weight_kg,'deliveredQuantity',q.dq,'deliveredWeightKg',q.dw,
    'remainingQuantity',a.quantity-q.dq,'remainingWeightKg',a.weight_kg-q.dw,
    'uncollectedQuantity',q.uq,'uncollectedWeightKg',q.uw,'onVehicleQuantity',q.vq,'onVehicleWeightKg',q.vw,
    'atWarehouseQuantity',q.wq,'atWarehouseWeightKg',q.ww,'organizedQuantity',q.oq,'organizedWeightKg',q.ow) AS item
  FROM anchors a JOIN quantities q ON q.scope_id=a.request_id AND q.anchor=a.cargo_lot_id
 ), line_summary AS (
  SELECT scope_id,bool_and(done) AS done,bool_or(bad) AS bad,jsonb_agg(item ORDER BY cargo_lot_id) AS items FROM lines GROUP BY scope_id
 ), request_paths AS (
  SELECT r.request_id AS scope_id,r.request_id AS id FROM effective r WHERE r.request_id=r.root_id OR r.request_id=ANY(p_requests)
  UNION
  SELECT p.scope_id,r.request_id FROM request_paths p JOIN effective r ON r.parent_request_id=p.id
 ), trip_outcomes AS (
  SELECT c.request_id,
   CASE WHEN bool_or(e.delivered_q>0 OR e.delivered_w>0) AND NOT bool_and(e.delivered_q=c.quantity AND e.delivered_w=c.weight_kg) THEN 'Partial' WHEN count(*)=0 OR bool_or(e.delivery_count<>1 OR e.bad) THEN CASE WHEN bool_and(c.trip_status='FAILED') THEN 'None' ELSE 'Unknown' END
    WHEN bool_and(e.delivered_q=c.quantity AND e.delivered_w=c.weight_kg) THEN 'Full'
    WHEN bool_or(e.delivered_q>0 OR e.delivered_w>0) THEN 'Partial' ELSE 'None' END AS outcome
  FROM lots c JOIN evidence e USING(cargo_lot_id) GROUP BY c.request_id
 ), trip_facts AS MATERIALIZED (
  SELECT r.*,
   (r.trip_status='COMPLETED' AND r.actual_start_at IS NOT NULL AND r.work_completed_at IS NOT NULL
    AND r.completed_at>=r.work_completed_at AND r.completed_by_account_id IS NOT NULL
    AND cardinality(public.log33_trip_issues(r.trip_id))=0 AND cardinality(public.log33_remainder_issues(r.trip_id))=0 OR public.log39_failed_operations_done(r.trip_id)) AS operationally_done,
   COALESCE(o.outcome,'Unknown') AS outcome
  FROM effective r LEFT JOIN trip_outcomes o USING(request_id)
 ), operations AS (
  SELECT p.scope_id,bool_or(r.actual_start_at IS NOT NULL) AS started,bool_or(COALESCE(r.dispatched,false)) AS dispatched,
   count(r.trip_id)>0 AND bool_and(COALESCE(r.operationally_done,false)) FILTER(WHERE r.trip_id IS NOT NULL) AS done
  FROM request_paths p JOIN trip_facts r ON r.request_id=p.id GROUP BY p.scope_id
 ), warehouse_manifests AS MATERIALIZED (
  SELECT DISTINCT root_id,request_id FROM lots WHERE supplement_source='WAREHOUSE_RETURN'
 ), warehouse_checks AS MATERIALIZED (
  SELECT root_id,request_id,public.log33_warehouse_manifest_ready(request_id) AS valid FROM warehouse_manifests
 ), family_issues AS (
  SELECT x.root_id,ARRAY_REMOVE(ARRAY[
   CASE WHEN EXISTS(SELECT 1 FROM effective f JOIN public.transport_requests root ON root.request_id=f.root_id
    WHERE f.root_id=x.root_id AND (f.customer_id<>root.customer_id OR (f.request_id<>f.root_id AND f.request_type<>'REDELIVERY')
     OR f.deleted_at IS NOT NULL OR f.status='CANCELLED' OR (f.has_work AND f.actual_start_at IS NULL))) THEN 'InvalidRequestHistory' END,
   CASE WHEN EXISTS(SELECT 1 FROM lots c JOIN effective f USING(request_id) LEFT JOIN public.cargo_lots o ON o.cargo_lot_id=c.origin_cargo_lot_id
    WHERE c.root_id=x.root_id AND (c.quantity<=0 OR c.weight_kg<=0
     OR (c.request_id=c.root_id AND (c.origin_cargo_lot_id IS NOT NULL OR c.supplement_source IS NOT NULL))
     OR (c.request_id<>c.root_id AND (o.cargo_lot_id IS NULL OR o.request_id IS DISTINCT FROM f.parent_request_id
      OR c.unit IS DISTINCT FROM o.unit OR c.supplement_source IS NULL
      OR NOT EXISTS(SELECT 1 FROM public.request_stops d JOIN public.request_stops old_d ON old_d.request_stop_id=o.delivery_stop_id
       WHERE d.request_stop_id=c.delivery_stop_id AND d.request_id=c.request_id AND d.stop_type='DELIVERY'
        AND (d.address,d.latitude,d.longitude) IS NOT DISTINCT FROM (old_d.address,old_d.latitude,old_d.longitude))
      OR (c.supplement_source='UNCOLLECTED' AND NOT EXISTS(SELECT 1 FROM public.request_stops p JOIN public.request_stops old_p ON old_p.request_stop_id=o.pickup_stop_id
       WHERE p.request_stop_id=c.pickup_stop_id AND p.request_id=c.request_id AND p.stop_type='PICKUP'
        AND (p.address,p.latitude,p.longitude) IS NOT DISTINCT FROM (old_p.address,old_p.latitude,old_p.longitude)))
      OR NOT EXISTS(SELECT 1 FROM paths p WHERE p.id=c.cargo_lot_id AND p.scope_id=c.root_id))))) THEN 'InvalidCargoLineage' END,
   CASE WHEN EXISTS(SELECT 1 FROM lots o JOIN public.cargo_lots c ON c.origin_cargo_lot_id=o.cargo_lot_id
    JOIN public.transport_requests r ON r.request_id=c.request_id WHERE o.root_id=x.root_id AND r.deleted_at IS NULL AND r.status<>'CANCELLED'
     AND NOT EXISTS(SELECT 1 FROM family f WHERE f.root_id=x.root_id AND f.id=r.request_id)) THEN 'CrossFamilyCargo' END,
   CASE WHEN EXISTS(SELECT 1 FROM warehouse_checks c WHERE c.root_id=x.root_id AND NOT c.valid) THEN 'WarehouseSourceNeedsReview' END,
   CASE WHEN EXISTS(SELECT 1 FROM lots c JOIN evidence e USING(cargo_lot_id) JOIN claims o ON o.origin_cargo_lot_id=c.cargo_lot_id
    WHERE c.root_id=x.root_id AND (o.uq>c.quantity-e.picked_q OR o.uw>c.weight_kg-e.picked_w
     OR ((o.uq>0 OR o.uw>0) AND c.trip_status IS DISTINCT FROM 'FAILED' AND (NOT EXISTS(SELECT 1 FROM public.trip_stops s JOIN public.stop_cargo_results v USING(trip_stop_id)
       WHERE s.trip_id=c.trip_id AND s.request_stop_id=c.pickup_stop_id AND s.stop_type='PICKUP'
        AND s.status IN('COMPLETED','PARTIAL','FAILED') AND s.completed_at IS NOT NULL AND v.cargo_lot_id=c.cargo_lot_id AND v.result_status<>'PENDING')
      OR EXISTS(SELECT 1 FROM public.trip_stops s WHERE s.trip_id=c.trip_id AND s.stop_type='PICKUP' AND s.status NOT IN('COMPLETED','PARTIAL','FAILED')))))) THEN 'UncollectedSourceNeedsReview' END,
   CASE WHEN EXISTS(SELECT 1 FROM effective f JOIN public.trip_stops s ON s.trip_id=f.trip_id
    JOIN public.stop_cargo_results v USING(trip_stop_id) JOIN public.cargo_lots c USING(cargo_lot_id)
    WHERE f.root_id=x.root_id AND (c.request_id<>f.request_id OR s.request_stop_id IS DISTINCT FROM CASE WHEN s.stop_type='PICKUP' THEN c.pickup_stop_id ELSE c.delivery_stop_id END))
    OR EXISTS(SELECT 1 FROM effective f JOIN public.return_handovers h ON h.trip_id=f.trip_id JOIN public.return_handover_items i USING(return_handover_id)
     JOIN public.cargo_lots c USING(cargo_lot_id) WHERE f.root_id=x.root_id AND c.request_id<>f.request_id) THEN 'InvalidExecutionEvidence' END,
   CASE WHEN EXISTS(SELECT 1 FROM lines l WHERE l.scope_id=x.root_id AND l.bad)
    OR (NOT EXISTS(SELECT 1 FROM lines l WHERE l.scope_id=x.root_id) AND EXISTS(SELECT 1 FROM effective r WHERE r.request_id=x.root_id AND r.status IN('READY_FOR_DISPATCH','DISPATCHED','IN_PROGRESS','COMPLETED','CLOSED'))) THEN 'QuantityWeightEvidenceNeedsReview' END,
   CASE WHEN EXISTS(SELECT 1 FROM trip_facts t WHERE t.root_id=x.root_id AND t.trip_status='COMPLETED' AND NOT COALESCE(t.operationally_done,false)) THEN 'OperationalHistoryNeedsReview' END
  ],NULL) AS issues FROM roots x
 ), execution_json AS (
  SELECT r.root_id,jsonb_agg(jsonb_build_object('requestId',r.request_id,'requestCode',r.request_code,'requestStatus',r.status,
   'isSupplement',r.request_id<>r.root_id,'tripId',r.trip_id,'tripCode',r.trip_code,'tripStatus',r.trip_status,'deliveryOutcome',COALESCE(t.outcome,'Unknown'),
   'started',r.actual_start_at IS NOT NULL,'operationallyCompleted',COALESCE(t.operationally_done,false)) ORDER BY r.request_id) AS items
  FROM family_rows r LEFT JOIN trip_facts t ON t.request_id=r.request_id GROUP BY r.root_id
 ), basis AS (
  SELECT f.root_id,md5(string_agg(concat_ws(':',f.request_id,f.row_version,f.trip_id,f.trip_version),',' ORDER BY f.request_id)) AS revision
  FROM family_rows f GROUP BY f.root_id
 )
 SELECT s.request_id,jsonb_build_object('requestId',s.request_id,'requestStatus',s.status,'requestRowVersion',s.row_version,'rootRequestId',r.root_id,
  'rootRequestCode',root.request_code,'rootStatus',root.status,'rootRowVersion',COALESCE(root.row_version,0),
  'scopeStarted',COALESCE(so.started,false),'rootStarted',COALESCE(ro.started,false),
  'scopeDispatched',COALESCE(so.dispatched,false),'rootDispatched',COALESCE(ro.dispatched,false),
  'scopeObligationsComplete',COALESCE(sl.done,false) AND NOT COALESCE(sl.bad,true),
  'scopeTripsCompleted',COALESCE(so.done,false),'rootObligationsComplete',COALESCE(rl.done,false) AND NOT COALESCE(rl.bad,true),
  'rootTripsCompleted',COALESCE(ro.done,false),'rootLines',COALESCE(rl.items,'[]'::jsonb),'scopeLines',COALESCE(sl.items,'[]'::jsonb),
  'issues',CASE WHEN r.root_id IS NULL THEN ARRAY['InvalidRootChain'] ELSE i.issues END,
  'executions',COALESCE(e.items,'[]'::jsonb),'currentContractId',cc.contract_id,'currentContractRowVersion',ct.row_version,
  'currentContractActive',COALESCE(ct.status='ACTIVE' AND ct.accepted_at IS NOT NULL AND NOT EXISTS(
   SELECT 1 FROM public.contracts other WHERE other.request_id=r.root_id AND other.status='ACTIVE' AND other.contract_id<>ct.contract_id),false),
  'evaluatedAt',statement_timestamp(),'basis',md5(COALESCE(b.revision,'')||COALESCE(rl.items::text,'')||COALESCE(sl.items::text,'')
   ||COALESCE(i.issues::text,'')||COALESCE(ct.contract_id::text,'')||COALESCE(ct.row_version::text,'')))
 FROM selected s JOIN resolved r ON r.selected_id=s.request_id LEFT JOIN public.transport_requests root ON root.request_id=r.root_id
 LEFT JOIN line_summary rl ON rl.scope_id=r.root_id LEFT JOIN line_summary sl ON sl.scope_id=s.request_id
 LEFT JOIN operations ro ON ro.scope_id=r.root_id LEFT JOIN operations so ON so.scope_id=s.request_id
 LEFT JOIN family_issues i ON i.root_id=r.root_id LEFT JOIN execution_json e ON e.root_id=r.root_id
 LEFT JOIN basis b ON b.root_id=r.root_id LEFT JOIN public.current_contracts cc ON cc.request_id=r.root_id
 LEFT JOIN public.contracts ct ON ct.contract_id=cc.contract_id
$$;

CREATE OR REPLACE FUNCTION public.validate_return_confirmation_basis() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_item record;
BEGIN
    IF NEW.status <> 'CONFIRMED' THEN
        RETURN NEW;
    END IF;

    IF current_setting('transaction_isolation')
            <> 'read committed' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1220',
            MESSAGE = 'Xác nhận bàn giao phải dùng READ COMMITTED.';
    END IF;

    -- Cùng cơ chế khóa lô với kiểm tra số lượng.
    PERFORM c.cargo_lot_id
    FROM public.cargo_lots c
    WHERE c.cargo_lot_id IN (
        SELECT i.cargo_lot_id
        FROM public.return_handover_items i
        WHERE i.return_handover_id = NEW.return_handover_id
    )
    ORDER BY c.cargo_lot_id
    FOR UPDATE;

    FOR v_item IN
        SELECT DISTINCT
            c.cargo_lot_id,
            c.pickup_stop_id,
            c.delivery_stop_id
        FROM public.return_handover_items i
        JOIN public.cargo_lots c
            ON c.cargo_lot_id = i.cargo_lot_id
        WHERE i.return_handover_id = NEW.return_handover_id
    LOOP
        -- Kết quả lấy của lô phải được xử lý.
        IF NOT EXISTS (
            SELECT 1
            FROM public.trip_stops s
            JOIN public.stop_cargo_results r
                ON r.trip_stop_id = s.trip_stop_id
            WHERE s.trip_id = NEW.trip_id
              AND s.request_stop_id = v_item.pickup_stop_id
              AND s.stop_type = 'PICKUP'
              AND s.status IN ('COMPLETED', 'PARTIAL', 'FAILED')
              AND r.cargo_lot_id = v_item.cargo_lot_id
              AND r.result_status <> 'PENDING'
              AND r.actual_quantity IS NOT NULL
        ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1221',
                MESSAGE = 'Lô bàn giao chưa có kết quả lấy hàng đã xử lý.';
        END IF;

        -- Kết quả giao của lô phải được xử lý.
        IF NOT EXISTS (SELECT 1 FROM public.trips WHERE trip_id=NEW.trip_id AND status='FAILED') AND NOT EXISTS (
            SELECT 1
            FROM public.trip_stops s
            JOIN public.stop_cargo_results r
                ON r.trip_stop_id = s.trip_stop_id
            WHERE s.trip_id = NEW.trip_id
              AND s.request_stop_id = v_item.delivery_stop_id
              AND s.stop_type = 'DELIVERY'
              AND s.status IN ('COMPLETED', 'PARTIAL', 'FAILED')
              AND r.cargo_lot_id = v_item.cargo_lot_id
              AND r.result_status <> 'PENDING'
              AND r.actual_quantity IS NOT NULL
        ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1221',
                MESSAGE = 'Lô bàn giao chưa có kết quả giao hàng đã xử lý.';
        END IF;
    END LOOP;

    RETURN NEW;
END;
$$;

CREATE OR REPLACE FUNCTION public.company_work_unresolved(p_trip bigint) RETURNS boolean LANGUAGE sql STABLE AS $$
 SELECT COALESCE((SELECT CASE WHEN t.status='FAILED' THEN NOT public.log39_failed_operations_done(t.trip_id) ELSE
   (EXISTS(SELECT 1 FROM public.return_handovers h WHERE h.trip_id=t.trip_id)
     AND (t.work_completed_at IS NULL OR EXISTS(SELECT 1 FROM public.return_handovers h WHERE h.trip_id=t.trip_id
       AND (h.status NOT IN ('HANDED_OVER','CONFIRMED') OR h.company_address IS NULL
         OR h.handed_over_at IS DISTINCT FROM t.work_completed_at
         OR h.company_latitude IS DISTINCT FROM t.work_end_latitude OR h.company_longitude IS DISTINCT FROM t.work_end_longitude))))
   OR (t.actual_start_at IS NOT NULL AND t.work_completed_at IS NULL AND t.completed_at IS NULL
     AND (t.customer_completed_at IS NOT NULL OR EXISTS(SELECT 1 FROM public.stop_cargo_results r JOIN public.trip_stops s ON s.trip_stop_id=r.trip_stop_id WHERE s.trip_id=t.trip_id))
     AND EXISTS(SELECT 1 FROM public.trip_stops s WHERE s.trip_id=t.trip_id)
     AND NOT EXISTS(SELECT 1 FROM public.trip_stops s WHERE s.trip_id=t.trip_id
       AND (s.status NOT IN ('COMPLETED','PARTIAL','FAILED') OR s.completed_at IS NULL)))
   OR (t.work_completed_at IS NOT NULL AND NOT EXISTS(SELECT 1 FROM public.trip_assignments a
      WHERE a.trip_id=t.trip_id AND public.has_actual_completion(t.trip_id,a.driver_id)))
 END FROM public.trips t WHERE t.trip_id=p_trip),false);
$$;

CREATE OR REPLACE FUNCTION public.validate_supplement_cargo_allocation() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_origin_request bigint;
    v_origin_quantity numeric;
    v_origin_unit text;
    v_origin_pickup bigint;

    v_request_type text;
    v_parent_request bigint;
    v_customer bigint;
    v_origin_customer bigint;

    v_trip_id bigint;
    v_received numeric;
    v_available numeric;
    v_allocated numeric;
BEGIN
    -- Chỉnh ghi chú/tên hàng không phải phân bổ lại nguồn.
    IF TG_OP = 'UPDATE' THEN
        IF NEW.cargo_lot_id IS DISTINCT FROM OLD.cargo_lot_id THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1230',
                MESSAGE = 'Không được đổi định danh lô hàng.';
        END IF;

        IF NEW.request_id IS NOT DISTINCT FROM OLD.request_id
           AND NEW.origin_cargo_lot_id
                IS NOT DISTINCT FROM OLD.origin_cargo_lot_id
           AND NEW.supplement_source
                IS NOT DISTINCT FROM OLD.supplement_source
           AND NEW.quantity IS NOT DISTINCT FROM OLD.quantity
           AND NEW.unit IS NOT DISTINCT FROM OLD.unit
           AND NEW.supplier_stock_confirmed_at
                IS NOT DISTINCT FROM OLD.supplier_stock_confirmed_at
        THEN
            RETURN NEW;
        END IF;

        -- Không chuyển một lô đã lưu sang nguồn/yêu cầu khác.
        IF NEW.request_id IS DISTINCT FROM OLD.request_id
           OR NEW.origin_cargo_lot_id
                IS DISTINCT FROM OLD.origin_cargo_lot_id
           OR NEW.supplement_source
                IS DISTINCT FROM OLD.supplement_source
        THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1230',
                MESSAGE =
                    'Không được đổi yêu cầu hoặc nguồn của lô đã lưu; hãy xóa lô chưa sử dụng và tạo lại.';
        END IF;

        -- Xác nhận cũ không được dùng cho số lượng mới.
        IF NEW.quantity IS DISTINCT FROM OLD.quantity
           AND NEW.supplier_stock_confirmed_at IS NOT NULL
        THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1231',
                MESSAGE =
                    'Khi đổi số lượng, phải xóa xác nhận tồn cũ rồi xác nhận lại.';
        END IF;
    END IF;

    SELECT request_type, parent_request_id, customer_id
    INTO v_request_type, v_parent_request, v_customer
    FROM public.transport_requests
    WHERE request_id = NEW.request_id
      AND deleted_at IS NULL;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1232',
            MESSAGE = 'Không tìm thấy yêu cầu của lô hàng.';
    END IF;

    IF NEW.origin_cargo_lot_id IS NULL THEN
        IF v_request_type IS DISTINCT FROM 'NORMAL' THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1232',
                MESSAGE = 'Lô của yêu cầu bổ sung phải có lô nguồn.';
        END IF;

        RETURN NEW;
    END IF;

    IF current_setting('transaction_isolation') <> 'read committed' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1233',
            MESSAGE =
                'Phân bổ hàng bổ sung phải dùng giao dịch READ COMMITTED.';
    END IF;

    IF NEW.origin_cargo_lot_id = NEW.cargo_lot_id THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1234',
            MESSAGE = 'Lô hàng không được lấy chính nó làm nguồn.';
    END IF;

    -- Mọi thao tác phân bổ cùng nguồn phải đi qua khóa này.
    SELECT request_id, quantity, unit, pickup_stop_id
    INTO v_origin_request, v_origin_quantity,
         v_origin_unit, v_origin_pickup
    FROM public.cargo_lots
    WHERE cargo_lot_id = NEW.origin_cargo_lot_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1234',
            MESSAGE = 'Không tìm thấy lô nguồn.';
    END IF;

    IF v_request_type IS DISTINCT FROM 'REDELIVERY'
       OR v_parent_request IS DISTINCT FROM v_origin_request
    THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1235',
            MESSAGE =
                'Yêu cầu bổ sung phải liên kết trực tiếp với yêu cầu chứa lô nguồn.';
    END IF;

    SELECT customer_id
    INTO v_origin_customer
    FROM public.transport_requests
    WHERE request_id = v_origin_request
      AND deleted_at IS NULL;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING ERRCODE = 'P1235',
            MESSAGE = 'Yêu cầu nguồn không tồn tại hoặc đã xóa mềm.';
    END IF;

    IF v_customer IS DISTINCT FROM v_origin_customer THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1235',
            MESSAGE =
                'Yêu cầu bổ sung phải thuộc cùng khách hàng với yêu cầu nguồn.';
    END IF;

    IF NEW.unit IS DISTINCT FROM v_origin_unit THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1236',
            MESSAGE = 'Lô bổ sung phải dùng cùng đơn vị với lô nguồn.';
    END IF;

    SELECT trip_id
    INTO v_trip_id
    FROM public.trips
    WHERE request_id = v_origin_request;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1237',
            MESSAGE = 'Lô nguồn chưa có chuyến để xác định hàng còn lại.';
    END IF;

    IF NEW.supplement_source = 'UNCOLLECTED' THEN
      IF NOT EXISTS(SELECT 1 FROM public.trips WHERE trip_id=v_trip_id AND status='FAILED') THEN
        -- Tất cả điểm lấy dự kiến phải đã xử lý.
        -- Điểm chưa được tạo trong trip_stops cũng bị chặn.
        IF EXISTS (
            SELECT 1
            FROM public.request_stops p
            WHERE p.request_id = v_origin_request
              AND p.stop_type = 'PICKUP'
              AND NOT EXISTS (
                  SELECT 1
                  FROM public.trip_stops s
                  WHERE s.trip_id = v_trip_id
                    AND s.request_stop_id = p.request_stop_id
                    AND s.stop_type = 'PICKUP'
                    AND s.status IN ('COMPLETED', 'PARTIAL', 'FAILED')
              )
        ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1238',
                MESSAGE =
                    'Phải xử lý toàn bộ điểm lấy trước khi phân bổ phần chưa lấy.';
        END IF;

        -- Không suy diễn kết quả thiếu thành đã lấy 0.
        IF NOT EXISTS (
            SELECT 1
            FROM public.stop_cargo_results r
            JOIN public.trip_stops s
              ON s.trip_stop_id = r.trip_stop_id
            WHERE s.trip_id = v_trip_id
              AND s.request_stop_id = v_origin_pickup
              AND s.stop_type = 'PICKUP'
              AND r.cargo_lot_id = NEW.origin_cargo_lot_id
              AND r.result_status <> 'PENDING'
              AND r.actual_quantity IS NOT NULL
        ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1238',
                MESSAGE = 'Lô nguồn chưa có kết quả lấy hàng hợp lệ.';
        END IF;

        END IF;
        SELECT COALESCE(SUM(r.actual_quantity), 0)
        INTO v_received
        FROM public.stop_cargo_results r
        JOIN public.trip_stops s
          ON s.trip_stop_id = r.trip_stop_id
        WHERE s.trip_id = v_trip_id
          AND s.stop_type = 'PICKUP'
          AND r.cargo_lot_id = NEW.origin_cargo_lot_id
          AND r.result_status <> 'PENDING';

        v_available := v_origin_quantity - v_received;

    ELSIF NEW.supplement_source = 'WAREHOUSE_RETURN' THEN
        SELECT COALESCE(SUM(i.quantity), 0)
        INTO v_available
        FROM public.return_handover_items i
        JOIN public.return_handovers h
          ON h.return_handover_id = i.return_handover_id
        WHERE h.trip_id = v_trip_id
          AND h.status = 'CONFIRMED'
          AND h.confirmed_at IS NOT NULL
          AND i.cargo_lot_id = NEW.origin_cargo_lot_id;

    ELSE
        RAISE EXCEPTION USING
            ERRCODE = 'P1239',
            MESSAGE = 'Nguồn hàng bổ sung không hợp lệ.';
    END IF;

    -- Tính riêng hai nguồn; không trộn hàng tại NCC với hàng ở kho.
    SELECT COALESCE(SUM(c.quantity), 0)
    INTO v_allocated
    FROM public.cargo_lots c
    JOIN public.transport_requests owner_request
      ON owner_request.request_id = c.request_id
     AND owner_request.deleted_at IS NULL AND owner_request.status <> 'CANCELLED'
    WHERE c.origin_cargo_lot_id = NEW.origin_cargo_lot_id
      AND c.supplement_source = NEW.supplement_source
      AND c.cargo_lot_id <> NEW.cargo_lot_id;

    IF NEW.quantity IS NULL
       OR NEW.quantity <= 0
       OR v_allocated + NEW.quantity > v_available
    THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1240',
            MESSAGE = format(
                'Vượt nguồn %s: có %s, đã phân bổ %s, đang yêu cầu %s.',
                NEW.supplement_source,
                v_available,
                v_allocated,
                NEW.quantity
            );
    END IF;

    RETURN NEW;
END;
$$;

CREATE OR REPLACE FUNCTION public.validate_trip_dispatch_gate() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
DECLARE
    v_request public.transport_requests%ROWTYPE;
    v_ancestor public.transport_requests%ROWTYPE;
    v_root_id bigint;
    v_next_id bigint;
    v_seen bigint[];

    v_source record;
    v_source_trip bigint;
    v_received numeric;
    v_available numeric;
    v_allocated numeric;
BEGIN
    IF TG_OP = 'UPDATE' THEN
        IF NEW.request_id IS DISTINCT FROM OLD.request_id THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1053',
                MESSAGE = 'Không được chuyển chuyến sang yêu cầu khác.';
        END IF;

        RETURN NEW;
    END IF;

    IF current_setting('transaction_isolation')
            <> 'read committed' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1260',
            MESSAGE = 'Tạo chuyến phải dùng READ COMMITTED.';
    END IF;

    SELECT *
    INTO v_request
    FROM public.transport_requests
    WHERE request_id = NEW.request_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Không tìm thấy yêu cầu vận chuyển.';
    END IF;

    IF v_request.deleted_at IS NOT NULL THEN
        RAISE EXCEPTION 'REQUEST_DELETED: Không được tạo chuyến từ yêu cầu đã xóa mềm.';
    END IF;

    IF v_request.status IS DISTINCT FROM 'READY_FOR_DISPATCH'
       OR v_request.approved_at IS NULL THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1050',
            MESSAGE = 'Yêu cầu phải đã duyệt và sẵn sàng điều phối.';
    END IF;

    IF NEW.current_driver_id IS NOT NULL THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1052',
            MESSAGE =
                'Tạo chuyến trước, phân công Driver qua đề nghị đã chấp thuận.';
    END IF;

    IF NOT EXISTS (
        SELECT 1
        FROM public.cargo_lots
        WHERE request_id = NEW.request_id
    ) THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1261',
            MESSAGE = 'Không được tạo chuyến không có lô hàng.';
    END IF;

    IF v_request.request_type = 'NORMAL' THEN
        IF v_request.parent_request_id IS NOT NULL
           OR EXISTS (
               SELECT 1
               FROM public.cargo_lots
               WHERE request_id = NEW.request_id
                 AND (
                     origin_cargo_lot_id IS NOT NULL
                     OR supplement_source IS NOT NULL
                 )
           ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1262',
                MESSAGE = 'Yêu cầu thông thường không được chứa nguồn bổ sung.';
        END IF;

        v_root_id := NEW.request_id;

    ELSIF v_request.request_type = 'REDELIVERY' THEN
        IF v_request.parent_request_id IS NULL THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1262',
                MESSAGE = 'Yêu cầu bổ sung phải có yêu cầu cha.';
        END IF;

        -- Tìm yêu cầu STANDARD gốc, đồng thời chặn vòng lặp.
        v_next_id := v_request.parent_request_id;
        v_seen := ARRAY[NEW.request_id];

        LOOP
            IF v_next_id = ANY(v_seen) THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1263',
                    MESSAGE = 'Chuỗi yêu cầu bổ sung có vòng lặp.';
            END IF;

            v_seen := array_append(v_seen, v_next_id);

            SELECT *
            INTO v_ancestor
            FROM public.transport_requests
            WHERE request_id = v_next_id
            FOR UPDATE;

            IF NOT FOUND THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1263',
                    MESSAGE = 'Không tìm thấy yêu cầu trong chuỗi nguồn.';
            END IF;

            IF v_ancestor.deleted_at IS NOT NULL THEN
                RAISE EXCEPTION 'REQUEST_DELETED: Chuỗi nguồn chứa yêu cầu đã xóa mềm.';
            END IF;

            IF v_ancestor.customer_id
                    IS DISTINCT FROM v_request.customer_id THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1263',
                    MESSAGE = 'Chuỗi bổ sung phải thuộc cùng khách hàng.';
            END IF;

            IF v_ancestor.request_type = 'NORMAL'
               AND v_ancestor.parent_request_id IS NULL THEN
                v_root_id := v_ancestor.request_id;
                EXIT;
            END IF;

            IF v_ancestor.request_type IS DISTINCT FROM 'REDELIVERY'
               OR v_ancestor.parent_request_id IS NULL THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1263',
                    MESSAGE = 'Chuỗi yêu cầu nguồn không hợp lệ.';
            END IF;

            v_next_id := v_ancestor.parent_request_id;
        END LOOP;

        IF EXISTS (
            SELECT 1
            FROM public.cargo_lots c
            LEFT JOIN public.cargo_lots o
              ON o.cargo_lot_id = c.origin_cargo_lot_id
            WHERE c.request_id = NEW.request_id
              AND (
                  o.cargo_lot_id IS NULL
                  OR o.request_id
                       IS DISTINCT FROM v_request.parent_request_id
                  OR c.unit IS DISTINCT FROM o.unit
                  OR c.supplement_source IS NULL
                  OR c.supplement_source NOT IN (
                      'UNCOLLECTED', 'WAREHOUSE_RETURN'
                  )
                  OR (
                      c.supplement_source = 'UNCOLLECTED'
                      AND c.supplier_stock_confirmed_at IS NULL
                  )
              )
        ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1264',
                MESSAGE =
                    'Lô bổ sung sai nguồn, sai đơn vị hoặc chưa xác nhận hàng còn tại nhà cung cấp.';
        END IF;

        -- Khóa các lô nguồn theo thứ tự định danh.
        PERFORM o.cargo_lot_id
        FROM public.cargo_lots o
        WHERE o.cargo_lot_id IN (
            SELECT c.origin_cargo_lot_id
            FROM public.cargo_lots c
            WHERE c.request_id = NEW.request_id
        )
        ORDER BY o.cargo_lot_id
        FOR UPDATE;

        FOR v_source IN
            SELECT DISTINCT
                o.cargo_lot_id,
                o.request_id,
                o.quantity,
                o.pickup_stop_id,
                c.supplement_source
            FROM public.cargo_lots c
            JOIN public.cargo_lots o
              ON o.cargo_lot_id = c.origin_cargo_lot_id
            WHERE c.request_id = NEW.request_id
            ORDER BY o.cargo_lot_id, c.supplement_source
        LOOP
            SELECT trip_id
            INTO v_source_trip
            FROM public.trips
            WHERE request_id = v_source.request_id;

            IF NOT FOUND THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1265',
                    MESSAGE = 'Yêu cầu nguồn chưa có chuyến.';
            END IF;

            IF v_source.supplement_source = 'UNCOLLECTED' THEN
              IF NOT EXISTS(SELECT 1 FROM public.trips WHERE trip_id=v_source_trip AND status='FAILED') THEN
                IF EXISTS (
                    SELECT 1
                    FROM public.request_stops p
                    WHERE p.request_id = v_source.request_id
                      AND p.stop_type = 'PICKUP'
                      AND NOT EXISTS (
                          SELECT 1
                          FROM public.trip_stops s
                          WHERE s.trip_id = v_source_trip
                            AND s.request_stop_id = p.request_stop_id
                            AND s.stop_type = 'PICKUP'
                            AND s.status IN (
                                'COMPLETED', 'PARTIAL', 'FAILED'
                            )
                      )
                ) OR NOT EXISTS (
                    SELECT 1
                    FROM public.stop_cargo_results r
                    JOIN public.trip_stops s
                      ON s.trip_stop_id = r.trip_stop_id
                    WHERE s.trip_id = v_source_trip
                      AND s.request_stop_id = v_source.pickup_stop_id
                      AND s.stop_type = 'PICKUP'
                      AND r.cargo_lot_id = v_source.cargo_lot_id
                      AND r.result_status <> 'PENDING'
                      AND r.actual_quantity IS NOT NULL
                ) THEN
                    RAISE EXCEPTION USING
                        ERRCODE = 'P1265',
                        MESSAGE = 'Nguồn chưa lấy chưa được xử lý đầy đủ.';
                END IF;

                END IF;
                SELECT COALESCE(SUM(r.actual_quantity), 0)
                INTO v_received
                FROM public.stop_cargo_results r
                JOIN public.trip_stops s
                  ON s.trip_stop_id = r.trip_stop_id
                WHERE s.trip_id = v_source_trip
                  AND s.stop_type = 'PICKUP'
                  AND r.cargo_lot_id = v_source.cargo_lot_id
                  AND r.result_status <> 'PENDING';

                v_available := v_source.quantity - v_received;
            ELSE
                SELECT COALESCE(SUM(i.quantity), 0)
                INTO v_available
                FROM public.return_handover_items i
                JOIN public.return_handovers h
                  ON h.return_handover_id = i.return_handover_id
                WHERE h.trip_id = v_source_trip
                  AND h.status = 'CONFIRMED'
                  AND h.confirmed_at IS NOT NULL
                  AND i.cargo_lot_id = v_source.cargo_lot_id;
            END IF;

            SELECT COALESCE(SUM(c.quantity), 0)
            INTO v_allocated
            FROM public.cargo_lots c
            JOIN public.transport_requests owner_request
              ON owner_request.request_id = c.request_id
             AND owner_request.deleted_at IS NULL AND owner_request.status <> 'CANCELLED'
            WHERE c.origin_cargo_lot_id = v_source.cargo_lot_id
              AND c.supplement_source = v_source.supplement_source;

            IF v_allocated > v_available THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1266',
                    MESSAGE = 'Tổng lượng bổ sung vượt nguồn hàng hiện có.';
            END IF;
        END LOOP;

    ELSE
        RAISE EXCEPTION USING
            ERRCODE = 'P1262',
            MESSAGE = 'Loại yêu cầu không hợp lệ.';
    END IF;

    -- Cả hai nhánh đều kiểm tra hợp đồng/cọc trên yêu cầu STANDARD gốc.
    IF NOT EXISTS (
        SELECT 1
        FROM public.contracts c
        JOIN public.payment_transactions p
          ON p.contract_id = c.contract_id
        WHERE c.request_id = v_root_id
          AND c.status = 'ACTIVE'
          AND c.accepted_at IS NOT NULL
          AND p.purpose = 'DEPOSIT'
          AND p.status = 'SUCCESS'
          AND p.amount_comparison_status = 'EXACT'
          AND p.expected_amount = c.deposit_amount
          AND p.paid_amount = c.deposit_amount
          AND p.paid_at IS NOT NULL
          AND p.provider_reference IS NOT NULL
          AND length(trim(p.provider_reference)) > 0
    ) THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1051',
            MESSAGE =
                'Cần hợp đồng gốc đã chấp thuận và cọc thành công hợp lệ.';
    END IF;

    RETURN NEW;
END;
$$;

-- Original-source redelivery shares the same quantity/kg balance and reservation ledger.
CREATE FUNCTION public.log39_uncollected_balance(p_origin bigint,p_excluded bigint DEFAULT NULL)
RETURNS TABLE("Quantity" numeric,"WeightKg" numeric,"ReservedQuantity" numeric,"ReservedWeightKg" numeric)
LANGUAGE sql VOLATILE AS $$
 WITH picked AS (
  SELECT COALESCE(sum(v.actual_quantity),0) AS q,COALESCE(sum(v.actual_weight_kg),0) AS w
  FROM public.stop_cargo_results v JOIN public.trip_stops s USING(trip_stop_id)
  WHERE v.cargo_lot_id=p_origin AND s.stop_type='PICKUP' AND v.result_status<>'PENDING'
 ), reserved AS (
  SELECT COALESCE(sum(c.quantity),0) AS q,COALESCE(sum(c.weight_kg),0) AS w
  FROM public.cargo_lots c JOIN public.transport_requests r USING(request_id)
  WHERE c.origin_cargo_lot_id=p_origin AND c.supplement_source='UNCOLLECTED'
   AND (p_excluded IS NULL OR c.cargo_lot_id<>p_excluded) AND r.deleted_at IS NULL AND r.status<>'CANCELLED'
 ) SELECT c.quantity-p.q-r.q,c.weight_kg-p.w-r.w,r.q,r.w FROM public.cargo_lots c CROSS JOIN picked p CROSS JOIN reserved r WHERE c.cargo_lot_id=p_origin
$$;
CREATE FUNCTION public.log39_uncollected_balance_guard() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE b record;
BEGIN
 IF NEW.supplement_source='UNCOLLECTED' THEN
  PERFORM 1 FROM public.cargo_lots WHERE cargo_lot_id=NEW.origin_cargo_lot_id FOR UPDATE;
  SELECT * INTO b FROM public.log39_uncollected_balance(NEW.origin_cargo_lot_id,NEW.cargo_lot_id);
  IF b."Quantity" IS NULL OR b."Quantity"-NEW.quantity<0 OR b."WeightKg"-NEW.weight_kg<0
    OR ((b."Quantity"-NEW.quantity=0)<>(b."WeightKg"-NEW.weight_kg=0)) THEN
   RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Original source quantity/kg reservation is inconsistent.';
  END IF;
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_log39_uncollected_balance BEFORE INSERT OR UPDATE ON public.cargo_lots FOR EACH ROW EXECUTE FUNCTION public.log39_uncollected_balance_guard();

-- Keep the established warehouse validator; extend its shared entry point for
-- original-source supplements after failure. Mixed source kinds are not accepted.
ALTER FUNCTION public.log33_warehouse_manifest_ready(bigint) RENAME TO log39_warehouse_manifest_ready_previous;
CREATE FUNCTION public.log33_warehouse_manifest_ready(p_request bigint) RETURNS boolean LANGUAGE sql VOLATILE AS $$
 SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM public.cargo_lots WHERE request_id=p_request AND supplement_source='UNCOLLECTED')
 THEN public.log39_warehouse_manifest_ready_previous(p_request)
 ELSE EXISTS(SELECT 1 FROM public.cargo_lots WHERE request_id=p_request)
  AND NOT EXISTS(
   SELECT 1 FROM public.cargo_lots c JOIN public.transport_requests r USING(request_id)
   LEFT JOIN public.cargo_lots o ON o.cargo_lot_id=c.origin_cargo_lot_id
   LEFT JOIN public.transport_requests parent ON parent.request_id=o.request_id
   LEFT JOIN public.trips t ON t.request_id=o.request_id
   LEFT JOIN public.request_stops p ON p.request_stop_id=c.pickup_stop_id
   LEFT JOIN public.request_stops op ON op.request_stop_id=o.pickup_stop_id
   LEFT JOIN public.request_stops d ON d.request_stop_id=c.delivery_stop_id
   LEFT JOIN public.request_stops od ON od.request_stop_id=o.delivery_stop_id
   LEFT JOIN LATERAL public.log39_uncollected_balance(o.cargo_lot_id,NULL) b ON true
   WHERE c.request_id=p_request AND (c.supplement_source IS DISTINCT FROM 'UNCOLLECTED' OR o.cargo_lot_id IS NULL
     OR r.parent_request_id IS DISTINCT FROM o.request_id OR parent.customer_id IS DISTINCT FROM r.customer_id
     OR parent.deleted_at IS NOT NULL OR parent.status='CANCELLED' OR t.status IS DISTINCT FROM 'FAILED'
     OR c.unit IS DISTINCT FROM o.unit OR c.quantity<=0 OR c.weight_kg<=0
     OR p.location_confirmed_at IS NULL OR d.location_confirmed_at IS NULL
     OR (p.address,p.latitude,p.longitude) IS DISTINCT FROM (op.address,op.latitude,op.longitude)
     OR (d.address,d.latitude,d.longitude) IS DISTINCT FROM (od.address,od.latitude,od.longitude)
     OR b."Quantity"<0 OR b."WeightKg"<0 OR ((b."Quantity"=0)<>(b."WeightKg"=0)))) END
$$;
CREATE FUNCTION public.log39_failure_handover_guard() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF EXISTS(SELECT 1 FROM public.trips WHERE trip_id=NEW.trip_id AND status='FAILED')
  AND NOT EXISTS(SELECT 1 FROM public.trips t JOIN public.trip_assignments a ON a.trip_id=t.trip_id
    WHERE t.trip_id=NEW.trip_id AND a.driver_id=NEW.driver_id AND a.ended_at=t.failed_at AND a.started_at IS NOT NULL) THEN
  RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Failure handover requires the performing driver at termination.';
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_log39_failure_handover BEFORE INSERT OR UPDATE ON public.return_handovers FOR EACH ROW EXECUTE FUNCTION public.log39_failure_handover_guard();
-- An ended failed assignment is not evidence of a safe departure location.
-- Use the latest performed work only; a later verified actual completion supersedes old history.
CREATE FUNCTION public.log39_driver_departure_ready(p_driver bigint,p_trip bigint) RETURNS boolean LANGUAGE sql STABLE AS $$
 SELECT COALESCE((SELECT t.status<>'FAILED' OR EXISTS(
   SELECT 1 FROM public.return_handovers h WHERE h.trip_id=t.trip_id
    AND h.driver_id=p_driver AND h.status IN('HANDED_OVER','CONFIRMED')
    AND h.handed_over_at>=t.failed_at AND h.handed_over_at<=clock_timestamp()
    AND h.company_latitude BETWEEN -90 AND 90 AND h.company_longitude BETWEEN -180 AND 180
    AND h.location_source IS NOT NULL AND h.company_address IS NOT NULL)
  FROM public.trip_assignments a JOIN public.trips t USING(trip_id)
  WHERE a.driver_id=p_driver AND a.trip_id<>p_trip AND a.started_at IS NOT NULL
  ORDER BY COALESCE(t.work_completed_at,t.failed_at,a.ended_at,a.started_at) DESC,a.trip_assignment_id DESC LIMIT 1),true)
$$;
CREATE FUNCTION public.log39_departure_guard() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF NEW.actual_start_at IS NOT NULL AND OLD.actual_start_at IS NULL
  AND NOT public.log39_driver_departure_ready(NEW.current_driver_id,NEW.trip_id) THEN
  RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Previous failed trip has no verified ending location; recheck connections before departure.';
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_log39_departure BEFORE UPDATE ON public.trips FOR EACH ROW EXECUTE FUNCTION public.log39_departure_guard();
