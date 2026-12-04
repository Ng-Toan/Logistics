-- Preserve historical classifications as archival data; new operations do not classify condition.
ALTER TABLE public.return_handover_items RENAME COLUMN condition TO legacy_condition;
ALTER TABLE public.return_handover_items ALTER COLUMN legacy_condition DROP NOT NULL;
ALTER TABLE public.return_handover_items ADD COLUMN weight_kg numeric(14,3) CHECK(weight_kg>0);
COMMENT ON COLUMN public.return_handover_items.legacy_condition IS 'Historical classification only; not an eligibility decision or proof of intact goods.';
ALTER TABLE public.trips ADD COLUMN completed_by_account_id bigint REFERENCES public.accounts(account_id);

-- A later measured fact is separate from the immutable historical handover.
CREATE TABLE public.warehouse_source_measurements(
 return_handover_item_id bigint PRIMARY KEY REFERENCES public.return_handover_items(return_handover_item_id),
 weight_kg numeric(14,3) NOT NULL CHECK(weight_kg>0),basis text NOT NULL CHECK(length(trim(basis))>0),
 measured_by_account_id bigint NOT NULL REFERENCES public.accounts(account_id),measured_at timestamptz NOT NULL);
CREATE FUNCTION public.log33_measurement_guard() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF TG_OP<>'INSERT' THEN RAISE EXCEPTION 'Không sửa/xóa căn cứ cân Kho đã lưu'; END IF;
 PERFORM 1 FROM public.cargo_lots c JOIN public.return_handover_items i ON i.cargo_lot_id=c.cargo_lot_id WHERE i.return_handover_item_id=NEW.return_handover_item_id FOR UPDATE OF c;
 IF NOT EXISTS(SELECT 1 FROM public.return_handover_items i JOIN public.return_handovers h USING(return_handover_id) WHERE i.return_handover_item_id=NEW.return_handover_item_id AND i.weight_kg IS NULL AND h.status='CONFIRMED' AND h.confirmed_at IS NOT NULL)
 OR NOT EXISTS(SELECT 1 FROM public.accounts WHERE account_id=NEW.measured_by_account_id AND role='ADMIN' AND status='ACTIVE' AND NOT must_change_password) THEN RAISE EXCEPTION 'Nguồn chưa xác nhận hoặc người đo không có quyền'; END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_log33_measurement BEFORE INSERT OR UPDATE OR DELETE ON public.warehouse_source_measurements FOR EACH ROW EXECUTE FUNCTION public.log33_measurement_guard();
CREATE FUNCTION public.log33_source_weight(p_item bigint) RETURNS numeric LANGUAGE sql STABLE AS $$
 SELECT COALESCE(i.weight_kg,m.weight_kg) FROM public.return_handover_items i LEFT JOIN public.warehouse_source_measurements m USING(return_handover_item_id) WHERE i.return_handover_item_id=p_item
