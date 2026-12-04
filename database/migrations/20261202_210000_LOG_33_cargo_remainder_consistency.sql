CREATE FUNCTION public.log33_remainder_issues(p_trip bigint) RETURNS text[]
LANGUAGE sql STABLE AS $$
 WITH balances AS (
   SELECT c.cargo_lot_id, c.cargo_code,
          sum(CASE WHEN s.stop_type='PICKUP' THEN r.actual_quantity ELSE -r.actual_quantity END) AS quantity,
          sum(CASE WHEN s.stop_type='PICKUP' THEN r.actual_weight_kg ELSE -r.actual_weight_kg END) AS kg
   FROM public.stop_cargo_results r
   JOIN public.trip_stops s USING(trip_stop_id)
   JOIN public.cargo_lots c USING(cargo_lot_id)
   WHERE s.trip_id=p_trip AND r.result_status<>'PENDING'
   GROUP BY c.cargo_lot_id, c.cargo_code
 )
 SELECT coalesce(array_agg(format('Lô %s: còn %s đơn vị và %s kg không nhất quán. Cần đối chiếu số liệu thực tế.',
                                  cargo_code, quantity, kg) ORDER BY cargo_lot_id), ARRAY[]::text[])
 FROM balances WHERE quantity<0 OR kg<0 OR (quantity=0)<>(kg=0)
$$;

CREATE FUNCTION public.log33_guard_delivery_remainder() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    trip bigint;
    kind text;
    opposite_quantity numeric;
    opposite_kg numeric;
    quantity numeric;
    kg numeric;
BEGIN
    IF NEW.result_status='PENDING' THEN RETURN NEW; END IF;
    SELECT trip_id, stop_type INTO trip, kind FROM public.trip_stops WHERE trip_stop_id=NEW.trip_stop_id;
    -- Two direct writers for the same lot must see a consistent pair of actual results.
    PERFORM 1 FROM public.cargo_lots WHERE cargo_lot_id=NEW.cargo_lot_id FOR UPDATE;
    SELECT r.actual_quantity, r.actual_weight_kg INTO opposite_quantity, opposite_kg
    FROM public.stop_cargo_results r JOIN public.trip_stops s USING(trip_stop_id)
    WHERE s.trip_id=trip AND s.stop_type<>kind AND r.cargo_lot_id=NEW.cargo_lot_id AND r.result_status<>'PENDING';
    IF kind='DELIVERY' THEN
        quantity := coalesce(opposite_quantity,0)-NEW.actual_quantity;
        kg := coalesce(opposite_kg,0)-NEW.actual_weight_kg;
    ELSIF FOUND THEN
        quantity := NEW.actual_quantity-opposite_quantity;
        kg := NEW.actual_weight_kg-opposite_kg;
    ELSE
        RETURN NEW;
    END IF;
    IF quantity<0 OR kg<0 OR (quantity=0)<>(kg=0) THEN
        RAISE EXCEPTION USING ERRCODE='P3102',
            MESSAGE=format('Lô %s: phần còn giữ %s đơn vị / %s kg không nhất quán.', NEW.cargo_lot_id, quantity, kg);
    END IF;
    RETURN NEW;
END $$;

CREATE TRIGGER trg_log33_delivery_remainder BEFORE INSERT OR UPDATE ON public.stop_cargo_results
FOR EACH ROW EXECUTE FUNCTION public.log33_guard_delivery_remainder();

CREATE FUNCTION public.log33_guard_remainder_close() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF (NEW.status='COMPLETED' AND OLD.status<>'COMPLETED'
        OR NEW.work_completed_at IS NOT NULL AND OLD.work_completed_at IS NULL)
        AND cardinality(public.log33_remainder_issues(OLD.trip_id))>0 THEN
        RAISE EXCEPTION USING ERRCODE='P3102', MESSAGE='Số lượng/kg còn giữ không nhất quán. Cần đối chiếu trước khi hoàn tất.';
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER trg_log33_remainder_close BEFORE UPDATE ON public.trips
FOR EACH ROW EXECUTE FUNCTION public.log33_guard_remainder_close();

CREATE OR REPLACE FUNCTION public.log33_source_weight(p_item bigint) RETURNS numeric LANGUAGE sql STABLE AS $$
 SELECT CASE WHEN cardinality(public.log33_remainder_issues(h.trip_id))=0 THEN coalesce(i.weight_kg,m.weight_kg) END
 FROM public.return_handover_items i
 JOIN public.return_handovers h USING(return_handover_id)
 LEFT JOIN public.warehouse_source_measurements m USING(return_handover_item_id)
 WHERE i.return_handover_item_id=p_item
$$;
