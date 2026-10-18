--
-- PostgreSQL database dump
--

\restrict wySr7JuCiUqUmVdsz5YtMTByFqYPNZwCqb3hcn0jv3zRTBuGNCl8csMvi7axR8G

-- Dumped from database version 18.6
-- Dumped by pg_dump version 18.6

-- Started on 2026-10-03 18:05:02

SET statement_timeout = 0;
SET lock_timeout = 0;
SET idle_in_transaction_session_timeout = 0;
SET transaction_timeout = 0;
SET client_encoding = 'UTF8';
SET standard_conforming_strings = on;
SELECT pg_catalog.set_config('search_path', '', false);
SET check_function_bodies = false;
SET xmloption = content;
SET client_min_messages = warning;
SET row_security = off;

--
-- TOC entry 362 (class 1255 OID 18742)
-- Name: assert_driver_schedule_coverage(bigint); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.assert_driver_schedule_coverage(p_driver_id bigint) RETURNS void
    LANGUAGE plpgsql
    AS $$
BEGIN
    IF EXISTS (
        SELECT 1
        FROM public.trip_assignments a
        JOIN public.trips t ON t.trip_id = a.trip_id
        WHERE a.driver_id = p_driver_id
          AND a.is_current
          AND t.status <> 'COMPLETED'
          AND (
              t.planned_start_at IS NULL
              OR t.planned_end_at IS NULL
              OR NOT EXISTS (
                  SELECT 1
                  FROM public.work_schedule_entries e
                  JOIN public.work_schedules s
                    ON s.work_schedule_id = e.work_schedule_id
                  WHERE e.driver_id = p_driver_id
                    AND e.entry_type = 'SHIFT'
                    AND s.status = 'PUBLISHED'
                    AND e.start_at <= t.planned_start_at
                    AND e.end_at >= t.planned_end_at
              )
          )
    ) THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1282',
            MESSAGE =
                'Thay đổi lịch làm mất ca bao phủ chuyến đã phân công; phải xử lý phân công trước.';
    END IF;
END;
$$;


