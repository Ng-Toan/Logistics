-- LOG_43: Wave 2 PostgreSQL integrity triggers, FK fix, outbox retry columns, and query-justified indexes.
-- Strictly transactional (no BEGIN/COMMIT/CONCURRENTLY). Safe against fresh bootstrap and populated upgrades.

-- 1. [P0] Protect ALL SUCCESS payment_transactions rows from DELETE (standard contract + framework orders).
CREATE OR REPLACE FUNCTION public.log40_protect_paid_payment_delete()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
    IF OLD.status = 'SUCCESS' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1043',
            MESSAGE = 'Không được xóa giao dịch thanh toán đã thành công.';
    END IF;
    RETURN OLD;
END;
$$;

-- 2. [P0] Resolve CASCADE/RESTRICT conflict on customer_order_template_lots composite FKs.
-- ON DELETE NO ACTION allows statement-end checks during whole-template cascade deletes,
-- while still blocking direct deletes of referenced stops (23503) and blocking key updates (23001).
ALTER TABLE public.customer_order_template_lots
    DROP CONSTRAINT fk_template_lots_pickup_stop,
    DROP CONSTRAINT fk_template_lots_delivery_stop,
    ADD CONSTRAINT fk_template_lots_pickup_stop
        FOREIGN KEY (template_id, pickup_template_stop_id, pickup_stop_type)
        REFERENCES public.customer_order_template_stops (template_id, template_stop_id, stop_type)
        ON DELETE NO ACTION
        ON UPDATE RESTRICT
        NOT DEFERRABLE,
    ADD CONSTRAINT fk_template_lots_delivery_stop
        FOREIGN KEY (template_id, delivery_template_stop_id, delivery_stop_type)
        REFERENCES public.customer_order_template_stops (template_id, template_stop_id, stop_type)
        ON DELETE NO ACTION
        ON UPDATE RESTRICT
        NOT DEFERRABLE;

-- 3. [P1] Bidirectional staff_profiles integrity, version trigger, and case-insensitive unique staff_code.
CREATE TRIGGER trg_staff_profiles_version
    BEFORE UPDATE ON public.staff_profiles
    FOR EACH ROW
    EXECUTE FUNCTION public.set_updated_at_and_version();

CREATE FUNCTION public.log43_guard_staff_profile_role()
RETURNS trigger
LANGUAGE plpgsql
AS $$
DECLARE
    v_role text;
BEGIN
    SELECT a.role
    INTO v_role
    FROM public.accounts a
    WHERE a.account_id = NEW.account_id
    FOR SHARE;

    IF v_role IS DISTINCT FROM 'STAFF' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1601',
            MESSAGE = 'Hồ sơ nhân viên chỉ được gắn với tài khoản có vai trò STAFF.';
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER trg_staff_profiles_guard
    BEFORE INSERT OR UPDATE ON public.staff_profiles
    FOR EACH ROW
    EXECUTE FUNCTION public.log43_guard_staff_profile_role();

CREATE FUNCTION public.log43_guard_account_role_with_staff_profile()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
    IF OLD.role = 'STAFF'
        AND NEW.role IS DISTINCT FROM 'STAFF'
        AND EXISTS (
            SELECT 1
            FROM public.staff_profiles sp
            WHERE sp.account_id = NEW.account_id
        ) THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1601',
            MESSAGE = 'Không thể đổi vai trò tài khoản khỏi STAFF khi vẫn còn hồ sơ nhân viên.';
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER trg_log43_guard_account_role_with_staff_profile
    BEFORE UPDATE OF role ON public.accounts
    FOR EACH ROW
    EXECUTE FUNCTION public.log43_guard_account_role_with_staff_profile();

-- Read-only preflight check before enforcing case-insensitive uniqueness (never rename silently).
DO $$
DECLARE
    v_dups text;
BEGIN
    SELECT string_agg(dup.code, ', ' ORDER BY dup.code)
    INTO v_dups
    FROM (
        SELECT lower(sp.staff_code) AS code
        FROM public.staff_profiles sp
        GROUP BY lower(sp.staff_code)
        HAVING count(*) > 1
    ) dup;

    IF v_dups IS NOT NULL THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1602',
            MESSAGE = 'Phát hiện mã nhân viên trùng không phân biệt hoa thường trong staff_profiles: '
                || v_dups
                || '. Cần xử lý dữ liệu trước khi tạo chỉ mục duy nhất ux_staff_profiles_code_lower.';
    END IF;
END;
$$;

CREATE UNIQUE INDEX IF NOT EXISTS ux_staff_profiles_code_lower
    ON public.staff_profiles (lower(staff_code));

-- 4. [P1] Immutable child-ledger triggers for driver_payroll_supplements and incident_updates.
CREATE FUNCTION public.log43_protect_payroll_supplement_immutable()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
    RAISE EXCEPTION USING
        ERRCODE = 'P1390',
        MESSAGE = 'Khoản bổ sung lương sau chi trả là bất biến, không được sửa hoặc xóa.';
