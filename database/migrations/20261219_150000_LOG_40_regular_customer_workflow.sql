-- LOG-40: Regular customer workflow (framework agreements, saved addresses, order templates,
-- fast-track approval & pricing freeze, request-targeted final payment, and acyclic lock guards).
-- Do not wrap this migration in BEGIN/COMMIT; DbUp manages the transaction.

-- 1. Customers: regular customer flag + lock-free guard against disabling while active agreement exists.
ALTER TABLE public.customers
    ADD COLUMN is_regular boolean NOT NULL DEFAULT false;

CREATE FUNCTION public.log40_customer_regular_guard() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
BEGIN
    IF OLD.is_regular IS TRUE AND NEW.is_regular IS FALSE THEN
        IF current_setting('transaction_isolation') <> 'read committed' THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1260',
                MESSAGE = 'Thay đổi trạng thái khách quen phải dùng READ COMMITTED.';
        END IF;

        IF EXISTS (
            SELECT 1
            FROM public.customer_framework_agreements a
            WHERE a.customer_id = NEW.customer_id
              AND a.status = 'ACTIVE'
        ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1401',
                MESSAGE = 'Không thể tắt trạng thái khách quen khi đang có hợp đồng nguyên tắc hiệu lực.';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;

CREATE TRIGGER trg_log40_customer_regular_guard
    BEFORE UPDATE OF is_regular ON public.customers
    FOR EACH ROW
    EXECUTE FUNCTION public.log40_customer_regular_guard();

-- 2. Framework agreements (Hợp đồng nguyên tắc)
CREATE TABLE public.customer_framework_agreements (
    agreement_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    agreement_number varchar(40) NOT NULL CONSTRAINT customer_framework_agreements_agreement_number_key UNIQUE,
    customer_id bigint NOT NULL CONSTRAINT customer_framework_agreements_customer_id_fkey
        REFERENCES public.customers(customer_id) ON DELETE RESTRICT,
    status varchar(20) NOT NULL DEFAULT 'DRAFT' CONSTRAINT customer_framework_agreements_status_check
        CHECK (status IN ('DRAFT', 'ACTIVE', 'SUSPENDED', 'EXPIRED', 'TERMINATED')),
    effective_from timestamptz NOT NULL,
    effective_to timestamptz NOT NULL,
    default_vehicle_type_id bigint NULL CONSTRAINT customer_framework_agreements_default_vehicle_type_id_fkey
        REFERENCES public.vehicle_types(vehicle_type_id) ON DELETE RESTRICT,
    terms_summary text NULL,
    activated_at timestamptz NULL,
    activated_by_account_id bigint NULL CONSTRAINT customer_framework_agreements_activated_by_account_id_fkey
        REFERENCES public.accounts(account_id) ON DELETE RESTRICT,
    status_reason text NULL,
    created_by_account_id bigint NULL CONSTRAINT customer_framework_agreements_created_by_account_id_fkey
        REFERENCES public.accounts(account_id) ON DELETE RESTRICT,
    row_version bigint NOT NULL DEFAULT 0 CONSTRAINT customer_framework_agreements_row_version_check
        CHECK (row_version >= 0),
    created_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP,
    CONSTRAINT ck_framework_agreement_window CHECK (effective_to > effective_from),
    CONSTRAINT ck_framework_agreement_status_reason
        CHECK (status NOT IN ('SUSPENDED', 'TERMINATED') OR COALESCE(length(btrim(status_reason)), 0) > 0),
    CONSTRAINT ck_framework_agreement_activation
        CHECK (status = 'DRAFT' OR (activated_at IS NOT NULL AND activated_by_account_id IS NOT NULL))
);

CREATE UNIQUE INDEX ux_framework_agreements_active_customer
    ON public.customer_framework_agreements(customer_id)
    WHERE status = 'ACTIVE';

CREATE INDEX ix_framework_agreements_customer_status
    ON public.customer_framework_agreements(customer_id, status, effective_to DESC);

CREATE TRIGGER trg_customer_framework_agreements_updated_at
    BEFORE UPDATE ON public.customer_framework_agreements
    FOR EACH ROW
    EXECUTE FUNCTION public.set_updated_at_and_version();

CREATE FUNCTION public.log40_framework_agreement_guard() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
DECLARE
    v_customer public.customers%ROWTYPE;
    v_now timestamptz;
BEGIN
    IF TG_OP = 'UPDATE' AND OLD.status <> 'DRAFT' THEN
        IF NEW.customer_id IS DISTINCT FROM OLD.customer_id
           OR NEW.agreement_number IS DISTINCT FROM OLD.agreement_number
           OR NEW.effective_from IS DISTINCT FROM OLD.effective_from
           OR NEW.activated_at IS DISTINCT FROM OLD.activated_at
           OR NEW.activated_by_account_id IS DISTINCT FROM OLD.activated_by_account_id THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1410',
                MESSAGE = 'Không được thay đổi thông tin định danh hoặc thời điểm hiệu lực gốc sau khi hợp đồng nguyên tắc rời trạng thái nháp.';
        END IF;

        IF NEW.status = 'DRAFT' THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1410',
                MESSAGE = 'Không được đưa hợp đồng nguyên tắc quay lại trạng thái nháp.';
        END IF;

        IF OLD.status IN ('EXPIRED', 'TERMINATED') AND NEW.status IS DISTINCT FROM OLD.status THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1410',
                MESSAGE = 'Hợp đồng nguyên tắc đã hết hạn hoặc chấm dứt không thể đổi trạng thái.';
        END IF;
    END IF;

    IF NEW.status = 'ACTIVE' THEN
        SELECT *
        INTO v_customer
        FROM public.customers
        WHERE customer_id = NEW.customer_id
        FOR SHARE;

        IF NOT FOUND
           OR NOT v_customer.is_active
           OR v_customer.email_verified_at IS NULL
           OR NOT v_customer.is_regular THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1403',
                MESSAGE = 'Khách hàng phải đang hoạt động, đã xác minh email và được gắn nhãn khách quen trước khi kích hoạt hợp đồng nguyên tắc.';
        END IF;

        IF TG_OP = 'INSERT' OR OLD.status IS DISTINCT FROM 'ACTIVE' THEN
            v_now := clock_timestamp();
            IF v_now >= NEW.effective_to THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1404',
                    MESSAGE = 'Hợp đồng nguyên tắc đã quá hạn hiệu lực; không thể kích hoạt hoặc khôi phục.';
            END IF;
        END IF;
    END IF;

    IF NEW.status = 'EXPIRED' AND (TG_OP = 'INSERT' OR OLD.status IS DISTINCT FROM 'EXPIRED') THEN
        v_now := clock_timestamp();
        IF NEW.effective_to > v_now THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1404',
                MESSAGE = 'Chỉ đánh dấu hết hạn khi đã đến hoặc vượt quá thời điểm kết thúc hiệu lực.';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;

CREATE TRIGGER trg_log40_framework_agreement_guard
    BEFORE INSERT OR UPDATE ON public.customer_framework_agreements
    FOR EACH ROW
    EXECUTE FUNCTION public.log40_framework_agreement_guard();

-- 3. Saved verified addresses for regular customers (map confirmation required)
CREATE TABLE public.customer_saved_addresses (
    saved_address_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    customer_id bigint NOT NULL CONSTRAINT customer_saved_addresses_customer_id_fkey
        REFERENCES public.customers(customer_id) ON DELETE RESTRICT,
    label varchar(120) NOT NULL CONSTRAINT customer_saved_addresses_label_check
        CHECK (length(btrim(label)) >= 2),
    default_stop_type varchar(20) NULL CONSTRAINT customer_saved_addresses_default_stop_type_check
        CHECK (default_stop_type IS NULL OR default_stop_type IN ('PICKUP', 'DELIVERY')),
    address varchar(500) NOT NULL CONSTRAINT customer_saved_addresses_address_check
        CHECK (length(btrim(address)) >= 5),
    latitude numeric(9,6) NOT NULL CONSTRAINT customer_saved_addresses_latitude_check
        CHECK (latitude >= -90 AND latitude <= 90),
    longitude numeric(9,6) NOT NULL CONSTRAINT customer_saved_addresses_longitude_check
        CHECK (longitude >= -180 AND longitude <= 180),
    location_confirmed_at timestamptz NOT NULL,
    contact_name varchar(150) NOT NULL CONSTRAINT customer_saved_addresses_contact_name_check
        CHECK (length(btrim(contact_name)) >= 2),
    contact_phone varchar(20) NOT NULL CONSTRAINT customer_saved_addresses_contact_phone_check
        CHECK (contact_phone ~ '^\+?[0-9]{9,15}$'),
    default_handling_provider varchar(20) NOT NULL CONSTRAINT customer_saved_addresses_default_handling_provider_check
        CHECK (default_handling_provider IN ('CUSTOMER', 'COMPANY')),
    note text NULL,
    is_active boolean NOT NULL DEFAULT true,
    created_by_account_id bigint NULL CONSTRAINT customer_saved_addresses_created_by_account_id_fkey
        REFERENCES public.accounts(account_id) ON DELETE RESTRICT,
    row_version bigint NOT NULL DEFAULT 0 CONSTRAINT customer_saved_addresses_row_version_check
        CHECK (row_version >= 0),
    created_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE UNIQUE INDEX ux_saved_addresses_customer_label
    ON public.customer_saved_addresses(customer_id, lower(btrim(label)))
    WHERE is_active = true;

CREATE INDEX ix_saved_addresses_customer_active
    ON public.customer_saved_addresses(customer_id, is_active);

CREATE TRIGGER trg_customer_saved_addresses_updated_at
    BEFORE UPDATE ON public.customer_saved_addresses
    FOR EACH ROW
    EXECUTE FUNCTION public.set_updated_at_and_version();

-- 4. Order templates (weight-only, zero volume_m3)
CREATE TABLE public.customer_order_templates (
    template_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    customer_id bigint NOT NULL CONSTRAINT customer_order_templates_customer_id_fkey
        REFERENCES public.customers(customer_id) ON DELETE RESTRICT,
    template_code varchar(40) NOT NULL CONSTRAINT customer_order_templates_template_code_key UNIQUE,
    template_name varchar(150) NOT NULL CONSTRAINT customer_order_templates_template_name_check
        CHECK (length(btrim(template_name)) >= 2),
    default_vehicle_type_id bigint NULL CONSTRAINT customer_order_templates_default_vehicle_type_id_fkey
        REFERENCES public.vehicle_types(vehicle_type_id) ON DELETE RESTRICT,
    use_framework_agreement_by_default boolean NOT NULL DEFAULT true,
    note text NULL,
    is_active boolean NOT NULL DEFAULT true,
    created_by_account_id bigint NULL CONSTRAINT customer_order_templates_created_by_account_id_fkey
        REFERENCES public.accounts(account_id) ON DELETE RESTRICT,
    row_version bigint NOT NULL DEFAULT 0 CONSTRAINT customer_order_templates_row_version_check
        CHECK (row_version >= 0),
    created_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE UNIQUE INDEX ux_order_templates_customer_name
    ON public.customer_order_templates(customer_id, lower(btrim(template_name)))
    WHERE is_active = true;

CREATE INDEX ix_order_templates_customer_active
    ON public.customer_order_templates(customer_id, is_active);

CREATE TRIGGER trg_customer_order_templates_updated_at
    BEFORE UPDATE ON public.customer_order_templates
    FOR EACH ROW
    EXECUTE FUNCTION public.set_updated_at_and_version();

CREATE TABLE public.customer_order_template_stops (
    template_stop_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    template_id bigint NOT NULL CONSTRAINT customer_order_template_stops_template_id_fkey
        REFERENCES public.customer_order_templates(template_id) ON DELETE CASCADE,
    saved_address_id bigint NULL CONSTRAINT customer_order_template_stops_saved_address_id_fkey
        REFERENCES public.customer_saved_addresses(saved_address_id) ON DELETE SET NULL,
    sequence_number integer NOT NULL CONSTRAINT customer_order_template_stops_sequence_number_check
        CHECK (sequence_number > 0),
    stop_type varchar(20) NOT NULL CONSTRAINT customer_order_template_stops_stop_type_check
        CHECK (stop_type IN ('PICKUP', 'DELIVERY')),
    address varchar(500) NOT NULL CONSTRAINT customer_order_template_stops_address_check
        CHECK (length(btrim(address)) >= 5),
    latitude numeric(9,6) NOT NULL CONSTRAINT customer_order_template_stops_latitude_check
        CHECK (latitude >= -90 AND latitude <= 90),
    longitude numeric(9,6) NOT NULL CONSTRAINT customer_order_template_stops_longitude_check
        CHECK (longitude >= -180 AND longitude <= 180),
    location_confirmed_at timestamptz NOT NULL,
    contact_name varchar(150) NOT NULL CONSTRAINT customer_order_template_stops_contact_name_check
        CHECK (length(btrim(contact_name)) >= 2),
    contact_phone varchar(20) NOT NULL CONSTRAINT customer_order_template_stops_contact_phone_check
        CHECK (contact_phone ~ '^\+?[0-9]{9,15}$'),
    handling_provider varchar(20) NOT NULL CONSTRAINT customer_order_template_stops_handling_provider_check
        CHECK (handling_provider IN ('CUSTOMER', 'COMPANY')),
    note text NULL,
    CONSTRAINT uq_template_stops_sequence UNIQUE (template_id, sequence_number),
    CONSTRAINT uq_template_stops_id_type UNIQUE (template_id, template_stop_id, stop_type)
);

CREATE TABLE public.customer_order_template_lots (
    template_lot_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    template_id bigint NOT NULL CONSTRAINT customer_order_template_lots_template_id_fkey
        REFERENCES public.customer_order_templates(template_id) ON DELETE CASCADE,
    pickup_template_stop_id bigint NOT NULL,
    pickup_stop_type varchar(20) NOT NULL DEFAULT 'PICKUP'
        CONSTRAINT ck_template_lot_pickup_type CHECK (pickup_stop_type = 'PICKUP'),
    delivery_template_stop_id bigint NOT NULL,
    delivery_stop_type varchar(20) NOT NULL DEFAULT 'DELIVERY'
        CONSTRAINT ck_template_lot_delivery_type CHECK (delivery_stop_type = 'DELIVERY'),
    cargo_name varchar(200) NOT NULL CONSTRAINT customer_order_template_lots_cargo_name_check
        CHECK (length(btrim(cargo_name)) >= 2),
    unit varchar(50) NOT NULL CONSTRAINT customer_order_template_lots_unit_check
        CHECK (length(btrim(unit)) >= 1),
    quantity numeric(14,3) NOT NULL CONSTRAINT customer_order_template_lots_quantity_check
        CHECK (quantity > 0),
    weight_kg numeric(14,3) NOT NULL CONSTRAINT customer_order_template_lots_weight_kg_check
        CHECK (weight_kg > 0),
    note text NULL,
    CONSTRAINT ck_template_lot_distinct_stops CHECK (pickup_template_stop_id <> delivery_template_stop_id),
    CONSTRAINT fk_template_lots_pickup_stop
        FOREIGN KEY (template_id, pickup_template_stop_id, pickup_stop_type)
        REFERENCES public.customer_order_template_stops(template_id, template_stop_id, stop_type)
        ON DELETE RESTRICT ON UPDATE RESTRICT,
    CONSTRAINT fk_template_lots_delivery_stop
        FOREIGN KEY (template_id, delivery_template_stop_id, delivery_stop_type)
        REFERENCES public.customer_order_template_stops(template_id, template_stop_id, stop_type)
        ON DELETE RESTRICT ON UPDATE RESTRICT
);

-- 5. Transport requests: framework agreement link and immutable frozen pricing snapshot.
ALTER TABLE public.transport_requests
    ADD COLUMN framework_agreement_id bigint NULL
        REFERENCES public.customer_framework_agreements(agreement_id) ON DELETE RESTRICT,
    ADD COLUMN source_template_id bigint NULL
        REFERENCES public.customer_order_templates(template_id) ON DELETE SET NULL,
    ADD COLUMN agreed_total_amount numeric(18,2) NULL,
    ADD COLUMN pricing_vehicle_type_id bigint NULL
        REFERENCES public.vehicle_types(vehicle_type_id) ON DELETE RESTRICT,
    ADD COLUMN framework_price_basis jsonb NULL,
    ADD COLUMN framework_priced_at timestamptz NULL,
    ADD CONSTRAINT ck_request_framework_normal
        CHECK (framework_agreement_id IS NULL OR (request_type = 'NORMAL' AND parent_request_id IS NULL)),
    ADD CONSTRAINT ck_request_framework_pricing_bundle
        CHECK (
            (agreed_total_amount IS NULL AND pricing_vehicle_type_id IS NULL AND framework_price_basis IS NULL AND framework_priced_at IS NULL)
            OR (
                framework_agreement_id IS NOT NULL
                AND agreed_total_amount IS NOT NULL
                AND agreed_total_amount > 0
                AND agreed_total_amount <> 'NaN'::numeric
                AND agreed_total_amount = trunc(agreed_total_amount)
                AND pricing_vehicle_type_id IS NOT NULL
                AND framework_price_basis IS NOT NULL
                AND jsonb_typeof(framework_price_basis) = 'object'
                AND framework_priced_at IS NOT NULL
            )
        );

CREATE INDEX ix_transport_requests_framework_agreement
    ON public.transport_requests(framework_agreement_id)
    WHERE framework_agreement_id IS NOT NULL;

CREATE FUNCTION public.log40_framework_request_guard() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
DECLARE
    v_agreement public.customer_framework_agreements%ROWTYPE;
    v_customer public.customers%ROWTYPE;
    v_now timestamptz;
BEGIN
    -- Path 3: Post-approval updates on a framework request.
    -- Freeze approval/pricing fields, and do not re-check agreement/customer activity so
    -- execution progression, completion, and settlement continue after expiry/suspension.
    IF TG_OP = 'UPDATE' AND OLD.approved_at IS NOT NULL THEN
        IF OLD.framework_agreement_id IS NOT NULL OR NEW.framework_agreement_id IS NOT NULL THEN
            IF NEW.approved_at IS DISTINCT FROM OLD.approved_at
               OR NEW.approved_by_account_id IS DISTINCT FROM OLD.approved_by_account_id
               OR NEW.customer_id IS DISTINCT FROM OLD.customer_id
               OR NEW.framework_agreement_id IS DISTINCT FROM OLD.framework_agreement_id
               OR NEW.agreed_total_amount IS DISTINCT FROM OLD.agreed_total_amount
               OR NEW.pricing_vehicle_type_id IS DISTINCT FROM OLD.pricing_vehicle_type_id
               OR NEW.framework_price_basis IS DISTINCT FROM OLD.framework_price_basis
               OR NEW.framework_priced_at IS DISTINCT FROM OLD.framework_priced_at THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1406',
                    MESSAGE = 'Không được thay đổi hoặc xóa thông tin duyệt và giá đã chốt của đơn theo hợp đồng nguyên tắc.';
            END IF;
        END IF;

        RETURN NEW;
    END IF;

    IF NEW.framework_agreement_id IS NULL THEN
        RETURN NEW;
    END IF;

    IF current_setting('transaction_isolation') <> 'read committed' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1260',
            MESSAGE = 'Thao tác đơn theo hợp đồng nguyên tắc phải dùng READ COMMITTED.';
    END IF;

    -- Mutual exclusion with per-order quotations and contracts (lock-free check while holding request row lock).
    IF EXISTS (
        SELECT 1
        FROM public.quotations q
        WHERE q.request_id = NEW.request_id
    ) OR EXISTS (
        SELECT 1
        FROM public.contracts c
        WHERE c.request_id = NEW.request_id
    ) THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1273',
            MESSAGE = 'Đơn hàng đã có báo giá hoặc hợp đồng lẻ; không thể áp dụng hợp đồng nguyên tắc.';
    END IF;

    -- Canonical lock order: transport_requests -> customer_framework_agreements -> customers.
    SELECT *
    INTO v_agreement
    FROM public.customer_framework_agreements
    WHERE agreement_id = NEW.framework_agreement_id
    FOR SHARE;

    IF NOT FOUND OR v_agreement.customer_id IS DISTINCT FROM NEW.customer_id THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1402',
            MESSAGE = 'Hợp đồng nguyên tắc không tồn tại hoặc không thuộc khách hàng của đơn hàng.';
    END IF;

    -- Path 1: INSERT must be unapproved and unpriced.
    IF TG_OP = 'INSERT' THEN
        IF NEW.status NOT IN ('DRAFT', 'PENDING_REVIEW')
           OR NEW.approved_at IS NOT NULL
           OR NEW.approved_by_account_id IS NOT NULL
           OR NEW.agreed_total_amount IS NOT NULL
           OR NEW.pricing_vehicle_type_id IS NOT NULL
           OR NEW.framework_price_basis IS NOT NULL
           OR NEW.framework_priced_at IS NOT NULL THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1405',
                MESSAGE = 'Đơn theo hợp đồng nguyên tắc phải được tạo ở trạng thái nháp hoặc chờ duyệt và chưa chốt giá.';
        END IF;

        SELECT *
        INTO v_customer
        FROM public.customers
        WHERE customer_id = NEW.customer_id
        FOR SHARE;

        IF NOT FOUND
           OR NOT v_customer.is_active
           OR v_customer.email_verified_at IS NULL
           OR NOT v_customer.is_regular THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1403',
                MESSAGE = 'Khách hàng phải đang hoạt động, đã xác minh email và là khách quen.';
        END IF;

        v_now := clock_timestamp();
        IF v_agreement.status IS DISTINCT FROM 'ACTIVE'
           OR v_now < v_agreement.effective_from
           OR v_now >= v_agreement.effective_to THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1404',
                MESSAGE = 'Hợp đồng nguyên tắc không còn hiệu lực.';
        END IF;

        RETURN NEW;
    END IF;

    -- Path 2a: UPDATE remaining unapproved.
    IF NEW.status IN ('DRAFT', 'PENDING_REVIEW', 'REJECTED', 'CANCELLED')
       AND NEW.approved_at IS NULL THEN
        IF NEW.agreed_total_amount IS NOT NULL
           OR NEW.pricing_vehicle_type_id IS NOT NULL
           OR NEW.framework_price_basis IS NOT NULL
           OR NEW.framework_priced_at IS NOT NULL THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1405',
                MESSAGE = 'Không được gắn thông tin chốt giá khi đơn chưa được duyệt.';
        END IF;

        IF NEW.framework_agreement_id IS DISTINCT FROM OLD.framework_agreement_id
           OR NEW.customer_id IS DISTINCT FROM OLD.customer_id
           OR NEW.status = 'PENDING_REVIEW' THEN
            SELECT *
            INTO v_customer
            FROM public.customers
            WHERE customer_id = NEW.customer_id
            FOR SHARE;

            IF NOT FOUND
               OR NOT v_customer.is_active
               OR v_customer.email_verified_at IS NULL
               OR NOT v_customer.is_regular THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1403',
                    MESSAGE = 'Khách hàng phải đang hoạt động, đã xác minh email và là khách quen.';
            END IF;

            v_now := clock_timestamp();
            IF v_agreement.status IS DISTINCT FROM 'ACTIVE'
               OR v_now < v_agreement.effective_from
               OR v_now >= v_agreement.effective_to THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1404',
                    MESSAGE = 'Hợp đồng nguyên tắc không còn hiệu lực.';
            END IF;
        END IF;

        RETURN NEW;
    END IF;

    -- Path 2b: Initial approval transition strictly requires PENDING_REVIEW -> READY_FOR_DISPATCH.
    IF OLD.status IS DISTINCT FROM 'PENDING_REVIEW'
       OR NEW.status IS DISTINCT FROM 'READY_FOR_DISPATCH' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1405',
            MESSAGE = 'Đơn theo hợp đồng nguyên tắc chỉ được duyệt từ PENDING_REVIEW sang READY_FOR_DISPATCH.';
    END IF;

    IF NEW.approved_at IS NULL
       OR NEW.approved_by_account_id IS NULL
       OR NEW.agreed_total_amount IS NULL
       OR NEW.agreed_total_amount <= 0
       OR NEW.agreed_total_amount = 'NaN'::numeric
       OR NEW.agreed_total_amount <> trunc(NEW.agreed_total_amount)
       OR NEW.pricing_vehicle_type_id IS NULL
       OR NEW.framework_price_basis IS NULL
       OR jsonb_typeof(NEW.framework_price_basis) <> 'object'
       OR NEW.framework_priced_at IS NULL THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1405',
            MESSAGE = 'Duyệt đơn theo hợp đồng nguyên tắc bắt buộc có người duyệt, thời điểm duyệt và giá nguyên VND hữu hạn đã cố định.';
    END IF;

    SELECT *
    INTO v_customer
    FROM public.customers
    WHERE customer_id = NEW.customer_id
    FOR SHARE;

    IF NOT FOUND
       OR NOT v_customer.is_active
       OR v_customer.email_verified_at IS NULL
       OR NOT v_customer.is_regular THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1403',
            MESSAGE = 'Khách hàng phải đang hoạt động, đã xác minh email và là khách quen khi duyệt đơn.';
    END IF;

    v_now := clock_timestamp();
    IF v_agreement.status IS DISTINCT FROM 'ACTIVE'
       OR v_now < v_agreement.effective_from
       OR v_now >= v_agreement.effective_to THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1404',
            MESSAGE = 'Hợp đồng nguyên tắc không còn hiệu lực tại thời điểm duyệt đơn.';
    END IF;

    RETURN NEW;
END;
$$;

CREATE TRIGGER trg_log40_framework_request_guard
    BEFORE INSERT OR UPDATE ON public.transport_requests
    FOR EACH ROW
    EXECUTE FUNCTION public.log40_framework_request_guard();

-- 6. Mutual exclusion on quotations and contracts inserts/updates.
CREATE OR REPLACE FUNCTION public.validate_original_financial_request() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_type text;
    v_parent bigint;
    v_status text;
    v_deleted_at timestamptz;
    v_framework_agreement_id bigint;
BEGIN
    SELECT request_type, parent_request_id, status, deleted_at, framework_agreement_id
    INTO v_type, v_parent, v_status, v_deleted_at, v_framework_agreement_id
    FROM public.transport_requests
    WHERE request_id = NEW.request_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1270',
            MESSAGE = 'Không tìm thấy yêu cầu của báo giá/hợp đồng.';
    END IF;

    IF v_deleted_at IS NOT NULL THEN
        RAISE EXCEPTION 'REQUEST_DELETED: Không được ghi báo giá/hợp đồng của yêu cầu đã xóa mềm.';
    END IF;

    IF v_type IS DISTINCT FROM 'NORMAL'
       OR v_parent IS NOT NULL THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1271',
            MESSAGE = 'Yêu cầu bổ sung dùng hợp đồng gốc; không lập báo giá hoặc hợp đồng riêng.';
    END IF;

    IF v_framework_agreement_id IS NOT NULL THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1273',
            MESSAGE = 'Đơn hàng đang áp dụng hợp đồng nguyên tắc; không lập báo giá hoặc hợp đồng lẻ.';
    END IF;

    IF TG_TABLE_NAME = 'contracts' THEN
        IF NEW.accepted_at IS NOT NULL
           AND v_status = 'CANCELLED' THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1272',
                MESSAGE = 'Không được ghi nhận chấp thuận hợp đồng cho yêu cầu đã hủy.';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;

-- 7. Payment transactions and final payment emails: XOR contract_id vs request_id.
ALTER TABLE public.payment_transactions
    ALTER COLUMN contract_id DROP NOT NULL,
    ADD COLUMN request_id bigint NULL
        REFERENCES public.transport_requests(request_id) ON DELETE RESTRICT,
    ADD CONSTRAINT ck_payment_target_xor
        CHECK (
            (contract_id IS NOT NULL AND request_id IS NULL)
            OR (contract_id IS NULL AND request_id IS NOT NULL AND purpose = 'FINAL_PAYMENT')
        );

CREATE UNIQUE INDEX ux_payment_request_one_exact_success
    ON public.payment_transactions(request_id, purpose)
    WHERE request_id IS NOT NULL AND status = 'SUCCESS' AND amount_comparison_status = 'EXACT';

CREATE UNIQUE INDEX uq_final_pending_request
    ON public.payment_transactions(request_id)
    WHERE request_id IS NOT NULL AND purpose = 'FINAL_PAYMENT' AND status = 'PENDING';

CREATE INDEX ix_payments_request
    ON public.payment_transactions(request_id, purpose, status)
    WHERE request_id IS NOT NULL;

CREATE FUNCTION public.log40_protect_paid_payment_delete() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
BEGIN
    IF OLD.request_id IS NOT NULL AND OLD.status = 'SUCCESS' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1043',
            MESSAGE = 'Không được xóa giao dịch thanh toán đã thành công.';
    END IF;

    RETURN OLD;
END;
$$;

CREATE TRIGGER trg_log40_protect_paid_payment_delete
    BEFORE DELETE ON public.payment_transactions
    FOR EACH ROW
    EXECUTE FUNCTION public.log40_protect_paid_payment_delete();

ALTER TABLE public.final_payment_emails
    ALTER COLUMN contract_id DROP NOT NULL,
    ADD COLUMN request_id bigint NULL
        REFERENCES public.transport_requests(request_id) ON DELETE RESTRICT,
    ADD CONSTRAINT ck_final_payment_email_target_xor
        CHECK (
            (contract_id IS NOT NULL AND request_id IS NULL)
            OR (contract_id IS NULL AND request_id IS NOT NULL)
        );

CREATE INDEX ix_final_payment_emails_request
    ON public.final_payment_emails(request_id, id)
    WHERE request_id IS NOT NULL;

-- 8. Late cancellation cutoff for framework orders once dispatched/in-flight or having non-cancelled trips.
CREATE OR REPLACE FUNCTION public.prevent_late_request_cancellation() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
DECLARE
    v_request_id bigint;
    v_parent_id bigint;
    v_visited bigint[] := ARRAY[]::bigint[];
    v_framework_id bigint;
    v_status text;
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

        IF OLD.status = 'DRAFT' AND NEW.request_type = 'REDELIVERY'
           AND EXISTS(SELECT 1 FROM public.cargo_lots WHERE request_id = NEW.request_id)
           AND NOT EXISTS(SELECT 1 FROM public.cargo_lots WHERE request_id = NEW.request_id AND supplement_source IS DISTINCT FROM 'UNCOLLECTED')
           AND EXISTS(SELECT 1 FROM public.trips WHERE request_id = NEW.parent_request_id AND status = 'FAILED')
           AND NOT EXISTS(SELECT 1 FROM public.contracts WHERE request_id = NEW.request_id AND accepted_at IS NOT NULL)
           AND NOT EXISTS(SELECT 1 FROM public.trips t WHERE t.request_id = NEW.request_id AND (t.actual_start_at IS NOT NULL OR EXISTS(SELECT 1 FROM public.trip_assignments a WHERE a.trip_id = t.trip_id AND (a.is_current OR a.started_at IS NOT NULL))))
        THEN
            RETURN NEW;
        END IF;

        IF NEW.request_type = 'REDELIVERY'
           AND EXISTS(SELECT 1 FROM public.cargo_lots WHERE request_id = NEW.request_id)
           AND NOT EXISTS(SELECT 1 FROM public.cargo_lots WHERE request_id = NEW.request_id AND supplement_source IS DISTINCT FROM 'WAREHOUSE_RETURN')
           AND NOT EXISTS(SELECT 1 FROM public.contracts WHERE request_id = NEW.request_id AND accepted_at IS NOT NULL)
           AND NOT EXISTS(SELECT 1 FROM public.trips t WHERE t.request_id = NEW.request_id AND (t.actual_start_at IS NOT NULL OR EXISTS(SELECT 1 FROM public.trip_assignments a WHERE a.trip_id = t.trip_id AND (a.is_current OR a.started_at IS NOT NULL))))
        THEN
            RETURN NEW;
        END IF;

        v_request_id := NEW.request_id;

        LOOP
            IF v_request_id = ANY(v_visited) THEN
                RAISE EXCEPTION 'Liên kết yêu cầu cha bị vòng lặp.';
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
                    MESSAGE = 'Không được hủy sau khi khách chấp thuận hợp đồng.';
            END IF;

            IF v_request_id = NEW.request_id THEN
                v_parent_id := NEW.parent_request_id;
                v_framework_id := NEW.framework_agreement_id;
                v_status := OLD.status;
            ELSE
                SELECT parent_request_id, framework_agreement_id, status
                INTO v_parent_id, v_framework_id, v_status
                FROM public.transport_requests
                WHERE request_id = v_request_id;

                IF NOT FOUND THEN
                    RAISE EXCEPTION 'Không tìm thấy yêu cầu cha.';
                END IF;
            END IF;

            IF v_framework_id IS NOT NULL
               AND (
                   v_status IN ('DISPATCHED', 'IN_PROGRESS', 'COMPLETED', 'CLOSED')
                   OR EXISTS (
                       SELECT 1
                       FROM public.trips t
                       WHERE t.request_id = v_request_id
                         AND t.status <> 'CANCELLED'
                   )
               ) THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1010',
                    MESSAGE = 'Không được hủy đơn theo hợp đồng nguyên tắc đã tạo chuyến hoặc đang thực hiện.';
            END IF;

            EXIT WHEN v_parent_id IS NULL;
            v_request_id := v_parent_id;
        END LOOP;
    END IF;

    RETURN NEW;
END;
$$;

-- 9. Fulfillment evidence: add framework agreement settlement projection without altering standard basis hash.
CREATE OR REPLACE FUNCTION public.log33_fulfillment_evidence(p_requests bigint[]) RETURNS TABLE(request_id bigint, payload jsonb)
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
  'frameworkAgreementId',fa.agreement_id,'frameworkAgreementNumber',fa.agreement_number,'agreedTotalAmount',root.agreed_total_amount,
  'frameworkSettlementReady',COALESCE(
   root.framework_agreement_id IS NOT NULL
   AND root.approved_at IS NOT NULL
   AND root.agreed_total_amount IS NOT NULL
   AND root.agreed_total_amount > 0
   AND fa.agreement_id IS NOT NULL
   AND fa.customer_id = root.customer_id
   AND fa.status <> 'DRAFT'
   AND NOT EXISTS (SELECT 1 FROM public.contracts c WHERE c.request_id = r.root_id),
   false),
  'evaluatedAt',statement_timestamp(),'basis',md5(COALESCE(b.revision,'')||COALESCE(rl.items::text,'')||COALESCE(sl.items::text,'')
   ||COALESCE(i.issues::text,'')||COALESCE(ct.contract_id::text,'')||COALESCE(ct.row_version::text,'')
   ||COALESCE(fa.agreement_id::text,'')||COALESCE(root.agreed_total_amount::text,'')))
 FROM selected s JOIN resolved r ON r.selected_id=s.request_id LEFT JOIN public.transport_requests root ON root.request_id=r.root_id
 LEFT JOIN line_summary rl ON rl.scope_id=r.root_id LEFT JOIN line_summary sl ON sl.scope_id=s.request_id
 LEFT JOIN operations ro ON ro.scope_id=r.root_id LEFT JOIN operations so ON so.scope_id=s.request_id
 LEFT JOIN family_issues i ON i.root_id=r.root_id LEFT JOIN execution_json e ON e.root_id=r.root_id
 LEFT JOIN basis b ON b.root_id=r.root_id LEFT JOIN public.current_contracts cc ON cc.request_id=r.root_id
 LEFT JOIN public.contracts ct ON ct.contract_id=cc.contract_id
 LEFT JOIN public.customer_framework_agreements fa ON fa.agreement_id=root.framework_agreement_id
$$;

-- 10. Request fulfillment guard: keep all outer CLOSED checks wrapping contract OR framework settlement branches.
CREATE OR REPLACE FUNCTION public.log33_request_fulfillment_guard() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    data jsonb;
    v_contract_id bigint;
    total numeric;
    paid numeric;
BEGIN
    IF NEW.status IS NOT DISTINCT FROM OLD.status THEN RETURN NEW; END IF;
    IF OLD.status = 'CLOSED' THEN
        RAISE EXCEPTION USING ERRCODE = 'P1240', MESSAGE = 'Không mở lại hồ sơ đã đóng bằng thay đổi trạng thái vận chuyển.';
    END IF;
    IF OLD.status IN ('IN_PROGRESS', 'COMPLETED')
       AND NEW.status IN ('DRAFT', 'PENDING_REVIEW', 'APPROVED', 'REJECTED', 'READY_FOR_DISPATCH', 'DISPATCHED') THEN
        RAISE EXCEPTION USING ERRCODE = 'P1240', MESSAGE = 'Không lùi trạng thái điều phối sau khi đã thực hiện.';
    END IF;
    IF NEW.status IN ('DISPATCHED', 'IN_PROGRESS', 'COMPLETED', 'CLOSED')
       OR (OLD.status = 'DISPATCHED' AND NEW.status = 'READY_FOR_DISPATCH') THEN
        SELECT payload INTO data FROM public.log33_fulfillment(ARRAY[NEW.request_id]);
        IF NEW.status = 'DISPATCHED' AND (
            NOT COALESCE((data->>'scopeDispatched')::boolean, false)
            OR COALESCE((data->>'scopeStarted')::boolean, false)
            OR jsonb_array_length(data->'issues') > 0
        ) THEN
            RAISE EXCEPTION USING ERRCODE = 'P1240', MESSAGE = 'Chưa có phân công hiện hành hợp lệ trước khởi hành.';
        END IF;
        IF OLD.status = 'DISPATCHED' AND NEW.status = 'READY_FOR_DISPATCH' AND (
            COALESCE((data->>'scopeDispatched')::boolean, false)
            OR COALESCE((data->>'scopeStarted')::boolean, false)
            OR jsonb_array_length(data->'issues') > 0
        ) THEN
            RAISE EXCEPTION USING ERRCODE = 'P1240', MESSAGE = 'Vẫn có phân công, tác nghiệp hoặc căn cứ cần đối chiếu; không lùi về sẵn sàng.';
        END IF;
        IF NEW.status IN ('IN_PROGRESS', 'COMPLETED', 'CLOSED') AND (
            NOT COALESCE((data->>'scopeStarted')::boolean, false)
            OR (NEW.status IN ('COMPLETED', 'CLOSED') AND (
                NOT COALESCE((data->>'scopeObligationsComplete')::boolean, false)
                OR NOT COALESCE((data->>'scopeTripsCompleted')::boolean, false)
                OR jsonb_array_length(data->'issues') > 0
            ))
        ) THEN
            RAISE EXCEPTION USING ERRCODE = 'P1240', MESSAGE = 'Chưa đủ căn cứ nghĩa vụ hàng và hoàn tất vận hành.';
        END IF;
        IF NEW.status = 'CLOSED' THEN
            IF OLD.status <> 'COMPLETED' OR (data->>'rootRequestId')::bigint IS DISTINCT FROM NEW.request_id THEN
                RAISE EXCEPTION USING ERRCODE = 'P1240', MESSAGE = 'Chỉ đóng yêu cầu gốc đã hoàn thành với chứng cứ hợp lệ.';
            END IF;

            IF COALESCE((data->>'currentContractActive')::boolean, false) THEN
                v_contract_id := (data->>'currentContractId')::bigint;
                SELECT c.total_amount INTO total FROM public.contracts c WHERE c.contract_id = v_contract_id FOR UPDATE;
                SELECT COALESCE(sum(p.paid_amount), 0) INTO paid
                FROM public.payment_transactions p
                WHERE p.contract_id = v_contract_id
                  AND p.status = 'SUCCESS'
                  AND p.amount_comparison_status = 'EXACT'
                  AND p.paid_amount = p.expected_amount
                  AND p.paid_amount > 0
                  AND p.paid_at IS NOT NULL
                  AND ((p.provider = 'MANUAL' AND p.confirmed_by_account_id IS NOT NULL)
                       OR NULLIF(trim(p.provider_reference), '') IS NOT NULL);
            ELSIF COALESCE((data->>'frameworkSettlementReady')::boolean, false) THEN
                total := NEW.agreed_total_amount;
                SELECT COALESCE(sum(p.paid_amount), 0) INTO paid
                FROM public.payment_transactions p
                WHERE p.request_id = NEW.request_id
                  AND p.status = 'SUCCESS'
                  AND p.amount_comparison_status = 'EXACT'
                  AND p.paid_amount = p.expected_amount
                  AND p.paid_amount > 0
                  AND p.paid_at IS NOT NULL
                  AND ((p.provider = 'MANUAL' AND p.confirmed_by_account_id IS NOT NULL)
                       OR NULLIF(trim(p.provider_reference), '') IS NOT NULL);
            ELSE
                RAISE EXCEPTION USING ERRCODE = 'P1240', MESSAGE = 'Chỉ đóng yêu cầu gốc đã hoàn thành với hợp đồng hiện hành hoặc hợp đồng nguyên tắc hợp lệ.';
            END IF;

            IF total IS NULL OR total <= 0 OR paid < total THEN
                RAISE EXCEPTION USING ERRCODE = 'P1240', MESSAGE = 'Chưa xác nhận đủ thực thu hợp lệ; không được đóng yêu cầu.';
            END IF;
        END IF;
    END IF;
    RETURN NEW;
END $$;

-- 11. Payment business rules: preserve SUCCESS immutability before target split + request-targeted gates.
CREATE OR REPLACE FUNCTION public.validate_payment_business_rules() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
DECLARE
    v_deposit numeric(18,2);
    v_remaining numeric(18,2);
    v_expected numeric(18,2);
    v_request public.transport_requests%ROWTYPE;
    v_data jsonb;
BEGIN
    IF TG_OP = 'UPDATE' THEN
        IF OLD.contract_id IS DISTINCT FROM NEW.contract_id
           OR OLD.request_id IS DISTINCT FROM NEW.request_id THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1043',
                MESSAGE = 'Không được thay đổi đối tượng hợp đồng hoặc yêu cầu của giao dịch thanh toán.';
        END IF;

        IF OLD.status = 'SUCCESS' THEN
            IF NEW.contract_id IS DISTINCT FROM OLD.contract_id
               OR NEW.request_id IS DISTINCT FROM OLD.request_id
               OR NEW.purpose IS DISTINCT FROM OLD.purpose
               OR NEW.provider IS DISTINCT FROM OLD.provider
               OR NEW.status IS DISTINCT FROM OLD.status
               OR NEW.expected_amount IS DISTINCT FROM OLD.expected_amount
               OR NEW.paid_amount IS DISTINCT FROM OLD.paid_amount
               OR NEW.provider_reference IS DISTINCT FROM OLD.provider_reference
               OR NEW.paid_at IS DISTINCT FROM OLD.paid_at
               OR NEW.confirmed_by_account_id IS DISTINCT FROM OLD.confirmed_by_account_id
               OR NEW.collection_requested_by IS DISTINCT FROM OLD.collection_requested_by
               OR NEW.command_id IS DISTINCT FROM OLD.command_id THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1043',
                    MESSAGE = 'Không được thay đổi dữ liệu thanh toán đã thành công.';
            END IF;
        END IF;
    END IF;

    IF NEW.contract_id IS NOT NULL THEN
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
                SELECT c.total_amount - COALESCE((
                    SELECT sum(p.paid_amount)
                    FROM public.payment_transactions p
                    WHERE p.contract_id = c.contract_id
                      AND p.payment_transaction_id IS DISTINCT FROM NEW.payment_transaction_id
                      AND p.status = 'SUCCESS'
                      AND p.amount_comparison_status = 'EXACT'
                      AND p.paid_amount = p.expected_amount
                      AND p.paid_at IS NOT NULL
                      AND p.paid_amount > 0
                      AND (p.provider = 'MANUAL' OR NULLIF(trim(p.provider_reference), '') IS NOT NULL)
                ), 0)
                INTO v_expected
                FROM public.contracts c
                WHERE c.contract_id = NEW.contract_id;
            ELSE
                RAISE EXCEPTION USING
                    ERRCODE = 'P1040',
                    MESSAGE = 'Phạm vi hiện tại chỉ có cọc và thanh toán phần còn lại.';
        END CASE;
    ELSE
        IF NEW.purpose IS DISTINCT FROM 'FINAL_PAYMENT' THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1040',
                MESSAGE = 'Đơn theo hợp đồng nguyên tắc chỉ phát sinh thanh toán cuối.';
        END IF;

        IF TG_OP = 'INSERT' THEN
            SELECT *
            INTO v_request
            FROM public.transport_requests
            WHERE request_id = NEW.request_id
            FOR UPDATE;
        ELSE
            SELECT *
            INTO v_request
            FROM public.transport_requests
            WHERE request_id = NEW.request_id
            FOR UPDATE NOWAIT;
        END IF;

        IF NOT FOUND
           OR v_request.deleted_at IS NOT NULL
           OR v_request.request_type IS DISTINCT FROM 'NORMAL'
           OR v_request.parent_request_id IS NOT NULL
           OR v_request.framework_agreement_id IS NULL
           OR v_request.approved_at IS NULL
           OR v_request.agreed_total_amount IS NULL
           OR v_request.agreed_total_amount <= 0 THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1044',
                MESSAGE = 'Không tìm thấy đơn hàng gốc theo hợp đồng nguyên tắc hợp lệ để thu tiền.';
        END IF;

        IF TG_OP = 'UPDATE'
           AND OLD.status = 'PENDING'
           AND NEW.status IN ('FAILED', 'EXPIRED')
           AND NEW.provider = 'VNPAY_SANDBOX'
           AND OLD.provider = 'VNPAY_SANDBOX'
           AND NEW.expected_amount IS NOT DISTINCT FROM OLD.expected_amount THEN
            NEW.amount_comparison_status := NULL;
            RETURN NEW;
        END IF;

        IF TG_OP = 'INSERT' OR NEW.status = 'SUCCESS' THEN
            SELECT payload INTO v_data FROM public.log33_fulfillment(ARRAY[NEW.request_id]);
            IF v_request.status IS DISTINCT FROM 'COMPLETED'
               OR (v_data->>'rootRequestId')::bigint IS DISTINCT FROM NEW.request_id
               OR NOT COALESCE((v_data->>'frameworkSettlementReady')::boolean, false)
               OR NOT COALESCE((v_data->>'rootStarted')::boolean, false)
               OR NOT COALESCE((v_data->>'rootObligationsComplete')::boolean, false)
               OR NOT COALESCE((v_data->>'rootTripsCompleted')::boolean, false)
               OR jsonb_array_length(v_data->'issues') > 0 THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1044',
                    MESSAGE = 'Chỉ ghi nhận thanh toán cuối khi đơn theo hợp đồng nguyên tắc đã hoàn tất vận hành.';
            END IF;
        END IF;

        IF NEW.provider = 'MANUAL'
           AND NEW.status = 'SUCCESS'
           AND EXISTS (
               SELECT 1
               FROM public.payment_transactions p
               WHERE p.request_id = NEW.request_id
                 AND p.payment_transaction_id IS DISTINCT FROM NEW.payment_transaction_id
                 AND p.purpose = 'FINAL_PAYMENT'
                 AND p.status = 'PENDING'
           ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1044',
                MESSAGE = 'Còn giao dịch thanh toán đang chờ xử lý; phải đối chiếu trước khi ghi nhận thu tiền thủ công.';
        END IF;

        SELECT v_request.agreed_total_amount - COALESCE((
            SELECT sum(p.paid_amount)
            FROM public.payment_transactions p
            WHERE p.request_id = NEW.request_id
              AND p.payment_transaction_id IS DISTINCT FROM NEW.payment_transaction_id
              AND p.status = 'SUCCESS'
              AND p.amount_comparison_status = 'EXACT'
              AND p.paid_amount = p.expected_amount
              AND p.paid_at IS NOT NULL
              AND p.paid_amount > 0
              AND ((p.provider = 'MANUAL' AND p.confirmed_by_account_id IS NOT NULL)
                   OR NULLIF(trim(p.provider_reference), '') IS NOT NULL)
        ), 0)
        INTO v_expected;

        IF v_expected IS NULL OR v_expected <= 0 THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1041',
                MESSAGE = 'Không còn số dư hợp lệ để yêu cầu thanh toán.';
        END IF;
    END IF;

    IF NEW.expected_amount IS DISTINCT FROM v_expected THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1041',
            MESSAGE = 'Số tiền yêu cầu thanh toán phải khớp hợp đồng.';
    END IF;

    IF NEW.status = 'SUCCESS' THEN
        IF NEW.paid_amount IS DISTINCT FROM NEW.expected_amount THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1042',
                MESSAGE = 'Chỉ ghi thành công khi số tiền nhận đúng số tiền yêu cầu.';
        END IF;

        IF NEW.paid_at IS NULL
           OR (NEW.provider <> 'MANUAL' AND NULLIF(trim(NEW.provider_reference), '') IS NULL) THEN
            RAISE EXCEPTION 'Thanh toán thành công phải có thời điểm và mã giao dịch.';
        END IF;

        NEW.amount_comparison_status := 'EXACT';
    ELSE
        NEW.amount_comparison_status := NULL;
    END IF;

    RETURN NEW;
END;
$$;

-- 12. Trip creation dispatch gates (preserve standard contract+deposit gate and authorize framework roots).
CREATE OR REPLACE FUNCTION public.validate_trip_dispatch_gate() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
DECLARE
    v_request public.transport_requests%ROWTYPE;
    v_ancestor public.transport_requests%ROWTYPE;
    v_root public.transport_requests%ROWTYPE;
    v_agreement public.customer_framework_agreements%ROWTYPE;
    v_root_id bigint;
    v_next_id bigint;
    v_seen bigint[];
    v_now timestamptz;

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

    IF NOT EXISTS (
        SELECT 1
        FROM public.transport_requests
        WHERE request_id = NEW.request_id
    ) THEN
        RAISE EXCEPTION 'Không tìm thấy yêu cầu vận chuyển.';
    END IF;

    -- Lock root and request family in canonical order before locking child request.
    PERFORM public.log33_lock_fulfillment(NEW.request_id);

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
            MESSAGE = 'Tạo chuyến trước, phân công Driver qua đề nghị đã chấp thuận.';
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
        v_root := v_request;

    ELSIF v_request.request_type = 'REDELIVERY' THEN
        IF v_request.parent_request_id IS NULL THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1262',
                MESSAGE = 'Yêu cầu bổ sung phải có yêu cầu cha.';
        END IF;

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

            IF v_ancestor.customer_id IS DISTINCT FROM v_request.customer_id THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1263',
                    MESSAGE = 'Chuỗi bổ sung phải thuộc cùng khách hàng.';
            END IF;

            IF v_ancestor.request_type = 'NORMAL'
               AND v_ancestor.parent_request_id IS NULL THEN
                v_root_id := v_ancestor.request_id;
                v_root := v_ancestor;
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
                  OR o.request_id IS DISTINCT FROM v_request.parent_request_id
                  OR c.unit IS DISTINCT FROM o.unit
                  OR c.supplement_source IS NULL
                  OR c.supplement_source NOT IN ('UNCOLLECTED', 'WAREHOUSE_RETURN')
                  OR (c.supplement_source = 'UNCOLLECTED' AND c.supplier_stock_confirmed_at IS NULL)
              )
        ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1264',
                MESSAGE = 'Lô bổ sung sai nguồn, sai đơn vị hoặc chưa xác nhận hàng còn tại nhà cung cấp.';
        END IF;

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
                IF NOT EXISTS (SELECT 1 FROM public.trips WHERE trip_id = v_source_trip AND status = 'FAILED') THEN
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
                                AND s.status IN ('COMPLETED', 'PARTIAL', 'FAILED')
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
             AND owner_request.deleted_at IS NULL
             AND owner_request.status <> 'CANCELLED'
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

    IF v_root.framework_agreement_id IS NOT NULL THEN
        SELECT *
        INTO v_agreement
        FROM public.customer_framework_agreements
        WHERE agreement_id = v_root.framework_agreement_id
        FOR SHARE;

        IF NOT FOUND
           OR v_root.approved_at IS NULL
           OR v_root.agreed_total_amount IS NULL
           OR v_root.agreed_total_amount <= 0
           OR v_agreement.customer_id IS DISTINCT FROM v_root.customer_id THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1051',
                MESSAGE = 'Đơn theo hợp đồng nguyên tắc chưa có căn cứ duyệt và giá hợp lệ.';
        END IF;

        IF NEW.request_id = v_root_id THEN
            v_now := clock_timestamp();
            IF v_agreement.status IS DISTINCT FROM 'ACTIVE'
               OR v_now < v_agreement.effective_from
               OR v_now >= v_agreement.effective_to THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1051',
                    MESSAGE = 'Hợp đồng nguyên tắc không còn hiệu lực để tạo chuyến đầu tiên.';
            END IF;
        ELSE
            IF v_agreement.status = 'DRAFT' THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1051',
                    MESSAGE = 'Hợp đồng nguyên tắc ở trạng thái nháp không hợp lệ cho giao bổ sung.';
            END IF;
        END IF;
    ELSIF NOT EXISTS (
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
            MESSAGE = 'Cần hợp đồng gốc đã chấp thuận và cọc thành công hợp lệ.';
    END IF;

    RETURN NEW;
END;
$$;

CREATE OR REPLACE FUNCTION public.kan58_guard_current_deposit_trip() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
DECLARE
    v_root public.transport_requests%ROWTYPE;
    v_agreement public.customer_framework_agreements%ROWTYPE;
    v_now timestamptz;
BEGIN
    WITH RECURSIVE ancestry AS (
        SELECT r.request_id, r.parent_request_id, r.request_type,
               ARRAY[r.request_id]::bigint[] AS path
        FROM public.transport_requests r
        WHERE r.request_id = NEW.request_id
        UNION ALL
        SELECT parent.request_id, parent.parent_request_id, parent.request_type,
               ancestry.path || parent.request_id
        FROM ancestry
        JOIN public.transport_requests parent
          ON parent.request_id = ancestry.parent_request_id
        WHERE NOT parent.request_id = ANY(ancestry.path)
    )
    SELECT tr.*
    INTO v_root
    FROM ancestry root
    JOIN public.transport_requests tr ON tr.request_id = root.request_id
    WHERE root.request_type = 'NORMAL' AND root.parent_request_id IS NULL
    LIMIT 1;

    IF v_root.request_id IS NOT NULL AND v_root.framework_agreement_id IS NOT NULL THEN
        SELECT *
        INTO v_agreement
        FROM public.customer_framework_agreements
        WHERE agreement_id = v_root.framework_agreement_id
        FOR SHARE;

        IF NOT FOUND
           OR v_root.approved_at IS NULL
           OR v_root.agreed_total_amount IS NULL
           OR v_root.agreed_total_amount <= 0
           OR v_agreement.customer_id IS DISTINCT FROM v_root.customer_id THEN
            RAISE EXCEPTION 'Framework agreement authorization is incomplete'
                USING ERRCODE = 'P1051';
        END IF;

        IF NEW.request_id = v_root.request_id THEN
            v_now := clock_timestamp();
            IF v_agreement.status IS DISTINCT FROM 'ACTIVE'
               OR v_now < v_agreement.effective_from
               OR v_now >= v_agreement.effective_to THEN
                RAISE EXCEPTION 'Framework agreement is not active for initial trip dispatch'
                    USING ERRCODE = 'P1051';
            END IF;
        ELSIF v_agreement.status = 'DRAFT' THEN
            RAISE EXCEPTION 'Framework agreement draft cannot authorize redelivery'
                USING ERRCODE = 'P1051';
        END IF;

        RETURN NEW;
    END IF;

    IF NOT EXISTS (
        SELECT 1
        FROM public.current_contracts current_contract
        JOIN public.contracts c ON c.contract_id = current_contract.contract_id
        JOIN public.payment_transactions p ON p.contract_id = c.contract_id
        WHERE current_contract.request_id = v_root.request_id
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
        RAISE EXCEPTION 'Current signed contract requires confirmed exact deposit'
            USING ERRCODE = 'P1051';
    END IF;

    RETURN NEW;
END;
$$;

-- 13. Initial driver assignment lock ordering (root -> trip -> agreement) and active-window guard.
CREATE OR REPLACE FUNCTION public.lock_trip_before_assignment() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
DECLARE
    v_request_id bigint;
BEGIN
    IF NEW.is_current THEN
        IF current_setting('transaction_isolation') <> 'read committed' THEN
            RAISE EXCEPTION 'Tạo phân công hiện tại phải dùng READ COMMITTED.';
        END IF;

        -- Lock root request family before locking the trip row, matching DirectAssignmentService.
        SELECT request_id
        INTO v_request_id
        FROM public.trips
        WHERE trip_id = NEW.trip_id;

        IF NOT FOUND THEN
            RAISE EXCEPTION 'Không tìm thấy Trip để phân công.';
        END IF;

        PERFORM public.log33_lock_fulfillment(v_request_id);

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

CREATE TRIGGER trg_a_lock_trip_before_assignment_update
    BEFORE UPDATE OF is_current ON public.trip_assignments
    FOR EACH ROW
    WHEN (OLD.is_current IS NOT TRUE AND NEW.is_current IS TRUE)
    EXECUTE FUNCTION public.lock_trip_before_assignment();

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
       )
       AND NOT public.log33_warehouse_manifest_ready(r.request_id) THEN
        RAISE EXCEPTION 'Nguồn Kho không còn đủ điều kiện phân công';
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
