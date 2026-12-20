CREATE OR REPLACE FUNCTION public.log33_assignment_guard() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
DECLARE
    r public.transport_requests%ROWTYPE;
    v_trip public.trips%ROWTYPE;
    v_agreement public.customer_framework_agreements%ROWTYPE;
    v_now timestamptz;
BEGIN
    SELECT req.*
    INTO r
    FROM public.transport_requests req
    JOIN public.trips t USING (request_id)
    WHERE t.trip_id = NEW.trip_id
    FOR SHARE OF req;

    IF NEW.is_current AND (r.status = 'CANCELLED' OR r.deleted_at IS NOT NULL) THEN
        RAISE EXCEPTION 'Hồ sơ đã hủy không được phân công';
    END IF;

    IF NEW.is_current
       AND r.request_type = 'REDELIVERY'
       AND EXISTS (
           SELECT 1
           FROM public.cargo_lots
           WHERE request_id = r.request_id
             AND supplement_source = 'WAREHOUSE_RETURN'
       ) THEN
        -- Serialize with LOG-33 reservation writers before reading the balance.
        PERFORM 1 FROM public.cargo_lots
        WHERE cargo_lot_id IN (
            SELECT origin_cargo_lot_id FROM public.cargo_lots
            WHERE request_id = r.request_id AND supplement_source = 'WAREHOUSE_RETURN'
        )
        ORDER BY cargo_lot_id FOR UPDATE;

        IF NOT public.log33_warehouse_manifest_ready(r.request_id) THEN
            RAISE EXCEPTION 'Nguồn Kho không còn đủ điều kiện phân công';
        END IF;
    END IF;

    IF NEW.is_current
       AND (TG_OP = 'INSERT' OR OLD.is_current IS NOT TRUE)
       AND r.request_type = 'NORMAL'
       AND r.framework_agreement_id IS NOT NULL THEN
        SELECT *
        INTO v_trip
        FROM public.trips
        WHERE trip_id = NEW.trip_id
        FOR SHARE;

        IF v_trip.current_driver_id IS NULL AND v_trip.actual_start_at IS NULL THEN
            SELECT *
            INTO v_agreement
            FROM public.customer_framework_agreements
            WHERE agreement_id = r.framework_agreement_id
            FOR SHARE;

            v_now := clock_timestamp();
            IF NOT FOUND
               OR r.approved_at IS NULL
               OR r.agreed_total_amount IS NULL
               OR r.agreed_total_amount <= 0
               OR v_agreement.customer_id IS DISTINCT FROM r.customer_id
               OR v_agreement.status IS DISTINCT FROM 'ACTIVE'
               OR v_now < v_agreement.effective_from
               OR v_now >= v_agreement.effective_to THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1051',
                    MESSAGE = 'Hợp đồng nguyên tắc không còn hiệu lực để phân công tài xế lần đầu.';
            END IF;
        END IF;
    END IF;

    RETURN NEW;
END;
$$;