END;
$$;

CREATE TRIGGER trg_log43_protect_payroll_supplement_immutable
    BEFORE UPDATE OR DELETE ON public.driver_payroll_supplements
    FOR EACH ROW
    EXECUTE FUNCTION public.log43_protect_payroll_supplement_immutable();

CREATE FUNCTION public.log43_require_paid_statement_for_supplement()
RETURNS trigger
LANGUAGE plpgsql
AS $$
DECLARE
    v_status text;
BEGIN
    SELECT s.status
    INTO v_status
    FROM public.driver_payroll_statements s
    WHERE s.statement_id = NEW.statement_id
    FOR SHARE;

    IF v_status IS DISTINCT FROM 'PAID' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1391',
            MESSAGE = 'Chỉ được ghi khoản bổ sung cho bảng lương đã chi trả (PAID).';
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER trg_log43_require_paid_statement_for_supplement
    BEFORE INSERT ON public.driver_payroll_supplements
    FOR EACH ROW
    EXECUTE FUNCTION public.log43_require_paid_statement_for_supplement();

CREATE FUNCTION public.log43_protect_incident_update_immutable()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
    RAISE EXCEPTION USING
        ERRCODE = 'P1392',
        MESSAGE = 'Nhật ký cập nhật sự cố là bất biến, không được sửa hoặc xóa.';
END;
$$;

CREATE TRIGGER trg_log43_protect_incident_update_immutable
    BEFORE UPDATE OR DELETE ON public.incident_updates
    FOR EACH ROW
    EXECUTE FUNCTION public.log43_protect_incident_update_immutable();

-- 5. [P1] Retry & retention columns/indexes on direct_assignment_outbox.
ALTER TABLE public.direct_assignment_outbox
    ADD COLUMN IF NOT EXISTS attempt_count integer NOT NULL DEFAULT 0 CHECK (attempt_count >= 0),
    ADD COLUMN IF NOT EXISTS next_attempt_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP,
    ADD COLUMN IF NOT EXISTS last_error text NULL;

CREATE INDEX IF NOT EXISTS ix_direct_assignment_outbox_ready
    ON public.direct_assignment_outbox (next_attempt_at, assignment_id)
    WHERE published_at IS NULL;

CREATE INDEX IF NOT EXISTS ix_direct_assignment_outbox_published
    ON public.direct_assignment_outbox (published_at)
    WHERE published_at IS NOT NULL;

-- 6. [P1] 9 groups of query-justified operational indexes (no references to LOG_30-only columns).
CREATE INDEX IF NOT EXISTS ix_audit_logs_created_desc
    ON public.audit_logs (created_at DESC, audit_log_id DESC);

CREATE INDEX IF NOT EXISTS ix_notifications_account_created_desc
    ON public.notifications (account_id, created_at DESC, notification_id DESC);

CREATE INDEX IF NOT EXISTS ix_payments_exact_success_paid_at
    ON public.payment_transactions (paid_at DESC)
    WHERE status = 'SUCCESS' AND amount_comparison_status = 'EXACT';

CREATE INDEX IF NOT EXISTS ix_payments_pending_deposit_expires
    ON public.payment_transactions (gateway_expires_at, contract_id)
    WHERE purpose = 'DEPOSIT' AND status = 'PENDING' AND contract_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_trips_status_planned_start
    ON public.trips (status, planned_start_at);

CREATE INDEX IF NOT EXISTS ix_trips_failed_at
    ON public.trips (failed_at)
    WHERE status = 'FAILED';

CREATE INDEX IF NOT EXISTS ix_trip_assignments_trip_assigned
    ON public.trip_assignments (trip_id, assigned_at DESC, trip_assignment_id DESC);

CREATE INDEX IF NOT EXISTS ix_incidents_status_reported
    ON public.incidents (status, reported_at DESC, incident_id DESC);

CREATE INDEX IF NOT EXISTS ix_incidents_related_driver
    ON public.incidents (related_driver_id, reported_at DESC)
    WHERE related_driver_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_transport_requests_parent
    ON public.transport_requests (parent_request_id)
    WHERE parent_request_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_transport_requests_status_created
    ON public.transport_requests (status, created_at DESC)
    WHERE deleted_at IS NULL;

CREATE INDEX IF NOT EXISTS ix_driver_payroll_statements_month_status
    ON public.driver_payroll_statements (month_start, status);

CREATE INDEX IF NOT EXISTS ix_cargo_lots_origin
    ON public.cargo_lots (origin_cargo_lot_id)
    WHERE origin_cargo_lot_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_stop_cargo_results_lot
    ON public.stop_cargo_results (cargo_lot_id, trip_stop_id);
