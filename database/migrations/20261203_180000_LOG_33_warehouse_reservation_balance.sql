-- Forward-only protection; existing reservations are preserved for reconciliation.
CREATE FUNCTION public.log33_warehouse_balance_valid(p_origin bigint, p_excluded bigint DEFAULT NULL,
 p_quantity numeric DEFAULT 0, p_weight numeric DEFAULT 0) RETURNS boolean
LANGUAGE sql VOLATILE AS $$
 WITH source AS (
  SELECT sum(i.quantity) AS quantity, sum(public.log33_source_weight(i.return_handover_item_id)) AS weight,
   bool_and(public.log33_source_weight(i.return_handover_item_id) IS NOT NULL) AS measured
  FROM public.return_handover_items i JOIN public.return_handovers h USING(return_handover_id)
  WHERE i.cargo_lot_id=p_origin AND h.status='CONFIRMED' AND h.confirmed_at IS NOT NULL
 ), reserved AS (
  SELECT COALESCE(sum(c.quantity),0) AS quantity, COALESCE(sum(c.weight_kg),0) AS weight
  FROM public.cargo_lots c JOIN public.transport_requests r USING(request_id)
  WHERE c.origin_cargo_lot_id=p_origin AND c.supplement_source='WAREHOUSE_RETURN'
   AND (p_excluded IS NULL OR c.cargo_lot_id<>p_excluded) AND r.deleted_at IS NULL AND r.status<>'CANCELLED'
 ), balance AS (
  SELECT s.quantity-r.quantity-p_quantity AS quantity,s.weight-r.weight-p_weight AS weight,s.measured
  FROM source s CROSS JOIN reserved r
 ) SELECT COALESCE(measured AND quantity>=0 AND weight>=0 AND ((quantity=0)=(weight=0)),false) FROM balance
$$;

CREATE FUNCTION public.log33_warehouse_balance_guard() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF NEW.supplement_source IS DISTINCT FROM 'WAREHOUSE_RETURN' THEN RETURN NEW; END IF;
 -- Same serialization point as existing quantity/kg guards, including direct SQL writers.
 PERFORM 1 FROM public.cargo_lots WHERE cargo_lot_id=NEW.origin_cargo_lot_id FOR UPDATE;
 IF EXISTS(SELECT 1 FROM public.transport_requests WHERE request_id=NEW.request_id AND deleted_at IS NULL AND status<>'CANCELLED')
    AND NOT public.log33_warehouse_balance_valid(NEW.origin_cargo_lot_id,NEW.cargo_lot_id,NEW.quantity,NEW.weight_kg) THEN
  RAISE EXCEPTION USING ERRCODE='P1240', MESSAGE='Số dư lượng/kg nguồn Kho không nhất quán. Cần đối chiếu; số dư phải cùng dương hoặc cùng bằng 0.';
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_log33_warehouse_zbalance BEFORE INSERT OR UPDATE ON public.cargo_lots
FOR EACH ROW EXECUTE FUNCTION public.log33_warehouse_balance_guard();
CREATE OR REPLACE FUNCTION public.log33_warehouse_manifest_ready(p_request bigint) RETURNS boolean LANGUAGE sql VOLATILE AS $$
 SELECT EXISTS(SELECT 1 FROM public.cargo_lots WHERE request_id=p_request)
 AND NOT EXISTS(
  SELECT 1 FROM public.cargo_lots c JOIN public.transport_requests r ON r.request_id=c.request_id
  LEFT JOIN public.cargo_lots origin ON origin.cargo_lot_id=c.origin_cargo_lot_id
  LEFT JOIN public.transport_requests parent ON parent.request_id=origin.request_id
  LEFT JOIN public.request_stops delivery ON delivery.request_stop_id=c.delivery_stop_id
  LEFT JOIN public.request_stops old_delivery ON old_delivery.request_stop_id=origin.delivery_stop_id
  LEFT JOIN public.request_stops pickup ON pickup.request_stop_id=c.pickup_stop_id
  WHERE c.request_id=p_request AND (NOT public.log33_warehouse_balance_valid(origin.cargo_lot_id) OR r.request_type<>'REDELIVERY' OR c.supplement_source IS DISTINCT FROM 'WAREHOUSE_RETURN'
    OR origin.cargo_lot_id IS NULL OR r.parent_request_id IS DISTINCT FROM origin.request_id
    OR parent.customer_id IS DISTINCT FROM r.customer_id OR parent.deleted_at IS NOT NULL OR parent.status='CANCELLED'
    OR c.unit IS DISTINCT FROM origin.unit OR pickup.location_confirmed_at IS NULL OR delivery.location_confirmed_at IS NULL
    OR (delivery.address,delivery.latitude,delivery.longitude) IS DISTINCT FROM (old_delivery.address,old_delivery.latitude,old_delivery.longitude)
    OR NOT EXISTS(SELECT 1 FROM public.return_handover_items i JOIN public.return_handovers h USING(return_handover_id)
       WHERE i.cargo_lot_id=origin.cargo_lot_id AND h.status='CONFIRMED' AND h.confirmed_at IS NOT NULL
        AND public.log33_source_weight(i.return_handover_item_id) IS NOT NULL AND pickup.address=h.company_address
        AND (h.company_latitude IS NULL OR (pickup.latitude,pickup.longitude) IS NOT DISTINCT FROM (h.company_latitude,h.company_longitude)))
    OR (SELECT COALESCE(sum(l.quantity),0) FROM public.cargo_lots l JOIN public.transport_requests owner_request USING(request_id) WHERE l.origin_cargo_lot_id=origin.cargo_lot_id AND l.supplement_source='WAREHOUSE_RETURN' AND owner_request.deleted_at IS NULL AND owner_request.status<>'CANCELLED')>
       (SELECT COALESCE(sum(i.quantity),0) FROM public.return_handover_items i JOIN public.return_handovers h USING(return_handover_id) WHERE i.cargo_lot_id=origin.cargo_lot_id AND h.status='CONFIRMED' AND h.confirmed_at IS NOT NULL)
    OR (SELECT COALESCE(sum(l.weight_kg),0) FROM public.cargo_lots l JOIN public.transport_requests owner_request USING(request_id) WHERE l.origin_cargo_lot_id=origin.cargo_lot_id AND l.supplement_source='WAREHOUSE_RETURN' AND owner_request.deleted_at IS NULL AND owner_request.status<>'CANCELLED')>
       (SELECT COALESCE(sum(public.log33_source_weight(i.return_handover_item_id)),0) FROM public.return_handover_items i JOIN public.return_handovers h USING(return_handover_id) WHERE i.cargo_lot_id=origin.cargo_lot_id AND h.status='CONFIRMED' AND h.confirmed_at IS NOT NULL)
  )
 )
