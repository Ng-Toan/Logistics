-- Forward migration after released fulfillment, before the unmerged LOG-36 slots.
-- No historical state, evidence, receipts or audits are rewritten during deployment.
ALTER TABLE public.transport_requests DROP CONSTRAINT transport_requests_status_check;
ALTER TABLE public.transport_requests ADD CONSTRAINT transport_requests_status_check
 CHECK (((status)::text = ANY ((ARRAY['DRAFT'::character varying, 'PENDING_REVIEW'::character varying, 'APPROVED'::character varying, 'REJECTED'::character varying, 'READY_FOR_DISPATCH'::character varying, 'DISPATCHED'::character varying, 'IN_PROGRESS'::character varying, 'COMPLETED'::character varying, 'CLOSED'::character varying, 'CANCELLED'::character varying])::text[])));
CREATE OR REPLACE FUNCTION public.log33_fulfillment(p_requests bigint[]) RETURNS TABLE(request_id bigint,payload jsonb)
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
   sum(CASE WHEN c.request_id=c.root_id OR (e.pickup_count=1 AND NOT src.pickup_depot) THEN c.quantity-e.picked_q-COALESCE(o.uq,0) ELSE 0 END) AS uq,
   sum(CASE WHEN c.request_id=c.root_id OR (e.pickup_count=1 AND NOT src.pickup_depot) THEN c.weight_kg-e.picked_w-COALESCE(o.uw,0) ELSE 0 END) AS uw,
   sum(e.picked_q-e.delivered_q-COALESCE(w.q,0)) AS vq,sum(e.picked_w-e.delivered_w-COALESCE(w.w,0)) AS vw,
   sum(COALESCE(w.q,0)-COALESCE(o.wq,0)+CASE WHEN c.request_id<>c.root_id AND e.pickup_count=1 AND src.pickup_depot THEN c.quantity-e.picked_q-COALESCE(o.uq,0) ELSE 0 END) AS wq,
   sum(COALESCE(w.w,0)-COALESCE(o.ww,0)+CASE WHEN c.request_id<>c.root_id AND e.pickup_count=1 AND src.pickup_depot THEN c.weight_kg-e.picked_w-COALESCE(o.uw,0) ELSE 0 END) AS ww,
   sum(CASE WHEN c.request_id<>c.root_id AND e.pickup_count=0 THEN c.quantity-COALESCE(o.uq,0) ELSE 0 END) AS oq,
   sum(CASE WHEN c.request_id<>c.root_id AND e.pickup_count=0 THEN c.weight_kg-COALESCE(o.uw,0) ELSE 0 END) AS ow,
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
   CASE WHEN count(*)=0 OR bool_or(e.delivery_count<>1 OR e.bad) THEN 'Unknown'
    WHEN bool_and(e.delivered_q=c.quantity AND e.delivered_w=c.weight_kg) THEN 'Full'
    WHEN bool_or(e.delivered_q>0 OR e.delivered_w>0) THEN 'Partial' ELSE 'None' END AS outcome
  FROM lots c JOIN evidence e USING(cargo_lot_id) GROUP BY c.request_id
 ), trip_facts AS MATERIALIZED (
  SELECT r.*,
   (r.trip_status='COMPLETED' AND r.actual_start_at IS NOT NULL AND r.work_completed_at IS NOT NULL
    AND r.completed_at>=r.work_completed_at AND r.completed_by_account_id IS NOT NULL
    AND cardinality(public.log33_trip_issues(r.trip_id))=0 AND cardinality(public.log33_remainder_issues(r.trip_id))=0) AS operationally_done,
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
     OR ((o.uq>0 OR o.uw>0) AND (NOT EXISTS(SELECT 1 FROM public.trip_stops s JOIN public.stop_cargo_results v USING(trip_stop_id)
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

CREATE OR REPLACE FUNCTION public.log33_sync_fulfillment(p_request bigint,p_actor bigint,p_reason text) RETURNS void LANGUAGE plpgsql AS $$
DECLARE root bigint; ids bigint[]; row record; wanted text; after_version bigint;
BEGIN
 IF NOT EXISTS(SELECT 1 FROM public.accounts WHERE account_id=p_actor AND role IN('ADMIN','DRIVER') AND status='ACTIVE' AND NOT must_change_password) THEN
  RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Không có tài khoản thực hiện đồng bộ hợp lệ.';
 END IF;
 root:=public.log33_lock_fulfillment(p_request);
 WITH RECURSIVE f AS (SELECT root AS id UNION SELECT r.request_id FROM public.transport_requests r JOIN f ON r.parent_request_id=f.id)
 SELECT array_agg(id ORDER BY id) INTO ids FROM f;
 FOR row IN SELECT r.request_id,r.status,r.row_version,p.payload FROM public.log33_fulfillment(ids) p JOIN public.transport_requests r USING(request_id) ORDER BY r.request_id LOOP
  IF row.status NOT IN('READY_FOR_DISPATCH','DISPATCHED','IN_PROGRESS','COMPLETED') THEN CONTINUE; END IF;
  IF (row.payload->>'scopeStarted')::boolean THEN
   wanted:='IN_PROGRESS';
   IF (row.payload->>'scopeObligationsComplete')::boolean AND (row.payload->>'scopeTripsCompleted')::boolean
    AND jsonb_array_length(row.payload->'issues')=0 THEN wanted:='COMPLETED'; END IF;
   IF row.status='COMPLETED' AND jsonb_array_length(row.payload->'issues')>0 THEN CONTINUE; END IF;
  ELSE
   -- Never regress a scope with prior work, or invent state from incomplete evidence.
   IF row.status IN('IN_PROGRESS','COMPLETED') OR jsonb_array_length(row.payload->'issues')>0 THEN CONTINUE; END IF;
   wanted:=CASE WHEN (row.payload->>'scopeDispatched')::boolean THEN 'DISPATCHED' ELSE 'READY_FOR_DISPATCH' END;
  END IF;
  IF row.status<>wanted THEN
   UPDATE public.transport_requests SET status=wanted WHERE request_id=row.request_id RETURNING row_version INTO after_version;
   INSERT INTO public.audit_logs(actor_account_id,actor_type,action,entity_type,entity_id,description,reason,metadata,created_at)
    SELECT p_actor,a.role,'REQUEST_FULFILLMENT_STATUS','TRANSPORT_REQUEST',row.request_id,'Đồng bộ trạng thái vận chuyển',p_reason,
     jsonb_build_object('from',row.status,'to',wanted,'rootRequestId',root,'basis',row.payload->>'basis',
      'versionBefore',row.row_version,'versionAfter',after_version),clock_timestamp()
    FROM public.accounts a WHERE a.account_id=p_actor;
  END IF;
 END LOOP;
END $$;

CREATE OR REPLACE FUNCTION public.log33_request_fulfillment_guard() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE data jsonb; v_contract_id bigint; total numeric; paid numeric;
BEGIN
 IF NEW.status IS NOT DISTINCT FROM OLD.status THEN RETURN NEW; END IF;
 IF OLD.status='CLOSED' THEN RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Không mở lại hồ sơ đã đóng bằng thay đổi trạng thái vận chuyển.'; END IF;
 IF OLD.status IN('IN_PROGRESS','COMPLETED') AND NEW.status IN('DRAFT','PENDING_REVIEW','APPROVED','REJECTED','READY_FOR_DISPATCH','DISPATCHED') THEN
  RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Không lùi trạng thái điều phối sau khi đã thực hiện.';
 END IF;
 IF NEW.status IN('DISPATCHED','IN_PROGRESS','COMPLETED','CLOSED') OR OLD.status='DISPATCHED' AND NEW.status='READY_FOR_DISPATCH' THEN
  SELECT payload INTO data FROM public.log33_fulfillment(ARRAY[NEW.request_id]);
  IF NEW.status='DISPATCHED' AND (NOT COALESCE((data->>'scopeDispatched')::boolean,false)
   OR COALESCE((data->>'scopeStarted')::boolean,false) OR jsonb_array_length(data->'issues')>0) THEN
   RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Chưa có phân công hiện hành hợp lệ trước khởi hành.';
  END IF;
  IF OLD.status='DISPATCHED' AND NEW.status='READY_FOR_DISPATCH' AND
   (COALESCE((data->>'scopeDispatched')::boolean,false) OR COALESCE((data->>'scopeStarted')::boolean,false) OR jsonb_array_length(data->'issues')>0) THEN
   RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Vẫn có phân công, tác nghiệp hoặc căn cứ cần đối chiếu; không lùi về sẵn sàng.';
  END IF;
  IF NEW.status IN('IN_PROGRESS','COMPLETED','CLOSED') AND
   (NOT COALESCE((data->>'scopeStarted')::boolean,false) OR (NEW.status IN('COMPLETED','CLOSED') AND
   (NOT COALESCE((data->>'scopeObligationsComplete')::boolean,false) OR NOT COALESCE((data->>'scopeTripsCompleted')::boolean,false)
    OR jsonb_array_length(data->'issues')>0))) THEN
   RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Chưa đủ căn cứ nghĩa vụ hàng và hoàn tất vận hành.';
  END IF;
  IF NEW.status='CLOSED' THEN
   IF OLD.status<>'COMPLETED' OR (data->>'rootRequestId')::bigint IS DISTINCT FROM NEW.request_id
    OR NOT COALESCE((data->>'currentContractActive')::boolean,false) THEN
    RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Chỉ đóng yêu cầu gốc đã hoàn thành với hợp đồng hiện hành hợp lệ.';
   END IF;
   v_contract_id:=(data->>'currentContractId')::bigint;
   SELECT c.total_amount INTO total FROM public.contracts c WHERE c.contract_id=v_contract_id FOR UPDATE;
   SELECT COALESCE(sum(p.paid_amount),0) INTO paid FROM public.payment_transactions p
    WHERE p.contract_id=v_contract_id AND p.status='SUCCESS' AND p.amount_comparison_status='EXACT'
     AND p.paid_amount=p.expected_amount AND p.paid_amount>0 AND p.paid_at IS NOT NULL
     AND p.provider_reference IS NOT NULL AND p.provider_reference<>'';
   IF total IS NULL OR total<=0 OR paid<total THEN
    RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Chưa xác nhận đủ thực thu hợp lệ; không được đóng yêu cầu.';
   END IF;
  END IF;
 END IF;
 RETURN NEW;
END $$;

CREATE OR REPLACE FUNCTION public.log33_request_balance_gate() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF NEW.request_type='REDELIVERY' AND NEW.status IN ('READY_FOR_DISPATCH','DISPATCHED','APPROVED','IN_PROGRESS')
    AND EXISTS(SELECT 1 FROM public.cargo_lots WHERE request_id=NEW.request_id AND supplement_source='WAREHOUSE_RETURN') THEN
  PERFORM 1 FROM public.cargo_lots WHERE cargo_lot_id IN
   (SELECT origin_cargo_lot_id FROM public.cargo_lots WHERE request_id=NEW.request_id AND supplement_source='WAREHOUSE_RETURN')
   ORDER BY cargo_lot_id FOR UPDATE;
  IF NOT public.log33_warehouse_manifest_ready(NEW.request_id) THEN
   RAISE EXCEPTION USING ERRCODE='P1240', MESSAGE='Nguồn Kho hoặc số dư lượng/kg không nhất quán. Cần đối chiếu trước khi tiếp tục.';
  END IF;
 END IF;
 RETURN NEW;
END $$;

