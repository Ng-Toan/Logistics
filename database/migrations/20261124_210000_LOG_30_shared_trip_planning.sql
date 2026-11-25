-- LOG-30: explicit planning semantics. No backfill or reinterpretation of legacy times.
ALTER TABLE public.trips
 ADD COLUMN execution_start_at timestamptz NULL,
 ADD COLUMN execution_completion_at timestamptz NULL,
 ADD COLUMN occupied_until timestamptz NULL,
 ADD COLUMN planning_basis varchar(64) NULL,
 ADD COLUMN planning_snapshot jsonb NULL;
ALTER TABLE public.trips ADD CONSTRAINT ck_trip_explicit_plan CHECK (
 (execution_start_at IS NULL AND execution_completion_at IS NULL AND occupied_until IS NULL AND planning_basis IS NULL AND planning_snapshot IS NULL)
 OR (execution_start_at IS NOT NULL AND execution_completion_at IS NOT NULL AND occupied_until IS NOT NULL AND execution_completion_at > execution_start_at
     AND occupied_until = execution_completion_at + INTERVAL '60 minutes'
     AND planning_basis IS NOT NULL AND planning_snapshot IS NOT NULL));
CREATE OR REPLACE FUNCTION public.validate_assigned_trip_time() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
 IF (NEW.planned_start_at,NEW.planned_end_at,NEW.execution_start_at,NEW.execution_completion_at,NEW.occupied_until,NEW.planning_basis,NEW.planning_snapshot)
    IS DISTINCT FROM (OLD.planned_start_at,OLD.planned_end_at,OLD.execution_start_at,OLD.execution_completion_at,OLD.occupied_until,OLD.planning_basis,OLD.planning_snapshot) THEN
   PERFORM 1 FROM public.drivers WHERE driver_id=NEW.current_driver_id FOR UPDATE;
   IF EXISTS(SELECT 1 FROM public.trip_assignments WHERE trip_id=NEW.trip_id AND is_current) THEN
     RAISE EXCEPTION USING ERRCODE='P1302', MESSAGE='Assigned trip plan is immutable; handle assignment before replanning';
   END IF;
 END IF;
 RETURN NEW;
END;
$$;
CREATE OR REPLACE FUNCTION public.validate_trip_assignment() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_offer_trip bigint;
    v_offer_driver bigint;
    v_offer_status varchar(20);

    v_trip_start timestamptz;
    v_trip_end timestamptz;
    v_occupied_end timestamptz;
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
        SELECT execution_start_at, execution_completion_at, occupied_until, actual_start_at
        INTO v_trip_start, v_trip_end, v_occupied_end, v_trip_started
        FROM public.trips
        WHERE trip_id = NEW.trip_id;

        -- LOGISTICS_ASSIGNMENT_TIME_GUARD_V1
        IF v_trip_start IS NULL
           OR v_trip_end IS NULL OR v_occupied_end IS NULL
           OR v_trip_end <= v_trip_start THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1082',
                MESSAGE =
                    'Phải có khoảng thời gian dự kiến hợp lệ trước khi phân công.';
        END IF;

        IF EXISTS (SELECT 1 FROM public.trip_assignments a JOIN public.trips t ON t.trip_id=a.trip_id
            WHERE a.driver_id=NEW.driver_id AND a.is_current AND t.trip_id<>NEW.trip_id AND t.status<>'COMPLETED'
              AND (t.execution_start_at IS NULL OR t.occupied_until IS NULL OR t.occupied_until <= CURRENT_TIMESTAMP)) THEN
            RAISE EXCEPTION USING ERRCODE='P1301', MESSAGE='Other assignment lacks planning basis or is overdue and unfinished';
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
                    COALESCE(t.execution_start_at,t.planned_start_at),
                    COALESCE(t.occupied_until,t.planned_end_at),
                    '[)'
                  ) && tstzrange(
                    v_trip_start,
                    v_occupied_end,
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
CREATE OR REPLACE FUNCTION public.assert_driver_schedule_coverage(p_driver_id bigint) RETURNS void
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
              COALESCE(t.execution_start_at,t.planned_start_at) IS NULL
              OR COALESCE(t.execution_completion_at,t.planned_end_at) IS NULL
              OR NOT EXISTS (
                  SELECT 1
                  FROM public.work_schedule_entries e
                  JOIN public.work_schedules s
                    ON s.work_schedule_id = e.work_schedule_id
                  WHERE e.driver_id = p_driver_id
                    AND e.entry_type = 'SHIFT'
                    AND s.status = 'PUBLISHED'
                    AND e.start_at <= COALESCE(t.execution_start_at,t.planned_start_at)
                    AND e.end_at >= COALESCE(t.execution_completion_at,t.planned_end_at)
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

-- The legacy trigger listened only to legacy time columns. Protect every explicit plan field too.
DROP TRIGGER trg_validate_assigned_trip_time ON public.trips;
CREATE TRIGGER trg_validate_assigned_trip_time BEFORE UPDATE OF planned_start_at,planned_end_at,
 execution_start_at,execution_completion_at,occupied_until,planning_basis,planning_snapshot
 ON public.trips FOR EACH ROW EXECUTE FUNCTION public.validate_assigned_trip_time();