$$;
CREATE FUNCTION public.log33_trip_issues(p_trip bigint) RETURNS text[] LANGUAGE plpgsql STABLE AS $$
DECLARE t public.trips%ROWTYPE; issues text[]:=ARRAY[]::text[];
BEGIN
 SELECT * INTO t FROM public.trips WHERE trip_id=p_trip;
 IF NOT FOUND THEN RETURN ARRAY['Không tìm thấy chuyến.']; END IF;
 IF t.work_completed_at IS NULL OR t.actual_start_at IS NULL OR t.work_completed_at<t.actual_start_at OR t.work_completed_at>clock_timestamp() THEN issues:=array_append(issues,'Chưa có mốc hoàn tất nhiệm vụ hợp lệ.'); END IF;
 IF (SELECT count(*) FROM public.trip_assignments a WHERE a.trip_id=p_trip AND NOT a.is_current AND a.ended_at=t.work_completed_at AND a.started_at>=a.assigned_at AND a.started_at>=t.actual_start_at AND a.started_at<=t.work_completed_at)<>1 THEN issues:=array_append(issues,'Chưa xác định duy nhất tài xế đã hoàn tất nhiệm vụ.'); END IF;
 IF EXISTS(SELECT 1 FROM public.trip_assignments WHERE trip_id=p_trip AND is_current) THEN issues:=array_append(issues,'Phân công chưa kết thúc.'); END IF;
 IF NOT EXISTS(SELECT 1 FROM public.cargo_lots WHERE request_id=t.request_id) OR EXISTS(
 SELECT 1 FROM public.request_stops rs LEFT JOIN public.trip_stops s ON s.request_stop_id=rs.request_stop_id AND s.trip_id=p_trip
 WHERE rs.request_id=t.request_id AND (s.trip_stop_id IS NULL OR s.status NOT IN ('COMPLETED','PARTIAL','FAILED') OR s.completed_at IS NULL)) THEN issues:=array_append(issues,'Còn điểm chưa có kết quả hoàn tất.'); END IF;
 IF EXISTS(SELECT 1 FROM public.cargo_lots c CROSS JOIN (VALUES('PICKUP'),('DELIVERY')) k(kind)
 WHERE c.request_id=t.request_id AND NOT EXISTS(SELECT 1 FROM public.stop_cargo_results r JOIN public.trip_stops s USING(trip_stop_id)
 WHERE s.trip_id=p_trip AND s.stop_type=k.kind AND s.request_stop_id=CASE WHEN k.kind='PICKUP' THEN c.pickup_stop_id ELSE c.delivery_stop_id END
 AND r.cargo_lot_id=c.cargo_lot_id AND r.result_status<>'PENDING' AND r.actual_quantity IS NOT NULL AND r.actual_weight_kg IS NOT NULL)) THEN issues:=array_append(issues,'Thiếu số lượng/kg thực tế từng lô và điểm.'); END IF;
 IF EXISTS(SELECT 1 FROM public.trip_stops s WHERE s.trip_id=p_trip AND EXISTS(SELECT 1 FROM public.stop_cargo_results r WHERE r.trip_stop_id=s.trip_stop_id AND (r.actual_quantity>0 OR r.actual_weight_kg>0))
 AND NOT EXISTS(SELECT 1 FROM public.attachments a WHERE a.entity_type='TRIP_STOP' AND a.entity_id=s.trip_stop_id)) THEN issues:=array_append(issues,'Thiếu bằng chứng tại điểm có lấy/giao hàng.'); END IF;
 IF EXISTS(SELECT 1 FROM public.cargo_lots c WHERE c.request_id=t.request_id AND (
 (SELECT COALESCE(sum(CASE WHEN s.stop_type='PICKUP' THEN r.actual_quantity ELSE -r.actual_quantity END),0) FROM public.stop_cargo_results r JOIN public.trip_stops s USING(trip_stop_id) WHERE s.trip_id=p_trip AND r.cargo_lot_id=c.cargo_lot_id)>0 OR
 (SELECT COALESCE(sum(CASE WHEN s.stop_type='PICKUP' THEN r.actual_weight_kg ELSE -r.actual_weight_kg END),0) FROM public.stop_cargo_results r JOIN public.trip_stops s USING(trip_stop_id) WHERE s.trip_id=p_trip AND r.cargo_lot_id=c.cargo_lot_id)>0)
 AND NOT EXISTS(SELECT 1 FROM public.return_handovers h JOIN public.return_handover_items i USING(return_handover_id) WHERE h.trip_id=p_trip AND h.status='CONFIRMED' AND h.confirmed_at IS NOT NULL AND i.cargo_lot_id=c.cargo_lot_id
 AND i.quantity=(SELECT sum(CASE WHEN s.stop_type='PICKUP' THEN r.actual_quantity ELSE -r.actual_quantity END) FROM public.stop_cargo_results r JOIN public.trip_stops s USING(trip_stop_id) WHERE s.trip_id=p_trip AND r.cargo_lot_id=c.cargo_lot_id)
 AND EXISTS(SELECT 1 FROM public.attachments a WHERE a.entity_type='RETURN_HANDOVER' AND a.entity_id=h.return_handover_id))) THEN issues:=array_append(issues,'Hàng còn giữ cần bàn giao, bằng chứng và Admin xác nhận Kho.'); END IF;
 RETURN issues;
END $$;
CREATE FUNCTION public.log33_close_guard() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF OLD.status='COMPLETED' AND (NEW.status IS DISTINCT FROM OLD.status OR NEW.completed_at IS DISTINCT FROM OLD.completed_at OR NEW.completed_by_account_id IS DISTINCT FROM OLD.completed_by_account_id) THEN RAISE EXCEPTION 'Không mở lại chuyến đã hoàn tất'; END IF;
 IF NEW.status='COMPLETED' AND OLD.status<>'COMPLETED' THEN
  IF OLD.status<>'AWAITING_RECONCILIATION' OR cardinality(public.log33_trip_issues(OLD.trip_id))>0 OR NEW.completed_at IS NULL OR NEW.completed_at<OLD.work_completed_at
    OR NOT EXISTS(SELECT 1 FROM public.accounts WHERE account_id=NEW.completed_by_account_id AND role='ADMIN' AND status='ACTIVE' AND NOT must_change_password)
    THEN RAISE EXCEPTION 'Chuyến chưa đủ điều kiện hoàn tất vận hành'; END IF;
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_log33_close BEFORE UPDATE ON public.trips FOR EACH ROW EXECUTE FUNCTION public.log33_close_guard();