$$;
-- Lock before evaluating the shared predicate at readiness and assignment write gates.
-- Draft repair and legitimate cancellation deliberately remain available after upgrade.
CREATE FUNCTION public.log33_request_balance_gate() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF NEW.request_type='REDELIVERY' AND NEW.status IN ('READY_FOR_DISPATCH','APPROVED','IN_PROGRESS')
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
CREATE TRIGGER trg_log33_request_balance BEFORE UPDATE OF status ON public.transport_requests
FOR EACH ROW EXECUTE FUNCTION public.log33_request_balance_gate();

-- Restoring a soft-deleted request reserves its lines again. Check AFTER the update so
-- the aggregate includes this request's newly active lines, under the same source locks.
CREATE FUNCTION public.log33_reservation_restore_guard() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE origin bigint;
BEGIN
 FOR origin IN SELECT DISTINCT origin_cargo_lot_id FROM public.cargo_lots
  WHERE request_id=NEW.request_id AND supplement_source='WAREHOUSE_RETURN' ORDER BY origin_cargo_lot_id LOOP
  PERFORM 1 FROM public.cargo_lots WHERE cargo_lot_id=origin FOR UPDATE;
  IF NOT public.log33_warehouse_balance_valid(origin) THEN
   RAISE EXCEPTION USING ERRCODE='P1240', MESSAGE='Khôi phục hồ sơ làm số dư lượng/kg nguồn Kho không nhất quán. Cần đối chiếu nguồn.';
  END IF;
 END LOOP;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_log33_reservation_restore AFTER UPDATE OF deleted_at ON public.transport_requests
FOR EACH ROW WHEN (OLD.deleted_at IS NOT NULL AND NEW.deleted_at IS NULL AND NEW.status<>'CANCELLED')
EXECUTE FUNCTION public.log33_reservation_restore_guard();

CREATE OR REPLACE FUNCTION public.log33_assignment_guard() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE r public.transport_requests%ROWTYPE;
BEGIN
 SELECT req.* INTO r FROM public.transport_requests req JOIN public.trips t USING(request_id) WHERE t.trip_id=NEW.trip_id FOR SHARE OF req;
 IF NEW.is_current AND (r.status='CANCELLED' OR r.deleted_at IS NOT NULL) THEN RAISE EXCEPTION 'Hồ sơ đã hủy không được phân công'; END IF;
 IF NEW.is_current AND r.request_type='REDELIVERY' AND EXISTS(SELECT 1 FROM public.cargo_lots WHERE request_id=r.request_id AND supplement_source='WAREHOUSE_RETURN') THEN
  PERFORM 1 FROM public.cargo_lots WHERE cargo_lot_id IN
   (SELECT origin_cargo_lot_id FROM public.cargo_lots WHERE request_id=r.request_id AND supplement_source='WAREHOUSE_RETURN')
   ORDER BY cargo_lot_id FOR UPDATE;
  IF NOT public.log33_warehouse_manifest_ready(r.request_id) THEN RAISE EXCEPTION 'Nguồn Kho không còn đủ điều kiện phân công'; END IF;
 END IF;
 RETURN NEW;
END $$;