--
-- TOC entry 330 (class 1255 OID 17997)
-- Name: enforce_pickup_before_delivery(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.enforce_pickup_before_delivery() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
DECLARE
    v_request_id bigint;
BEGIN
    -- Không mở lại điểm đã xử lý để thực hiện lần nữa.
    IF TG_OP = 'UPDATE' THEN
        IF OLD.status IN ('COMPLETED', 'PARTIAL', 'FAILED')
           AND NEW.status IN ('PENDING', 'ARRIVED', 'IN_SERVICE') THEN
            RAISE EXCEPTION
                'Không được mở lại điểm đã xử lý để thực hiện lần nữa.';
        END IF;
    END IF;

    IF NEW.stop_type = 'DELIVERY'
       AND NEW.status IN (
           'ARRIVED', 'IN_SERVICE', 'COMPLETED', 'PARTIAL'
       ) THEN

        SELECT request_id
        INTO v_request_id
        FROM public.trips
        WHERE trip_id = NEW.trip_id;

        IF v_request_id IS NULL THEN
            RAISE EXCEPTION 'Không tìm thấy chuyến tương ứng.';
        END IF;

        -- Yêu cầu phải có điểm lấy.
        IF NOT EXISTS (
            SELECT 1
            FROM public.request_stops
            WHERE request_id = v_request_id
              AND stop_type = 'PICKUP'
        ) THEN
            RAISE EXCEPTION 'Yêu cầu chưa có điểm lấy hàng.';
        END IF;

        -- Mọi điểm lấy dự kiến phải có trên chuyến và đã xử lý.
        -- Kiểm cả điểm chưa được tạo trong trip_stops.
        IF EXISTS (
            SELECT 1
            FROM public.request_stops rs
            WHERE rs.request_id = v_request_id
              AND rs.stop_type = 'PICKUP'
              AND NOT EXISTS (
                  SELECT 1
                  FROM public.trip_stops ps
                  WHERE ps.trip_id = NEW.trip_id
                    AND ps.request_stop_id = rs.request_stop_id
                    AND ps.stop_type = 'PICKUP'
                    AND ps.status IN (
                        'COMPLETED', 'PARTIAL', 'FAILED'
                    )
              )
        ) THEN
            RAISE EXCEPTION
                'Phải xử lý xong tất cả điểm lấy trước khi giao.';
        END IF;

        -- Phải có hàng thực nhận dành cho chính điểm giao này.
        IF NOT EXISTS (
            SELECT 1
            FROM public.cargo_lots c
            JOIN public.trip_stops ps
              ON ps.trip_id = NEW.trip_id
             AND ps.request_stop_id = c.pickup_stop_id
             AND ps.stop_type = 'PICKUP'
            JOIN public.stop_cargo_results r
              ON r.trip_stop_id = ps.trip_stop_id
             AND r.cargo_lot_id = c.cargo_lot_id
            WHERE c.request_id = v_request_id
              AND c.delivery_stop_id = NEW.request_stop_id
              AND r.result_status <> 'PENDING'
              AND r.actual_quantity > 0
        ) THEN
            RAISE EXCEPTION
                'Không có hàng thực nhận để thực hiện điểm giao này.';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 358 (class 1255 OID 18639)
-- Name: lock_schedule_entry_drivers(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.lock_schedule_entry_drivers() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_old_driver bigint;
    v_new_driver bigint;
BEGIN
    IF current_setting('transaction_isolation')
            <> 'read committed' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1278',
            MESSAGE = 'Ghi lịch làm việc phải dùng READ COMMITTED.';
    END IF;

    IF TG_OP IN ('UPDATE', 'DELETE') THEN
        v_old_driver := OLD.driver_id;
    END IF;

    IF TG_OP IN ('INSERT', 'UPDATE') THEN
        v_new_driver := NEW.driver_id;
    END IF;

    PERFORM driver_id
    FROM public.drivers
    WHERE driver_id IN (v_old_driver, v_new_driver)
    ORDER BY driver_id
    FOR UPDATE;

    IF TG_OP = 'DELETE' THEN
        RETURN OLD;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 368 (class 1255 OID 18869)
-- Name: lock_trip_before_assignment(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.lock_trip_before_assignment() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
BEGIN
    IF NEW.is_current THEN
        IF current_setting('transaction_isolation')
                <> 'read committed' THEN
            RAISE EXCEPTION
                'Tạo phân công hiện tại phải dùng READ COMMITTED.';
        END IF;

        PERFORM 1
        FROM public.trips
        WHERE trip_id = NEW.trip_id
        FOR UPDATE;

        IF NOT FOUND THEN
            RAISE EXCEPTION 'Không tìm thấy Trip để phân công.';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 313 (class 1255 OID 17969)
-- Name: normalize_and_reset_customer_email(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.normalize_and_reset_customer_email() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
    NEW.customer_code := upper(trim(NEW.customer_code));
    NEW.email := lower(trim(NEW.email));
    IF TG_OP = 'UPDATE' AND lower(OLD.email) <> NEW.email THEN NEW.email_verified_at := NULL; END IF;
    RETURN NEW;
END;
$$;


--
-- TOC entry 357 (class 1255 OID 18637)
-- Name: prevent_assignment_delete(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.prevent_assignment_delete() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
    RAISE EXCEPTION USING
        ERRCODE = 'P1277',
        MESSAGE =
            'Không được xóa lịch sử phân công; hãy kết thúc phân công bằng is_current=false và ghi thời gian/lý do.';
END;
$$;


--
-- TOC entry 329 (class 1255 OID 18005)
-- Name: prevent_audit_change(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.prevent_audit_change() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
    RAISE EXCEPTION 'Audit logs are append-only';
END;
$$;


--
-- TOC entry 332 (class 1255 OID 17977)
-- Name: prevent_late_request_cancellation(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.prevent_late_request_cancellation() RETURNS trigger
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


--
-- TOC entry 351 (class 1255 OID 18509)
-- Name: protect_allocated_pickup_result(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.protect_allocated_pickup_result() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_cargo_id bigint;
    v_stop_id bigint;
    v_stop_type text;
BEGIN
    IF TG_OP = 'UPDATE' THEN
        IF NEW IS NOT DISTINCT FROM OLD THEN
            RETURN NEW;
        END IF;
    END IF;

    IF TG_OP = 'DELETE' THEN
        v_cargo_id := OLD.cargo_lot_id;
        v_stop_id := OLD.trip_stop_id;
    ELSE
        v_cargo_id := NEW.cargo_lot_id;
        v_stop_id := NEW.trip_stop_id;
    END IF;

    SELECT stop_type
    INTO v_stop_type
    FROM public.trip_stops
    WHERE trip_stop_id = v_stop_id;

    IF v_stop_type = 'PICKUP' THEN
        IF current_setting('transaction_isolation')
                <> 'read committed' THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1241',
                MESSAGE =
                    'Ghi kết quả lấy hàng phải dùng READ COMMITTED.';
        END IF;

        PERFORM 1
        FROM public.cargo_lots
        WHERE cargo_lot_id = v_cargo_id
        FOR UPDATE;

        IF EXISTS (
            SELECT 1
            FROM public.cargo_lots c
            WHERE c.origin_cargo_lot_id = v_cargo_id
              AND c.supplement_source = 'UNCOLLECTED'
        ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1242',
                MESSAGE =
                    'Phần chưa lấy đã được phân bổ; không được thêm, sửa hoặc xóa kết quả lấy của lô nguồn.';
        END IF;
    END IF;

    IF TG_OP = 'DELETE' THEN
        RETURN OLD;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 363 (class 1255 OID 18743)
-- Name: protect_assigned_schedule(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.protect_assigned_schedule() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_old_driver bigint;
    v_new_driver bigint;
    v_driver record;
BEGIN
    IF current_setting('transaction_isolation')
            <> 'read committed' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1280',
            MESSAGE = 'Thay đổi lịch phải dùng READ COMMITTED.';
    END IF;

    IF TG_TABLE_NAME = 'work_schedule_entries' THEN
        IF TG_OP IN ('UPDATE', 'DELETE') THEN
            v_old_driver := OLD.driver_id;
        END IF;

        IF TG_OP IN ('INSERT', 'UPDATE') THEN
            v_new_driver := NEW.driver_id;
        END IF;

        PERFORM driver_id
        FROM public.drivers
        WHERE driver_id IN (v_old_driver, v_new_driver)
        ORDER BY driver_id
        FOR UPDATE;

        FOR v_driver IN
            SELECT DISTINCT driver_id
            FROM public.drivers
            WHERE driver_id IN (v_old_driver, v_new_driver)
            ORDER BY driver_id
        LOOP
            PERFORM public.assert_driver_schedule_coverage(
                v_driver.driver_id
            );
        END LOOP;

    ELSIF TG_TABLE_NAME = 'work_schedules' THEN
        -- Hàm này được gắn AFTER UPDATE cho bảng lịch cha.
        -- Không được thu hẹp kỳ làm các ca hiện có nằm ngoài kỳ.
        IF EXISTS (
            SELECT 1
            FROM public.work_schedule_entries e
            WHERE e.work_schedule_id = NEW.work_schedule_id
              AND (
                  (e.start_at AT TIME ZONE 'Asia/Ho_Chi_Minh')::date
                      < NEW.period_start
                  OR
                  (e.end_at AT TIME ZONE 'Asia/Ho_Chi_Minh')::date
                      > NEW.period_end
              )
        ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1283',
                MESSAGE = 'Kỳ lịch mới không bao phủ các ca hiện có.';
        END IF;

        PERFORM d.driver_id
        FROM public.drivers d
        WHERE EXISTS (
            SELECT 1
            FROM public.work_schedule_entries e
            WHERE e.work_schedule_id = NEW.work_schedule_id
              AND e.driver_id = d.driver_id
        )
        ORDER BY d.driver_id
        FOR UPDATE;

        FOR v_driver IN
            SELECT DISTINCT e.driver_id
            FROM public.work_schedule_entries e
            WHERE e.work_schedule_id = NEW.work_schedule_id
            ORDER BY e.driver_id
        LOOP
            PERFORM public.assert_driver_schedule_coverage(
                v_driver.driver_id
            );
        END LOOP;
    END IF;

    -- AFTER trigger không thay đổi NEW/OLD.
    RETURN NULL;
END;
$$;


--
-- TOC entry 352 (class 1255 OID 18310)
-- Name: protect_cargo_result_basis(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.protect_cargo_result_basis() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
    IF NEW.request_id IS DISTINCT FROM OLD.request_id
       OR NEW.pickup_stop_id IS DISTINCT FROM OLD.pickup_stop_id
       OR NEW.delivery_stop_id IS DISTINCT FROM OLD.delivery_stop_id
       OR NEW.origin_cargo_lot_id
            IS DISTINCT FROM OLD.origin_cargo_lot_id
       OR NEW.quantity IS DISTINCT FROM OLD.quantity
       OR NEW.unit IS DISTINCT FROM OLD.unit
       OR NEW.weight_kg IS DISTINCT FROM OLD.weight_kg
       OR NEW.supplement_source
            IS DISTINCT FROM OLD.supplement_source
       OR NEW.supplier_stock_confirmed_at
            IS DISTINCT FROM OLD.supplier_stock_confirmed_at
    THEN
        IF EXISTS (
            SELECT 1
            FROM public.stop_cargo_results r
            WHERE r.cargo_lot_id = OLD.cargo_lot_id
        ) OR EXISTS (
            SELECT 1
            FROM public.cargo_lots c
            WHERE c.origin_cargo_lot_id = OLD.cargo_lot_id
        ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1170',
                MESSAGE =
                    'Lô đã có kết quả hoặc đã làm nguồn bổ sung không được đổi dữ liệu nền.';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 350 (class 1255 OID 18440)
-- Name: protect_confirmed_return_handover_delete(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.protect_confirmed_return_handover_delete() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
    IF OLD.status = 'CONFIRMED' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1223',
            MESSAGE = 'Không được xóa phiếu bàn giao đã xác nhận.';
    END IF;

    RETURN OLD;
END;
$$;


--
-- TOC entry 349 (class 1255 OID 18438)
-- Name: protect_confirmed_return_results(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.protect_confirmed_return_results() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_old_stop bigint;
    v_old_cargo bigint;
    v_new_stop bigint;
    v_new_cargo bigint;
    v_pair record;
BEGIN
    IF TG_OP = 'UPDATE' THEN
        IF NEW IS NOT DISTINCT FROM OLD THEN
            RETURN NEW;
        END IF;
    END IF;

    IF current_setting('transaction_isolation')
            <> 'read committed' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1220',
            MESSAGE = 'Ghi kết quả hàng phải dùng READ COMMITTED.';
    END IF;

    IF TG_OP IN ('UPDATE', 'DELETE') THEN
        v_old_stop := OLD.trip_stop_id;
        v_old_cargo := OLD.cargo_lot_id;
    END IF;

    IF TG_OP IN ('INSERT', 'UPDATE') THEN
        v_new_stop := NEW.trip_stop_id;
        v_new_cargo := NEW.cargo_lot_id;
    END IF;

    -- Khóa trước khi kiểm tra phiếu đã xác nhận.
    PERFORM c.cargo_lot_id
    FROM public.cargo_lots c
    WHERE c.cargo_lot_id IN (v_old_cargo, v_new_cargo)
    ORDER BY c.cargo_lot_id
    FOR UPDATE;

    -- Kiểm tra cả liên kết cũ và mới nếu UPDATE.
    FOR v_pair IN
        SELECT DISTINCT s.trip_id, k.cargo_lot_id
        FROM (
            VALUES
                (v_old_stop, v_old_cargo),
                (v_new_stop, v_new_cargo)
        ) AS k(trip_stop_id, cargo_lot_id)
        JOIN public.trip_stops s
            ON s.trip_stop_id = k.trip_stop_id
    LOOP
        IF EXISTS (
            SELECT 1
            FROM public.return_handovers h
            JOIN public.return_handover_items i
                ON i.return_handover_id = h.return_handover_id
            WHERE h.trip_id = v_pair.trip_id
              AND h.status = 'CONFIRMED'
              AND i.cargo_lot_id = v_pair.cargo_lot_id
        ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1222',
                MESSAGE =
                    'Không được thêm, sửa hoặc xóa kết quả hàng đã làm căn cứ bàn giao được xác nhận.';
        END IF;
    END LOOP;

    IF TG_OP = 'DELETE' THEN
        RETURN OLD;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 364 (class 1255 OID 18746)
-- Name: protect_locked_payroll(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.protect_locked_payroll() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_period_id bigint;
    v_period_status text;
    v_item_id bigint;
BEGIN
    IF current_setting('transaction_isolation')
            <> 'read committed' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1290',
            MESSAGE = 'Ghi dữ liệu lương phải dùng READ COMMITTED.';
    END IF;

    -- Mỗi nhánh chỉ truy cập các trường của đúng bảng.
    IF TG_TABLE_NAME = 'payroll_periods' THEN
        IF TG_OP = 'DELETE' THEN
            IF OLD.status IN ('LOCKED', 'PAID') THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1291',
                    MESSAGE = 'Không được xóa kỳ lương đã khóa hoặc đã trả.';
            END IF;

            RETURN OLD;
        END IF;

        IF TG_OP = 'INSERT' THEN
            IF NEW.status IS DISTINCT FROM 'DRAFT' THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1291',
                    MESSAGE = 'Kỳ lương mới phải bắt đầu ở DRAFT.';
            END IF;
        ELSE
            IF NEW.payroll_period_id
                    IS DISTINCT FROM OLD.payroll_period_id THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1291',
                    MESSAGE = 'Không được đổi định danh kỳ lương.';
            END IF;

            IF OLD.status IN ('LOCKED', 'PAID') THEN
                -- Chỉ cho đổi trạng thái trả tiền và thời điểm trả.
                -- updated_at/row_version do trigger phiên bản quản lý.
                IF (
                    to_jsonb(NEW)
                    - ARRAY['status', 'paid_at', 'updated_at', 'row_version']
                ) IS DISTINCT FROM (
                    to_jsonb(OLD)
                    - ARRAY['status', 'paid_at', 'updated_at', 'row_version']
                ) THEN
                    RAISE EXCEPTION USING
                        ERRCODE = 'P1291',
                        MESSAGE = 'Không được sửa nội dung kỳ lương đã khóa.';
                END IF;

                IF OLD.status = 'LOCKED' THEN
                    IF NEW.status NOT IN ('LOCKED', 'PAID') THEN
                        RAISE EXCEPTION USING
                            ERRCODE = 'P1291',
                            MESSAGE = 'Kỳ lương đã khóa không được mở lại.';
                    END IF;
                ELSE
                    IF NEW.status IS DISTINCT FROM 'PAID'
                       OR NEW.paid_at IS DISTINCT FROM OLD.paid_at THEN
                        RAISE EXCEPTION USING
                            ERRCODE = 'P1291',
                            MESSAGE =
                                'Không được thay trạng thái hoặc thời điểm kỳ đã trả.';
                    END IF;
                END IF;
            END IF;

            IF NEW.status = 'LOCKED'
               AND OLD.status IS DISTINCT FROM 'LOCKED' THEN
                IF OLD.status IS DISTINCT FROM 'APPROVED' THEN
                    RAISE EXCEPTION USING
                        ERRCODE = 'P1291',
                        MESSAGE = 'Chỉ khóa kỳ lương đã APPROVED.';
                END IF;

                IF EXISTS (
                    SELECT 1
                    FROM public.payroll_items i
                    WHERE i.payroll_period_id = NEW.payroll_period_id
                      AND i.status NOT IN ('APPROVED', 'PAID')
                ) THEN
                    RAISE EXCEPTION USING
                        ERRCODE = 'P1291',
                        MESSAGE = 'Phải duyệt các bảng lương trước khi khóa kỳ.';
                END IF;
            END IF;

            IF NEW.status = 'PAID'
               AND OLD.status NOT IN ('LOCKED', 'PAID') THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1291',
                    MESSAGE = 'Phải khóa kỳ lương trước khi ghi đã trả.';
            END IF;
        END IF;

        IF NEW.status IN ('APPROVED', 'LOCKED', 'PAID')
           AND NEW.approved_at IS NULL THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1291',
                MESSAGE = 'Kỳ lương đã duyệt phải có thời điểm duyệt.';
        END IF;

        IF NEW.status = 'PAID' THEN
            IF NEW.paid_at IS NULL
               OR EXISTS (
                   SELECT 1
                   FROM public.payroll_items i
                   WHERE i.payroll_period_id = NEW.payroll_period_id
                     AND i.status <> 'PAID'
               ) THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1291',
                    MESSAGE =
                        'Chỉ ghi kỳ PAID khi các bảng lương đã trả và có thời điểm trả.';
            END IF;
        ELSE
            IF NEW.paid_at IS NOT NULL THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1291',
                    MESSAGE = 'Kỳ chưa PAID không được có thời điểm trả.';
            END IF;
        END IF;

        RETURN NEW;

    ELSIF TG_TABLE_NAME = 'payroll_items' THEN
        IF TG_OP = 'UPDATE' THEN
            IF NEW.payroll_item_id IS DISTINCT FROM OLD.payroll_item_id
               OR NEW.payroll_period_id
                    IS DISTINCT FROM OLD.payroll_period_id
               OR NEW.driver_id IS DISTINCT FROM OLD.driver_id THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1292',
                    MESSAGE =
                        'Không được đổi định danh, kỳ hoặc tài xế của bảng lương.';
            END IF;
        END IF;

        IF TG_OP = 'DELETE' THEN
            v_period_id := OLD.payroll_period_id;
        ELSE
            v_period_id := NEW.payroll_period_id;
        END IF;

    ELSIF TG_TABLE_NAME = 'payroll_segments' THEN
        IF TG_OP = 'UPDATE' THEN
            IF NEW.payroll_segment_id
                    IS DISTINCT FROM OLD.payroll_segment_id
               OR NEW.payroll_item_id
                    IS DISTINCT FROM OLD.payroll_item_id THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1293',
                    MESSAGE =
                        'Không được đổi định danh hoặc chuyển đoạn lương sang bảng khác.';
            END IF;
        END IF;

        IF TG_OP = 'DELETE' THEN
            v_item_id := OLD.payroll_item_id;
        ELSE
            v_item_id := NEW.payroll_item_id;
        END IF;

        SELECT payroll_period_id
        INTO v_period_id
        FROM public.payroll_items
        WHERE payroll_item_id = v_item_id;

        IF NOT FOUND THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1293',
                MESSAGE = 'Không tìm thấy bảng lương của đoạn quãng đường.';
        END IF;
    ELSE
        RAISE EXCEPTION 'Hàm bảo vệ lương được gắn vào bảng không phù hợp.';
    END IF;

    -- Ghi bảng lương/đoạn lương cùng kỳ dùng chung khóa kỳ.
    SELECT status
    INTO v_period_status
    FROM public.payroll_periods
    WHERE payroll_period_id = v_period_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1293',
            MESSAGE = 'Không tìm thấy kỳ lương.';
    END IF;

    IF v_period_status = 'PAID' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1293',
            MESSAGE = 'Không được thay đổi dữ liệu của kỳ đã trả.';
    END IF;

    IF v_period_status = 'LOCKED' THEN
        IF TG_TABLE_NAME = 'payroll_segments' THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1293',
                MESSAGE =
                    'Kỳ đã khóa không được thêm, sửa hoặc xóa đoạn lương.';
        END IF;

        IF TG_OP <> 'UPDATE' THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1292',
                MESSAGE =
                    'Kỳ đã khóa không được thêm hoặc xóa bảng lương.';
        END IF;

        IF (
            to_jsonb(NEW) - ARRAY['status', 'paid_at']
        ) IS DISTINCT FROM (
            to_jsonb(OLD) - ARRAY['status', 'paid_at']
        ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1292',
                MESSAGE = 'Không được sửa số liệu bảng lương đã khóa.';
        END IF;

        IF OLD.status = 'PAID' THEN
            IF NEW.status IS DISTINCT FROM OLD.status
               OR NEW.paid_at IS DISTINCT FROM OLD.paid_at THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1292',
                    MESSAGE = 'Không được thay kết quả bảng lương đã trả.';
            END IF;
        ELSE
            IF NEW.status IS DISTINCT FROM OLD.status
               AND NEW.status IS DISTINCT FROM 'PAID' THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1292',
                    MESSAGE = 'Bảng lương đã khóa chỉ được chuyển sang PAID.';
            END IF;
        END IF;
    END IF;

    IF TG_TABLE_NAME = 'payroll_items' THEN
        IF TG_OP <> 'DELETE' THEN
            IF NEW.status = 'PAID' THEN
                IF v_period_status <> 'LOCKED'
                   OR NEW.paid_at IS NULL THEN
                    RAISE EXCEPTION USING
                        ERRCODE = 'P1292',
                        MESSAGE =
                            'Chỉ ghi trả tiền sau khi khóa kỳ và phải có thời điểm trả.';
                END IF;
            ELSE
                IF NEW.paid_at IS NOT NULL THEN
                    RAISE EXCEPTION USING
                        ERRCODE = 'P1292',
                        MESSAGE = 'Bảng lương chưa PAID không có thời điểm trả.';
                END IF;
            END IF;
        END IF;
    END IF;

    IF TG_OP = 'DELETE' THEN
        RETURN OLD;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 366 (class 1255 OID 18808)
-- Name: protect_pickup_result_delete(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.protect_pickup_result_delete() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
DECLARE
    v_trip_id bigint;
    v_stop_type text;
BEGIN
    SELECT trip_id, stop_type
    INTO v_trip_id, v_stop_type
    FROM public.trip_stops
    WHERE trip_stop_id = OLD.trip_stop_id;

    IF NOT FOUND THEN
        RAISE EXCEPTION
            'Không tìm thấy điểm của kết quả hàng cần xóa.';
    END IF;

    IF v_stop_type <> 'PICKUP' THEN
        RETURN OLD;
    END IF;

    IF current_setting('transaction_isolation')
            <> 'read committed' THEN
        RAISE EXCEPTION
            'Xóa kết quả lấy hàng phải dùng READ COMMITTED.';
    END IF;

    -- Cùng khóa lô với luồng ghi kết quả lấy/giao hiện có.
    PERFORM 1
    FROM public.cargo_lots
    WHERE cargo_lot_id = OLD.cargo_lot_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Không tìm thấy lô hàng.';
    END IF;

    IF EXISTS (
        SELECT 1
        FROM public.stop_cargo_results r
        JOIN public.trip_stops s
          ON s.trip_stop_id = r.trip_stop_id
        WHERE s.trip_id = v_trip_id
          AND s.stop_type = 'DELIVERY'
          AND r.cargo_lot_id = OLD.cargo_lot_id
          AND r.result_status <> 'PENDING'
    ) THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1401',
            MESSAGE =
                'Đã có kết quả giao; không được xóa kết quả lấy làm căn cứ.';
    END IF;

    RETURN OLD;
END;
$$;


--
-- TOC entry 356 (class 1255 OID 18635)
-- Name: protect_quotation_charge_items(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.protect_quotation_charge_items() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_quote_id bigint;
    v_status text;
BEGIN
    IF TG_OP = 'UPDATE' THEN
        IF NEW.quotation_charge_item_id
                IS DISTINCT FROM OLD.quotation_charge_item_id
           OR NEW.quotation_id IS DISTINCT FROM OLD.quotation_id THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1274',
                MESSAGE =
                    'Không được đổi định danh hoặc chuyển dòng tiền sang báo giá khác.';
        END IF;
    END IF;

    IF TG_OP = 'DELETE' THEN
        v_quote_id := OLD.quotation_id;
    ELSE
        v_quote_id := NEW.quotation_id;
    END IF;

    IF current_setting('transaction_isolation')
            <> 'read committed' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1275',
            MESSAGE = 'Ghi chi tiết báo giá phải dùng READ COMMITTED.';
    END IF;

    SELECT status
    INTO v_status
    FROM public.quotations
    WHERE quotation_id = v_quote_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1274',
            MESSAGE = 'Không tìm thấy báo giá.';
    END IF;

    IF v_status IS DISTINCT FROM 'DRAFT' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1276',
            MESSAGE =
                'Báo giá đã gửi không được thêm, sửa hoặc xóa dòng tiền; hãy tạo phiên bản mới.';
    END IF;

    IF TG_OP = 'DELETE' THEN
        RETURN OLD;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 334 (class 1255 OID 17983)
-- Name: protect_sent_contract(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.protect_sent_contract() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
BEGIN
    -- Không xóa hoặc thay thời điểm khách đã chấp thuận.
    IF OLD.accepted_at IS NOT NULL
       AND NEW.accepted_at IS DISTINCT FROM OLD.accepted_at THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1023',
            MESSAGE =
            'Không được xóa hoặc thay thời điểm chấp thuận hợp đồng.';
    END IF;

    IF OLD.status <> 'DRAFT' THEN
        IF NEW.status = 'DRAFT' THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1024',
                MESSAGE =
                'Không được đưa hợp đồng đã gửi về nháp để sửa.';
        END IF;

        IF NEW.contract_number IS DISTINCT FROM OLD.contract_number
           OR NEW.request_id IS DISTINCT FROM OLD.request_id
           OR NEW.quotation_id IS DISTINCT FROM OLD.quotation_id
           OR NEW.version_number IS DISTINCT FROM OLD.version_number
           OR NEW.customer_snapshot IS DISTINCT FROM OLD.customer_snapshot
           OR NEW.total_amount IS DISTINCT FROM OLD.total_amount
           OR NEW.deposit_percentage IS DISTINCT FROM OLD.deposit_percentage
           OR NEW.deposit_amount IS DISTINCT FROM OLD.deposit_amount
           OR NEW.remaining_amount IS DISTINCT FROM OLD.remaining_amount THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1020',
                MESSAGE =
                'Nội dung hợp đồng đã gửi không được sửa; hãy tạo phiên bản mới.';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 333 (class 1255 OID 17981)
-- Name: protect_sent_quotation(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.protect_sent_quotation() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
BEGIN
    IF OLD.status <> 'DRAFT' THEN
        IF NEW.status = 'DRAFT' THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1022',
                MESSAGE =
                'Không được đưa báo giá đã gửi về nháp để sửa.';
        END IF;

        IF NEW.quotation_number IS DISTINCT FROM OLD.quotation_number
           OR NEW.request_id IS DISTINCT FROM OLD.request_id
           OR NEW.pricing_rule_id IS DISTINCT FROM OLD.pricing_rule_id
           OR NEW.version_number IS DISTINCT FROM OLD.version_number
           OR NEW.subtotal_amount IS DISTINCT FROM OLD.subtotal_amount
           OR NEW.discount_amount IS DISTINCT FROM OLD.discount_amount
           OR NEW.total_amount IS DISTINCT FROM OLD.total_amount
           OR NEW.valid_until IS DISTINCT FROM OLD.valid_until THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1021',
                MESSAGE =
                'Nội dung báo giá đã gửi không được sửa; hãy tạo phiên bản mới.';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 353 (class 1255 OID 18511)
-- Name: protect_supplement_request_links(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.protect_supplement_request_links() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
    IF NEW.request_id IS DISTINCT FROM OLD.request_id
       OR NEW.request_type IS DISTINCT FROM OLD.request_type
       OR NEW.parent_request_id IS DISTINCT FROM OLD.parent_request_id
       OR NEW.customer_id IS DISTINCT FROM OLD.customer_id
    THEN
        IF EXISTS (
            SELECT 1
            FROM public.cargo_lots c
            WHERE c.request_id = OLD.request_id
        ) OR EXISTS (
            SELECT 1
            FROM public.transport_requests r
            WHERE r.parent_request_id = OLD.request_id
        ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1243',
                MESSAGE =
                    'Yêu cầu đã có lô hàng hoặc yêu cầu con không được đổi định danh, loại, yêu cầu cha hoặc khách hàng.';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 354 (class 1255 OID 18562)
-- Name: protect_trip_cargo_manifest(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.protect_trip_cargo_manifest() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_request_id bigint;
BEGIN
    IF TG_OP = 'UPDATE' THEN
        IF NEW IS NOT DISTINCT FROM OLD THEN
            RETURN NEW;
        END IF;

        IF NEW.request_id IS DISTINCT FROM OLD.request_id THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1250',
                MESSAGE = 'Không được chuyển lô đã lưu sang yêu cầu khác.';
        END IF;
    END IF;

    IF TG_OP = 'DELETE' THEN
        v_request_id := OLD.request_id;
    ELSE
        v_request_id := NEW.request_id;
    END IF;

    IF current_setting('transaction_isolation')
            <> 'read committed' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1251',
            MESSAGE = 'Ghi lô hàng phải dùng READ COMMITTED.';
    END IF;

    PERFORM 1
    FROM public.transport_requests
    WHERE request_id = v_request_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1252',
            MESSAGE = 'Không tìm thấy yêu cầu của lô hàng.';
    END IF;

    IF EXISTS (
        SELECT 1
        FROM public.trips
        WHERE request_id = v_request_id
    ) THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1253',
            MESSAGE =
                'Yêu cầu đã có chuyến; không được thêm, sửa hoặc xóa lô hàng.';
    END IF;

    IF TG_OP = 'DELETE' THEN
        RETURN OLD;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 344 (class 1255 OID 18292)
-- Name: protect_trip_stop_result_links(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.protect_trip_stop_result_links() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
    IF NEW.trip_id IS DISTINCT FROM OLD.trip_id
       OR NEW.request_stop_id IS DISTINCT FROM OLD.request_stop_id
       OR NEW.stop_type IS DISTINCT FROM OLD.stop_type THEN

        IF EXISTS (
            SELECT 1
            FROM public.stop_cargo_results r
            WHERE r.trip_stop_id = OLD.trip_stop_id
        ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1160',
                MESSAGE =
                    'Điểm chuyến đã có bản ghi kết quả hàng không được đổi chuyến, điểm nguồn hoặc loại điểm.';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 343 (class 1255 OID 18266)
-- Name: protect_used_request_stop_links(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.protect_used_request_stop_links() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
    IF NEW.request_id IS DISTINCT FROM OLD.request_id
       OR NEW.stop_type IS DISTINCT FROM OLD.stop_type THEN

        IF EXISTS (
            SELECT 1
            FROM public.cargo_lots c
            WHERE c.pickup_stop_id = OLD.request_stop_id
               OR c.delivery_stop_id = OLD.request_stop_id
        ) OR EXISTS (
            SELECT 1
            FROM public.trip_stops s
            WHERE s.request_stop_id = OLD.request_stop_id
        ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1150',
                MESSAGE =
                    'Điểm đã được sử dụng không được đổi yêu cầu hoặc loại PICKUP/DELIVERY.';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 312 (class 1255 OID 17949)
-- Name: set_updated_at_and_version(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.set_updated_at_and_version() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
    NEW.updated_at := CURRENT_TIMESTAMP;
    NEW.row_version := OLD.row_version + 1;
    RETURN NEW;
END;
$$;


--
-- TOC entry 336 (class 1255 OID 17995)
-- Name: sync_trip_current_driver(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.sync_trip_current_driver() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_current_driver_id bigint;
BEGIN
    -- Khóa dòng chuyến trước khi đọc và đồng bộ phân công.
    PERFORM 1
    FROM public.trips
    WHERE trip_id = NEW.trip_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1070',
            MESSAGE = 'Không tìm thấy chuyến để đồng bộ tài xế.';
    END IF;

    -- Đọc phân công hiện tại thực sự,
    -- không suy ra tài xế từ riêng bản ghi đang cập nhật.
    SELECT driver_id
    INTO v_current_driver_id
    FROM public.trip_assignments
    WHERE trip_id = NEW.trip_id
      AND is_current = true;

    UPDATE public.trips
    SET current_driver_id = v_current_driver_id,
        status = CASE
            WHEN v_current_driver_id IS NOT NULL
                 AND status IN (
                     'WAITING_ASSIGNMENT',
                     'AWAITING_DRIVER_RESPONSE'
                 )
                THEN 'ASSIGNED'

            WHEN v_current_driver_id IS NULL
                 AND status = 'ASSIGNED'
                 AND actual_start_at IS NULL
                THEN 'WAITING_ASSIGNMENT'

            ELSE status
        END
    WHERE trip_id = NEW.trip_id;

    RETURN NEW;
END;
$$;


--
-- TOC entry 365 (class 1255 OID 18871)
-- Name: validate_assigned_trip_time(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.validate_assigned_trip_time() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
DECLARE
    v_driver_id bigint;
BEGIN
    IF NEW.planned_start_at IS NOT DISTINCT FROM OLD.planned_start_at
       AND NEW.planned_end_at IS NOT DISTINCT FROM OLD.planned_end_at THEN
        RETURN NEW;
    END IF;

    IF current_setting('transaction_isolation')
            <> 'read committed' THEN
        RAISE EXCEPTION
            'Đổi giờ Trip phải dùng READ COMMITTED.';
    END IF;

    SELECT driver_id
    INTO v_driver_id
    FROM public.trip_assignments
    WHERE trip_id = NEW.trip_id
      AND is_current = true;

    IF v_driver_id IS NULL THEN
        RETURN NEW;
    END IF;

    -- Cùng khóa Driver với phân công và thay đổi lịch.
    PERFORM 1
    FROM public.drivers
    WHERE driver_id = v_driver_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Không tìm thấy Driver của phân công.';
    END IF;

    IF NEW.planned_start_at IS NULL
       OR NEW.planned_end_at IS NULL
       OR NEW.planned_end_at <= NEW.planned_start_at THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1403',
            MESSAGE =
                'Trip đã phân công phải có khoảng thời gian dự kiến hợp lệ.';
    END IF;

    IF NOT EXISTS (
        SELECT 1
        FROM public.work_schedule_entries e
        JOIN public.work_schedules s
          ON s.work_schedule_id = e.work_schedule_id
        WHERE e.driver_id = v_driver_id
          AND e.entry_type = 'SHIFT'
          AND s.status = 'PUBLISHED'
          AND e.start_at <= NEW.planned_start_at
          AND e.end_at >= NEW.planned_end_at
    ) THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1404',
            MESSAGE =
                'Giờ mới của Trip không nằm trọn trong ca đã công bố của Driver.';
    END IF;

    IF NEW.status <> 'COMPLETED' AND EXISTS (
        SELECT 1
        FROM public.trip_assignments a
        JOIN public.trips t ON t.trip_id = a.trip_id
        WHERE a.driver_id = v_driver_id
          AND a.is_current = true
          AND t.trip_id <> NEW.trip_id
          AND t.status <> 'COMPLETED'
          AND tstzrange(
                t.planned_start_at,
                t.planned_end_at,
                '[)'
              ) && tstzrange(
                NEW.planned_start_at,
                NEW.planned_end_at,
                '[)'
              )
    ) THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1405',
            MESSAGE =
                'Giờ mới của Trip trùng chuyến khác của Driver.';
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 326 (class 1255 OID 17991)
-- Name: validate_assignment_offer_response(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.validate_assignment_offer_response() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_now timestamptz;
    v_new_acceptance boolean;
BEGIN
    v_now := clock_timestamp();

    IF TG_OP = 'INSERT' THEN
        v_new_acceptance := NEW.status = 'ACCEPTED';
    ELSE
        v_new_acceptance :=
            NEW.status = 'ACCEPTED'
            AND OLD.status IS DISTINCT FROM 'ACCEPTED';

        -- Không cho hồi sinh lời mời đã kết thúc.
        IF OLD.status IN ('REJECTED', 'EXPIRED', 'REVOKED')
           AND NEW.status IN ('PENDING', 'ACCEPTED') THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1060',
                MESSAGE =
                    'Lời mời đã từ chối, hết hạn hoặc thu hồi không được mở lại; hãy tạo lời mời mới.';
        END IF;

        -- Không mở lại lời mời đã được chấp nhận.
        IF OLD.status = 'ACCEPTED'
           AND NEW.status = 'PENDING' THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1060',
                MESSAGE =
                    'Lời mời đã chấp nhận không được chuyển lại thành đang chờ.';
        END IF;

        -- Giữ nguyên bằng chứng thời gian chấp nhận.
        -- Chuyển ACCEPTED sang REVOKED vẫn được phép.
        IF OLD.status = 'ACCEPTED'
           AND (
               NEW.responded_at IS DISTINCT FROM OLD.responded_at
               OR NEW.offered_at IS DISTINCT FROM OLD.offered_at
               OR NEW.expires_at IS DISTINCT FROM OLD.expires_at
           ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1062',
                MESSAGE =
                    'Không được sửa mốc thời gian của lời mời đã chấp nhận.';
        END IF;
    END IF;

    IF v_new_acceptance THEN
        -- Khi UPDATE, dùng hạn đã lưu để không thể vừa kéo dài
        -- thời hạn vừa chấp nhận trong cùng một câu lệnh.
        IF TG_OP = 'UPDATE' THEN
            IF NEW.offered_at IS DISTINCT FROM OLD.offered_at
               OR NEW.expires_at IS DISTINCT FROM OLD.expires_at THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1062',
                    MESSAGE =
                        'Không được thay đổi thời hạn cùng lúc chấp nhận lời mời.';
            END IF;
        END IF;

        IF v_now < NEW.offered_at
           OR v_now >= NEW.expires_at THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1061',
                MESSAGE =
                    'Không thể chấp nhận lời mời chưa bắt đầu hoặc đã hết hạn.';
        END IF;

        -- Không tin thời gian phản hồi do phía gọi truyền vào.
        NEW.responded_at := v_now;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 338 (class 1255 OID 17971)
-- Name: validate_cargo_stops(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.validate_cargo_stops() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_pickup_request bigint;
    v_delivery_request bigint;
    v_pickup_type varchar(20);
    v_delivery_type varchar(20);
BEGIN
    SELECT request_id, stop_type
    INTO v_pickup_request, v_pickup_type
    FROM public.request_stops
    WHERE request_stop_id = NEW.pickup_stop_id;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1100',
            MESSAGE = 'Không tìm thấy điểm lấy của lô hàng.';
    END IF;

    SELECT request_id, stop_type
    INTO v_delivery_request, v_delivery_type
    FROM public.request_stops
    WHERE request_stop_id = NEW.delivery_stop_id;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1101',
            MESSAGE = 'Không tìm thấy điểm giao của lô hàng.';
    END IF;

    IF v_pickup_request IS DISTINCT FROM NEW.request_id
       OR v_delivery_request IS DISTINCT FROM NEW.request_id THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1102',
            MESSAGE =
                'Điểm lấy và điểm giao phải thuộc cùng yêu cầu với lô hàng.';
    END IF;

    IF v_pickup_type IS DISTINCT FROM 'PICKUP'
       OR v_delivery_type IS DISTINCT FROM 'DELIVERY' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1103',
            MESSAGE =
                'Lô hàng phải liên kết đúng điểm PICKUP và DELIVERY.';
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 335 (class 1255 OID 17979)
-- Name: validate_contract_business_rules(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.validate_contract_business_rules() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
DECLARE
    v_quote_request bigint;
    v_quote_status text;
    v_quote_total numeric(18,2);
    v_need_validation boolean;
BEGIN
    IF TG_OP = 'INSERT' THEN
        v_need_validation := true;
    ELSE
        v_need_validation :=
            NEW.request_id IS DISTINCT FROM OLD.request_id
            OR NEW.quotation_id IS DISTINCT FROM OLD.quotation_id
            OR NEW.total_amount IS DISTINCT FROM OLD.total_amount;
    END IF;

    -- Cập nhật trạng thái hoặc metadata không kiểm lại
    -- trạng thái hiện tại của báo giá lịch sử.
    IF NOT v_need_validation THEN
        RETURN NEW;
    END IF;

    SELECT request_id, status, total_amount
    INTO v_quote_request, v_quote_status, v_quote_total
    FROM public.quotations
    WHERE quotation_id = NEW.quotation_id
    FOR SHARE;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1030',
            MESSAGE = 'Không tìm thấy báo giá của hợp đồng.';
    END IF;

    IF v_quote_request IS DISTINCT FROM NEW.request_id THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1031',
            MESSAGE =
            'Hợp đồng và báo giá phải thuộc cùng một yêu cầu.';
    END IF;

    IF v_quote_status IS DISTINCT FROM 'ACCEPTED' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1032',
            MESSAGE =
            'Chỉ lập hợp đồng từ báo giá đã được khách chấp thuận.';
    END IF;

    IF v_quote_total IS DISTINCT FROM NEW.total_amount THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1033',
            MESSAGE =
            'Tổng tiền hợp đồng phải bằng báo giá đã chấp thuận.';
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 339 (class 1255 OID 17967)
-- Name: validate_driver_account_role(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.validate_driver_account_role() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_role varchar(20);
    v_vehicle_active boolean;
    v_check_vehicle_active boolean;
BEGIN
    SELECT role
    INTO v_role
    FROM public.accounts
    WHERE account_id = NEW.account_id;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1110',
            MESSAGE = 'Không tìm thấy tài khoản của tài xế.';
    END IF;

    IF v_role IS DISTINCT FROM 'DRIVER' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1111',
            MESSAGE = 'Tài xế phải liên kết với tài khoản có vai trò DRIVER.';
    END IF;

    -- Chưa có loại xe hoặc không còn làm việc:
    -- không được ở trạng thái sẵn sàng.
    IF NEW.vehicle_type_id IS NULL
       OR NEW.employment_status IS DISTINCT FROM 'ACTIVE' THEN
        NEW.readiness := 'NOT_READY';
    END IF;

    IF NEW.vehicle_type_id IS NOT NULL THEN
        SELECT is_active
        INTO v_vehicle_active
        FROM public.vehicle_types
        WHERE vehicle_type_id = NEW.vehicle_type_id;

        IF NOT FOUND THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1112',
                MESSAGE = 'Không tìm thấy loại xe của tài xế.';
        END IF;

        IF TG_OP = 'INSERT' THEN
            v_check_vehicle_active := true;
        ELSE
            v_check_vehicle_active :=
                NEW.vehicle_type_id IS DISTINCT FROM OLD.vehicle_type_id
                OR (
                    NEW.readiness = 'READY'
                    AND OLD.readiness IS DISTINCT FROM 'READY'
                );
        END IF;

        IF v_check_vehicle_active
           AND v_vehicle_active IS DISTINCT FROM true THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1113',
                MESSAGE =
                    'Không được gắn loại xe ngừng sử dụng hoặc bật sẵn sàng với loại xe đó.';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 341 (class 1255 OID 18001)
-- Name: validate_gps_trip_driver(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.validate_gps_trip_driver() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
    IF TG_OP = 'UPDATE' THEN
        -- Không sửa chuyến, tài xế, tọa độ, thời gian
        -- hoặc nội dung khác của bản ghi GPS đã lưu.
        IF NEW IS DISTINCT FROM OLD THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1131',
                MESSAGE =
                    'Không được sửa nội dung GPS đã lưu; mỗi lần đo phải tạo bản ghi mới.';
        END IF;

        -- UPDATE không làm thay đổi dữ liệu được phép,
        -- kể cả sau khi đã thay tài xế.
        RETURN NEW;
    END IF;

    IF NOT EXISTS (
        SELECT 1
        FROM public.trips t
        WHERE t.trip_id = NEW.trip_id
          AND t.current_driver_id = NEW.driver_id
    ) THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1130',
            MESSAGE =
                'Vị trí GPS mới phải thuộc tài xế hiện tại của chuyến.';
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 340 (class 1255 OID 18003)
-- Name: validate_incident_links(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.validate_incident_links() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_role varchar(20);
    v_driver_account bigint;
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM public.trips
        WHERE trip_id = NEW.trip_id
    ) THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1120',
            MESSAGE = 'Không tìm thấy chuyến của sự cố.';
    END IF;

    IF NEW.trip_stop_id IS NOT NULL
       AND NOT EXISTS (
           SELECT 1
           FROM public.trip_stops
           WHERE trip_stop_id = NEW.trip_stop_id
             AND trip_id = NEW.trip_id
       ) THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1121',
            MESSAGE = 'Điểm dừng của sự cố phải thuộc đúng chuyến.';
    END IF;

    IF TG_OP = 'UPDATE' THEN
        -- Giữ lịch sử: không chuyển sự cố sang chuyến khác
        -- hoặc thay người đã báo sự cố.
        IF NEW.trip_id IS DISTINCT FROM OLD.trip_id
           OR NEW.reported_by_account_id
                IS DISTINCT FROM OLD.reported_by_account_id THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1122',
                MESSAGE =
                    'Không được đổi chuyến hoặc người báo của sự cố đã tạo.';
        END IF;

        -- Cho phép cập nhật xử lý sau khi đã thay tài xế.
        RETURN NEW;
    END IF;

    -- Giữ hành vi cũ với bản ghi không có người báo.
    -- Không biến trường này thành bắt buộc ở bước này.
    IF NEW.reported_by_account_id IS NOT NULL THEN
        SELECT role
        INTO v_role
        FROM public.accounts
        WHERE account_id = NEW.reported_by_account_id;

        IF v_role = 'DRIVER' THEN
            SELECT d.account_id
            INTO v_driver_account
            FROM public.trips t
            JOIN public.drivers d
              ON d.driver_id = t.current_driver_id
            WHERE t.trip_id = NEW.trip_id;

            IF v_driver_account
                    IS DISTINCT FROM NEW.reported_by_account_id THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1123',
                    MESSAGE =
                        'Chỉ tài xế hiện tại của chuyến được báo sự cố với vai trò Driver.';
            END IF;

        ELSIF v_role IS DISTINCT FROM 'ADMIN' THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1124',
                MESSAGE = 'Người báo sự cố phải có vai trò ADMIN hoặc DRIVER.';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 361 (class 1255 OID 18630)
-- Name: validate_original_financial_request(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.validate_original_financial_request() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_type text;
    v_parent bigint;
    v_status text;
BEGIN
    SELECT request_type, parent_request_id, status
    INTO v_type, v_parent, v_status
    FROM public.transport_requests
    WHERE request_id = NEW.request_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1270',
            MESSAGE = 'Không tìm thấy yêu cầu của báo giá/hợp đồng.';
    END IF;

    IF v_type IS DISTINCT FROM 'NORMAL'
       OR v_parent IS NOT NULL THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1271',
            MESSAGE =
                'Yêu cầu bổ sung dùng hợp đồng gốc; không lập báo giá hoặc hợp đồng riêng.';
    END IF;

    -- Chỉ truy cập accepted_at khi đang xử lý bảng contracts.
    IF TG_TABLE_NAME = 'contracts' THEN
        IF NEW.accepted_at IS NOT NULL
           AND v_status = 'CANCELLED' THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1272',
                MESSAGE =
                    'Không được ghi nhận chấp thuận hợp đồng cho yêu cầu đã hủy.';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 360 (class 1255 OID 17985)
-- Name: validate_payment_business_rules(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.validate_payment_business_rules() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
DECLARE
    v_deposit numeric(18,2);
    v_remaining numeric(18,2);
    v_expected numeric(18,2);
BEGIN
    -- Giữ dữ liệu giao dịch thành công để không làm sai
    -- điều kiện tạo chuyến hoặc ghi nhận thanh toán.
    IF TG_OP = 'UPDATE' THEN
        IF OLD.status = 'SUCCESS' THEN
            IF NEW.contract_id IS DISTINCT FROM OLD.contract_id
               OR NEW.purpose IS DISTINCT FROM OLD.purpose
               OR NEW.provider IS DISTINCT FROM OLD.provider
               OR NEW.status IS DISTINCT FROM OLD.status
               OR NEW.expected_amount IS DISTINCT FROM OLD.expected_amount
               OR NEW.paid_amount IS DISTINCT FROM OLD.paid_amount
               OR NEW.provider_reference IS DISTINCT FROM OLD.provider_reference
               OR NEW.paid_at IS DISTINCT FROM OLD.paid_at THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1043',
                    MESSAGE =
                    'Không được thay đổi dữ liệu thanh toán đã thành công.';
            END IF;
        END IF;
    END IF;

    SELECT deposit_amount, remaining_amount
    INTO v_deposit, v_remaining
    FROM public.contracts
    WHERE contract_id = NEW.contract_id
    FOR SHARE;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Không tìm thấy hợp đồng thanh toán.';
    END IF;

    CASE NEW.purpose
        WHEN 'DEPOSIT' THEN
            v_expected := v_deposit;
        WHEN 'FINAL_PAYMENT' THEN
            v_expected := v_remaining;
        ELSE
            RAISE EXCEPTION USING
                ERRCODE = 'P1040',
                MESSAGE =
                'Phạm vi hiện tại chỉ có cọc và thanh toán phần còn lại.';
    END CASE;

    IF NEW.expected_amount IS DISTINCT FROM v_expected THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1041',
            MESSAGE =
            'Số tiền yêu cầu thanh toán phải khớp hợp đồng.';
    END IF;

    IF NEW.status = 'SUCCESS' THEN
        IF NEW.paid_amount IS DISTINCT FROM NEW.expected_amount THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1042',
                MESSAGE =
                'Chỉ ghi thành công khi số tiền nhận đúng số tiền yêu cầu.';
        END IF;

        IF NEW.paid_at IS NULL
           OR NEW.provider_reference IS NULL
           OR length(trim(NEW.provider_reference)) = 0 THEN
            RAISE EXCEPTION
                'Thanh toán thành công phải có thời điểm và mã giao dịch.';
        END IF;

        NEW.amount_comparison_status := 'EXACT';
    ELSE
        -- Chưa thành công thì chưa kết luận đã nhận đúng tiền.
        NEW.amount_comparison_status := NULL;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 347 (class 1255 OID 18633)
-- Name: validate_quotation_acceptance(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.validate_quotation_acceptance() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_new_acceptance boolean;
BEGIN
    IF TG_OP = 'INSERT' THEN
        v_new_acceptance := NEW.status = 'ACCEPTED';
    ELSE
        v_new_acceptance :=
            NEW.status = 'ACCEPTED'
            AND OLD.status IS DISTINCT FROM 'ACCEPTED';
    END IF;

    IF v_new_acceptance THEN
        IF NEW.valid_until IS NULL
           OR clock_timestamp() >= NEW.valid_until THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1273',
                MESSAGE = 'Báo giá đã hết hạn; không được chấp thuận.';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 359 (class 1255 OID 17975)
-- Name: validate_request_customer_email(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.validate_request_customer_email() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_verified_at timestamptz;
    v_active boolean;
BEGIN
    SELECT email_verified_at, is_active
    INTO v_verified_at, v_active
    FROM public.customers
    WHERE customer_id = NEW.customer_id;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Không tìm thấy khách hàng.';
    END IF;

    IF v_active IS DISTINCT FROM true THEN
        RAISE EXCEPTION 'Khách hàng đã ngừng sử dụng.';
    END IF;

    IF v_verified_at IS NULL THEN
        RAISE EXCEPTION
            'Phải xác minh email khách hàng trước khi tạo yêu cầu.';
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 348 (class 1255 OID 18436)
-- Name: validate_return_confirmation_basis(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.validate_return_confirmation_basis() RETURNS trigger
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
        IF NOT EXISTS (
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


--
-- TOC entry 346 (class 1255 OID 18393)
-- Name: validate_return_confirmation_quantities(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.validate_return_confirmation_quantities() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_trip_request bigint;
    v_cargo_request bigint;
    v_received numeric;
    v_delivered numeric;
    v_item record;
BEGIN
    IF NEW.status <> 'CONFIRMED' THEN
        RETURN NEW;
    END IF;

    IF current_setting('transaction_isolation')
            <> 'read committed' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1210',
            MESSAGE =
                'Xác nhận bàn giao phải dùng giao dịch READ COMMITTED.';
    END IF;

    SELECT request_id
    INTO v_trip_request
    FROM public.trips
    WHERE trip_id = NEW.trip_id;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1211',
            MESSAGE = 'Không tìm thấy chuyến của phiếu bàn giao.';
    END IF;

    -- Khóa các lô theo thứ tự cố định trước khi kiểm tra số lượng.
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
        SELECT
            i.cargo_lot_id,
            SUM(i.quantity) AS returned_quantity
        FROM public.return_handover_items i
        WHERE i.return_handover_id = NEW.return_handover_id
        GROUP BY i.cargo_lot_id
        ORDER BY i.cargo_lot_id
    LOOP
        SELECT request_id
        INTO v_cargo_request
        FROM public.cargo_lots
        WHERE cargo_lot_id = v_item.cargo_lot_id;

        IF NOT FOUND
           OR v_cargo_request IS DISTINCT FROM v_trip_request THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1211',
                MESSAGE =
                    'Phiếu có lô hàng không thuộc yêu cầu của chuyến.';
        END IF;

        SELECT
            COALESCE(
                SUM(r.actual_quantity)
                    FILTER (WHERE s.stop_type = 'PICKUP'),
                0
            ),
            COALESCE(
                SUM(r.actual_quantity)
                    FILTER (WHERE s.stop_type = 'DELIVERY'),
                0
            )
        INTO v_received, v_delivered
        FROM public.stop_cargo_results r
        JOIN public.trip_stops s
            ON s.trip_stop_id = r.trip_stop_id
        WHERE s.trip_id = NEW.trip_id
          AND r.cargo_lot_id = v_item.cargo_lot_id
          AND r.result_status <> 'PENDING';

        IF v_item.returned_quantity <= 0
           OR v_item.returned_quantity > v_received - v_delivered THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1212',
                MESSAGE = format(
                    'Không thể xác nhận lô %s: trả %s, đã lấy %s, đã giao %s.',
                    v_item.cargo_lot_id,
                    v_item.returned_quantity,
                    v_received,
                    v_delivered
                );
        END IF;
    END LOOP;

    RETURN NEW;
END;
$$;


--
-- TOC entry 342 (class 1255 OID 18328)
-- Name: validate_return_handover(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.validate_return_handover() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
    IF TG_OP = 'UPDATE' THEN
        IF OLD.status = 'CONFIRMED'
           AND (
               NEW.trip_id IS DISTINCT FROM OLD.trip_id
               OR NEW.driver_id IS DISTINCT FROM OLD.driver_id
               OR NEW.status IS DISTINCT FROM OLD.status
               OR NEW.handed_over_at
                    IS DISTINCT FROM OLD.handed_over_at
               OR NEW.confirmed_at
                    IS DISTINCT FROM OLD.confirmed_at
           ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1180',
                MESSAGE =
                    'Không được thay đổi liên kết, trạng thái hoặc thời gian của phiếu đã xác nhận.';
        END IF;

        -- Không chuyển các dòng hàng đang có sang chuyến khác.
        IF (
            NEW.trip_id IS DISTINCT FROM OLD.trip_id
            OR NEW.driver_id IS DISTINCT FROM OLD.driver_id
        ) AND (
            OLD.status <> 'PENDING'
            OR EXISTS (
                SELECT 1
                FROM public.return_handover_items i
                WHERE i.return_handover_id = OLD.return_handover_id
            )
        ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1181',
                MESSAGE =
                    'Phiếu đã có hàng hoặc đã bàn giao không được đổi chuyến, tài xế.';
        END IF;
    END IF;

    IF NOT EXISTS (
        SELECT 1
        FROM public.trip_assignments a
        WHERE a.trip_id = NEW.trip_id
          AND a.driver_id = NEW.driver_id
    ) THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1182',
            MESSAGE =
                'Tài xế bàn giao phải từng được phân công cho chuyến.';
    END IF;

    IF NEW.status = 'PENDING' THEN
        IF NEW.handed_over_at IS NOT NULL
           OR NEW.confirmed_at IS NOT NULL THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1183',
                MESSAGE =
                    'Phiếu PENDING chưa được có thời gian bàn giao hoặc xác nhận.';
        END IF;

    ELSIF NEW.status = 'HANDED_OVER' THEN
        IF NEW.handed_over_at IS NULL
           OR NEW.confirmed_at IS NOT NULL THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1183',
                MESSAGE =
                    'Phiếu HANDED_OVER phải có thời gian bàn giao và chưa có thời gian xác nhận.';
        END IF;

    ELSIF NEW.status = 'CONFIRMED' THEN
        IF NEW.handed_over_at IS NULL
           OR NEW.confirmed_at IS NULL
           OR NEW.confirmed_at < NEW.handed_over_at THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1183',
                MESSAGE =
                    'Phiếu CONFIRMED phải có thời gian bàn giao và xác nhận hợp lệ.';
        END IF;

        IF NOT EXISTS (
            SELECT 1
            FROM public.return_handover_items i
            WHERE i.return_handover_id = NEW.return_handover_id
        ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1184',
                MESSAGE = 'Không được xác nhận phiếu bàn giao không có dòng hàng.';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 345 (class 1255 OID 18350)
-- Name: validate_return_handover_item(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.validate_return_handover_item() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_handover_id bigint;
    v_trip_id bigint;
    v_status varchar(20);
    v_trip_request bigint;
    v_cargo_request bigint;
    v_received numeric;
    v_delivered numeric;
    v_other_returned numeric;
BEGIN
    -- UPDATE không được chuyển dòng sang phiếu hoặc lô khác.
    IF TG_OP = 'UPDATE' THEN
        IF NEW.return_handover_item_id
                IS DISTINCT FROM OLD.return_handover_item_id
           OR NEW.return_handover_id
                IS DISTINCT FROM OLD.return_handover_id
           OR NEW.cargo_lot_id IS DISTINCT FROM OLD.cargo_lot_id THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1200',
                MESSAGE =
                    'Không được đổi định danh, phiếu hoặc lô nguồn của dòng bàn giao.';
        END IF;
    END IF;

    IF TG_OP = 'DELETE' THEN
        v_handover_id := OLD.return_handover_id;
    ELSE
        v_handover_id := NEW.return_handover_id;
    END IF;

    -- Cơ chế kiểm tra sau khóa sử dụng READ COMMITTED.
    IF current_setting('transaction_isolation')
            <> 'read committed' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1201',
            MESSAGE =
                'Ghi dòng bàn giao phải dùng giao dịch READ COMMITTED.';
    END IF;

    SELECT h.trip_id, h.status
    INTO v_trip_id, v_status
    FROM public.return_handovers h
    WHERE h.return_handover_id = v_handover_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1202',
            MESSAGE = 'Không tìm thấy phiếu bàn giao.';
    END IF;

    IF v_status = 'CONFIRMED' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1203',
            MESSAGE =
                'Phiếu đã xác nhận không được thêm, sửa hoặc xóa dòng hàng.';
    END IF;

    IF TG_OP = 'DELETE' THEN
        RETURN OLD;
    END IF;

    IF NEW.quantity IS NULL OR NEW.quantity <= 0 THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1204',
            MESSAGE = 'Số lượng bàn giao phải lớn hơn 0.';
    END IF;

    SELECT request_id
    INTO v_cargo_request
    FROM public.cargo_lots
    WHERE cargo_lot_id = NEW.cargo_lot_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1205',
            MESSAGE = 'Không tìm thấy lô hàng bàn giao.';
    END IF;

    SELECT request_id
    INTO v_trip_request
    FROM public.trips
    WHERE trip_id = v_trip_id;

    IF NOT FOUND
       OR v_trip_request IS DISTINCT FROM v_cargo_request THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1206',
            MESSAGE = 'Lô hàng phải thuộc yêu cầu của chuyến trên phiếu.';
    END IF;

    -- Chỉ tính kết quả đã được ghi nhận, không tính PENDING.
    SELECT
        COALESCE(
            SUM(r.actual_quantity)
                FILTER (WHERE s.stop_type = 'PICKUP'),
            0
        ),
        COALESCE(
            SUM(r.actual_quantity)
                FILTER (WHERE s.stop_type = 'DELIVERY'),
            0
        )
    INTO v_received, v_delivered
    FROM public.stop_cargo_results r
    JOIN public.trip_stops s
        ON s.trip_stop_id = r.trip_stop_id
    WHERE s.trip_id = v_trip_id
      AND r.cargo_lot_id = NEW.cargo_lot_id
      AND r.result_status <> 'PENDING';

    -- Cộng các dòng khác của cùng lô trên phiếu.
    SELECT COALESCE(SUM(i.quantity), 0)
    INTO v_other_returned
    FROM public.return_handover_items i
    WHERE i.return_handover_id = v_handover_id
      AND i.cargo_lot_id = NEW.cargo_lot_id
      AND i.return_handover_item_id
            <> COALESCE(NEW.return_handover_item_id, 0);

    IF v_other_returned + NEW.quantity
            > v_received - v_delivered THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1207',
            MESSAGE =
                'Tổng lượng bàn giao vượt lượng đã lấy nhưng chưa giao của lô trên chuyến.';
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 327 (class 1255 OID 17989)
-- Name: validate_schedule_entry(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.validate_schedule_entry() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_start_local timestamp;
    v_end_local timestamp;
    v_period_start date;
    v_period_end date;
    v_week_start date;
    v_hours numeric;
BEGIN
    -- Khoảng thời gian phải hợp lệ.
    IF NEW.start_at IS NULL
       OR NEW.end_at IS NULL
       OR NEW.end_at <= NEW.start_at THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1140',
            MESSAGE = 'Giờ kết thúc lịch phải sau giờ bắt đầu.';
    END IF;

    v_start_local :=
        NEW.start_at AT TIME ZONE 'Asia/Ho_Chi_Minh';

    v_end_local :=
        NEW.end_at AT TIME ZONE 'Asia/Ho_Chi_Minh';

    -- Kiểm tra lịch cha.
    SELECT period_start, period_end
    INTO v_period_start, v_period_end
    FROM public.work_schedules
    WHERE work_schedule_id = NEW.work_schedule_id;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1141',
            MESSAGE = 'Không tìm thấy lịch làm việc chứa ca này.';
    END IF;

    IF v_start_local::date < v_period_start
       OR v_end_local::date > v_period_end THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1142',
            MESSAGE = 'Ca hoặc khoảng nghỉ phải nằm trong kỳ của lịch.';
    END IF;

    -- Không trùng với khoảng lịch khác của cùng tài xế.
    -- Khi UPDATE, loại chính bản ghi đang sửa.
    IF EXISTS (
        SELECT 1
        FROM public.work_schedule_entries e
        WHERE e.driver_id = NEW.driver_id
          AND e.work_schedule_entry_id
                <> COALESCE(NEW.work_schedule_entry_id, 0)
          AND tstzrange(e.start_at, e.end_at, '[)')
              && tstzrange(NEW.start_at, NEW.end_at, '[)')
    ) THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1143',
            MESSAGE = 'Các khoảng lịch của cùng tài xế không được trùng nhau.';
    END IF;

    IF NEW.entry_type = 'SHIFT' THEN
        -- Kiểm tra giờ cố định của từng loại ca.
        IF NEW.shift_type = 'MORNING' THEN
            IF NOT (
                v_start_local::time = time '06:00'
                AND v_end_local::time = time '14:00'
                AND v_end_local::date = v_start_local::date
            ) THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1144',
                    MESSAGE = 'Ca sáng phải từ 06:00 đến 14:00 cùng ngày.';
            END IF;

        ELSIF NEW.shift_type = 'AFTERNOON' THEN
            IF NOT (
                v_start_local::time = time '14:00'
                AND v_end_local::time = time '22:00'
                AND v_end_local::date = v_start_local::date
            ) THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1144',
                    MESSAGE = 'Ca chiều phải từ 14:00 đến 22:00 cùng ngày.';
            END IF;

        ELSIF NEW.shift_type = 'NIGHT' THEN
            IF NOT (
                v_start_local::time = time '22:00'
                AND v_end_local::time = time '06:00'
                AND v_end_local::date = v_start_local::date + 1
            ) THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1144',
                    MESSAGE = 'Ca tối phải từ 22:00 đến 06:00 hôm sau.';
            END IF;

        ELSE
            RAISE EXCEPTION USING
                ERRCODE = 'P1144',
                MESSAGE = 'Loại ca làm việc không hợp lệ.';
        END IF;

        -- Nghỉ toàn bộ Chủ nhật.
        IF extract(isodow FROM v_start_local) = 7
           OR extract(isodow FROM v_end_local) = 7 THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1145',
                MESSAGE = 'Không xếp ca làm việc vào Chủ nhật.';
        END IF;

        -- LOGISTICS_SCHEDULE_REST_12H_V1
        -- Kiểm tra khoảng nghỉ với cả ca trước và ca sau.
        IF EXISTS (
            SELECT 1
            FROM public.work_schedule_entries e
            WHERE e.driver_id = NEW.driver_id
              AND e.entry_type = 'SHIFT'
              AND e.work_schedule_entry_id
                    <> COALESCE(NEW.work_schedule_entry_id, 0)
              AND e.end_at <= NEW.start_at
              AND NEW.start_at < e.end_at + interval '12 hours'
        ) OR EXISTS (
            SELECT 1
            FROM public.work_schedule_entries e
            WHERE e.driver_id = NEW.driver_id
              AND e.entry_type = 'SHIFT'
              AND e.work_schedule_entry_id
                    <> COALESCE(NEW.work_schedule_entry_id, 0)
              AND NEW.end_at <= e.start_at
              AND e.start_at < NEW.end_at + interval '12 hours'
        ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1147',
                MESSAGE = 'Tài xế phải nghỉ tối thiểu 12 giờ giữa hai ca làm việc.';
        END IF;

        -- Tổng giờ làm việc trong tuần theo giờ Việt Nam.
        v_week_start :=
            date_trunc('week', v_start_local)::date;

        SELECT COALESCE(
            sum(extract(epoch FROM (e.end_at - e.start_at)) / 3600),
            0
        )
        INTO v_hours
        FROM public.work_schedule_entries e
        WHERE e.driver_id = NEW.driver_id
          AND e.entry_type = 'SHIFT'
          AND e.work_schedule_entry_id
                <> COALESCE(NEW.work_schedule_entry_id, 0)
          AND date_trunc(
                'week',
                e.start_at AT TIME ZONE 'Asia/Ho_Chi_Minh'
              )::date = v_week_start;

        v_hours := v_hours
            + extract(epoch FROM (NEW.end_at - NEW.start_at)) / 3600;

        IF v_hours > 48 THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1146',
                MESSAGE = 'Tổng giờ làm việc không được vượt 48 giờ/tuần.';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 331 (class 1255 OID 17999)
-- Name: validate_stop_cargo_result(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.validate_stop_cargo_result() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
DECLARE
    v_trip_id bigint;
    v_trip_request bigint;
    v_request_stop bigint;
    v_stop_type text;

    v_cargo_request bigint;
    v_pickup_stop bigint;
    v_delivery_stop bigint;
    v_quantity numeric(14,3);
    v_weight numeric(14,3);

    v_received numeric(14,3);
    v_delivered numeric(14,3);
BEGIN
    IF TG_OP = 'UPDATE' THEN
        IF NEW.trip_stop_id IS DISTINCT FROM OLD.trip_stop_id
           OR NEW.cargo_lot_id IS DISTINCT FROM OLD.cargo_lot_id THEN
            RAISE EXCEPTION
                'Không được chuyển kết quả sang điểm hoặc lô khác.';
        END IF;
    END IF;

    SELECT s.trip_id, t.request_id, s.request_stop_id, s.stop_type
    INTO v_trip_id, v_trip_request, v_request_stop, v_stop_type
    FROM public.trip_stops s
    JOIN public.trips t ON t.trip_id = s.trip_id
    WHERE s.trip_stop_id = NEW.trip_stop_id;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Không tìm thấy điểm của chuyến.';
    END IF;

    SELECT request_id, pickup_stop_id, delivery_stop_id,
           quantity, weight_kg
    INTO v_cargo_request, v_pickup_stop, v_delivery_stop,
         v_quantity, v_weight
    FROM public.cargo_lots
    WHERE cargo_lot_id = NEW.cargo_lot_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Không tìm thấy lô hàng.';
    END IF;

    IF v_trip_request IS DISTINCT FROM v_cargo_request
       OR (
           v_stop_type = 'PICKUP'
           AND v_request_stop IS DISTINCT FROM v_pickup_stop
       )
       OR (
           v_stop_type = 'DELIVERY'
           AND v_request_stop IS DISTINCT FROM v_delivery_stop
       ) THEN
        RAISE EXCEPTION
            'Lô hàng không thuộc đúng yêu cầu hoặc điểm lấy/giao.';
    END IF;

    IF NEW.expected_quantity IS DISTINCT FROM v_quantity
       OR NEW.expected_weight_kg IS DISTINCT FROM v_weight THEN
        RAISE EXCEPTION
            'Số lượng và khối lượng dự kiến phải khớp lô hàng.';
    END IF;

    IF NEW.result_status = 'PENDING' THEN
        IF NEW.actual_quantity IS NOT NULL
           OR NEW.actual_weight_kg IS NOT NULL THEN
            RAISE EXCEPTION
                'Kết quả PENDING chưa được chứa lượng thực tế.';
        END IF;
    ELSE
        IF NEW.actual_quantity IS NULL THEN
            RAISE EXCEPTION
                'Phải ghi số lượng thực tế, kể cả khi bằng 0.';
        END IF;
    END IF;

    IF NEW.actual_quantity < 0
       OR NEW.actual_quantity > v_quantity THEN
        RAISE EXCEPTION
            'Lượng thực tế phải nằm trong khoảng từ 0 đến lượng dự kiến.';
    END IF;

    -- FULL vẫn nghĩa là đủ theo kế hoạch của lô.
    IF NEW.result_status = 'FULL'
       AND (
           NEW.actual_quantity IS DISTINCT FROM v_quantity
           OR NEW.actual_weight_kg IS DISTINCT FROM v_weight
       ) THEN
        RAISE EXCEPTION
            'FULL phải đủ số lượng và khối lượng dự kiến.';
    END IF;

    IF v_stop_type = 'DELIVERY' THEN
        -- Chỉ chặn việc ghi nhận có giao hàng.
        -- Vẫn cho ghi lượng 0 để xử lý trường hợp không thể giao.
        IF COALESCE(NEW.actual_quantity, 0) > 0 THEN
            IF EXISTS (
                SELECT 1
                FROM public.request_stops rs
                WHERE rs.request_id = v_trip_request
                  AND rs.stop_type = 'PICKUP'
                  AND NOT EXISTS (
                      SELECT 1
                      FROM public.trip_stops ps
                      WHERE ps.trip_id = v_trip_id
                        AND ps.request_stop_id = rs.request_stop_id
                        AND ps.stop_type = 'PICKUP'
                        AND ps.status IN (
                            'COMPLETED', 'PARTIAL', 'FAILED'
                        )
                  )
            ) THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1001',
                    MESSAGE =
                    'Phải xử lý xong mọi điểm lấy trước khi ghi nhận giao hàng.';
            END IF;
        END IF;

        SELECT r.actual_quantity
        INTO v_received
        FROM public.stop_cargo_results r
        JOIN public.trip_stops ps
          ON ps.trip_stop_id = r.trip_stop_id
        WHERE ps.trip_id = v_trip_id
          AND ps.request_stop_id = v_pickup_stop
          AND ps.stop_type = 'PICKUP'
          AND r.cargo_lot_id = NEW.cargo_lot_id
          AND r.result_status <> 'PENDING';

        IF COALESCE(NEW.actual_quantity, 0)
           > COALESCE(v_received, 0) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1002',
                MESSAGE = 'Không được giao vượt số lượng đã thực nhận.';
        END IF;
    ELSE
        SELECT r.actual_quantity
        INTO v_delivered
        FROM public.stop_cargo_results r
        JOIN public.trip_stops ds
          ON ds.trip_stop_id = r.trip_stop_id
        WHERE ds.trip_id = v_trip_id
          AND ds.request_stop_id = v_delivery_stop
          AND ds.stop_type = 'DELIVERY'
          AND r.cargo_lot_id = NEW.cargo_lot_id
          AND r.result_status <> 'PENDING';

        IF COALESCE(v_delivered, 0)
           > COALESCE(NEW.actual_quantity, 0) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1003',
                MESSAGE =
                'Không được giảm lượng nhận xuống dưới lượng đã giao.';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 355 (class 1255 OID 18506)
-- Name: validate_supplement_cargo_allocation(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.validate_supplement_cargo_allocation() RETURNS trigger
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
    WHERE request_id = NEW.request_id;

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
    WHERE request_id = v_origin_request;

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


--
-- TOC entry 337 (class 1255 OID 17993)
-- Name: validate_trip_assignment(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.validate_trip_assignment() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_offer_trip bigint;
    v_offer_driver bigint;
    v_offer_status varchar(20);

    v_trip_start timestamptz;
    v_trip_end timestamptz;
    v_trip_started timestamptz;

    v_employment varchar(20);
    v_readiness varchar(20);
    v_account_status varchar(20);
    v_account_role varchar(20);
BEGIN
    -- LOGISTICS_ASSIGNMENT_HISTORY_GUARD_V1
    IF TG_OP = 'UPDATE' THEN
        IF NEW.trip_id IS DISTINCT FROM OLD.trip_id
           OR NEW.driver_id IS DISTINCT FROM OLD.driver_id
           OR NEW.assignment_offer_id
                IS DISTINCT FROM OLD.assignment_offer_id THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1080',
                MESSAGE =
                    'Không được đổi chuyến, tài xế hoặc lời mời của phân công đã tạo.';
        END IF;

        IF OLD.is_current = false
           AND NEW.is_current = true THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1081',
                MESSAGE =
                    'Phân công đã kết thúc không được kích hoạt lại; hãy tạo phân công mới.';
        END IF;

        RETURN NEW;
    END IF;

    IF NEW.is_current THEN
        -- LOGISTICS_ASSIGNMENT_CONCURRENCY_GUARD_V1
        IF current_setting('transaction_isolation')
                <> 'read committed' THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1085',
                MESSAGE =
                    'Tạo phân công hiện tại phải dùng giao dịch READ COMMITTED.';
        END IF;

        -- Các thao tác tạo phân công cho cùng tài xế
        -- phải lần lượt đi qua khóa này.
        -- Khóa được giữ đến COMMIT hoặc ROLLBACK.
        PERFORM 1
        FROM public.drivers
        WHERE driver_id = NEW.driver_id
        FOR UPDATE;

        IF NOT FOUND THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1086',
                MESSAGE = 'Không tìm thấy tài xế để phân công.';
        END IF;

        IF NEW.assignment_offer_id IS NULL THEN
            RAISE EXCEPTION
                'Current trip assignment requires an accepted assignment offer';
        END IF;

        SELECT trip_id, driver_id, status
        INTO v_offer_trip, v_offer_driver, v_offer_status
        FROM public.assignment_offers
        WHERE assignment_offer_id = NEW.assignment_offer_id;

        IF v_offer_trip IS DISTINCT FROM NEW.trip_id
           OR v_offer_driver IS DISTINCT FROM NEW.driver_id
           OR v_offer_status IS DISTINCT FROM 'ACCEPTED' THEN
            RAISE EXCEPTION
                'Assignment offer must be accepted and match the trip and driver';
        END IF;

        SELECT planned_start_at, planned_end_at, actual_start_at
        INTO v_trip_start, v_trip_end, v_trip_started
        FROM public.trips
        WHERE trip_id = NEW.trip_id;

        -- LOGISTICS_ASSIGNMENT_TIME_GUARD_V1
        IF v_trip_start IS NULL
           OR v_trip_end IS NULL
           OR v_trip_end <= v_trip_start THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1082',
                MESSAGE =
                    'Phải có khoảng thời gian dự kiến hợp lệ trước khi phân công.';
        END IF;

        -- LOGISTICS_ASSIGNMENT_ACCOUNT_GUARD_V1
        SELECT
            d.employment_status,
            d.readiness,
            a.status,
            a.role
        INTO
            v_employment,
            v_readiness,
            v_account_status,
            v_account_role
        FROM public.drivers d
        JOIN public.accounts a ON a.account_id = d.account_id
        WHERE d.driver_id = NEW.driver_id;

        IF v_account_status IS DISTINCT FROM 'ACTIVE'
           OR v_account_role IS DISTINCT FROM 'DRIVER' THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1084',
                MESSAGE =
                    'Chỉ được phân công cho tài xế có tài khoản DRIVER đang hoạt động.';
        END IF;

        IF v_employment IS DISTINCT FROM 'ACTIVE'
           OR v_readiness IS DISTINCT FROM 'READY' THEN
            RAISE EXCEPTION
                'Assigned driver must be active and ready';
        END IF;

        IF NOT EXISTS (
            SELECT 1
            FROM public.work_schedule_entries e
            JOIN public.work_schedules s
              ON s.work_schedule_id = e.work_schedule_id
            WHERE e.driver_id = NEW.driver_id
              AND e.entry_type = 'SHIFT'
              AND s.status = 'PUBLISHED'
              AND e.start_at <= v_trip_start
              AND e.end_at >= v_trip_end
        ) THEN
            RAISE EXCEPTION
                'Trip must fit inside the driver published shift';
        END IF;

        IF EXISTS (
            SELECT 1
            FROM public.trip_assignments a
            JOIN public.trips t ON t.trip_id = a.trip_id
            WHERE a.driver_id = NEW.driver_id
              AND a.is_current = true
              AND a.trip_assignment_id
                    <> COALESCE(NEW.trip_assignment_id, 0)
              AND t.status <> 'COMPLETED'
              AND tstzrange(
                    t.planned_start_at,
                    t.planned_end_at,
                    '[)'
                  ) && tstzrange(
                    v_trip_start,
                    v_trip_end,
                    '[)'
                  )
        ) THEN
            RAISE EXCEPTION
                'Driver already has an overlapping trip assignment';
        END IF;

        IF v_trip_started IS NOT NULL
           AND EXISTS (
               SELECT 1
               FROM public.trip_assignments a
               WHERE a.trip_id = NEW.trip_id
           )
           AND NOT EXISTS (
               SELECT 1
               FROM public.incidents i
               WHERE i.trip_id = NEW.trip_id
                 AND i.status IN ('OPEN', 'IN_PROGRESS')
           ) THEN
            RAISE EXCEPTION
                'Replacing a driver after departure requires an open incident';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 367 (class 1255 OID 18841)
-- Name: validate_trip_current_driver(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.validate_trip_current_driver() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
DECLARE
    v_driver_id bigint;
BEGIN
    SELECT driver_id
    INTO v_driver_id
    FROM public.trip_assignments
    WHERE trip_id = NEW.trip_id
      AND is_current = true;

    IF NEW.current_driver_id IS DISTINCT FROM v_driver_id THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1402',
            MESSAGE =
                'Driver hiện tại phải khớp phân công hiện tại; hãy thay Driver qua luồng phân công.';
    END IF;

    RETURN NEW;
END;
$$;


--
-- TOC entry 328 (class 1255 OID 17987)
-- Name: validate_trip_dispatch_gate(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.validate_trip_dispatch_gate() RETURNS trigger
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


--
-- TOC entry 314 (class 1255 OID 17973)
-- Name: validate_trip_stop_snapshot(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.validate_trip_stop_snapshot() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE v_request bigint; v_stop_type varchar(20);
BEGIN
    SELECT request_id INTO v_request FROM trips WHERE trip_id = NEW.trip_id;
    SELECT stop_type INTO v_stop_type FROM request_stops WHERE request_stop_id = NEW.request_stop_id AND request_id = v_request;
    IF v_stop_type IS NULL OR v_stop_type <> NEW.stop_type THEN
        RAISE EXCEPTION 'Trip stop must match a request stop of the trip request';
    END IF;
    RETURN NEW;
END;
$$;


SET default_tablespace = '';

SET default_table_access_method = heap;

--
-- TOC entry 220 (class 1259 OID 16390)
-- Name: accounts; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.accounts (
    account_id bigint NOT NULL,
    username character varying(100) NOT NULL,
    password_hash character varying(500) NOT NULL,
    role character varying(20) NOT NULL,
    status character varying(20) DEFAULT 'ACTIVE'::character varying NOT NULL,
    must_change_password boolean DEFAULT true NOT NULL,
    temporary_password_expires_at timestamp with time zone,
    failed_login_count integer DEFAULT 0 NOT NULL,
    lockout_end_at timestamp with time zone,
    password_changed_at timestamp with time zone,
    last_login_at timestamp with time zone,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT accounts_failed_login_count_check CHECK ((failed_login_count >= 0)),
    CONSTRAINT accounts_role_check CHECK (((role)::text = ANY ((ARRAY['ADMIN'::character varying, 'DRIVER'::character varying])::text[]))),
    CONSTRAINT accounts_row_version_check CHECK ((row_version >= 0)),
    CONSTRAINT accounts_status_check CHECK (((status)::text = ANY ((ARRAY['ACTIVE'::character varying, 'LOCKED'::character varying])::text[]))),
    CONSTRAINT ck_accounts_password_hash CHECK ((length(TRIM(BOTH FROM password_hash)) >= 40)),
    CONSTRAINT ck_accounts_temp_password CHECK (((NOT must_change_password) OR (temporary_password_expires_at IS NOT NULL))),
    CONSTRAINT ck_accounts_updated CHECK ((updated_at >= created_at)),
    CONSTRAINT ck_accounts_username CHECK ((length(TRIM(BOTH FROM username)) >= 3))
);


--
-- TOC entry 219 (class 1259 OID 16389)
-- Name: accounts_account_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.accounts ALTER COLUMN account_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.accounts_account_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 283 (class 1259 OID 17447)
-- Name: assignment_offers; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.assignment_offers (
    assignment_offer_id bigint NOT NULL,
    trip_id bigint NOT NULL,
    driver_id bigint NOT NULL,
    status character varying(20) DEFAULT 'PENDING'::character varying NOT NULL,
    offered_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    expires_at timestamp with time zone NOT NULL,
    responded_at timestamp with time zone,
    rejection_reason text,
    schedule_snapshot jsonb NOT NULL,
    row_version bigint DEFAULT 0 NOT NULL,
    CONSTRAINT assignment_offers_schedule_snapshot_check CHECK ((jsonb_typeof(schedule_snapshot) = 'object'::text)),
    CONSTRAINT assignment_offers_status_check CHECK (((status)::text = ANY ((ARRAY['PENDING'::character varying, 'ACCEPTED'::character varying, 'REJECTED'::character varying, 'EXPIRED'::character varying, 'REVOKED'::character varying])::text[]))),
    CONSTRAINT ck_offer_expiry CHECK ((expires_at > offered_at)),
    CONSTRAINT ck_offer_response CHECK (((((status)::text = 'PENDING'::text) AND (responded_at IS NULL)) OR (((status)::text = ANY ((ARRAY['ACCEPTED'::character varying, 'REJECTED'::character varying])::text[])) AND (responded_at IS NOT NULL)) OR ((status)::text = ANY ((ARRAY['EXPIRED'::character varying, 'REVOKED'::character varying])::text[]))))
);


--
-- TOC entry 282 (class 1259 OID 17446)
-- Name: assignment_offers_assignment_offer_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.assignment_offers ALTER COLUMN assignment_offer_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.assignment_offers_assignment_offer_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 295 (class 1259 OID 17651)
-- Name: attachments; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.attachments (
    attachment_id bigint NOT NULL,
    uploaded_by_account_id bigint,
    entity_type character varying(30) NOT NULL,
    entity_id bigint NOT NULL,
    file_name character varying(255) NOT NULL,
    storage_path character varying(1000) NOT NULL,
    content_type character varying(100) NOT NULL,
    file_size_bytes bigint NOT NULL,
    file_hash character varying(128) NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT attachments_entity_id_check CHECK ((entity_id > 0)),
    CONSTRAINT attachments_entity_type_check CHECK (((entity_type)::text = ANY ((ARRAY['INCIDENT'::character varying, 'TRIP_STOP'::character varying, 'RETURN_HANDOVER'::character varying, 'TRIP_RECONCILIATION'::character varying])::text[]))),
    CONSTRAINT attachments_file_size_bytes_check CHECK ((file_size_bytes > 0))
);


--
-- TOC entry 294 (class 1259 OID 17650)
-- Name: attachments_attachment_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.attachments ALTER COLUMN attachment_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.attachments_attachment_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 226 (class 1259 OID 16489)
-- Name: audit_logs; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.audit_logs (
    audit_log_id bigint NOT NULL,
    actor_account_id bigint,
    actor_type character varying(30) NOT NULL,
    action character varying(100) NOT NULL,
    entity_type character varying(50) NOT NULL,
    entity_id bigint,
    description text NOT NULL,
    reason text,
    correlation_id character varying(100),
    ip_address inet,
    user_agent character varying(500),
    metadata jsonb,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT audit_logs_action_check CHECK ((length(TRIM(BOTH FROM action)) > 0)),
    CONSTRAINT audit_logs_actor_type_check CHECK (((actor_type)::text = ANY ((ARRAY['ADMIN'::character varying, 'DRIVER'::character varying, 'SYSTEM'::character varying, 'CUSTOMER_EMAIL'::character varying])::text[]))),
    CONSTRAINT audit_logs_description_check CHECK ((length(TRIM(BOTH FROM description)) > 0)),
    CONSTRAINT audit_logs_entity_id_check CHECK (((entity_id IS NULL) OR (entity_id > 0))),
    CONSTRAINT audit_logs_entity_type_check CHECK ((length(TRIM(BOTH FROM entity_type)) > 0)),
    CONSTRAINT audit_logs_metadata_check CHECK (((metadata IS NULL) OR (jsonb_typeof(metadata) = 'object'::text))),
    CONSTRAINT ck_audit_actor CHECK (((((actor_type)::text = ANY ((ARRAY['ADMIN'::character varying, 'DRIVER'::character varying])::text[])) AND (actor_account_id IS NOT NULL)) OR (((actor_type)::text = ANY ((ARRAY['SYSTEM'::character varying, 'CUSTOMER_EMAIL'::character varying])::text[])) AND (actor_account_id IS NULL))))
);


--
-- TOC entry 225 (class 1259 OID 16488)
-- Name: audit_logs_audit_log_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.audit_logs ALTER COLUMN audit_log_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.audit_logs_audit_log_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 249 (class 1259 OID 16882)
-- Name: cargo_lots; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.cargo_lots (
    cargo_lot_id bigint NOT NULL,
    request_id bigint NOT NULL,
    pickup_stop_id bigint NOT NULL,
    delivery_stop_id bigint NOT NULL,
    origin_cargo_lot_id bigint,
    cargo_code character varying(30) NOT NULL,
    cargo_name character varying(200) NOT NULL,
    quantity numeric(14,3) NOT NULL,
    unit character varying(30) NOT NULL,
    weight_kg numeric(14,3) NOT NULL,
    volume_m3 numeric(14,3),
    declared_value numeric(18,2),
    handling_note text,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    supplement_source character varying(20),
    supplier_stock_confirmed_at timestamp with time zone,
    CONSTRAINT cargo_lots_declared_value_check CHECK (((declared_value IS NULL) OR (declared_value >= (0)::numeric))),
    CONSTRAINT cargo_lots_quantity_check CHECK ((quantity > (0)::numeric)),
    CONSTRAINT cargo_lots_volume_m3_check CHECK (((volume_m3 IS NULL) OR (volume_m3 > (0)::numeric))),
    CONSTRAINT cargo_lots_weight_kg_check CHECK ((weight_kg > (0)::numeric)),
    CONSTRAINT ck_cargo_different_stops CHECK ((pickup_stop_id <> delivery_stop_id)),
    CONSTRAINT ck_cargo_supplement_source CHECK ((((origin_cargo_lot_id IS NULL) AND (supplement_source IS NULL) AND (supplier_stock_confirmed_at IS NULL)) OR ((origin_cargo_lot_id IS NOT NULL) AND (supplement_source IS NOT NULL) AND (((supplement_source)::text = 'UNCOLLECTED'::text) OR (((supplement_source)::text = 'WAREHOUSE_RETURN'::text) AND (supplier_stock_confirmed_at IS NULL))))))
);


--
-- TOC entry 5997 (class 0 OID 0)
-- Dependencies: 249
-- Name: COLUMN cargo_lots.supplement_source; Type: COMMENT; Schema: public; Owner: -
--

COMMENT ON COLUMN public.cargo_lots.supplement_source IS 'Nguồn lô bổ sung: UNCOLLECTED tại nhà cung cấp; WAREHOUSE_RETURN đã trả về kho. NULL đối với lô gốc.';


--
-- TOC entry 5998 (class 0 OID 0)
-- Dependencies: 249
-- Name: COLUMN cargo_lots.supplier_stock_confirmed_at; Type: COMMENT; Schema: public; Owner: -
--

COMMENT ON COLUMN public.cargo_lots.supplier_stock_confirmed_at IS 'Thời điểm admin xác nhận hàng chưa lấy còn tại nhà cung cấp. Chỉ dùng cho UNCOLLECTED.';


--
-- TOC entry 248 (class 1259 OID 16881)
-- Name: cargo_lots_cargo_lot_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.cargo_lots ALTER COLUMN cargo_lot_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.cargo_lots_cargo_lot_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 243 (class 1259 OID 16771)
-- Name: company_calendar; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.company_calendar (
    calendar_date date NOT NULL,
    day_type character varying(30) NOT NULL,
    day_name character varying(200) NOT NULL,
    is_working_day boolean NOT NULL,
    start_time time without time zone,
    end_time time without time zone,
    note text,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_calendar_time CHECK ((((NOT is_working_day) AND (start_time IS NULL) AND (end_time IS NULL)) OR (is_working_day AND (start_time IS NOT NULL) AND (end_time > start_time)))),
    CONSTRAINT ck_calendar_type CHECK (((((day_type)::text = 'HOLIDAY'::text) AND (NOT is_working_day)) OR (((day_type)::text = 'SPECIAL_WORKDAY'::text) AND is_working_day))),
    CONSTRAINT company_calendar_day_name_check CHECK ((length(TRIM(BOTH FROM day_name)) > 0)),
    CONSTRAINT company_calendar_day_type_check CHECK (((day_type)::text = ANY ((ARRAY['HOLIDAY'::character varying, 'SPECIAL_WORKDAY'::character varying])::text[])))
);


--
-- TOC entry 265 (class 1259 OID 17161)
-- Name: contract_responses; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.contract_responses (
    contract_response_id bigint NOT NULL,
    contract_id bigint NOT NULL,
    response_type character varying(30) NOT NULL,
    customer_comment text,
    responded_email character varying(255) NOT NULL,
    responded_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    ip_address inet,
    CONSTRAINT ck_contract_response_comment CHECK ((((response_type)::text = 'ACCEPTED'::text) OR (length(TRIM(BOTH FROM customer_comment)) > 0))),
    CONSTRAINT contract_responses_response_type_check CHECK (((response_type)::text = ANY ((ARRAY['ACCEPTED'::character varying, 'REJECTED'::character varying, 'REVISION_REQUESTED'::character varying])::text[])))
);


--
-- TOC entry 264 (class 1259 OID 17160)
-- Name: contract_responses_contract_response_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.contract_responses ALTER COLUMN contract_response_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.contract_responses_contract_response_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 263 (class 1259 OID 17109)
-- Name: contracts; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.contracts (
    contract_id bigint NOT NULL,
    contract_number character varying(40) NOT NULL,
    request_id bigint NOT NULL,
    quotation_id bigint NOT NULL,
    version_number integer NOT NULL,
    status character varying(30) DEFAULT 'DRAFT'::character varying NOT NULL,
    customer_snapshot jsonb NOT NULL,
    total_amount numeric(18,2) NOT NULL,
    deposit_percentage numeric(5,2) NOT NULL,
    deposit_amount numeric(18,2) NOT NULL,
    remaining_amount numeric(18,2) NOT NULL,
    sent_at timestamp with time zone,
    accepted_at timestamp with time zone,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_contract_accepted_time CHECK ((((status)::text <> 'ACTIVE'::text) OR (accepted_at IS NOT NULL))),
    CONSTRAINT ck_contract_amounts CHECK (((deposit_amount + remaining_amount) = total_amount)),
    CONSTRAINT ck_contract_deposit_formula CHECK ((deposit_amount = round(((total_amount * deposit_percentage) / 100.0), 2))),
    CONSTRAINT contracts_customer_snapshot_check CHECK ((jsonb_typeof(customer_snapshot) = 'object'::text)),
    CONSTRAINT contracts_deposit_amount_check CHECK ((deposit_amount >= (0)::numeric)),
    CONSTRAINT contracts_deposit_percentage_check CHECK (((deposit_percentage > (0)::numeric) AND (deposit_percentage < (100)::numeric))),
    CONSTRAINT contracts_remaining_amount_check CHECK ((remaining_amount >= (0)::numeric)),
    CONSTRAINT contracts_status_check CHECK (((status)::text = ANY ((ARRAY['DRAFT'::character varying, 'PENDING_CONFIRMATION'::character varying, 'ACTIVE'::character varying, 'REJECTED'::character varying, 'REVISION_REQUESTED'::character varying, 'SUPERSEDED'::character varying])::text[]))),
    CONSTRAINT contracts_total_amount_check CHECK ((total_amount >= (0)::numeric)),
    CONSTRAINT contracts_version_number_check CHECK ((version_number > 0))
);


--
-- TOC entry 262 (class 1259 OID 17108)
-- Name: contracts_contract_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.contracts ALTER COLUMN contract_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.contracts_contract_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 232 (class 1259 OID 16585)
-- Name: customer_email_verification_tokens; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.customer_email_verification_tokens (
    verification_token_id bigint CONSTRAINT customer_email_verification_toke_verification_token_id_not_null NOT NULL,
    customer_id bigint NOT NULL,
    email character varying(255) NOT NULL,
    token_hash character varying(128) NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    expires_at timestamp with time zone NOT NULL,
    used_at timestamp with time zone,
    invalidated_at timestamp with time zone,
    requested_ip_address inet,
    used_ip_address inet,
    CONSTRAINT ck_customer_token_expiry CHECK ((expires_at > created_at)),
    CONSTRAINT ck_customer_token_final CHECK ((NOT ((used_at IS NOT NULL) AND (invalidated_at IS NOT NULL)))),
    CONSTRAINT ck_customer_token_used CHECK (((used_at IS NULL) OR ((used_at >= created_at) AND (used_at <= expires_at)))),
    CONSTRAINT customer_email_verification_tokens_token_hash_check CHECK ((length(TRIM(BOTH FROM token_hash)) >= 40))
);


--
-- TOC entry 231 (class 1259 OID 16584)
-- Name: customer_email_verification_tokens_verification_token_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.customer_email_verification_tokens ALTER COLUMN verification_token_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.customer_email_verification_tokens_verification_token_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 230 (class 1259 OID 16553)
-- Name: customers; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.customers (
    customer_id bigint NOT NULL,
    customer_code character varying(30) NOT NULL,
    customer_name character varying(200) NOT NULL,
    customer_type character varying(20) NOT NULL,
    tax_code character varying(13),
    phone character varying(20) NOT NULL,
    email character varying(255) NOT NULL,
    email_verified_at timestamp with time zone,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    is_active boolean DEFAULT true NOT NULL,
    CONSTRAINT ck_customer_tax CHECK (((((customer_type)::text = 'INDIVIDUAL'::text) AND (tax_code IS NULL)) OR (((customer_type)::text = 'BUSINESS'::text) AND ((tax_code)::text ~ '^[0-9]{10}([0-9]{3})?$'::text)))),
    CONSTRAINT customers_customer_name_check CHECK ((length(TRIM(BOTH FROM customer_name)) >= 2)),
    CONSTRAINT customers_customer_type_check CHECK (((customer_type)::text = ANY ((ARRAY['INDIVIDUAL'::character varying, 'BUSINESS'::character varying])::text[]))),
    CONSTRAINT customers_email_check CHECK (((email)::text ~ '^[^[:space:]@]+@[^[:space:]@]+\.[^[:space:]@]+$'::text)),
    CONSTRAINT customers_phone_check CHECK (((phone)::text ~ '^\+?[0-9]{9,15}$'::text)),
    CONSTRAINT customers_row_version_check CHECK ((row_version >= 0))
);


--
-- TOC entry 229 (class 1259 OID 16552)
-- Name: customers_customer_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.customers ALTER COLUMN customer_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.customers_customer_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 311 (class 1259 OID 17905)
-- Name: dispatch_recommendations; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.dispatch_recommendations (
    dispatch_recommendation_id bigint NOT NULL,
    trip_id bigint NOT NULL,
    driver_id bigint NOT NULL,
    rank_number integer NOT NULL,
    total_score numeric(8,4) NOT NULL,
    schedule_score numeric(8,4) NOT NULL,
    capacity_score numeric(8,4) NOT NULL,
    distance_score numeric(8,4) NOT NULL,
    workload_score numeric(8,4) NOT NULL,
    explanation jsonb NOT NULL,
    model_version character varying(50) NOT NULL,
    generated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    selected_by_admin boolean DEFAULT false NOT NULL,
    CONSTRAINT dispatch_recommendations_capacity_score_check CHECK (((capacity_score >= (0)::numeric) AND (capacity_score <= (100)::numeric))),
    CONSTRAINT dispatch_recommendations_distance_score_check CHECK (((distance_score >= (0)::numeric) AND (distance_score <= (100)::numeric))),
    CONSTRAINT dispatch_recommendations_explanation_check CHECK ((jsonb_typeof(explanation) = 'object'::text)),
    CONSTRAINT dispatch_recommendations_rank_number_check CHECK ((rank_number > 0)),
    CONSTRAINT dispatch_recommendations_schedule_score_check CHECK (((schedule_score >= (0)::numeric) AND (schedule_score <= (100)::numeric))),
    CONSTRAINT dispatch_recommendations_total_score_check CHECK (((total_score >= (0)::numeric) AND (total_score <= (100)::numeric))),
    CONSTRAINT dispatch_recommendations_workload_score_check CHECK (((workload_score >= (0)::numeric) AND (workload_score <= (100)::numeric)))
);


--
-- TOC entry 310 (class 1259 OID 17904)
-- Name: dispatch_recommendations_dispatch_recommendation_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.dispatch_recommendations ALTER COLUMN dispatch_recommendation_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.dispatch_recommendations_dispatch_recommendation_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 238 (class 1259 OID 16664)
-- Name: drivers; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.drivers (
    driver_id bigint NOT NULL,
    account_id bigint NOT NULL,
    vehicle_type_id bigint,
    driver_code character varying(30) NOT NULL,
    full_name character varying(200) NOT NULL,
    phone character varying(20) NOT NULL,
    email character varying(255),
    license_number character varying(50) NOT NULL,
    license_expires_at date NOT NULL,
    employment_status character varying(20) DEFAULT 'ACTIVE'::character varying NOT NULL,
    readiness character varying(20) DEFAULT 'NOT_READY'::character varying NOT NULL,
    hired_at date,
    terminated_at date,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_driver_employment_ready CHECK ((((employment_status)::text = 'ACTIVE'::text) OR ((readiness)::text = 'NOT_READY'::text))),
    CONSTRAINT ck_driver_termination CHECK (((((employment_status)::text = 'TERMINATED'::text) AND (terminated_at IS NOT NULL) AND (hired_at IS NOT NULL) AND (terminated_at >= hired_at)) OR (((employment_status)::text <> 'TERMINATED'::text) AND (terminated_at IS NULL)))),
    CONSTRAINT ck_driver_vehicle_ready CHECK (((vehicle_type_id IS NOT NULL) OR ((readiness)::text = 'NOT_READY'::text))),
    CONSTRAINT drivers_employment_status_check CHECK (((employment_status)::text = ANY ((ARRAY['ACTIVE'::character varying, 'ON_LEAVE'::character varying, 'TERMINATED'::character varying])::text[]))),
    CONSTRAINT drivers_full_name_check CHECK ((length(TRIM(BOTH FROM full_name)) >= 2)),
    CONSTRAINT drivers_phone_check CHECK (((phone)::text ~ '^\+?[0-9]{9,15}$'::text)),
    CONSTRAINT drivers_readiness_check CHECK (((readiness)::text = ANY ((ARRAY['NOT_READY'::character varying, 'READY'::character varying])::text[])))
);


--
-- TOC entry 237 (class 1259 OID 16663)
-- Name: drivers_driver_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.drivers ALTER COLUMN driver_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.drivers_driver_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 273 (class 1259 OID 17277)
-- Name: email_action_tokens; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.email_action_tokens (
    email_action_token_id bigint NOT NULL,
    email_delivery_log_id bigint NOT NULL,
    scope character varying(20) NOT NULL,
    related_entity_id bigint NOT NULL,
    recipient_email character varying(255) NOT NULL,
    token_hash character varying(128) NOT NULL,
    expires_at timestamp with time zone NOT NULL,
    used_at timestamp with time zone,
    selected_action character varying(30),
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_email_action_expiry CHECK ((expires_at > created_at)),
    CONSTRAINT ck_email_action_used CHECK ((((used_at IS NULL) AND (selected_action IS NULL)) OR ((used_at >= created_at) AND (used_at <= expires_at) AND (selected_action IS NOT NULL)))),
    CONSTRAINT email_action_tokens_related_entity_id_check CHECK ((related_entity_id > 0)),
    CONSTRAINT email_action_tokens_scope_check CHECK (((scope)::text = ANY ((ARRAY['QUOTATION'::character varying, 'CONTRACT'::character varying])::text[]))),
    CONSTRAINT email_action_tokens_selected_action_check CHECK (((selected_action)::text = ANY ((ARRAY['ACCEPTED'::character varying, 'REJECTED'::character varying, 'REVISION_REQUESTED'::character varying])::text[]))),
    CONSTRAINT email_action_tokens_token_hash_check CHECK ((length(TRIM(BOTH FROM token_hash)) >= 40))
);


--
-- TOC entry 272 (class 1259 OID 17276)
-- Name: email_action_tokens_email_action_token_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.email_action_tokens ALTER COLUMN email_action_token_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.email_action_tokens_email_action_token_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 267 (class 1259 OID 17184)
-- Name: email_delivery_logs; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.email_delivery_logs (
    email_delivery_log_id bigint NOT NULL,
    customer_id bigint,
    email_type character varying(30) NOT NULL,
    recipient_email character varying(255) NOT NULL,
    template_name character varying(100) NOT NULL,
    related_entity_type character varying(50),
    related_entity_id bigint,
    status character varying(20) DEFAULT 'PENDING'::character varying NOT NULL,
    attempt_count integer DEFAULT 0 NOT NULL,
    provider_message_id character varying(200),
    error_message text,
    sent_at timestamp with time zone,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_email_delivery_reference CHECK ((((related_entity_type IS NULL) AND (related_entity_id IS NULL)) OR ((length(TRIM(BOTH FROM related_entity_type)) > 0) AND (related_entity_id > 0)))),
    CONSTRAINT ck_email_delivery_result CHECK (((((status)::text = 'SENT'::text) AND (sent_at IS NOT NULL) AND (error_message IS NULL)) OR (((status)::text = 'FAILED'::text) AND (length(TRIM(BOTH FROM error_message)) > 0)) OR ((status)::text = 'PENDING'::text))),
    CONSTRAINT email_delivery_logs_attempt_count_check CHECK ((attempt_count >= 0)),
    CONSTRAINT email_delivery_logs_email_type_check CHECK (((email_type)::text = ANY ((ARRAY['EMAIL_VERIFICATION'::character varying, 'QUOTATION'::character varying, 'CONTRACT'::character varying, 'PAYMENT'::character varying, 'TRIP_UPDATE'::character varying, 'SYSTEM'::character varying])::text[]))),
    CONSTRAINT email_delivery_logs_status_check CHECK (((status)::text = ANY ((ARRAY['PENDING'::character varying, 'SENT'::character varying, 'FAILED'::character varying])::text[])))
);


--
-- TOC entry 266 (class 1259 OID 17183)
-- Name: email_delivery_logs_email_delivery_log_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.email_delivery_logs ALTER COLUMN email_delivery_log_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.email_delivery_logs_email_delivery_log_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 291 (class 1259 OID 17577)
-- Name: gps_locations; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.gps_locations (
    gps_location_id bigint NOT NULL,
    trip_id bigint NOT NULL,
    driver_id bigint NOT NULL,
    latitude numeric(9,6) NOT NULL,
    longitude numeric(9,6) NOT NULL,
    accuracy_meters numeric(10,2),
    speed_kph numeric(10,2),
    heading_degrees numeric(6,2),
    source character varying(20) NOT NULL,
    recorded_at timestamp with time zone NOT NULL,
    received_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_gps_receive CHECK ((received_at >= recorded_at)),
    CONSTRAINT gps_locations_accuracy_meters_check CHECK (((accuracy_meters IS NULL) OR (accuracy_meters >= (0)::numeric))),
    CONSTRAINT gps_locations_heading_degrees_check CHECK (((heading_degrees IS NULL) OR ((heading_degrees >= (0)::numeric) AND (heading_degrees <= (360)::numeric)))),
    CONSTRAINT gps_locations_latitude_check CHECK (((latitude >= ('-90'::integer)::numeric) AND (latitude <= (90)::numeric))),
    CONSTRAINT gps_locations_longitude_check CHECK (((longitude >= ('-180'::integer)::numeric) AND (longitude <= (180)::numeric))),
    CONSTRAINT gps_locations_source_check CHECK (((source)::text = ANY ((ARRAY['REAL'::character varying, 'SIMULATED'::character varying])::text[]))),
    CONSTRAINT gps_locations_speed_kph_check CHECK (((speed_kph IS NULL) OR (speed_kph >= (0)::numeric)))
);


--
-- TOC entry 290 (class 1259 OID 17576)
-- Name: gps_locations_gps_location_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.gps_locations ALTER COLUMN gps_location_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.gps_locations_gps_location_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 228 (class 1259 OID 16518)
-- Name: idempotency_requests; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.idempotency_requests (
    idempotency_request_id bigint NOT NULL,
    account_id bigint,
    idempotency_key character varying(150) NOT NULL,
    http_method character varying(10) NOT NULL,
    request_path character varying(500) NOT NULL,
    request_hash character varying(128) NOT NULL,
    processing_status character varying(20) DEFAULT 'PROCESSING'::character varying NOT NULL,
    response_status_code integer,
    response_body jsonb,
    locked_until timestamp with time zone,
    expires_at timestamp with time zone NOT NULL,
    completed_at timestamp with time zone,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_idempotency_expiry CHECK ((expires_at > created_at)),
    CONSTRAINT ck_idempotency_result CHECK (((((processing_status)::text = 'PROCESSING'::text) AND (response_status_code IS NULL) AND (completed_at IS NULL)) OR (((processing_status)::text = ANY ((ARRAY['COMPLETED'::character varying, 'FAILED'::character varying])::text[])) AND (response_status_code IS NOT NULL) AND (completed_at >= created_at)))),
    CONSTRAINT idempotency_requests_http_method_check CHECK (((http_method)::text = ANY ((ARRAY['POST'::character varying, 'PUT'::character varying, 'PATCH'::character varying, 'DELETE'::character varying])::text[]))),
    CONSTRAINT idempotency_requests_idempotency_key_check CHECK ((length(TRIM(BOTH FROM idempotency_key)) >= 8)),
    CONSTRAINT idempotency_requests_processing_status_check CHECK (((processing_status)::text = ANY ((ARRAY['PROCESSING'::character varying, 'COMPLETED'::character varying, 'FAILED'::character varying])::text[]))),
    CONSTRAINT idempotency_requests_request_hash_check CHECK ((length(TRIM(BOTH FROM request_hash)) >= 40)),
    CONSTRAINT idempotency_requests_request_path_check CHECK (("left"((request_path)::text, 1) = '/'::text)),
    CONSTRAINT idempotency_requests_response_status_code_check CHECK (((response_status_code >= 100) AND (response_status_code <= 599)))
);


--
-- TOC entry 227 (class 1259 OID 16517)
-- Name: idempotency_requests_idempotency_request_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.idempotency_requests ALTER COLUMN idempotency_request_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.idempotency_requests_idempotency_request_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 251 (class 1259 OID 16929)
-- Name: import_batches; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.import_batches (
    import_batch_id bigint NOT NULL,
    file_name character varying(255) NOT NULL,
    file_hash character varying(128) NOT NULL,
    mapping_configuration jsonb NOT NULL,
    status character varying(20) DEFAULT 'UPLOADED'::character varying NOT NULL,
    total_rows integer DEFAULT 0 NOT NULL,
    valid_rows integer DEFAULT 0 NOT NULL,
    invalid_rows integer DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    completed_at timestamp with time zone,
    CONSTRAINT ck_import_counts CHECK (((valid_rows + invalid_rows) <= total_rows)),
    CONSTRAINT import_batches_invalid_rows_check CHECK ((invalid_rows >= 0)),
    CONSTRAINT import_batches_mapping_configuration_check CHECK ((jsonb_typeof(mapping_configuration) = 'object'::text)),
    CONSTRAINT import_batches_status_check CHECK (((status)::text = ANY ((ARRAY['UPLOADED'::character varying, 'VALIDATED'::character varying, 'IMPORTED'::character varying, 'FAILED'::character varying, 'CANCELLED'::character varying])::text[]))),
    CONSTRAINT import_batches_total_rows_check CHECK ((total_rows >= 0)),
    CONSTRAINT import_batches_valid_rows_check CHECK ((valid_rows >= 0))
);


--
-- TOC entry 250 (class 1259 OID 16928)
-- Name: import_batches_import_batch_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.import_batches ALTER COLUMN import_batch_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.import_batches_import_batch_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 253 (class 1259 OID 16958)
-- Name: import_rows; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.import_rows (
    import_row_id bigint NOT NULL,
    import_batch_id bigint NOT NULL,
    row_number integer NOT NULL,
    raw_data jsonb NOT NULL,
    normalized_data jsonb,
    validation_status character varying(20) NOT NULL,
    error_message text,
    created_request_id bigint,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_import_row_error CHECK (((((validation_status)::text = 'INVALID'::text) AND (length(TRIM(BOTH FROM error_message)) > 0)) OR ((validation_status)::text <> 'INVALID'::text))),
    CONSTRAINT ck_import_row_request CHECK (((((validation_status)::text = 'IMPORTED'::text) AND (created_request_id IS NOT NULL)) OR ((validation_status)::text <> 'IMPORTED'::text))),
    CONSTRAINT import_rows_row_number_check CHECK ((row_number > 0)),
    CONSTRAINT import_rows_validation_status_check CHECK (((validation_status)::text = ANY ((ARRAY['PENDING'::character varying, 'VALID'::character varying, 'INVALID'::character varying, 'IMPORTED'::character varying])::text[])))
);


--
-- TOC entry 252 (class 1259 OID 16957)
-- Name: import_rows_import_row_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.import_rows ALTER COLUMN import_row_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.import_rows_import_row_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 293 (class 1259 OID 17611)
-- Name: incidents; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.incidents (
    incident_id bigint NOT NULL,
    trip_id bigint NOT NULL,
    trip_stop_id bigint,
    reported_by_account_id bigint,
    incident_type character varying(30) NOT NULL,
    severity character varying(20) NOT NULL,
    status character varying(20) DEFAULT 'OPEN'::character varying NOT NULL,
    description text NOT NULL,
    resolution text,
    reported_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    resolved_at timestamp with time zone,
    row_version bigint DEFAULT 0 NOT NULL,
    CONSTRAINT ck_incident_resolution CHECK (((((status)::text = 'RESOLVED'::text) AND (resolved_at IS NOT NULL) AND (length(TRIM(BOTH FROM resolution)) > 0)) OR ((status)::text <> 'RESOLVED'::text))),
    CONSTRAINT incidents_description_check CHECK ((length(TRIM(BOTH FROM description)) > 0)),
    CONSTRAINT incidents_incident_type_check CHECK (((incident_type)::text = ANY ((ARRAY['TRAFFIC'::character varying, 'ACCIDENT'::character varying, 'VEHICLE_BREAKDOWN'::character varying, 'DELIVERY_FAILED'::character varying, 'OTHER'::character varying])::text[]))),
    CONSTRAINT incidents_severity_check CHECK (((severity)::text = ANY ((ARRAY['LOW'::character varying, 'MEDIUM'::character varying, 'HIGH'::character varying, 'CRITICAL'::character varying])::text[]))),
    CONSTRAINT incidents_status_check CHECK (((status)::text = ANY ((ARRAY['OPEN'::character varying, 'IN_PROGRESS'::character varying, 'RESOLVED'::character varying])::text[])))
);


--
-- TOC entry 292 (class 1259 OID 17610)
-- Name: incidents_incident_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.incidents ALTER COLUMN incident_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.incidents_incident_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 224 (class 1259 OID 16459)
-- Name: notifications; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.notifications (
    notification_id bigint NOT NULL,
    account_id bigint NOT NULL,
    notification_type character varying(30) NOT NULL,
    title character varying(200) NOT NULL,
    message text NOT NULL,
    related_entity_type character varying(50),
    related_entity_id bigint,
    is_read boolean DEFAULT false NOT NULL,
    read_at timestamp with time zone,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_notification_read CHECK ((((NOT is_read) AND (read_at IS NULL)) OR (is_read AND (read_at >= created_at)))),
    CONSTRAINT ck_notification_reference CHECK ((((related_entity_type IS NULL) AND (related_entity_id IS NULL)) OR ((length(TRIM(BOTH FROM related_entity_type)) > 0) AND (related_entity_id > 0)))),
    CONSTRAINT notifications_message_check CHECK ((length(TRIM(BOTH FROM message)) > 0)),
    CONSTRAINT notifications_notification_type_check CHECK (((notification_type)::text = ANY ((ARRAY['ACCOUNT'::character varying, 'ASSIGNMENT'::character varying, 'SCHEDULE'::character varying, 'TRIP'::character varying, 'INCIDENT'::character varying, 'PAYMENT'::character varying, 'SYSTEM'::character varying])::text[]))),
    CONSTRAINT notifications_title_check CHECK ((length(TRIM(BOTH FROM title)) > 0))
);


--
-- TOC entry 223 (class 1259 OID 16458)
-- Name: notifications_notification_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.notifications ALTER COLUMN notification_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.notifications_notification_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 275 (class 1259 OID 17305)
-- Name: payment_adjustments; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.payment_adjustments (
    payment_adjustment_id bigint NOT NULL,
    payment_transaction_id bigint NOT NULL,
    adjustment_type character varying(30) NOT NULL,
    status character varying(20) DEFAULT 'PENDING'::character varying NOT NULL,
    amount numeric(18,2) NOT NULL,
    reason text NOT NULL,
    resolution_note text,
    resolved_at timestamp with time zone,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_payment_adjustment_resolution CHECK (((((status)::text = 'PENDING'::text) AND (resolved_at IS NULL)) OR (((status)::text = ANY ((ARRAY['RESOLVED'::character varying, 'REJECTED'::character varying])::text[])) AND (resolved_at IS NOT NULL) AND (length(TRIM(BOTH FROM resolution_note)) > 0)))),
    CONSTRAINT payment_adjustments_adjustment_type_check CHECK (((adjustment_type)::text = ANY ((ARRAY['UNDERPAYMENT'::character varying, 'OVERPAYMENT'::character varying, 'REFUND'::character varying, 'MANUAL_CORRECTION'::character varying])::text[]))),
    CONSTRAINT payment_adjustments_amount_check CHECK ((amount > (0)::numeric)),
    CONSTRAINT payment_adjustments_reason_check CHECK ((length(TRIM(BOTH FROM reason)) > 0)),
    CONSTRAINT payment_adjustments_status_check CHECK (((status)::text = ANY ((ARRAY['PENDING'::character varying, 'RESOLVED'::character varying, 'REJECTED'::character varying])::text[])))
);


--
-- TOC entry 274 (class 1259 OID 17304)
-- Name: payment_adjustments_payment_adjustment_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.payment_adjustments ALTER COLUMN payment_adjustment_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.payment_adjustments_payment_adjustment_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 271 (class 1259 OID 17250)
-- Name: payment_callback_logs; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.payment_callback_logs (
    payment_callback_log_id bigint NOT NULL,
    payment_transaction_id bigint,
    callback_type character varying(20) NOT NULL,
    provider_event_key character varying(150) NOT NULL,
    raw_payload jsonb NOT NULL,
    is_signature_valid boolean NOT NULL,
    is_duplicate boolean DEFAULT false NOT NULL,
    processing_status character varying(20) NOT NULL,
    error_message text,
    received_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    processed_at timestamp with time zone,
    CONSTRAINT payment_callback_logs_callback_type_check CHECK (((callback_type)::text = ANY ((ARRAY['RETURN_URL'::character varying, 'IPN'::character varying])::text[]))),
    CONSTRAINT payment_callback_logs_processing_status_check CHECK (((processing_status)::text = ANY ((ARRAY['RECEIVED'::character varying, 'PROCESSED'::character varying, 'REJECTED'::character varying, 'FAILED'::character varying])::text[])))
);


--
-- TOC entry 270 (class 1259 OID 17249)
-- Name: payment_callback_logs_payment_callback_log_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.payment_callback_logs ALTER COLUMN payment_callback_log_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.payment_callback_logs_payment_callback_log_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 269 (class 1259 OID 17212)
-- Name: payment_transactions; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.payment_transactions (
    payment_transaction_id bigint NOT NULL,
    contract_id bigint NOT NULL,
    purpose character varying(30) NOT NULL,
    provider character varying(30) DEFAULT 'VNPAY_SANDBOX'::character varying NOT NULL,
    status character varying(30) DEFAULT 'PENDING'::character varying NOT NULL,
    amount_comparison_status character varying(20),
    expected_amount numeric(18,2) NOT NULL,
    paid_amount numeric(18,2),
    provider_reference character varying(100),
    failure_code character varying(50),
    failure_message text,
    paid_at timestamp with time zone,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_payment_failure CHECK ((((status)::text <> 'FAILED'::text) OR (length(TRIM(BOTH FROM failure_message)) > 0))),
    CONSTRAINT ck_payment_success CHECK ((((status)::text <> 'SUCCESS'::text) OR ((paid_amount IS NOT NULL) AND (paid_amount = expected_amount) AND (paid_at IS NOT NULL) AND (provider_reference IS NOT NULL) AND (length(TRIM(BOTH FROM provider_reference)) > 0) AND (amount_comparison_status IS NOT NULL) AND ((amount_comparison_status)::text = 'EXACT'::text)))),
    CONSTRAINT payment_transactions_amount_comparison_status_check CHECK (((amount_comparison_status IS NULL) OR ((amount_comparison_status)::text = 'EXACT'::text))),
    CONSTRAINT payment_transactions_expected_amount_check CHECK ((expected_amount > (0)::numeric)),
    CONSTRAINT payment_transactions_paid_amount_check CHECK (((paid_amount IS NULL) OR (paid_amount >= (0)::numeric))),
    CONSTRAINT payment_transactions_provider_check CHECK (((provider)::text = 'VNPAY_SANDBOX'::text)),
    CONSTRAINT payment_transactions_purpose_check CHECK (((purpose)::text = ANY ((ARRAY['DEPOSIT'::character varying, 'FINAL_PAYMENT'::character varying])::text[]))),
    CONSTRAINT payment_transactions_status_check CHECK (((status)::text = ANY ((ARRAY['PENDING'::character varying, 'SUCCESS'::character varying, 'FAILED'::character varying, 'EXPIRED'::character varying])::text[])))
);


--
-- TOC entry 268 (class 1259 OID 17211)
-- Name: payment_transactions_payment_transaction_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.payment_transactions ALTER COLUMN payment_transaction_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.payment_transactions_payment_transaction_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 307 (class 1259 OID 17832)
-- Name: payroll_items; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.payroll_items (
    payroll_item_id bigint NOT NULL,
    payroll_period_id bigint NOT NULL,
    driver_id bigint NOT NULL,
    total_approved_distance_km numeric(14,3) DEFAULT 0 NOT NULL,
    rate_per_km numeric(18,2) NOT NULL,
    gross_amount numeric(18,2) NOT NULL,
    adjustment_amount numeric(18,2) DEFAULT 0 NOT NULL,
    net_amount numeric(18,2) NOT NULL,
    status character varying(20) DEFAULT 'DRAFT'::character varying NOT NULL,
    paid_at timestamp with time zone,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_payroll_item_paid CHECK (((((status)::text = 'PAID'::text) AND (paid_at IS NOT NULL)) OR ((status)::text <> 'PAID'::text))),
    CONSTRAINT ck_payroll_item_total CHECK ((net_amount = (gross_amount + adjustment_amount))),
    CONSTRAINT payroll_items_gross_amount_check CHECK ((gross_amount >= (0)::numeric)),
    CONSTRAINT payroll_items_net_amount_check CHECK ((net_amount >= (0)::numeric)),
    CONSTRAINT payroll_items_rate_per_km_check CHECK ((rate_per_km >= (0)::numeric)),
    CONSTRAINT payroll_items_status_check CHECK (((status)::text = ANY ((ARRAY['DRAFT'::character varying, 'APPROVED'::character varying, 'PAID'::character varying])::text[]))),
    CONSTRAINT payroll_items_total_approved_distance_km_check CHECK ((total_approved_distance_km >= (0)::numeric))
);


--
-- TOC entry 306 (class 1259 OID 17831)
-- Name: payroll_items_payroll_item_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.payroll_items ALTER COLUMN payroll_item_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.payroll_items_payroll_item_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 305 (class 1259 OID 17809)
-- Name: payroll_periods; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.payroll_periods (
    payroll_period_id bigint NOT NULL,
    period_code character varying(30) NOT NULL,
    period_start date NOT NULL,
    period_end date NOT NULL,
    status character varying(20) DEFAULT 'DRAFT'::character varying NOT NULL,
    calculated_at timestamp with time zone,
    approved_at timestamp with time zone,
    paid_at timestamp with time zone,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT payroll_periods_check CHECK ((period_end >= period_start)),
    CONSTRAINT payroll_periods_status_check CHECK (((status)::text = ANY ((ARRAY['DRAFT'::character varying, 'REVIEWING'::character varying, 'APPROVED'::character varying, 'LOCKED'::character varying, 'PAID'::character varying])::text[])))
);


--
-- TOC entry 304 (class 1259 OID 17808)
-- Name: payroll_periods_payroll_period_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.payroll_periods ALTER COLUMN payroll_period_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.payroll_periods_payroll_period_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 309 (class 1259 OID 17871)
-- Name: payroll_segments; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.payroll_segments (
    payroll_segment_id bigint NOT NULL,
    payroll_item_id bigint NOT NULL,
    trip_assignment_id bigint NOT NULL,
    trip_id bigint NOT NULL,
    approved_distance_km numeric(12,3) NOT NULL,
    rate_per_km numeric(18,2) NOT NULL,
    amount numeric(18,2) NOT NULL,
    CONSTRAINT ck_payroll_segment_amount CHECK ((amount = (approved_distance_km * rate_per_km))),
    CONSTRAINT payroll_segments_amount_check CHECK ((amount >= (0)::numeric)),
    CONSTRAINT payroll_segments_approved_distance_km_check CHECK ((approved_distance_km >= (0)::numeric)),
    CONSTRAINT payroll_segments_rate_per_km_check CHECK ((rate_per_km >= (0)::numeric))
);


--
-- TOC entry 308 (class 1259 OID 17870)
-- Name: payroll_segments_payroll_segment_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.payroll_segments ALTER COLUMN payroll_segment_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.payroll_segments_payroll_segment_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 255 (class 1259 OID 16989)
-- Name: pricing_rules; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.pricing_rules (
    pricing_rule_id bigint NOT NULL,
    rule_code character varying(30) NOT NULL,
    price_per_kg numeric(18,2) NOT NULL,
    minimum_charge numeric(18,2) DEFAULT 0 NOT NULL,
    outside_area_surcharge numeric(18,2) DEFAULT 0 NOT NULL,
    extra_stop_charge numeric(18,2) DEFAULT 0 NOT NULL,
    effective_from timestamp with time zone NOT NULL,
    effective_to timestamp with time zone,
    is_active boolean DEFAULT true NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_pricing_period CHECK (((effective_to IS NULL) OR (effective_to > effective_from))),
    CONSTRAINT pricing_rules_extra_stop_charge_check CHECK ((extra_stop_charge >= (0)::numeric)),
    CONSTRAINT pricing_rules_minimum_charge_check CHECK ((minimum_charge >= (0)::numeric)),
    CONSTRAINT pricing_rules_outside_area_surcharge_check CHECK ((outside_area_surcharge >= (0)::numeric)),
    CONSTRAINT pricing_rules_price_per_kg_check CHECK ((price_per_kg >= (0)::numeric))
);


--
-- TOC entry 254 (class 1259 OID 16988)
-- Name: pricing_rules_pricing_rule_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.pricing_rules ALTER COLUMN pricing_rule_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.pricing_rules_pricing_rule_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 259 (class 1259 OID 17061)
-- Name: quotation_charge_items; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.quotation_charge_items (
    quotation_charge_item_id bigint NOT NULL,
    quotation_id bigint NOT NULL,
    charge_type character varying(30) NOT NULL,
    description character varying(250) NOT NULL,
    quantity numeric(14,3) NOT NULL,
    unit_price numeric(18,2) NOT NULL,
    amount numeric(18,2) NOT NULL,
    sequence_number integer NOT NULL,
    CONSTRAINT ck_quote_charge_amount CHECK ((amount = (quantity * unit_price))),
    CONSTRAINT quotation_charge_items_charge_type_check CHECK (((charge_type)::text = ANY ((ARRAY['WEIGHT'::character varying, 'MINIMUM'::character varying, 'OUTSIDE_AREA'::character varying, 'EXTRA_STOP'::character varying, 'SPECIAL_HANDLING'::character varying, 'DISCOUNT'::character varying, 'ADJUSTMENT'::character varying])::text[]))),
    CONSTRAINT quotation_charge_items_quantity_check CHECK ((quantity > (0)::numeric)),
    CONSTRAINT quotation_charge_items_sequence_number_check CHECK ((sequence_number > 0))
);


--
-- TOC entry 258 (class 1259 OID 17060)
-- Name: quotation_charge_items_quotation_charge_item_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.quotation_charge_items ALTER COLUMN quotation_charge_item_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.quotation_charge_items_quotation_charge_item_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 261 (class 1259 OID 17086)
-- Name: quotation_responses; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.quotation_responses (
    quotation_response_id bigint NOT NULL,
    quotation_id bigint NOT NULL,
    response_type character varying(30) NOT NULL,
    customer_comment text,
    responded_email character varying(255) NOT NULL,
    responded_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    ip_address inet,
    CONSTRAINT ck_quote_response_comment CHECK ((((response_type)::text = 'ACCEPTED'::text) OR (length(TRIM(BOTH FROM customer_comment)) > 0))),
    CONSTRAINT quotation_responses_response_type_check CHECK (((response_type)::text = ANY ((ARRAY['ACCEPTED'::character varying, 'REJECTED'::character varying, 'REVISION_REQUESTED'::character varying])::text[])))
);


--
-- TOC entry 260 (class 1259 OID 17085)
-- Name: quotation_responses_quotation_response_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.quotation_responses ALTER COLUMN quotation_response_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.quotation_responses_quotation_response_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 257 (class 1259 OID 17016)
-- Name: quotations; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.quotations (
    quotation_id bigint NOT NULL,
    quotation_number character varying(40) NOT NULL,
    request_id bigint NOT NULL,
    pricing_rule_id bigint NOT NULL,
    version_number integer NOT NULL,
    status character varying(30) DEFAULT 'DRAFT'::character varying NOT NULL,
    subtotal_amount numeric(18,2) NOT NULL,
    discount_amount numeric(18,2) DEFAULT 0 NOT NULL,
    total_amount numeric(18,2) NOT NULL,
    valid_until timestamp with time zone NOT NULL,
    sent_at timestamp with time zone,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_quotation_total CHECK ((total_amount = (subtotal_amount - discount_amount))),
    CONSTRAINT ck_quotation_valid CHECK ((valid_until > created_at)),
    CONSTRAINT quotations_discount_amount_check CHECK ((discount_amount >= (0)::numeric)),
    CONSTRAINT quotations_status_check CHECK (((status)::text = ANY ((ARRAY['DRAFT'::character varying, 'SENT'::character varying, 'ACCEPTED'::character varying, 'REJECTED'::character varying, 'REVISION_REQUESTED'::character varying, 'SUPERSEDED'::character varying])::text[]))),
    CONSTRAINT quotations_subtotal_amount_check CHECK ((subtotal_amount >= (0)::numeric)),
    CONSTRAINT quotations_total_amount_check CHECK ((total_amount >= (0)::numeric)),
    CONSTRAINT quotations_version_number_check CHECK ((version_number > 0))
);


--
-- TOC entry 256 (class 1259 OID 17015)
-- Name: quotations_quotation_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.quotations ALTER COLUMN quotation_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.quotations_quotation_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 222 (class 1259 OID 16425)
-- Name: refresh_tokens; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.refresh_tokens (
    refresh_token_id bigint NOT NULL,
    account_id bigint NOT NULL,
    token_hash character varying(128) NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    expires_at timestamp with time zone NOT NULL,
    revoked_at timestamp with time zone,
    revoke_reason character varying(250),
    replaced_by_token_id bigint,
    device_name character varying(200),
    ip_address inet,
    user_agent character varying(500),
    CONSTRAINT ck_refresh_expiry CHECK ((expires_at > created_at)),
    CONSTRAINT ck_refresh_hash CHECK ((length(TRIM(BOTH FROM token_hash)) >= 40)),
    CONSTRAINT ck_refresh_reason CHECK ((((revoked_at IS NULL) AND (revoke_reason IS NULL)) OR ((revoked_at IS NOT NULL) AND (length(TRIM(BOTH FROM revoke_reason)) > 0)))),
    CONSTRAINT ck_refresh_replaced CHECK (((replaced_by_token_id IS NULL) OR ((revoked_at IS NOT NULL) AND (replaced_by_token_id <> refresh_token_id)))),
    CONSTRAINT ck_refresh_revoked CHECK (((revoked_at IS NULL) OR (revoked_at >= created_at)))
);


--
-- TOC entry 221 (class 1259 OID 16424)
-- Name: refresh_tokens_refresh_token_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.refresh_tokens ALTER COLUMN refresh_token_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.refresh_tokens_refresh_token_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 247 (class 1259 OID 16843)
-- Name: request_stops; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.request_stops (
    request_stop_id bigint NOT NULL,
    request_id bigint NOT NULL,
    supplier_id bigint,
    stop_type character varying(20) NOT NULL,
    sequence_number integer NOT NULL,
    contact_name character varying(150) NOT NULL,
    contact_phone character varying(20) NOT NULL,
    address text NOT NULL,
    latitude numeric(9,6) NOT NULL,
    longitude numeric(9,6) NOT NULL,
    window_start_at timestamp with time zone,
    window_end_at timestamp with time zone,
    note text,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_request_stop_window CHECK ((((window_start_at IS NULL) AND (window_end_at IS NULL)) OR ((window_start_at IS NOT NULL) AND (window_end_at > window_start_at)))),
    CONSTRAINT request_stops_address_check CHECK ((length(TRIM(BOTH FROM address)) >= 5)),
    CONSTRAINT request_stops_contact_phone_check CHECK (((contact_phone)::text ~ '^\+?[0-9]{9,15}$'::text)),
    CONSTRAINT request_stops_latitude_check CHECK (((latitude >= ('-90'::integer)::numeric) AND (latitude <= (90)::numeric))),
    CONSTRAINT request_stops_longitude_check CHECK (((longitude >= ('-180'::integer)::numeric) AND (longitude <= (180)::numeric))),
    CONSTRAINT request_stops_sequence_number_check CHECK ((sequence_number > 0)),
    CONSTRAINT request_stops_stop_type_check CHECK (((stop_type)::text = ANY ((ARRAY['PICKUP'::character varying, 'DELIVERY'::character varying])::text[])))
);


--
-- TOC entry 246 (class 1259 OID 16842)
-- Name: request_stops_request_stop_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.request_stops ALTER COLUMN request_stop_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.request_stops_request_stop_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 299 (class 1259 OID 17713)
-- Name: return_handover_items; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.return_handover_items (
    return_handover_item_id bigint NOT NULL,
    return_handover_id bigint NOT NULL,
    cargo_lot_id bigint NOT NULL,
    quantity numeric(14,3) NOT NULL,
    condition character varying(20) NOT NULL,
    reason text NOT NULL,
    note text,
    CONSTRAINT return_handover_items_condition_check CHECK (((condition)::text = ANY ((ARRAY['INTACT'::character varying, 'DAMAGED'::character varying, 'MISSING_PARTS'::character varying])::text[]))),
    CONSTRAINT return_handover_items_quantity_check CHECK ((quantity > (0)::numeric)),
    CONSTRAINT return_handover_items_reason_check CHECK ((length(TRIM(BOTH FROM reason)) > 0))
);


--
-- TOC entry 298 (class 1259 OID 17712)
-- Name: return_handover_items_return_handover_item_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.return_handover_items ALTER COLUMN return_handover_item_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.return_handover_items_return_handover_item_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 297 (class 1259 OID 17682)
-- Name: return_handovers; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.return_handovers (
    return_handover_id bigint NOT NULL,
    trip_id bigint NOT NULL,
    driver_id bigint NOT NULL,
    status character varying(20) DEFAULT 'PENDING'::character varying NOT NULL,
    handed_over_at timestamp with time zone,
    confirmed_at timestamp with time zone,
    note text,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_return_handover_time CHECK (((confirmed_at IS NULL) OR ((handed_over_at IS NOT NULL) AND (confirmed_at >= handed_over_at)))),
    CONSTRAINT return_handovers_status_check CHECK (((status)::text = ANY ((ARRAY['PENDING'::character varying, 'HANDED_OVER'::character varying, 'CONFIRMED'::character varying, 'DISPUTED'::character varying])::text[])))
);


--
-- TOC entry 296 (class 1259 OID 17681)
-- Name: return_handovers_return_handover_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.return_handovers ALTER COLUMN return_handover_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.return_handovers_return_handover_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 289 (class 1259 OID 17550)
-- Name: route_plan_stops; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.route_plan_stops (
    route_plan_stop_id bigint NOT NULL,
    route_plan_id bigint NOT NULL,
    trip_stop_id bigint NOT NULL,
    sequence_number integer NOT NULL,
    estimated_arrival_at timestamp with time zone,
    distance_from_previous_km numeric(12,3),
    duration_from_previous_minutes integer,
    CONSTRAINT route_plan_stops_distance_from_previous_km_check CHECK (((distance_from_previous_km IS NULL) OR (distance_from_previous_km >= (0)::numeric))),
    CONSTRAINT route_plan_stops_duration_from_previous_minutes_check CHECK (((duration_from_previous_minutes IS NULL) OR (duration_from_previous_minutes >= 0))),
    CONSTRAINT route_plan_stops_sequence_number_check CHECK ((sequence_number > 0))
);


--
-- TOC entry 288 (class 1259 OID 17549)
-- Name: route_plan_stops_route_plan_stop_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.route_plan_stops ALTER COLUMN route_plan_stop_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.route_plan_stops_route_plan_stop_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 287 (class 1259 OID 17519)
-- Name: route_plans; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.route_plans (
    route_plan_id bigint NOT NULL,
    trip_id bigint NOT NULL,
    version_number integer NOT NULL,
    status character varying(20) DEFAULT 'DRAFT'::character varying NOT NULL,
    provider character varying(30) NOT NULL,
    total_distance_km numeric(12,3) NOT NULL,
    estimated_duration_minutes integer NOT NULL,
    route_polyline text,
    reason text,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT route_plans_estimated_duration_minutes_check CHECK ((estimated_duration_minutes >= 0)),
    CONSTRAINT route_plans_provider_check CHECK (((provider)::text = ANY ((ARRAY['MANUAL'::character varying, 'GOOGLE_ROUTES'::character varying, 'SIMULATION'::character varying])::text[]))),
    CONSTRAINT route_plans_status_check CHECK (((status)::text = ANY ((ARRAY['DRAFT'::character varying, 'ACTIVE'::character varying, 'SUPERSEDED'::character varying])::text[]))),
    CONSTRAINT route_plans_total_distance_km_check CHECK ((total_distance_km >= (0)::numeric)),
    CONSTRAINT route_plans_version_number_check CHECK ((version_number > 0))
);


--
-- TOC entry 286 (class 1259 OID 17518)
-- Name: route_plans_route_plan_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.route_plans ALTER COLUMN route_plan_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.route_plans_route_plan_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 281 (class 1259 OID 17415)
-- Name: stop_cargo_results; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.stop_cargo_results (
    stop_cargo_result_id bigint NOT NULL,
    trip_stop_id bigint NOT NULL,
    cargo_lot_id bigint NOT NULL,
    expected_quantity numeric(14,3) NOT NULL,
    actual_quantity numeric(14,3),
    expected_weight_kg numeric(14,3) NOT NULL,
    actual_weight_kg numeric(14,3),
    result_status character varying(20) DEFAULT 'PENDING'::character varying NOT NULL,
    note text,
    CONSTRAINT stop_cargo_results_actual_quantity_check CHECK (((actual_quantity IS NULL) OR (actual_quantity >= (0)::numeric))),
    CONSTRAINT stop_cargo_results_actual_weight_kg_check CHECK (((actual_weight_kg IS NULL) OR (actual_weight_kg >= (0)::numeric))),
    CONSTRAINT stop_cargo_results_expected_quantity_check CHECK ((expected_quantity > (0)::numeric)),
    CONSTRAINT stop_cargo_results_expected_weight_kg_check CHECK ((expected_weight_kg > (0)::numeric)),
    CONSTRAINT stop_cargo_results_result_status_check CHECK (((result_status)::text = ANY ((ARRAY['PENDING'::character varying, 'FULL'::character varying, 'PARTIAL'::character varying, 'MISSING'::character varying, 'DAMAGED'::character varying, 'REFUSED'::character varying])::text[])))
);


--
-- TOC entry 280 (class 1259 OID 17414)
-- Name: stop_cargo_results_stop_cargo_result_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.stop_cargo_results ALTER COLUMN stop_cargo_result_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.stop_cargo_results_stop_cargo_result_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 234 (class 1259 OID 16612)
-- Name: suppliers; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.suppliers (
    supplier_id bigint NOT NULL,
    supplier_code character varying(30) NOT NULL,
    supplier_name character varying(200) NOT NULL,
    contact_name character varying(150),
    phone character varying(20) NOT NULL,
    email character varying(255),
    address text NOT NULL,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    is_active boolean DEFAULT true NOT NULL,
    CONSTRAINT suppliers_address_check CHECK ((length(TRIM(BOTH FROM address)) >= 5)),
    CONSTRAINT suppliers_email_check CHECK (((email IS NULL) OR ((email)::text ~ '^[^[:space:]@]+@[^[:space:]@]+\.[^[:space:]@]+$'::text))),
    CONSTRAINT suppliers_phone_check CHECK (((phone)::text ~ '^\+?[0-9]{9,15}$'::text)),
    CONSTRAINT suppliers_supplier_name_check CHECK ((length(TRIM(BOTH FROM supplier_name)) >= 2))
);


--
-- TOC entry 233 (class 1259 OID 16611)
-- Name: suppliers_supplier_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.suppliers ALTER COLUMN supplier_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.suppliers_supplier_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 245 (class 1259 OID 16793)
-- Name: transport_requests; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.transport_requests (
    request_id bigint NOT NULL,
    request_code character varying(30) NOT NULL,
    customer_id bigint NOT NULL,
    parent_request_id bigint,
    request_type character varying(20) DEFAULT 'NORMAL'::character varying NOT NULL,
    source_type character varying(20) NOT NULL,
    status character varying(30) DEFAULT 'DRAFT'::character varying NOT NULL,
    total_weight_kg numeric(14,3) DEFAULT 0 NOT NULL,
    total_volume_m3 numeric(14,3) DEFAULT 0 NOT NULL,
    geographic_status character varying(20) DEFAULT 'IN_AREA'::character varying NOT NULL,
    geographic_override_reason text,
    requested_pickup_at timestamp with time zone,
    requested_delivery_at timestamp with time zone,
    approved_at timestamp with time zone,
    cancelled_at timestamp with time zone,
    cancellation_reason text,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_request_cancel CHECK (((((status)::text = 'CANCELLED'::text) AND (cancelled_at IS NOT NULL) AND (length(TRIM(BOTH FROM cancellation_reason)) > 0)) OR ((status)::text <> 'CANCELLED'::text))),
    CONSTRAINT ck_request_geo_override CHECK ((((geographic_status)::text <> 'OVERRIDDEN'::text) OR (COALESCE(length(btrim(geographic_override_reason)), 0) > 0))),
    CONSTRAINT ck_request_parent CHECK (((((request_type)::text = 'NORMAL'::text) AND (parent_request_id IS NULL)) OR (((request_type)::text = 'REDELIVERY'::text) AND (parent_request_id IS NOT NULL)))),
    CONSTRAINT transport_requests_geographic_status_check CHECK (((geographic_status)::text = ANY ((ARRAY['IN_AREA'::character varying, 'OUTSIDE_WARNING'::character varying, 'OVERRIDDEN'::character varying])::text[]))),
    CONSTRAINT transport_requests_request_type_check CHECK (((request_type)::text = ANY ((ARRAY['NORMAL'::character varying, 'REDELIVERY'::character varying])::text[]))),
    CONSTRAINT transport_requests_source_type_check CHECK (((source_type)::text = ANY ((ARRAY['MANUAL'::character varying, 'EXCEL'::character varying, 'FIXED_FORM'::character varying])::text[]))),
    CONSTRAINT transport_requests_status_check CHECK (((status)::text = ANY ((ARRAY['DRAFT'::character varying, 'PENDING_REVIEW'::character varying, 'APPROVED'::character varying, 'REJECTED'::character varying, 'READY_FOR_DISPATCH'::character varying, 'IN_PROGRESS'::character varying, 'COMPLETED'::character varying, 'CLOSED'::character varying, 'CANCELLED'::character varying])::text[]))),
    CONSTRAINT transport_requests_total_volume_m3_check CHECK ((total_volume_m3 >= (0)::numeric)),
    CONSTRAINT transport_requests_total_weight_kg_check CHECK ((total_weight_kg >= (0)::numeric))
);


--
-- TOC entry 244 (class 1259 OID 16792)
-- Name: transport_requests_request_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.transport_requests ALTER COLUMN request_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.transport_requests_request_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 285 (class 1259 OID 17482)
-- Name: trip_assignments; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.trip_assignments (
    trip_assignment_id bigint NOT NULL,
    trip_id bigint NOT NULL,
    driver_id bigint NOT NULL,
    assignment_offer_id bigint,
    assigned_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    started_at timestamp with time zone,
    ended_at timestamp with time zone,
    unassigned_at timestamp with time zone,
    unassignment_reason text,
    is_current boolean DEFAULT true NOT NULL,
    approved_distance_km numeric(12,3),
    CONSTRAINT ck_assignment_end CHECK ((((is_current = true) AND (ended_at IS NULL) AND (unassigned_at IS NULL) AND (unassignment_reason IS NULL)) OR ((is_current = false) AND (ended_at IS NOT NULL) AND (ended_at >= assigned_at) AND (((unassigned_at IS NULL) AND (unassignment_reason IS NULL)) OR ((unassigned_at IS NOT NULL) AND (unassigned_at >= assigned_at) AND (length(TRIM(BOTH FROM unassignment_reason)) > 0)))))),
    CONSTRAINT ck_assignment_start CHECK (((started_at IS NULL) OR (started_at >= assigned_at))),
    CONSTRAINT trip_assignments_approved_distance_km_check CHECK (((approved_distance_km IS NULL) OR (approved_distance_km >= (0)::numeric)))
);


--
-- TOC entry 284 (class 1259 OID 17481)
-- Name: trip_assignments_trip_assignment_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.trip_assignments ALTER COLUMN trip_assignment_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.trip_assignments_trip_assignment_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 303 (class 1259 OID 17779)
-- Name: trip_expenses; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.trip_expenses (
    trip_expense_id bigint NOT NULL,
    trip_id bigint NOT NULL,
    expense_type character varying(30) NOT NULL,
    amount numeric(18,2) NOT NULL,
    description text NOT NULL,
    incurred_at timestamp with time zone NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    row_version bigint DEFAULT 0 NOT NULL,
    CONSTRAINT trip_expenses_amount_check CHECK ((amount > (0)::numeric)),
    CONSTRAINT trip_expenses_description_check CHECK ((length(TRIM(BOTH FROM description)) > 0)),
    CONSTRAINT trip_expenses_expense_type_check CHECK (((expense_type)::text = ANY ((ARRAY['FUEL'::character varying, 'TOLL'::character varying, 'PARKING'::character varying, 'REPAIR'::character varying, 'OTHER'::character varying])::text[]))),
    CONSTRAINT trip_expenses_row_version_check CHECK ((row_version >= 0))
);


--
-- TOC entry 302 (class 1259 OID 17778)
-- Name: trip_expenses_trip_expense_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.trip_expenses ALTER COLUMN trip_expense_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.trip_expenses_trip_expense_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 301 (class 1259 OID 17742)
-- Name: trip_reconciliations; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.trip_reconciliations (
    trip_reconciliation_id bigint NOT NULL,
    trip_id bigint NOT NULL,
    status character varying(20) DEFAULT 'PENDING'::character varying NOT NULL,
    successful_stop_count integer DEFAULT 0 NOT NULL,
    failed_stop_count integer DEFAULT 0 NOT NULL,
    returned_cargo_count integer DEFAULT 0 NOT NULL,
    approved_distance_km numeric(12,3),
    note text,
    approved_at timestamp with time zone,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_reconciliation_approval CHECK (((((status)::text = 'APPROVED'::text) AND (approved_at IS NOT NULL) AND (approved_distance_km IS NOT NULL)) OR ((status)::text <> 'APPROVED'::text))),
    CONSTRAINT trip_reconciliations_approved_distance_km_check CHECK (((approved_distance_km IS NULL) OR (approved_distance_km >= (0)::numeric))),
    CONSTRAINT trip_reconciliations_failed_stop_count_check CHECK ((failed_stop_count >= 0)),
    CONSTRAINT trip_reconciliations_returned_cargo_count_check CHECK ((returned_cargo_count >= 0)),
    CONSTRAINT trip_reconciliations_status_check CHECK (((status)::text = ANY ((ARRAY['PENDING'::character varying, 'IN_REVIEW'::character varying, 'APPROVED'::character varying, 'REJECTED'::character varying])::text[]))),
    CONSTRAINT trip_reconciliations_successful_stop_count_check CHECK ((successful_stop_count >= 0))
);


--
-- TOC entry 300 (class 1259 OID 17741)
-- Name: trip_reconciliations_trip_reconciliation_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.trip_reconciliations ALTER COLUMN trip_reconciliation_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.trip_reconciliations_trip_reconciliation_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 279 (class 1259 OID 17370)
-- Name: trip_stops; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.trip_stops (
    trip_stop_id bigint NOT NULL,
    trip_id bigint NOT NULL,
    request_stop_id bigint NOT NULL,
    stop_type character varying(20) NOT NULL,
    status character varying(20) DEFAULT 'PENDING'::character varying NOT NULL,
    planned_sequence integer NOT NULL,
    actual_sequence integer,
    address text NOT NULL,
    latitude numeric(9,6) NOT NULL,
    longitude numeric(9,6) NOT NULL,
    eta timestamp with time zone,
    arrived_at timestamp with time zone,
    service_started_at timestamp with time zone,
    completed_at timestamp with time zone,
    failure_reason text,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_trip_stop_failure CHECK ((((status)::text <> 'FAILED'::text) OR (COALESCE(length(btrim(failure_reason)), 0) > 0))),
    CONSTRAINT trip_stops_actual_sequence_check CHECK (((actual_sequence IS NULL) OR (actual_sequence > 0))),
    CONSTRAINT trip_stops_latitude_check CHECK (((latitude >= ('-90'::integer)::numeric) AND (latitude <= (90)::numeric))),
    CONSTRAINT trip_stops_longitude_check CHECK (((longitude >= ('-180'::integer)::numeric) AND (longitude <= (180)::numeric))),
    CONSTRAINT trip_stops_planned_sequence_check CHECK ((planned_sequence > 0)),
    CONSTRAINT trip_stops_status_check CHECK (((status)::text = ANY ((ARRAY['PENDING'::character varying, 'ARRIVED'::character varying, 'IN_SERVICE'::character varying, 'COMPLETED'::character varying, 'PARTIAL'::character varying, 'FAILED'::character varying])::text[]))),
    CONSTRAINT trip_stops_stop_type_check CHECK (((stop_type)::text = ANY ((ARRAY['PICKUP'::character varying, 'DELIVERY'::character varying])::text[])))
);


--
-- TOC entry 278 (class 1259 OID 17369)
-- Name: trip_stops_trip_stop_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.trip_stops ALTER COLUMN trip_stop_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.trip_stops_trip_stop_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 277 (class 1259 OID 17332)
-- Name: trips; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.trips (
    trip_id bigint NOT NULL,
    trip_code character varying(30) NOT NULL,
    request_id bigint NOT NULL,
    current_driver_id bigint,
    status character varying(30) DEFAULT 'WAITING_ASSIGNMENT'::character varying NOT NULL,
    planned_start_at timestamp with time zone NOT NULL,
    planned_end_at timestamp with time zone,
    actual_start_at timestamp with time zone,
    completed_at timestamp with time zone,
    planned_distance_km numeric(12,3),
    actual_distance_km numeric(12,3),
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_trip_actual_time CHECK (((completed_at IS NULL) OR ((actual_start_at IS NOT NULL) AND (completed_at >= actual_start_at)))),
    CONSTRAINT ck_trip_planned_time CHECK (((planned_end_at IS NULL) OR (planned_end_at > planned_start_at))),
    CONSTRAINT trips_actual_distance_km_check CHECK (((actual_distance_km IS NULL) OR (actual_distance_km >= (0)::numeric))),
    CONSTRAINT trips_planned_distance_km_check CHECK (((planned_distance_km IS NULL) OR (planned_distance_km >= (0)::numeric))),
    CONSTRAINT trips_status_check CHECK (((status)::text = ANY ((ARRAY['WAITING_ASSIGNMENT'::character varying, 'AWAITING_DRIVER_RESPONSE'::character varying, 'ASSIGNED'::character varying, 'IN_PROGRESS'::character varying, 'PAUSED'::character varying, 'AWAITING_RECONCILIATION'::character varying, 'COMPLETED'::character varying])::text[])))
);


--
-- TOC entry 276 (class 1259 OID 17331)
-- Name: trips_trip_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.trips ALTER COLUMN trip_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.trips_trip_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 236 (class 1259 OID 16639)
-- Name: vehicle_types; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.vehicle_types (
    vehicle_type_id bigint NOT NULL,
    vehicle_type_code character varying(30) NOT NULL,
    vehicle_type_name character varying(100) NOT NULL,
    maximum_weight_kg numeric(12,3) NOT NULL,
    maximum_volume_m3 numeric(12,3) NOT NULL,
    description text,
    is_active boolean DEFAULT true NOT NULL,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT vehicle_types_maximum_volume_m3_check CHECK ((maximum_volume_m3 > (0)::numeric)),
    CONSTRAINT vehicle_types_maximum_weight_kg_check CHECK ((maximum_weight_kg > (0)::numeric))
);


--
-- TOC entry 235 (class 1259 OID 16638)
-- Name: vehicle_types_vehicle_type_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.vehicle_types ALTER COLUMN vehicle_type_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.vehicle_types_vehicle_type_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 242 (class 1259 OID 16736)
-- Name: work_schedule_entries; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.work_schedule_entries (
    work_schedule_entry_id bigint NOT NULL,
    work_schedule_id bigint NOT NULL,
    driver_id bigint NOT NULL,
    entry_type character varying(20) NOT NULL,
    shift_type character varying(20),
    start_at timestamp with time zone NOT NULL,
    end_at timestamp with time zone NOT NULL,
    note text,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_schedule_entry_shift CHECK (((((entry_type)::text = 'SHIFT'::text) AND ((shift_type)::text = ANY ((ARRAY['MORNING'::character varying, 'AFTERNOON'::character varying, 'NIGHT'::character varying])::text[]))) OR (((entry_type)::text = ANY ((ARRAY['LEAVE'::character varying, 'DAY_OFF'::character varying])::text[])) AND (shift_type IS NULL)))),
    CONSTRAINT work_schedule_entries_check CHECK ((end_at > start_at)),
    CONSTRAINT work_schedule_entries_entry_type_check CHECK (((entry_type)::text = ANY ((ARRAY['SHIFT'::character varying, 'LEAVE'::character varying, 'DAY_OFF'::character varying])::text[])))
);


--
-- TOC entry 241 (class 1259 OID 16735)
-- Name: work_schedule_entries_work_schedule_entry_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.work_schedule_entries ALTER COLUMN work_schedule_entry_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.work_schedule_entries_work_schedule_entry_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 240 (class 1259 OID 16714)
-- Name: work_schedules; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.work_schedules (
    work_schedule_id bigint NOT NULL,
    schedule_code character varying(30) NOT NULL,
    period_start date NOT NULL,
    period_end date NOT NULL,
    status character varying(20) DEFAULT 'DRAFT'::character varying NOT NULL,
    published_at timestamp with time zone,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_schedule_published CHECK (((((status)::text = 'DRAFT'::text) AND (published_at IS NULL)) OR (((status)::text = 'PUBLISHED'::text) AND (published_at IS NOT NULL)))),
    CONSTRAINT work_schedules_check CHECK ((period_end >= period_start)),
    CONSTRAINT ck_work_schedules_full_week CHECK ((extract(isodow FROM period_start) = 1) AND (period_end = (period_start + 6))),
    CONSTRAINT work_schedules_status_check CHECK (((status)::text = ANY ((ARRAY['DRAFT'::character varying, 'PUBLISHED'::character varying])::text[])))
);


--
-- TOC entry 239 (class 1259 OID 16713)
-- Name: work_schedules_work_schedule_id_seq; Type: SEQUENCE; Schema: public; Owner: -
--

ALTER TABLE public.work_schedules ALTER COLUMN work_schedule_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.work_schedules_work_schedule_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 5499 (class 2606 OID 16420)
-- Name: accounts accounts_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.accounts
    ADD CONSTRAINT accounts_pkey PRIMARY KEY (account_id);


--
-- TOC entry 5645 (class 2606 OID 17468)
-- Name: assignment_offers assignment_offers_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.assignment_offers
    ADD CONSTRAINT assignment_offers_pkey PRIMARY KEY (assignment_offer_id);


--
-- TOC entry 5673 (class 2606 OID 17670)
-- Name: attachments attachments_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.attachments
    ADD CONSTRAINT attachments_pkey PRIMARY KEY (attachment_id);


--
-- TOC entry 5514 (class 2606 OID 16509)
-- Name: audit_logs audit_logs_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.audit_logs
    ADD CONSTRAINT audit_logs_pkey PRIMARY KEY (audit_log_id);


--
-- TOC entry 5569 (class 2606 OID 16904)
-- Name: cargo_lots cargo_lots_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.cargo_lots
    ADD CONSTRAINT cargo_lots_pkey PRIMARY KEY (cargo_lot_id);


--
-- TOC entry 5557 (class 2606 OID 16791)
-- Name: company_calendar company_calendar_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.company_calendar
    ADD CONSTRAINT company_calendar_pkey PRIMARY KEY (calendar_date);


--
-- TOC entry 5607 (class 2606 OID 17177)
-- Name: contract_responses contract_responses_contract_id_key; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.contract_responses
    ADD CONSTRAINT contract_responses_contract_id_key UNIQUE (contract_id);


--
-- TOC entry 5609 (class 2606 OID 17175)
-- Name: contract_responses contract_responses_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.contract_responses
    ADD CONSTRAINT contract_responses_pkey PRIMARY KEY (contract_response_id);


--
-- TOC entry 5599 (class 2606 OID 17145)
-- Name: contracts contracts_contract_number_key; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.contracts
    ADD CONSTRAINT contracts_contract_number_key UNIQUE (contract_number);


--
-- TOC entry 5601 (class 2606 OID 17143)
-- Name: contracts contracts_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.contracts
    ADD CONSTRAINT contracts_pkey PRIMARY KEY (contract_id);


--
-- TOC entry 5603 (class 2606 OID 17147)
-- Name: contracts contracts_quotation_id_key; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.contracts
    ADD CONSTRAINT contracts_quotation_id_key UNIQUE (quotation_id);


--
-- TOC entry 5527 (class 2606 OID 16602)
-- Name: customer_email_verification_tokens customer_email_verification_tokens_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.customer_email_verification_tokens
    ADD CONSTRAINT customer_email_verification_tokens_pkey PRIMARY KEY (verification_token_id);


--
-- TOC entry 5529 (class 2606 OID 16604)
-- Name: customer_email_verification_tokens customer_email_verification_tokens_token_hash_key; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.customer_email_verification_tokens
    ADD CONSTRAINT customer_email_verification_tokens_token_hash_key UNIQUE (token_hash);


--
-- TOC entry 5522 (class 2606 OID 16580)
-- Name: customers customers_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.customers
    ADD CONSTRAINT customers_pkey PRIMARY KEY (customer_id);


--
-- TOC entry 5708 (class 2606 OID 17933)
-- Name: dispatch_recommendations dispatch_recommendations_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.dispatch_recommendations
    ADD CONSTRAINT dispatch_recommendations_pkey PRIMARY KEY (dispatch_recommendation_id);


--
-- TOC entry 5539 (class 2606 OID 16696)
-- Name: drivers drivers_account_id_key; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.drivers
    ADD CONSTRAINT drivers_account_id_key UNIQUE (account_id);


--
-- TOC entry 5541 (class 2606 OID 16698)
-- Name: drivers drivers_phone_key; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.drivers
    ADD CONSTRAINT drivers_phone_key UNIQUE (phone);


--
-- TOC entry 5543 (class 2606 OID 16694)
-- Name: drivers drivers_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.drivers
    ADD CONSTRAINT drivers_pkey PRIMARY KEY (driver_id);


--
-- TOC entry 5622 (class 2606 OID 17296)
-- Name: email_action_tokens email_action_tokens_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.email_action_tokens
    ADD CONSTRAINT email_action_tokens_pkey PRIMARY KEY (email_action_token_id);


--
-- TOC entry 5624 (class 2606 OID 17298)
-- Name: email_action_tokens email_action_tokens_token_hash_key; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.email_action_tokens
    ADD CONSTRAINT email_action_tokens_token_hash_key UNIQUE (token_hash);


--
-- TOC entry 5611 (class 2606 OID 17205)
-- Name: email_delivery_logs email_delivery_logs_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.email_delivery_logs
    ADD CONSTRAINT email_delivery_logs_pkey PRIMARY KEY (email_delivery_log_id);


--
-- TOC entry 5666 (class 2606 OID 17597)
-- Name: gps_locations gps_locations_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.gps_locations
    ADD CONSTRAINT gps_locations_pkey PRIMARY KEY (gps_location_id);


--
-- TOC entry 5518 (class 2606 OID 16544)
-- Name: idempotency_requests idempotency_requests_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.idempotency_requests
    ADD CONSTRAINT idempotency_requests_pkey PRIMARY KEY (idempotency_request_id);


--
-- TOC entry 5574 (class 2606 OID 16955)
-- Name: import_batches import_batches_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.import_batches
    ADD CONSTRAINT import_batches_pkey PRIMARY KEY (import_batch_id);


--
-- TOC entry 5577 (class 2606 OID 16975)
-- Name: import_rows import_rows_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.import_rows
    ADD CONSTRAINT import_rows_pkey PRIMARY KEY (import_row_id);


--
-- TOC entry 5670 (class 2606 OID 17633)
-- Name: incidents incidents_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.incidents
    ADD CONSTRAINT incidents_pkey PRIMARY KEY (incident_id);


--
-- TOC entry 5512 (class 2606 OID 16481)
-- Name: notifications notifications_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.notifications
    ADD CONSTRAINT notifications_pkey PRIMARY KEY (notification_id);


--
-- TOC entry 5626 (class 2606 OID 17325)
-- Name: payment_adjustments payment_adjustments_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.payment_adjustments
    ADD CONSTRAINT payment_adjustments_pkey PRIMARY KEY (payment_adjustment_id);


--
-- TOC entry 5618 (class 2606 OID 17268)
-- Name: payment_callback_logs payment_callback_logs_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.payment_callback_logs
    ADD CONSTRAINT payment_callback_logs_pkey PRIMARY KEY (payment_callback_log_id);


--
-- TOC entry 5614 (class 2606 OID 17240)
-- Name: payment_transactions payment_transactions_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.payment_transactions
    ADD CONSTRAINT payment_transactions_pkey PRIMARY KEY (payment_transaction_id);


--
-- TOC entry 5700 (class 2606 OID 17857)
-- Name: payroll_items payroll_items_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.payroll_items
    ADD CONSTRAINT payroll_items_pkey PRIMARY KEY (payroll_item_id);


--
-- TOC entry 5695 (class 2606 OID 17829)
-- Name: payroll_periods payroll_periods_period_code_key; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.payroll_periods
    ADD CONSTRAINT payroll_periods_period_code_key UNIQUE (period_code);


--
-- TOC entry 5697 (class 2606 OID 17827)
-- Name: payroll_periods payroll_periods_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.payroll_periods
    ADD CONSTRAINT payroll_periods_pkey PRIMARY KEY (payroll_period_id);


--
-- TOC entry 5704 (class 2606 OID 17886)
-- Name: payroll_segments payroll_segments_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.payroll_segments
    ADD CONSTRAINT payroll_segments_pkey PRIMARY KEY (payroll_segment_id);


--
-- TOC entry 5706 (class 2606 OID 17888)
-- Name: payroll_segments payroll_segments_trip_assignment_id_key; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.payroll_segments
    ADD CONSTRAINT payroll_segments_trip_assignment_id_key UNIQUE (trip_assignment_id);


--
-- TOC entry 5581 (class 2606 OID 17012)
-- Name: pricing_rules pricing_rules_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.pricing_rules
    ADD CONSTRAINT pricing_rules_pkey PRIMARY KEY (pricing_rule_id);


--
-- TOC entry 5583 (class 2606 OID 17014)
-- Name: pricing_rules pricing_rules_rule_code_key; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.pricing_rules
    ADD CONSTRAINT pricing_rules_rule_code_key UNIQUE (rule_code);


--
-- TOC entry 5591 (class 2606 OID 17077)
-- Name: quotation_charge_items quotation_charge_items_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.quotation_charge_items
    ADD CONSTRAINT quotation_charge_items_pkey PRIMARY KEY (quotation_charge_item_id);


--
-- TOC entry 5595 (class 2606 OID 17100)
-- Name: quotation_responses quotation_responses_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.quotation_responses
    ADD CONSTRAINT quotation_responses_pkey PRIMARY KEY (quotation_response_id);


--
-- TOC entry 5597 (class 2606 OID 17102)
-- Name: quotation_responses quotation_responses_quotation_id_key; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.quotation_responses
    ADD CONSTRAINT quotation_responses_quotation_id_key UNIQUE (quotation_id);


--
-- TOC entry 5585 (class 2606 OID 17045)
-- Name: quotations quotations_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.quotations
    ADD CONSTRAINT quotations_pkey PRIMARY KEY (quotation_id);


--
-- TOC entry 5587 (class 2606 OID 17047)
-- Name: quotations quotations_quotation_number_key; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.quotations
    ADD CONSTRAINT quotations_quotation_number_key UNIQUE (quotation_number);


--
-- TOC entry 5505 (class 2606 OID 16442)
-- Name: refresh_tokens refresh_tokens_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.refresh_tokens
    ADD CONSTRAINT refresh_tokens_pkey PRIMARY KEY (refresh_token_id);


--
-- TOC entry 5507 (class 2606 OID 16446)
-- Name: refresh_tokens refresh_tokens_replaced_by_token_id_key; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.refresh_tokens
    ADD CONSTRAINT refresh_tokens_replaced_by_token_id_key UNIQUE (replaced_by_token_id);


--
-- TOC entry 5509 (class 2606 OID 16444)
-- Name: refresh_tokens refresh_tokens_token_hash_key; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.refresh_tokens
    ADD CONSTRAINT refresh_tokens_token_hash_key UNIQUE (token_hash);


--
-- TOC entry 5565 (class 2606 OID 16867)
-- Name: request_stops request_stops_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.request_stops
    ADD CONSTRAINT request_stops_pkey PRIMARY KEY (request_stop_id);


--
-- TOC entry 5684 (class 2606 OID 17728)
-- Name: return_handover_items return_handover_items_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.return_handover_items
    ADD CONSTRAINT return_handover_items_pkey PRIMARY KEY (return_handover_item_id);


--
-- TOC entry 5680 (class 2606 OID 17699)
-- Name: return_handovers return_handovers_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.return_handovers
    ADD CONSTRAINT return_handovers_pkey PRIMARY KEY (return_handover_id);


--
-- TOC entry 5682 (class 2606 OID 17701)
-- Name: return_handovers return_handovers_trip_id_key; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.return_handovers
    ADD CONSTRAINT return_handovers_trip_id_key UNIQUE (trip_id);


--
-- TOC entry 5660 (class 2606 OID 17561)
-- Name: route_plan_stops route_plan_stops_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.route_plan_stops
    ADD CONSTRAINT route_plan_stops_pkey PRIMARY KEY (route_plan_stop_id);


--
-- TOC entry 5655 (class 2606 OID 17540)
-- Name: route_plans route_plans_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.route_plans
    ADD CONSTRAINT route_plans_pkey PRIMARY KEY (route_plan_id);


--
-- TOC entry 5641 (class 2606 OID 17433)
-- Name: stop_cargo_results stop_cargo_results_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.stop_cargo_results
    ADD CONSTRAINT stop_cargo_results_pkey PRIMARY KEY (stop_cargo_result_id);


--
-- TOC entry 5532 (class 2606 OID 16636)
-- Name: suppliers suppliers_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.suppliers
    ADD CONSTRAINT suppliers_pkey PRIMARY KEY (supplier_id);


--
-- TOC entry 5560 (class 2606 OID 16828)
-- Name: transport_requests transport_requests_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.transport_requests
    ADD CONSTRAINT transport_requests_pkey PRIMARY KEY (request_id);


--
-- TOC entry 5562 (class 2606 OID 16830)
-- Name: transport_requests transport_requests_request_code_key; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.transport_requests
    ADD CONSTRAINT transport_requests_request_code_key UNIQUE (request_code);


--
-- TOC entry 5650 (class 2606 OID 17500)
-- Name: trip_assignments trip_assignments_assignment_offer_id_key; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.trip_assignments
    ADD CONSTRAINT trip_assignments_assignment_offer_id_key UNIQUE (assignment_offer_id);


--
-- TOC entry 5652 (class 2606 OID 17498)
-- Name: trip_assignments trip_assignments_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.trip_assignments
    ADD CONSTRAINT trip_assignments_pkey PRIMARY KEY (trip_assignment_id);


--
-- TOC entry 5693 (class 2606 OID 17801)
-- Name: trip_expenses trip_expenses_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.trip_expenses
    ADD CONSTRAINT trip_expenses_pkey PRIMARY KEY (trip_expense_id);


--
-- TOC entry 5688 (class 2606 OID 17770)
-- Name: trip_reconciliations trip_reconciliations_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.trip_reconciliations
    ADD CONSTRAINT trip_reconciliations_pkey PRIMARY KEY (trip_reconciliation_id);


--
-- TOC entry 5690 (class 2606 OID 17772)
-- Name: trip_reconciliations trip_reconciliations_trip_id_key; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.trip_reconciliations
    ADD CONSTRAINT trip_reconciliations_trip_id_key UNIQUE (trip_id);


--
-- TOC entry 5635 (class 2606 OID 17399)
-- Name: trip_stops trip_stops_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.trip_stops
    ADD CONSTRAINT trip_stops_pkey PRIMARY KEY (trip_stop_id);


--
-- TOC entry 5637 (class 2606 OID 17401)
-- Name: trip_stops trip_stops_request_stop_id_key; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.trip_stops
    ADD CONSTRAINT trip_stops_request_stop_id_key UNIQUE (request_stop_id);


--
-- TOC entry 5629 (class 2606 OID 17353)
-- Name: trips trips_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.trips
    ADD CONSTRAINT trips_pkey PRIMARY KEY (trip_id);


--
-- TOC entry 5631 (class 2606 OID 17357)
-- Name: trips trips_request_id_key; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.trips
    ADD CONSTRAINT trips_request_id_key UNIQUE (request_id);


--
-- TOC entry 5633 (class 2606 OID 17355)
-- Name: trips trips_trip_code_key; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.trips
    ADD CONSTRAINT trips_trip_code_key UNIQUE (trip_code);


--
-- TOC entry 5676 (class 2606 OID 17674)
-- Name: attachments uq_attachment_hash_entity; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.attachments
    ADD CONSTRAINT uq_attachment_hash_entity UNIQUE (entity_type, entity_id, file_hash);


--
-- TOC entry 5678 (class 2606 OID 17672)
-- Name: attachments uq_attachment_storage; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.attachments
    ADD CONSTRAINT uq_attachment_storage UNIQUE (storage_path);


--
-- TOC entry 5572 (class 2606 OID 16906)
-- Name: cargo_lots uq_cargo_code; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.cargo_lots
    ADD CONSTRAINT uq_cargo_code UNIQUE (request_id, cargo_code);


--
-- TOC entry 5605 (class 2606 OID 17149)
-- Name: contracts uq_contract_version; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.contracts
    ADD CONSTRAINT uq_contract_version UNIQUE (request_id, version_number);


--
-- TOC entry 5710 (class 2606 OID 17937)
-- Name: dispatch_recommendations uq_dispatch_driver; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.dispatch_recommendations
    ADD CONSTRAINT uq_dispatch_driver UNIQUE (trip_id, driver_id);


--
-- TOC entry 5712 (class 2606 OID 17935)
-- Name: dispatch_recommendations uq_dispatch_rank; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.dispatch_recommendations
    ADD CONSTRAINT uq_dispatch_rank UNIQUE (trip_id, rank_number);


--
-- TOC entry 5579 (class 2606 OID 16977)
-- Name: import_rows uq_import_row; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.import_rows
    ADD CONSTRAINT uq_import_row UNIQUE (import_batch_id, row_number);


--
-- TOC entry 5620 (class 2606 OID 17270)
-- Name: payment_callback_logs uq_payment_callback_event; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.payment_callback_logs
    ADD CONSTRAINT uq_payment_callback_event UNIQUE (callback_type, provider_event_key);


--
-- TOC entry 5702 (class 2606 OID 17859)
-- Name: payroll_items uq_payroll_driver; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.payroll_items
    ADD CONSTRAINT uq_payroll_driver UNIQUE (payroll_period_id, driver_id);


--
-- TOC entry 5589 (class 2606 OID 17049)
-- Name: quotations uq_quotation_version; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.quotations
    ADD CONSTRAINT uq_quotation_version UNIQUE (request_id, version_number);


--
-- TOC entry 5593 (class 2606 OID 17079)
-- Name: quotation_charge_items uq_quote_charge_sequence; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.quotation_charge_items
    ADD CONSTRAINT uq_quote_charge_sequence UNIQUE (quotation_id, sequence_number);


--
-- TOC entry 5567 (class 2606 OID 16869)
-- Name: request_stops uq_request_stop_sequence; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.request_stops
    ADD CONSTRAINT uq_request_stop_sequence UNIQUE (request_id, sequence_number);


--
-- TOC entry 5686 (class 2606 OID 17730)
-- Name: return_handover_items uq_return_cargo; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.return_handover_items
    ADD CONSTRAINT uq_return_cargo UNIQUE (return_handover_id, cargo_lot_id);


--
-- TOC entry 5662 (class 2606 OID 17565)
-- Name: route_plan_stops uq_route_sequence; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.route_plan_stops
    ADD CONSTRAINT uq_route_sequence UNIQUE (route_plan_id, sequence_number);


--
-- TOC entry 5664 (class 2606 OID 17563)
-- Name: route_plan_stops uq_route_stop; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.route_plan_stops
    ADD CONSTRAINT uq_route_stop UNIQUE (route_plan_id, trip_stop_id);


--
-- TOC entry 5657 (class 2606 OID 17542)
-- Name: route_plans uq_route_version; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.route_plans
    ADD CONSTRAINT uq_route_version UNIQUE (trip_id, version_number);


--
-- TOC entry 5553 (class 2606 OID 16759)
-- Name: work_schedule_entries uq_schedule_entry; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.work_schedule_entries
    ADD CONSTRAINT uq_schedule_entry UNIQUE (work_schedule_id, driver_id, start_at, end_at);


--
-- TOC entry 5643 (class 2606 OID 17435)
-- Name: stop_cargo_results uq_stop_cargo; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.stop_cargo_results
    ADD CONSTRAINT uq_stop_cargo UNIQUE (trip_stop_id, cargo_lot_id);


--
-- TOC entry 5639 (class 2606 OID 17403)
-- Name: trip_stops uq_trip_stop_sequence; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.trip_stops
    ADD CONSTRAINT uq_trip_stop_sequence UNIQUE (trip_id, planned_sequence);


--
-- TOC entry 5537 (class 2606 OID 16660)
-- Name: vehicle_types vehicle_types_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.vehicle_types
    ADD CONSTRAINT vehicle_types_pkey PRIMARY KEY (vehicle_type_id);


--
-- TOC entry 5555 (class 2606 OID 16757)
-- Name: work_schedule_entries work_schedule_entries_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.work_schedule_entries
    ADD CONSTRAINT work_schedule_entries_pkey PRIMARY KEY (work_schedule_entry_id);


--
-- TOC entry 5550 (class 2606 OID 16733)
-- Name: work_schedules work_schedules_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.work_schedules
    ADD CONSTRAINT work_schedules_pkey PRIMARY KEY (work_schedule_id);


--
-- TOC entry 5500 (class 1259 OID 16423)
-- Name: ix_accounts_role_status; Type: INDEX; Schema: public; Owner: -
--

CREATE INDEX ix_accounts_role_status ON public.accounts USING btree (role, status);


--
-- TOC entry 5674 (class 1259 OID 17680)
-- Name: ix_attachments_entity; Type: INDEX; Schema: public; Owner: -
--

CREATE INDEX ix_attachments_entity ON public.attachments USING btree (entity_type, entity_id);


--
-- TOC entry 5515 (class 1259 OID 16516)
-- Name: ix_audit_actor; Type: INDEX; Schema: public; Owner: -
--

CREATE INDEX ix_audit_actor ON public.audit_logs USING btree (actor_account_id, created_at DESC);


--
-- TOC entry 5516 (class 1259 OID 16515)
-- Name: ix_audit_entity; Type: INDEX; Schema: public; Owner: -
--

CREATE INDEX ix_audit_entity ON public.audit_logs USING btree (entity_type, entity_id, created_at DESC);


--
-- TOC entry 5570 (class 1259 OID 16927)
-- Name: ix_cargo_request; Type: INDEX; Schema: public; Owner: -
--

CREATE INDEX ix_cargo_request ON public.cargo_lots USING btree (request_id, pickup_stop_id, delivery_stop_id);


--
-- TOC entry 5648 (class 1259 OID 17517)
-- Name: ix_driver_current_assignment; Type: INDEX; Schema: public; Owner: -
--

CREATE INDEX ix_driver_current_assignment ON public.trip_assignments USING btree (driver_id, is_current, assigned_at);


--
-- TOC entry 5544 (class 1259 OID 16712)
-- Name: ix_drivers_availability; Type: INDEX; Schema: public; Owner: -
--

CREATE INDEX ix_drivers_availability ON public.drivers USING btree (employment_status, readiness, vehicle_type_id);


--
-- TOC entry 5691 (class 1259 OID 17807)
-- Name: ix_expenses_trip; Type: INDEX; Schema: public; Owner: -
--

CREATE INDEX ix_expenses_trip ON public.trip_expenses USING btree (trip_id, incurred_at);


--
-- TOC entry 5667 (class 1259 OID 17609)
-- Name: ix_gps_driver_time; Type: INDEX; Schema: public; Owner: -
--

CREATE INDEX ix_gps_driver_time ON public.gps_locations USING btree (driver_id, recorded_at DESC);


--
-- TOC entry 5668 (class 1259 OID 17608)
-- Name: ix_gps_trip_time; Type: INDEX; Schema: public; Owner: -
--

CREATE INDEX ix_gps_trip_time ON public.gps_locations USING btree (trip_id, recorded_at DESC);


--
-- TOC entry 5671 (class 1259 OID 17649)
-- Name: ix_incidents_trip_status; Type: INDEX; Schema: public; Owner: -
--

CREATE INDEX ix_incidents_trip_status ON public.incidents USING btree (trip_id, status, reported_at DESC);


--
-- TOC entry 5510 (class 1259 OID 16487)
-- Name: ix_notifications_unread; Type: INDEX; Schema: public; Owner: -
--

CREATE INDEX ix_notifications_unread ON public.notifications USING btree (account_id, created_at DESC) WHERE (NOT is_read);


--
-- TOC entry 5612 (class 1259 OID 17248)
-- Name: ix_payments_contract; Type: INDEX; Schema: public; Owner: -
--

CREATE INDEX ix_payments_contract ON public.payment_transactions USING btree (contract_id, purpose, status);


--
-- TOC entry 5503 (class 1259 OID 16457)
-- Name: ix_refresh_account_active; Type: INDEX; Schema: public; Owner: -
--

CREATE INDEX ix_refresh_account_active ON public.refresh_tokens USING btree (account_id, expires_at) WHERE (revoked_at IS NULL);


--
-- TOC entry 5563 (class 1259 OID 16880)
-- Name: ix_request_stops_request_type; Type: INDEX; Schema: public; Owner: -
--

CREATE INDEX ix_request_stops_request_type ON public.request_stops USING btree (request_id, stop_type, sequence_number);


--
-- TOC entry 5558 (class 1259 OID 16841)
-- Name: ix_requests_customer_status; Type: INDEX; Schema: public; Owner: -
--

CREATE INDEX ix_requests_customer_status ON public.transport_requests USING btree (customer_id, status, created_at DESC);


--
-- TOC entry 5551 (class 1259 OID 16770)
-- Name: ix_schedule_entries_driver; Type: INDEX; Schema: public; Owner: -
--

CREATE INDEX ix_schedule_entries_driver ON public.work_schedule_entries USING btree (driver_id, start_at, end_at);


--
-- TOC entry 5627 (class 1259 OID 17368)
-- Name: ix_trips_driver_status; Type: INDEX; Schema: public; Owner: -
--

CREATE INDEX ix_trips_driver_status ON public.trips USING btree (current_driver_id, status, planned_start_at);


--
-- TOC entry 5501 (class 1259 OID 16422)
-- Name: ux_accounts_single_admin; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_accounts_single_admin ON public.accounts USING btree (role) WHERE ((role)::text = 'ADMIN'::text);


--
-- TOC entry 5502 (class 1259 OID 16421)
-- Name: ux_accounts_username; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_accounts_username ON public.accounts USING btree (lower((username)::text));


--
-- TOC entry 5530 (class 1259 OID 16610)
-- Name: ux_customer_pending_token; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_customer_pending_token ON public.customer_email_verification_tokens USING btree (customer_id) WHERE ((used_at IS NULL) AND (invalidated_at IS NULL));


--
-- TOC entry 5523 (class 1259 OID 16581)
-- Name: ux_customers_code; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_customers_code ON public.customers USING btree (lower((customer_code)::text));


--
-- TOC entry 5524 (class 1259 OID 16582)
-- Name: ux_customers_email; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_customers_email ON public.customers USING btree (lower((email)::text));


--
-- TOC entry 5525 (class 1259 OID 16583)
-- Name: ux_customers_tax; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_customers_tax ON public.customers USING btree (tax_code) WHERE (tax_code IS NOT NULL);


--
-- TOC entry 5713 (class 1259 OID 17948)
-- Name: ux_dispatch_selected; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_dispatch_selected ON public.dispatch_recommendations USING btree (trip_id) WHERE selected_by_admin;


--
-- TOC entry 5545 (class 1259 OID 16709)
-- Name: ux_drivers_code; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_drivers_code ON public.drivers USING btree (lower((driver_code)::text));


--
-- TOC entry 5546 (class 1259 OID 16711)
-- Name: ux_drivers_email; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_drivers_email ON public.drivers USING btree (lower((email)::text)) WHERE (email IS NOT NULL);


--
-- TOC entry 5547 (class 1259 OID 16710)
-- Name: ux_drivers_license; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_drivers_license ON public.drivers USING btree (lower((license_number)::text));


--
-- TOC entry 5519 (class 1259 OID 16550)
-- Name: ux_idempotency_account; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_idempotency_account ON public.idempotency_requests USING btree (account_id, http_method, request_path, idempotency_key) WHERE (account_id IS NOT NULL);


--
-- TOC entry 5520 (class 1259 OID 16551)
-- Name: ux_idempotency_system; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_idempotency_system ON public.idempotency_requests USING btree (http_method, request_path, idempotency_key) WHERE (account_id IS NULL);


--
-- TOC entry 5575 (class 1259 OID 16956)
-- Name: ux_import_file_hash; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_import_file_hash ON public.import_batches USING btree (file_hash) WHERE ((status)::text = 'IMPORTED'::text);


--
-- TOC entry 5646 (class 1259 OID 17480)
-- Name: ux_offer_one_pending_driver; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_offer_one_pending_driver ON public.assignment_offers USING btree (driver_id) WHERE ((status)::text = 'PENDING'::text);


--
-- TOC entry 5647 (class 1259 OID 17479)
-- Name: ux_offer_one_pending_trip; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_offer_one_pending_trip ON public.assignment_offers USING btree (trip_id) WHERE ((status)::text = 'PENDING'::text);


--
-- TOC entry 5615 (class 1259 OID 18732)
-- Name: ux_payment_one_exact_success; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_payment_one_exact_success ON public.payment_transactions USING btree (contract_id, purpose) WHERE (((status)::text = 'SUCCESS'::text) AND ((amount_comparison_status)::text = 'EXACT'::text));


--
-- TOC entry 5616 (class 1259 OID 17246)
-- Name: ux_payment_provider_reference; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_payment_provider_reference ON public.payment_transactions USING btree (provider, provider_reference) WHERE (provider_reference IS NOT NULL);


--
-- TOC entry 5698 (class 1259 OID 17830)
-- Name: ux_payroll_period_range; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_payroll_period_range ON public.payroll_periods USING btree (period_start, period_end);


--
-- TOC entry 5658 (class 1259 OID 17548)
-- Name: ux_route_active; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_route_active ON public.route_plans USING btree (trip_id) WHERE ((status)::text = 'ACTIVE'::text);


--
-- TOC entry 5533 (class 1259 OID 16637)
-- Name: ux_suppliers_code; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_suppliers_code ON public.suppliers USING btree (lower((supplier_code)::text));


--
-- TOC entry 5653 (class 1259 OID 17516)
-- Name: ux_trip_current_assignment; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_trip_current_assignment ON public.trip_assignments USING btree (trip_id) WHERE is_current;


--
-- TOC entry 5534 (class 1259 OID 16661)
-- Name: ux_vehicle_types_code; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_vehicle_types_code ON public.vehicle_types USING btree (lower((vehicle_type_code)::text));


--
-- TOC entry 5535 (class 1259 OID 16662)
-- Name: ux_vehicle_types_name; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_vehicle_types_name ON public.vehicle_types USING btree (lower((vehicle_type_name)::text));


--
-- TOC entry 5548 (class 1259 OID 16734)
-- Name: ux_work_schedules_code; Type: INDEX; Schema: public; Owner: -
--

CREATE UNIQUE INDEX ux_work_schedules_code ON public.work_schedules USING btree (lower((schedule_code)::text));

CREATE UNIQUE INDEX ux_work_schedules_week ON public.work_schedules USING btree (period_start);


--
-- TOC entry 5790 (class 2620 OID 18640)
-- Name: work_schedule_entries trg_a_lock_schedule_entry_drivers; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_a_lock_schedule_entry_drivers BEFORE INSERT OR DELETE OR UPDATE ON public.work_schedule_entries FOR EACH ROW EXECUTE FUNCTION public.lock_schedule_entry_drivers();


--
-- TOC entry 5828 (class 2620 OID 18870)
-- Name: trip_assignments trg_a_lock_trip_before_assignment; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_a_lock_trip_before_assignment BEFORE INSERT ON public.trip_assignments FOR EACH ROW EXECUTE FUNCTION public.lock_trip_before_assignment();


--
-- TOC entry 5809 (class 2620 OID 18632)
-- Name: contracts trg_a_original_financial_request; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_a_original_financial_request BEFORE INSERT OR UPDATE ON public.contracts FOR EACH ROW EXECUTE FUNCTION public.validate_original_financial_request();


--
-- TOC entry 5804 (class 2620 OID 18631)
-- Name: quotations trg_a_original_financial_request; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_a_original_financial_request BEFORE INSERT OR UPDATE ON public.quotations FOR EACH ROW EXECUTE FUNCTION public.validate_original_financial_request();


--
-- TOC entry 5800 (class 2620 OID 18563)
-- Name: cargo_lots trg_a_protect_trip_cargo_manifest; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_a_protect_trip_cargo_manifest BEFORE INSERT OR DELETE OR UPDATE ON public.cargo_lots FOR EACH ROW EXECUTE FUNCTION public.protect_trip_cargo_manifest();


--
-- TOC entry 5779 (class 2620 OID 17950)
-- Name: accounts trg_accounts_version; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_accounts_version BEFORE UPDATE ON public.accounts FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5780 (class 2620 OID 18007)
-- Name: audit_logs trg_audit_no_delete; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_audit_no_delete BEFORE DELETE ON public.audit_logs FOR EACH ROW EXECUTE FUNCTION public.prevent_audit_change();


--
-- TOC entry 5781 (class 2620 OID 18006)
-- Name: audit_logs trg_audit_no_update; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_audit_no_update BEFORE UPDATE ON public.audit_logs FOR EACH ROW EXECUTE FUNCTION public.prevent_audit_change();


--
-- TOC entry 5794 (class 2620 OID 17957)
-- Name: company_calendar trg_calendar_version; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_calendar_version BEFORE UPDATE ON public.company_calendar FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5810 (class 2620 OID 17960)
-- Name: contracts trg_contracts_version; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_contracts_version BEFORE UPDATE ON public.contracts FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5782 (class 2620 OID 17951)
-- Name: customers trg_customers_version; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_customers_version BEFORE UPDATE ON public.customers FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5786 (class 2620 OID 17954)
-- Name: drivers trg_drivers_version; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_drivers_version BEFORE UPDATE ON public.drivers FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5783 (class 2620 OID 17970)
-- Name: customers trg_normalize_customer; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_normalize_customer BEFORE INSERT OR UPDATE ON public.customers FOR EACH ROW EXECUTE FUNCTION public.normalize_and_reset_customer_email();


--
-- TOC entry 5813 (class 2620 OID 17961)
-- Name: payment_transactions trg_payments_version; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_payments_version BEFORE UPDATE ON public.payment_transactions FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5841 (class 2620 OID 17965)
-- Name: payroll_periods trg_payroll_periods_version; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_payroll_periods_version BEFORE UPDATE ON public.payroll_periods FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5819 (class 2620 OID 17998)
-- Name: trip_stops trg_pickup_before_delivery; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_pickup_before_delivery BEFORE INSERT OR UPDATE OF status ON public.trip_stops FOR EACH ROW EXECUTE FUNCTION public.enforce_pickup_before_delivery();


--
-- TOC entry 5829 (class 2620 OID 18638)
-- Name: trip_assignments trg_prevent_assignment_delete; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_prevent_assignment_delete BEFORE DELETE ON public.trip_assignments FOR EACH ROW EXECUTE FUNCTION public.prevent_assignment_delete();


--
-- TOC entry 5823 (class 2620 OID 18510)
-- Name: stop_cargo_results trg_protect_allocated_pickup_result; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_protect_allocated_pickup_result BEFORE INSERT OR DELETE OR UPDATE ON public.stop_cargo_results FOR EACH ROW EXECUTE FUNCTION public.protect_allocated_pickup_result();


--
-- TOC entry 5791 (class 2620 OID 18744)
-- Name: work_schedule_entries trg_protect_assigned_schedule_entry; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_protect_assigned_schedule_entry AFTER INSERT OR DELETE OR UPDATE ON public.work_schedule_entries FOR EACH ROW EXECUTE FUNCTION public.protect_assigned_schedule();


--
-- TOC entry 5788 (class 2620 OID 18745)
-- Name: work_schedules trg_protect_assigned_schedule_header; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_protect_assigned_schedule_header AFTER UPDATE ON public.work_schedules FOR EACH ROW EXECUTE FUNCTION public.protect_assigned_schedule();


--
-- TOC entry 5801 (class 2620 OID 18629)
-- Name: cargo_lots trg_protect_cargo_result_basis; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_protect_cargo_result_basis BEFORE UPDATE OF request_id, pickup_stop_id, delivery_stop_id, origin_cargo_lot_id, quantity, unit, weight_kg, supplement_source, supplier_stock_confirmed_at ON public.cargo_lots FOR EACH ROW EXECUTE FUNCTION public.protect_cargo_result_basis();


--
-- TOC entry 5834 (class 2620 OID 18441)
-- Name: return_handovers trg_protect_confirmed_return_handover_delete; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_protect_confirmed_return_handover_delete BEFORE DELETE ON public.return_handovers FOR EACH ROW EXECUTE FUNCTION public.protect_confirmed_return_handover_delete();


--
-- TOC entry 5824 (class 2620 OID 18439)
-- Name: stop_cargo_results trg_protect_confirmed_return_results; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_protect_confirmed_return_results BEFORE INSERT OR DELETE OR UPDATE ON public.stop_cargo_results FOR EACH ROW EXECUTE FUNCTION public.protect_confirmed_return_results();


--
-- TOC entry 5843 (class 2620 OID 18749)
-- Name: payroll_items trg_protect_locked_payroll; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_protect_locked_payroll BEFORE INSERT OR DELETE OR UPDATE ON public.payroll_items FOR EACH ROW EXECUTE FUNCTION public.protect_locked_payroll();


--
-- TOC entry 5842 (class 2620 OID 18748)
-- Name: payroll_periods trg_protect_locked_payroll; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_protect_locked_payroll BEFORE INSERT OR DELETE OR UPDATE ON public.payroll_periods FOR EACH ROW EXECUTE FUNCTION public.protect_locked_payroll();


--
-- TOC entry 5844 (class 2620 OID 18750)
-- Name: payroll_segments trg_protect_locked_payroll; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_protect_locked_payroll BEFORE INSERT OR DELETE OR UPDATE ON public.payroll_segments FOR EACH ROW EXECUTE FUNCTION public.protect_locked_payroll();


--
-- TOC entry 5825 (class 2620 OID 18809)
-- Name: stop_cargo_results trg_protect_pickup_result_delete; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_protect_pickup_result_delete BEFORE DELETE ON public.stop_cargo_results FOR EACH ROW EXECUTE FUNCTION public.protect_pickup_result_delete();


--
-- TOC entry 5808 (class 2620 OID 18636)
-- Name: quotation_charge_items trg_protect_quotation_charge_items; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_protect_quotation_charge_items BEFORE INSERT OR DELETE OR UPDATE ON public.quotation_charge_items FOR EACH ROW EXECUTE FUNCTION public.protect_quotation_charge_items();


--
-- TOC entry 5811 (class 2620 OID 17984)
-- Name: contracts trg_protect_sent_contract; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_protect_sent_contract BEFORE UPDATE ON public.contracts FOR EACH ROW EXECUTE FUNCTION public.protect_sent_contract();


--
-- TOC entry 5805 (class 2620 OID 17982)
-- Name: quotations trg_protect_sent_quotation; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_protect_sent_quotation BEFORE UPDATE ON public.quotations FOR EACH ROW EXECUTE FUNCTION public.protect_sent_quotation();


--
-- TOC entry 5795 (class 2620 OID 18512)
-- Name: transport_requests trg_protect_supplement_request_links; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_protect_supplement_request_links BEFORE UPDATE ON public.transport_requests FOR EACH ROW EXECUTE FUNCTION public.protect_supplement_request_links();


--
-- TOC entry 5820 (class 2620 OID 18293)
-- Name: trip_stops trg_protect_trip_stop_result_links; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_protect_trip_stop_result_links BEFORE UPDATE OF trip_id, request_stop_id, stop_type ON public.trip_stops FOR EACH ROW EXECUTE FUNCTION public.protect_trip_stop_result_links();


--
-- TOC entry 5799 (class 2620 OID 18267)
-- Name: request_stops trg_protect_used_request_stop_links; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_protect_used_request_stop_links BEFORE UPDATE OF request_id, stop_type ON public.request_stops FOR EACH ROW EXECUTE FUNCTION public.protect_used_request_stop_links();


--
-- TOC entry 5806 (class 2620 OID 18634)
-- Name: quotations trg_quotation_acceptance_expiry; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_quotation_acceptance_expiry BEFORE INSERT OR UPDATE ON public.quotations FOR EACH ROW EXECUTE FUNCTION public.validate_quotation_acceptance();


--
-- TOC entry 5807 (class 2620 OID 17959)
-- Name: quotations trg_quotations_version; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_quotations_version BEFORE UPDATE ON public.quotations FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5839 (class 2620 OID 17964)
-- Name: trip_reconciliations trg_reconciliations_version; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_reconciliations_version BEFORE UPDATE ON public.trip_reconciliations FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5796 (class 2620 OID 17978)
-- Name: transport_requests trg_request_cancel_cutoff; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_request_cancel_cutoff BEFORE UPDATE OF status ON public.transport_requests FOR EACH ROW EXECUTE FUNCTION public.prevent_late_request_cancellation();


--
-- TOC entry 5797 (class 2620 OID 17976)
-- Name: transport_requests trg_request_verified_customer; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_request_verified_customer BEFORE INSERT OR UPDATE OF customer_id ON public.transport_requests FOR EACH ROW EXECUTE FUNCTION public.validate_request_customer_email();


--
-- TOC entry 5798 (class 2620 OID 17958)
-- Name: transport_requests trg_requests_version; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_requests_version BEFORE UPDATE ON public.transport_requests FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5792 (class 2620 OID 17956)
-- Name: work_schedule_entries trg_schedule_entries_version; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_schedule_entries_version BEFORE UPDATE ON public.work_schedule_entries FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5789 (class 2620 OID 17955)
-- Name: work_schedules trg_schedules_version; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_schedules_version BEFORE UPDATE ON public.work_schedules FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5784 (class 2620 OID 17952)
-- Name: suppliers trg_suppliers_version; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_suppliers_version BEFORE UPDATE ON public.suppliers FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5830 (class 2620 OID 17996)
-- Name: trip_assignments trg_sync_trip_current_driver; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_sync_trip_current_driver AFTER INSERT OR UPDATE OF is_current, driver_id ON public.trip_assignments FOR EACH ROW EXECUTE FUNCTION public.sync_trip_current_driver();


--
-- TOC entry 5840 (class 2620 OID 17966)
-- Name: trip_expenses trg_trip_expenses_version; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_trip_expenses_version BEFORE UPDATE ON public.trip_expenses FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5821 (class 2620 OID 17963)
-- Name: trip_stops trg_trip_stops_version; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_trip_stops_version BEFORE UPDATE ON public.trip_stops FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5815 (class 2620 OID 17962)
-- Name: trips trg_trips_version; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_trips_version BEFORE UPDATE ON public.trips FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5816 (class 2620 OID 18872)
-- Name: trips trg_validate_assigned_trip_time; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_validate_assigned_trip_time BEFORE UPDATE OF planned_start_at, planned_end_at ON public.trips FOR EACH ROW EXECUTE FUNCTION public.validate_assigned_trip_time();


--
-- TOC entry 5802 (class 2620 OID 17972)
-- Name: cargo_lots trg_validate_cargo_stops; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_validate_cargo_stops BEFORE INSERT OR UPDATE ON public.cargo_lots FOR EACH ROW EXECUTE FUNCTION public.validate_cargo_stops();


--
-- TOC entry 5812 (class 2620 OID 17980)
-- Name: contracts trg_validate_contract; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_validate_contract BEFORE INSERT OR UPDATE ON public.contracts FOR EACH ROW EXECUTE FUNCTION public.validate_contract_business_rules();


--
-- TOC entry 5787 (class 2620 OID 17968)
-- Name: drivers trg_validate_driver; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_validate_driver BEFORE INSERT OR UPDATE ON public.drivers FOR EACH ROW EXECUTE FUNCTION public.validate_driver_account_role();


--
-- TOC entry 5832 (class 2620 OID 18002)
-- Name: gps_locations trg_validate_gps_driver; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_validate_gps_driver BEFORE INSERT OR UPDATE ON public.gps_locations FOR EACH ROW EXECUTE FUNCTION public.validate_gps_trip_driver();


--
-- TOC entry 5833 (class 2620 OID 18004)
-- Name: incidents trg_validate_incident_links; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_validate_incident_links BEFORE INSERT OR UPDATE ON public.incidents FOR EACH ROW EXECUTE FUNCTION public.validate_incident_links();


--
-- TOC entry 5827 (class 2620 OID 17992)
-- Name: assignment_offers trg_validate_offer_response; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_validate_offer_response BEFORE INSERT OR UPDATE ON public.assignment_offers FOR EACH ROW EXECUTE FUNCTION public.validate_assignment_offer_response();


--
-- TOC entry 5814 (class 2620 OID 17986)
-- Name: payment_transactions trg_validate_payment; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_validate_payment BEFORE INSERT OR UPDATE ON public.payment_transactions FOR EACH ROW EXECUTE FUNCTION public.validate_payment_business_rules();


--
-- TOC entry 5835 (class 2620 OID 18437)
-- Name: return_handovers trg_validate_return_confirmation_basis; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_validate_return_confirmation_basis BEFORE INSERT OR UPDATE ON public.return_handovers FOR EACH ROW EXECUTE FUNCTION public.validate_return_confirmation_basis();


--
-- TOC entry 5836 (class 2620 OID 18394)
-- Name: return_handovers trg_validate_return_confirmation_quantities; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_validate_return_confirmation_quantities BEFORE INSERT OR UPDATE ON public.return_handovers FOR EACH ROW EXECUTE FUNCTION public.validate_return_confirmation_quantities();


--
-- TOC entry 5837 (class 2620 OID 18329)
-- Name: return_handovers trg_validate_return_handover; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_validate_return_handover BEFORE INSERT OR UPDATE ON public.return_handovers FOR EACH ROW EXECUTE FUNCTION public.validate_return_handover();


--
-- TOC entry 5838 (class 2620 OID 18351)
-- Name: return_handover_items trg_validate_return_handover_item; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_validate_return_handover_item BEFORE INSERT OR DELETE OR UPDATE ON public.return_handover_items FOR EACH ROW EXECUTE FUNCTION public.validate_return_handover_item();


--
-- TOC entry 5793 (class 2620 OID 17990)
-- Name: work_schedule_entries trg_validate_schedule_entry; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_validate_schedule_entry BEFORE INSERT OR UPDATE ON public.work_schedule_entries FOR EACH ROW EXECUTE FUNCTION public.validate_schedule_entry();


--
-- TOC entry 5826 (class 2620 OID 18000)
-- Name: stop_cargo_results trg_validate_stop_cargo_result; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_validate_stop_cargo_result BEFORE INSERT OR UPDATE ON public.stop_cargo_results FOR EACH ROW EXECUTE FUNCTION public.validate_stop_cargo_result();


--
-- TOC entry 5803 (class 2620 OID 18508)
-- Name: cargo_lots trg_validate_supplement_cargo_allocation; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_validate_supplement_cargo_allocation BEFORE INSERT OR UPDATE ON public.cargo_lots FOR EACH ROW EXECUTE FUNCTION public.validate_supplement_cargo_allocation();


--
-- TOC entry 5831 (class 2620 OID 17994)
-- Name: trip_assignments trg_validate_trip_assignment; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_validate_trip_assignment BEFORE INSERT OR UPDATE ON public.trip_assignments FOR EACH ROW EXECUTE FUNCTION public.validate_trip_assignment();


--
-- TOC entry 5817 (class 2620 OID 18842)
-- Name: trips trg_validate_trip_current_driver; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_validate_trip_current_driver BEFORE INSERT OR UPDATE OF current_driver_id ON public.trips FOR EACH ROW EXECUTE FUNCTION public.validate_trip_current_driver();


--
-- TOC entry 5818 (class 2620 OID 17988)
-- Name: trips trg_validate_trip_dispatch; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_validate_trip_dispatch BEFORE INSERT OR UPDATE OF request_id ON public.trips FOR EACH ROW EXECUTE FUNCTION public.validate_trip_dispatch_gate();


--
-- TOC entry 5822 (class 2620 OID 17974)
-- Name: trip_stops trg_validate_trip_stop; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_validate_trip_stop BEFORE INSERT OR UPDATE ON public.trip_stops FOR EACH ROW EXECUTE FUNCTION public.validate_trip_stop_snapshot();


--
-- TOC entry 5785 (class 2620 OID 17953)
-- Name: vehicle_types trg_vehicle_types_version; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER trg_vehicle_types_version BEFORE UPDATE ON public.vehicle_types FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5752 (class 2606 OID 17474)
-- Name: assignment_offers assignment_offers_driver_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.assignment_offers
    ADD CONSTRAINT assignment_offers_driver_id_fkey FOREIGN KEY (driver_id) REFERENCES public.drivers(driver_id) ON DELETE RESTRICT;


--
-- TOC entry 5753 (class 2606 OID 17469)
-- Name: assignment_offers assignment_offers_trip_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.assignment_offers
    ADD CONSTRAINT assignment_offers_trip_id_fkey FOREIGN KEY (trip_id) REFERENCES public.trips(trip_id) ON DELETE RESTRICT;


--
-- TOC entry 5765 (class 2606 OID 17675)
-- Name: attachments attachments_uploaded_by_account_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.attachments
    ADD CONSTRAINT attachments_uploaded_by_account_id_fkey FOREIGN KEY (uploaded_by_account_id) REFERENCES public.accounts(account_id) ON DELETE RESTRICT;


--
-- TOC entry 5717 (class 2606 OID 16510)
-- Name: audit_logs audit_logs_actor_account_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.audit_logs
    ADD CONSTRAINT audit_logs_actor_account_id_fkey FOREIGN KEY (actor_account_id) REFERENCES public.accounts(account_id) ON DELETE RESTRICT;


--
-- TOC entry 5728 (class 2606 OID 16917)
-- Name: cargo_lots cargo_lots_delivery_stop_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.cargo_lots
    ADD CONSTRAINT cargo_lots_delivery_stop_id_fkey FOREIGN KEY (delivery_stop_id) REFERENCES public.request_stops(request_stop_id) ON DELETE RESTRICT;


--
-- TOC entry 5729 (class 2606 OID 16922)
-- Name: cargo_lots cargo_lots_origin_cargo_lot_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.cargo_lots
    ADD CONSTRAINT cargo_lots_origin_cargo_lot_id_fkey FOREIGN KEY (origin_cargo_lot_id) REFERENCES public.cargo_lots(cargo_lot_id) ON DELETE RESTRICT;


--
-- TOC entry 5730 (class 2606 OID 16912)
-- Name: cargo_lots cargo_lots_pickup_stop_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.cargo_lots
    ADD CONSTRAINT cargo_lots_pickup_stop_id_fkey FOREIGN KEY (pickup_stop_id) REFERENCES public.request_stops(request_stop_id) ON DELETE RESTRICT;


--
-- TOC entry 5731 (class 2606 OID 16907)
-- Name: cargo_lots cargo_lots_request_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.cargo_lots
    ADD CONSTRAINT cargo_lots_request_id_fkey FOREIGN KEY (request_id) REFERENCES public.transport_requests(request_id) ON DELETE RESTRICT;


--
-- TOC entry 5740 (class 2606 OID 17178)
-- Name: contract_responses contract_responses_contract_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.contract_responses
    ADD CONSTRAINT contract_responses_contract_id_fkey FOREIGN KEY (contract_id) REFERENCES public.contracts(contract_id) ON DELETE RESTRICT;


--
-- TOC entry 5738 (class 2606 OID 17155)
-- Name: contracts contracts_quotation_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.contracts
    ADD CONSTRAINT contracts_quotation_id_fkey FOREIGN KEY (quotation_id) REFERENCES public.quotations(quotation_id) ON DELETE RESTRICT;


--
-- TOC entry 5739 (class 2606 OID 17150)
-- Name: contracts contracts_request_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.contracts
    ADD CONSTRAINT contracts_request_id_fkey FOREIGN KEY (request_id) REFERENCES public.transport_requests(request_id) ON DELETE RESTRICT;


--
-- TOC entry 5719 (class 2606 OID 16605)
-- Name: customer_email_verification_tokens customer_email_verification_tokens_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.customer_email_verification_tokens
    ADD CONSTRAINT customer_email_verification_tokens_customer_id_fkey FOREIGN KEY (customer_id) REFERENCES public.customers(customer_id) ON DELETE RESTRICT;


--
-- TOC entry 5777 (class 2606 OID 17943)
-- Name: dispatch_recommendations dispatch_recommendations_driver_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.dispatch_recommendations
    ADD CONSTRAINT dispatch_recommendations_driver_id_fkey FOREIGN KEY (driver_id) REFERENCES public.drivers(driver_id) ON DELETE RESTRICT;


--
-- TOC entry 5778 (class 2606 OID 17938)
-- Name: dispatch_recommendations dispatch_recommendations_trip_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.dispatch_recommendations
    ADD CONSTRAINT dispatch_recommendations_trip_id_fkey FOREIGN KEY (trip_id) REFERENCES public.trips(trip_id) ON DELETE RESTRICT;


--
-- TOC entry 5720 (class 2606 OID 16699)
-- Name: drivers drivers_account_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.drivers
    ADD CONSTRAINT drivers_account_id_fkey FOREIGN KEY (account_id) REFERENCES public.accounts(account_id) ON DELETE RESTRICT;


--
-- TOC entry 5721 (class 2606 OID 16704)
-- Name: drivers drivers_vehicle_type_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.drivers
    ADD CONSTRAINT drivers_vehicle_type_id_fkey FOREIGN KEY (vehicle_type_id) REFERENCES public.vehicle_types(vehicle_type_id) ON DELETE RESTRICT;


--
-- TOC entry 5744 (class 2606 OID 17299)
-- Name: email_action_tokens email_action_tokens_email_delivery_log_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.email_action_tokens
    ADD CONSTRAINT email_action_tokens_email_delivery_log_id_fkey FOREIGN KEY (email_delivery_log_id) REFERENCES public.email_delivery_logs(email_delivery_log_id) ON DELETE RESTRICT;


--
-- TOC entry 5741 (class 2606 OID 17206)
-- Name: email_delivery_logs email_delivery_logs_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.email_delivery_logs
    ADD CONSTRAINT email_delivery_logs_customer_id_fkey FOREIGN KEY (customer_id) REFERENCES public.customers(customer_id) ON DELETE RESTRICT;


--
-- TOC entry 5760 (class 2606 OID 17603)
-- Name: gps_locations gps_locations_driver_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.gps_locations
    ADD CONSTRAINT gps_locations_driver_id_fkey FOREIGN KEY (driver_id) REFERENCES public.drivers(driver_id) ON DELETE RESTRICT;


--
-- TOC entry 5761 (class 2606 OID 17598)
-- Name: gps_locations gps_locations_trip_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.gps_locations
    ADD CONSTRAINT gps_locations_trip_id_fkey FOREIGN KEY (trip_id) REFERENCES public.trips(trip_id) ON DELETE RESTRICT;


--
-- TOC entry 5718 (class 2606 OID 16545)
-- Name: idempotency_requests idempotency_requests_account_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.idempotency_requests
    ADD CONSTRAINT idempotency_requests_account_id_fkey FOREIGN KEY (account_id) REFERENCES public.accounts(account_id) ON DELETE RESTRICT;


--
-- TOC entry 5732 (class 2606 OID 16983)
-- Name: import_rows import_rows_created_request_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.import_rows
    ADD CONSTRAINT import_rows_created_request_id_fkey FOREIGN KEY (created_request_id) REFERENCES public.transport_requests(request_id) ON DELETE RESTRICT;


--
-- TOC entry 5733 (class 2606 OID 16978)
-- Name: import_rows import_rows_import_batch_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.import_rows
    ADD CONSTRAINT import_rows_import_batch_id_fkey FOREIGN KEY (import_batch_id) REFERENCES public.import_batches(import_batch_id) ON DELETE RESTRICT;


--
-- TOC entry 5762 (class 2606 OID 17644)
-- Name: incidents incidents_reported_by_account_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.incidents
    ADD CONSTRAINT incidents_reported_by_account_id_fkey FOREIGN KEY (reported_by_account_id) REFERENCES public.accounts(account_id) ON DELETE RESTRICT;


--
-- TOC entry 5763 (class 2606 OID 17634)
-- Name: incidents incidents_trip_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.incidents
    ADD CONSTRAINT incidents_trip_id_fkey FOREIGN KEY (trip_id) REFERENCES public.trips(trip_id) ON DELETE RESTRICT;


--
-- TOC entry 5764 (class 2606 OID 17639)
-- Name: incidents incidents_trip_stop_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.incidents
    ADD CONSTRAINT incidents_trip_stop_id_fkey FOREIGN KEY (trip_stop_id) REFERENCES public.trip_stops(trip_stop_id) ON DELETE RESTRICT;


--
-- TOC entry 5716 (class 2606 OID 16482)
-- Name: notifications notifications_account_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.notifications
    ADD CONSTRAINT notifications_account_id_fkey FOREIGN KEY (account_id) REFERENCES public.accounts(account_id) ON DELETE RESTRICT;


--
-- TOC entry 5745 (class 2606 OID 17326)
-- Name: payment_adjustments payment_adjustments_payment_transaction_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.payment_adjustments
    ADD CONSTRAINT payment_adjustments_payment_transaction_id_fkey FOREIGN KEY (payment_transaction_id) REFERENCES public.payment_transactions(payment_transaction_id) ON DELETE RESTRICT;


--
-- TOC entry 5743 (class 2606 OID 17271)
-- Name: payment_callback_logs payment_callback_logs_payment_transaction_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.payment_callback_logs
    ADD CONSTRAINT payment_callback_logs_payment_transaction_id_fkey FOREIGN KEY (payment_transaction_id) REFERENCES public.payment_transactions(payment_transaction_id) ON DELETE RESTRICT;


--
-- TOC entry 5742 (class 2606 OID 17241)
-- Name: payment_transactions payment_transactions_contract_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.payment_transactions
    ADD CONSTRAINT payment_transactions_contract_id_fkey FOREIGN KEY (contract_id) REFERENCES public.contracts(contract_id) ON DELETE RESTRICT;


--
-- TOC entry 5772 (class 2606 OID 17865)
-- Name: payroll_items payroll_items_driver_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.payroll_items
    ADD CONSTRAINT payroll_items_driver_id_fkey FOREIGN KEY (driver_id) REFERENCES public.drivers(driver_id) ON DELETE RESTRICT;


--
-- TOC entry 5773 (class 2606 OID 17860)
-- Name: payroll_items payroll_items_payroll_period_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.payroll_items
    ADD CONSTRAINT payroll_items_payroll_period_id_fkey FOREIGN KEY (payroll_period_id) REFERENCES public.payroll_periods(payroll_period_id) ON DELETE RESTRICT;


--
-- TOC entry 5774 (class 2606 OID 17889)
-- Name: payroll_segments payroll_segments_payroll_item_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.payroll_segments
    ADD CONSTRAINT payroll_segments_payroll_item_id_fkey FOREIGN KEY (payroll_item_id) REFERENCES public.payroll_items(payroll_item_id) ON DELETE RESTRICT;


--
-- TOC entry 5775 (class 2606 OID 17894)
-- Name: payroll_segments payroll_segments_trip_assignment_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.payroll_segments
    ADD CONSTRAINT payroll_segments_trip_assignment_id_fkey FOREIGN KEY (trip_assignment_id) REFERENCES public.trip_assignments(trip_assignment_id) ON DELETE RESTRICT;


--
-- TOC entry 5776 (class 2606 OID 17899)
-- Name: payroll_segments payroll_segments_trip_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.payroll_segments
    ADD CONSTRAINT payroll_segments_trip_id_fkey FOREIGN KEY (trip_id) REFERENCES public.trips(trip_id) ON DELETE RESTRICT;


--
-- TOC entry 5736 (class 2606 OID 17080)
-- Name: quotation_charge_items quotation_charge_items_quotation_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.quotation_charge_items
    ADD CONSTRAINT quotation_charge_items_quotation_id_fkey FOREIGN KEY (quotation_id) REFERENCES public.quotations(quotation_id) ON DELETE RESTRICT;


--
-- TOC entry 5737 (class 2606 OID 17103)
-- Name: quotation_responses quotation_responses_quotation_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.quotation_responses
    ADD CONSTRAINT quotation_responses_quotation_id_fkey FOREIGN KEY (quotation_id) REFERENCES public.quotations(quotation_id) ON DELETE RESTRICT;


--
-- TOC entry 5734 (class 2606 OID 17055)
-- Name: quotations quotations_pricing_rule_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.quotations
    ADD CONSTRAINT quotations_pricing_rule_id_fkey FOREIGN KEY (pricing_rule_id) REFERENCES public.pricing_rules(pricing_rule_id) ON DELETE RESTRICT;


--
-- TOC entry 5735 (class 2606 OID 17050)
-- Name: quotations quotations_request_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.quotations
    ADD CONSTRAINT quotations_request_id_fkey FOREIGN KEY (request_id) REFERENCES public.transport_requests(request_id) ON DELETE RESTRICT;


--
-- TOC entry 5714 (class 2606 OID 16447)
-- Name: refresh_tokens refresh_tokens_account_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.refresh_tokens
    ADD CONSTRAINT refresh_tokens_account_id_fkey FOREIGN KEY (account_id) REFERENCES public.accounts(account_id) ON DELETE RESTRICT;


--
-- TOC entry 5715 (class 2606 OID 16452)
-- Name: refresh_tokens refresh_tokens_replaced_by_token_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.refresh_tokens
    ADD CONSTRAINT refresh_tokens_replaced_by_token_id_fkey FOREIGN KEY (replaced_by_token_id) REFERENCES public.refresh_tokens(refresh_token_id) ON DELETE SET NULL;


--
-- TOC entry 5726 (class 2606 OID 16870)
-- Name: request_stops request_stops_request_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.request_stops
    ADD CONSTRAINT request_stops_request_id_fkey FOREIGN KEY (request_id) REFERENCES public.transport_requests(request_id) ON DELETE RESTRICT;


--
-- TOC entry 5727 (class 2606 OID 16875)
-- Name: request_stops request_stops_supplier_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.request_stops
    ADD CONSTRAINT request_stops_supplier_id_fkey FOREIGN KEY (supplier_id) REFERENCES public.suppliers(supplier_id) ON DELETE RESTRICT;


--
-- TOC entry 5768 (class 2606 OID 17736)
-- Name: return_handover_items return_handover_items_cargo_lot_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.return_handover_items
    ADD CONSTRAINT return_handover_items_cargo_lot_id_fkey FOREIGN KEY (cargo_lot_id) REFERENCES public.cargo_lots(cargo_lot_id) ON DELETE RESTRICT;


--
-- TOC entry 5769 (class 2606 OID 17731)
-- Name: return_handover_items return_handover_items_return_handover_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.return_handover_items
    ADD CONSTRAINT return_handover_items_return_handover_id_fkey FOREIGN KEY (return_handover_id) REFERENCES public.return_handovers(return_handover_id) ON DELETE RESTRICT;


--
-- TOC entry 5766 (class 2606 OID 17707)
-- Name: return_handovers return_handovers_driver_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.return_handovers
    ADD CONSTRAINT return_handovers_driver_id_fkey FOREIGN KEY (driver_id) REFERENCES public.drivers(driver_id) ON DELETE RESTRICT;


--
-- TOC entry 5767 (class 2606 OID 17702)
-- Name: return_handovers return_handovers_trip_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.return_handovers
    ADD CONSTRAINT return_handovers_trip_id_fkey FOREIGN KEY (trip_id) REFERENCES public.trips(trip_id) ON DELETE RESTRICT;


--
-- TOC entry 5758 (class 2606 OID 17566)
-- Name: route_plan_stops route_plan_stops_route_plan_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.route_plan_stops
    ADD CONSTRAINT route_plan_stops_route_plan_id_fkey FOREIGN KEY (route_plan_id) REFERENCES public.route_plans(route_plan_id) ON DELETE RESTRICT;


--
-- TOC entry 5759 (class 2606 OID 17571)
-- Name: route_plan_stops route_plan_stops_trip_stop_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.route_plan_stops
    ADD CONSTRAINT route_plan_stops_trip_stop_id_fkey FOREIGN KEY (trip_stop_id) REFERENCES public.trip_stops(trip_stop_id) ON DELETE RESTRICT;


--
-- TOC entry 5757 (class 2606 OID 17543)
-- Name: route_plans route_plans_trip_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.route_plans
    ADD CONSTRAINT route_plans_trip_id_fkey FOREIGN KEY (trip_id) REFERENCES public.trips(trip_id) ON DELETE RESTRICT;


--
-- TOC entry 5750 (class 2606 OID 17441)
-- Name: stop_cargo_results stop_cargo_results_cargo_lot_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.stop_cargo_results
    ADD CONSTRAINT stop_cargo_results_cargo_lot_id_fkey FOREIGN KEY (cargo_lot_id) REFERENCES public.cargo_lots(cargo_lot_id) ON DELETE RESTRICT;


--
-- TOC entry 5751 (class 2606 OID 17436)
-- Name: stop_cargo_results stop_cargo_results_trip_stop_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.stop_cargo_results
    ADD CONSTRAINT stop_cargo_results_trip_stop_id_fkey FOREIGN KEY (trip_stop_id) REFERENCES public.trip_stops(trip_stop_id) ON DELETE RESTRICT;


--
-- TOC entry 5724 (class 2606 OID 16831)
-- Name: transport_requests transport_requests_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.transport_requests
    ADD CONSTRAINT transport_requests_customer_id_fkey FOREIGN KEY (customer_id) REFERENCES public.customers(customer_id) ON DELETE RESTRICT;


--
-- TOC entry 5725 (class 2606 OID 16836)
-- Name: transport_requests transport_requests_parent_request_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.transport_requests
    ADD CONSTRAINT transport_requests_parent_request_id_fkey FOREIGN KEY (parent_request_id) REFERENCES public.transport_requests(request_id) ON DELETE RESTRICT;


--
-- TOC entry 5754 (class 2606 OID 17511)
-- Name: trip_assignments trip_assignments_assignment_offer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.trip_assignments
    ADD CONSTRAINT trip_assignments_assignment_offer_id_fkey FOREIGN KEY (assignment_offer_id) REFERENCES public.assignment_offers(assignment_offer_id) ON DELETE RESTRICT;


--
-- TOC entry 5755 (class 2606 OID 17506)
-- Name: trip_assignments trip_assignments_driver_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.trip_assignments
    ADD CONSTRAINT trip_assignments_driver_id_fkey FOREIGN KEY (driver_id) REFERENCES public.drivers(driver_id) ON DELETE RESTRICT;


--
-- TOC entry 5756 (class 2606 OID 17501)
-- Name: trip_assignments trip_assignments_trip_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.trip_assignments
    ADD CONSTRAINT trip_assignments_trip_id_fkey FOREIGN KEY (trip_id) REFERENCES public.trips(trip_id) ON DELETE RESTRICT;


--
-- TOC entry 5771 (class 2606 OID 17802)
-- Name: trip_expenses trip_expenses_trip_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.trip_expenses
    ADD CONSTRAINT trip_expenses_trip_id_fkey FOREIGN KEY (trip_id) REFERENCES public.trips(trip_id) ON DELETE RESTRICT;


--
-- TOC entry 5770 (class 2606 OID 17773)
-- Name: trip_reconciliations trip_reconciliations_trip_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.trip_reconciliations
    ADD CONSTRAINT trip_reconciliations_trip_id_fkey FOREIGN KEY (trip_id) REFERENCES public.trips(trip_id) ON DELETE RESTRICT;


--
-- TOC entry 5748 (class 2606 OID 17409)
-- Name: trip_stops trip_stops_request_stop_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.trip_stops
    ADD CONSTRAINT trip_stops_request_stop_id_fkey FOREIGN KEY (request_stop_id) REFERENCES public.request_stops(request_stop_id) ON DELETE RESTRICT;


--
-- TOC entry 5749 (class 2606 OID 17404)
-- Name: trip_stops trip_stops_trip_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.trip_stops
    ADD CONSTRAINT trip_stops_trip_id_fkey FOREIGN KEY (trip_id) REFERENCES public.trips(trip_id) ON DELETE RESTRICT;


--
-- TOC entry 5746 (class 2606 OID 17363)
-- Name: trips trips_current_driver_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.trips
    ADD CONSTRAINT trips_current_driver_id_fkey FOREIGN KEY (current_driver_id) REFERENCES public.drivers(driver_id) ON DELETE RESTRICT;


--
-- TOC entry 5747 (class 2606 OID 17358)
-- Name: trips trips_request_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.trips
    ADD CONSTRAINT trips_request_id_fkey FOREIGN KEY (request_id) REFERENCES public.transport_requests(request_id) ON DELETE RESTRICT;


--
-- TOC entry 5722 (class 2606 OID 16765)
-- Name: work_schedule_entries work_schedule_entries_driver_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.work_schedule_entries
    ADD CONSTRAINT work_schedule_entries_driver_id_fkey FOREIGN KEY (driver_id) REFERENCES public.drivers(driver_id) ON DELETE RESTRICT;


--
-- TOC entry 5723 (class 2606 OID 16760)
-- Name: work_schedule_entries work_schedule_entries_work_schedule_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.work_schedule_entries
    ADD CONSTRAINT work_schedule_entries_work_schedule_id_fkey FOREIGN KEY (work_schedule_id) REFERENCES public.work_schedules(work_schedule_id) ON DELETE RESTRICT;


-- Completed on 2026-10-03 18:05:02

--
-- PostgreSQL database dump complete
--

\unrestrict wySr7JuCiUqUmVdsz5YtMTByFqYPNZwCqb3hcn0jv3zRTBuGNCl8csMvi7axR8G