CREATE FUNCTION public.log33_warehouse_weight_guard() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE available numeric; allocated numeric; origin_delivery public.request_stops%ROWTYPE; target_delivery public.request_stops%ROWTYPE;
BEGIN
 IF NEW.supplement_source IS DISTINCT FROM 'WAREHOUSE_RETURN' THEN RETURN NEW; END IF;
 PERFORM 1 FROM public.cargo_lots WHERE cargo_lot_id=NEW.origin_cargo_lot_id FOR UPDATE;
 SELECT rs.* INTO origin_delivery FROM public.request_stops rs JOIN public.cargo_lots c ON c.delivery_stop_id=rs.request_stop_id WHERE c.cargo_lot_id=NEW.origin_cargo_lot_id;
 SELECT * INTO target_delivery FROM public.request_stops WHERE request_stop_id=NEW.delivery_stop_id;
 IF target_delivery.address IS DISTINCT FROM origin_delivery.address OR target_delivery.latitude IS DISTINCT FROM origin_delivery.latitude OR target_delivery.longitude IS DISTINCT FROM origin_delivery.longitude THEN RAISE EXCEPTION 'Điểm giao không khớp lô nguồn'; END IF;
 SELECT sum(public.log33_source_weight(i.return_handover_item_id)) INTO available FROM public.return_handover_items i JOIN public.return_handovers h USING(return_handover_id) WHERE i.cargo_lot_id=NEW.origin_cargo_lot_id AND h.status='CONFIRMED' AND h.confirmed_at IS NOT NULL;
 SELECT COALESCE(sum(c.weight_kg),0) INTO allocated FROM public.cargo_lots c JOIN public.transport_requests r USING(request_id) WHERE c.origin_cargo_lot_id=NEW.origin_cargo_lot_id AND c.supplement_source='WAREHOUSE_RETURN' AND c.cargo_lot_id<>NEW.cargo_lot_id AND r.deleted_at IS NULL AND r.status<>'CANCELLED';
 IF available IS NULL OR NEW.weight_kg<=0 OR allocated+NEW.weight_kg>available THEN RAISE EXCEPTION 'Nguồn Kho chưa có căn cứ kg hoặc vượt kg còn được chọn'; END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_log33_warehouse_weight BEFORE INSERT OR UPDATE ON public.cargo_lots FOR EACH ROW EXECUTE FUNCTION public.log33_warehouse_weight_guard();

CREATE FUNCTION public.log33_cancel_guard() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF OLD.request_type='REDELIVERY' THEN
  IF OLD.status='CANCELLED' AND NEW.status<>'CANCELLED' THEN RAISE EXCEPTION 'Không mở lại hồ sơ bổ sung đã hủy'; END IF;
  IF NEW.status='CANCELLED' OR NEW.deleted_at IS NOT NULL THEN
   IF EXISTS(SELECT 1 FROM public.trips t WHERE t.request_id=OLD.request_id AND (t.actual_start_at IS NOT NULL OR EXISTS(SELECT 1 FROM public.trip_assignments a WHERE a.trip_id=t.trip_id AND (a.is_current OR a.started_at IS NOT NULL)))) THEN RAISE EXCEPTION 'Không giải phóng nguồn của công việc đã bắt đầu/đang phân công'; END IF;
  END IF;
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_log33_cancel BEFORE UPDATE ON public.transport_requests FOR EACH ROW EXECUTE FUNCTION public.log33_cancel_guard();
CREATE FUNCTION public.log33_assignment_guard() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE r public.transport_requests%ROWTYPE;
BEGIN
 SELECT req.* INTO r FROM public.transport_requests req JOIN public.trips t USING(request_id) WHERE t.trip_id=NEW.trip_id FOR SHARE OF req;
 IF NEW.is_current AND (r.status='CANCELLED' OR r.deleted_at IS NOT NULL) THEN RAISE EXCEPTION 'Hồ sơ đã hủy không được phân công'; END IF;
 IF NEW.is_current AND r.request_type='REDELIVERY' AND EXISTS(SELECT 1 FROM public.cargo_lots WHERE request_id=r.request_id AND supplement_source='WAREHOUSE_RETURN') AND NOT public.log33_warehouse_manifest_ready(r.request_id) THEN RAISE EXCEPTION 'Nguồn Kho không còn đủ điều kiện phân công'; END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_log33_assignment BEFORE INSERT OR UPDATE ON public.trip_assignments FOR EACH ROW EXECUTE FUNCTION public.log33_assignment_guard();

