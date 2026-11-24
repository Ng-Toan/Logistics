-- LOG-29: retire consent-based offers; retain historical records and assignment links.
-- Waiting offers never become assignments automatically.
UPDATE public.assignment_offers SET status = 'EXPIRED' WHERE status = 'PENDING';
UPDATE public.trips SET status = 'WAITING_ASSIGNMENT'
WHERE status = 'AWAITING_DRIVER_RESPONSE' AND current_driver_id IS NULL;
CREATE OR REPLACE FUNCTION public.validate_trip_assignment() RETURNS trigger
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

        IF NEW.assignment_offer_id IS NOT NULL THEN
            RAISE EXCEPTION 'New assignments must use direct dispatch, not an offer';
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

            a.status,
            a.role
        INTO
            v_employment,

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

        IF v_employment IS DISTINCT FROM 'ACTIVE' THEN
            RAISE EXCEPTION
                'Assigned driver must be employed and active';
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
-- Prevent old application binaries from creating or responding to offers.
CREATE OR REPLACE FUNCTION public.retire_assignment_offer_writes() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION USING ERRCODE = 'P1087', MESSAGE = 'Assignment offers are retired; use direct assignment';
END;
$$;
CREATE TRIGGER trg_retire_assignment_offer_writes BEFORE INSERT OR UPDATE OR DELETE
ON public.assignment_offers FOR EACH ROW EXECUTE FUNCTION public.retire_assignment_offer_writes();
CREATE OR REPLACE FUNCTION public.validate_driver_account_role() RETURNS trigger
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
;
        END IF;

        IF v_check_vehicle_active
           AND v_vehicle_active IS DISTINCT FROM true THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1113',
                MESSAGE =
                    'Không được gắn loại xe ngừng sử dụng.';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;
ALTER TABLE public.drivers DROP COLUMN readiness;
CREATE INDEX ix_drivers_availability ON public.drivers (employment_status, vehicle_type_id);

UPDATE public.trips SET status = 'ASSIGNED' WHERE status = 'AWAITING_DRIVER_RESPONSE' AND current_driver_id IS NOT NULL;
ALTER TABLE public.trips DROP CONSTRAINT trips_status_check;
ALTER TABLE public.trips ADD CONSTRAINT trips_status_check CHECK (status IN
    ('WAITING_ASSIGNMENT','ASSIGNED','IN_PROGRESS','PAUSED','AWAITING_RECONCILIATION','COMPLETED'));
CREATE TABLE public.direct_assignment_outbox (
    assignment_id bigint PRIMARY KEY REFERENCES public.trip_assignments(trip_assignment_id) ON DELETE RESTRICT,
    driver_account_id bigint NOT NULL REFERENCES public.accounts(account_id) ON DELETE RESTRICT,
    published_at timestamptz NULL
);
CREATE INDEX ix_direct_assignment_outbox_pending ON public.direct_assignment_outbox(assignment_id) WHERE published_at IS NULL;