-- Same allocation rules, excluding legitimately cancelled reservations in both write gates.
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

CREATE FUNCTION public.log33_dispatch_manifest_guard() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE c record; source_qty numeric; source_kg numeric; allocated_qty numeric; allocated_kg numeric;
BEGIN
 FOR c IN SELECT l.*, origin.request_id AS origin_request, origin.delivery_stop_id AS origin_delivery
 FROM public.cargo_lots l JOIN public.cargo_lots origin ON origin.cargo_lot_id=l.origin_cargo_lot_id
 WHERE l.request_id=NEW.request_id AND l.supplement_source='WAREHOUSE_RETURN' ORDER BY l.origin_cargo_lot_id LOOP
  PERFORM 1 FROM public.cargo_lots WHERE cargo_lot_id=c.origin_cargo_lot_id FOR UPDATE;
  IF EXISTS(SELECT 1 FROM public.transport_requests WHERE request_id=c.origin_request AND (status='CANCELLED' OR deleted_at IS NOT NULL))
     OR NOT EXISTS(SELECT 1 FROM public.request_stops a JOIN public.request_stops b ON b.request_stop_id=c.delivery_stop_id WHERE a.request_stop_id=c.origin_delivery AND (a.address,a.latitude,a.longitude) IS NOT DISTINCT FROM (b.address,b.latitude,b.longitude)) THEN RAISE EXCEPTION 'Nguồn hoặc điểm giao bổ sung không còn hợp lệ'; END IF;
  SELECT sum(i.quantity),sum(public.log33_source_weight(i.return_handover_item_id)) INTO source_qty,source_kg FROM public.return_handover_items i JOIN public.return_handovers h USING(return_handover_id) WHERE i.cargo_lot_id=c.origin_cargo_lot_id AND h.status='CONFIRMED' AND h.confirmed_at IS NOT NULL;
  SELECT sum(l.quantity),sum(l.weight_kg) INTO allocated_qty,allocated_kg FROM public.cargo_lots l JOIN public.transport_requests r USING(request_id) WHERE l.origin_cargo_lot_id=c.origin_cargo_lot_id AND l.supplement_source='WAREHOUSE_RETURN' AND r.status<>'CANCELLED' AND r.deleted_at IS NULL;
  IF source_qty IS NULL OR source_kg IS NULL OR allocated_qty>source_qty OR allocated_kg>source_kg THEN RAISE EXCEPTION 'Lượng/kg giữ nguồn vượt Kho hoặc thiếu căn cứ'; END IF;
 END LOOP;
 IF EXISTS(SELECT 1 FROM public.cargo_lots WHERE request_id=NEW.request_id AND supplement_source='WAREHOUSE_RETURN') AND NOT public.log33_warehouse_manifest_ready(NEW.request_id) THEN RAISE EXCEPTION 'Manifest giao bổ sung không còn đủ điều kiện'; END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_log33_dispatch_manifest BEFORE INSERT ON public.trips FOR EACH ROW EXECUTE FUNCTION public.log33_dispatch_manifest_guard();
-- Shared read predicate: the eligible list, preview, readiness and assignment must agree.
CREATE FUNCTION public.log33_warehouse_manifest_ready(p_request bigint) RETURNS boolean LANGUAGE sql STABLE AS $$
 SELECT EXISTS(SELECT 1 FROM public.cargo_lots WHERE request_id=p_request)
 AND NOT EXISTS(
  SELECT 1 FROM public.cargo_lots c JOIN public.transport_requests r ON r.request_id=c.request_id
  LEFT JOIN public.cargo_lots origin ON origin.cargo_lot_id=c.origin_cargo_lot_id
  LEFT JOIN public.transport_requests parent ON parent.request_id=origin.request_id
  LEFT JOIN public.request_stops delivery ON delivery.request_stop_id=c.delivery_stop_id
  LEFT JOIN public.request_stops old_delivery ON old_delivery.request_stop_id=origin.delivery_stop_id
  LEFT JOIN public.request_stops pickup ON pickup.request_stop_id=c.pickup_stop_id
  WHERE c.request_id=p_request AND (r.request_type<>'REDELIVERY' OR c.supplement_source IS DISTINCT FROM 'WAREHOUSE_RETURN'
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