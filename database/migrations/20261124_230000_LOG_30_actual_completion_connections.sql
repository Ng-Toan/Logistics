-- LOG-30 forward correction. Keep all previous migration SQL immutable.
-- This proves recorded completion/visited endpoint/performing Driver, never a planned endpoint alone.
CREATE FUNCTION public.has_actual_completion(p_trip bigint,p_driver bigint) RETURNS boolean
LANGUAGE sql STABLE AS $$
 SELECT EXISTS (
  SELECT 1 FROM public.trips t
  WHERE t.trip_id=p_trip AND t.actual_start_at IS NOT NULL AND t.completed_at IS NOT NULL
    AND t.actual_start_at<=t.completed_at AND t.completed_at<=CURRENT_TIMESTAMP
    AND EXISTS(SELECT 1 FROM public.trip_stops s WHERE s.trip_id=t.trip_id)
    AND NOT EXISTS(SELECT 1 FROM public.request_stops r WHERE r.request_id=t.request_id
      AND NOT EXISTS(SELECT 1 FROM public.trip_stops s WHERE s.trip_id=t.trip_id AND s.request_stop_id=r.request_stop_id))
    AND NOT EXISTS(SELECT 1 FROM public.trip_stops s WHERE s.trip_id=t.trip_id
      AND (s.status NOT IN ('COMPLETED','PARTIAL','FAILED') OR s.completed_at IS NULL
           OR s.completed_at<t.actual_start_at OR s.completed_at>t.completed_at))
    AND (SELECT count(*) FROM public.trip_stops s WHERE s.trip_id=t.trip_id
      AND s.completed_at=(SELECT max(x.completed_at) FROM public.trip_stops x WHERE x.trip_id=t.trip_id)
      AND (NOT EXISTS(SELECT 1 FROM public.trip_stops x WHERE x.trip_id=t.trip_id AND x.actual_sequence IS NOT NULL)
        OR s.actual_sequence=(SELECT max(x.actual_sequence) FROM public.trip_stops x WHERE x.trip_id=t.trip_id)))=1
    AND EXISTS(SELECT 1 FROM public.trip_stops s WHERE s.trip_id=t.trip_id
      AND s.completed_at=(SELECT max(x.completed_at) FROM public.trip_stops x WHERE x.trip_id=t.trip_id)
      AND (NOT EXISTS(SELECT 1 FROM public.trip_stops x WHERE x.trip_id=t.trip_id AND x.actual_sequence IS NOT NULL)
        OR s.actual_sequence=(SELECT max(x.actual_sequence) FROM public.trip_stops x WHERE x.trip_id=t.trip_id))
      AND s.arrived_at>=t.actual_start_at AND s.arrived_at<=s.completed_at
      AND s.latitude BETWEEN -90 AND 90 AND s.longitude BETWEEN -180 AND 180
      AND (NOT EXISTS(SELECT 1 FROM public.trip_stops x WHERE x.trip_id=t.trip_id AND x.actual_sequence IS NOT NULL)
        OR (NOT EXISTS(SELECT 1 FROM public.trip_stops x WHERE x.trip_id=t.trip_id AND (x.actual_sequence IS NULL OR x.actual_sequence<=0))
          AND (SELECT count(DISTINCT x.actual_sequence) FROM public.trip_stops x WHERE x.trip_id=t.trip_id)
            =(SELECT count(*) FROM public.trip_stops x WHERE x.trip_id=t.trip_id)
          AND s.actual_sequence=(SELECT max(x.actual_sequence) FROM public.trip_stops x WHERE x.trip_id=t.trip_id))))
    AND (SELECT count(*) FROM public.trip_assignments a WHERE a.trip_id=t.trip_id
      AND a.started_at IS NOT NULL AND a.assigned_at<=a.started_at AND a.started_at<=t.completed_at
      AND ((a.ended_at IS NULL AND a.is_current) OR a.ended_at>=t.completed_at)
      AND (a.unassigned_at IS NULL OR a.unassigned_at>=t.completed_at))=1
    AND EXISTS(SELECT 1 FROM public.trip_assignments a WHERE a.trip_id=t.trip_id AND a.driver_id=p_driver
      AND a.started_at IS NOT NULL AND a.assigned_at<=a.started_at AND a.started_at<=t.completed_at
      AND ((a.ended_at IS NULL AND a.is_current) OR a.ended_at>=t.completed_at)
      AND (a.unassigned_at IS NULL OR a.unassigned_at>=t.completed_at))
 );
$$;

-- Completion, endpoint and assignment evidence cannot change while dispatch owns this Driver lock.
-- Existing Trip -> Driver ordering remains; no provider/network calls are made by these guards.
CREATE FUNCTION public.lock_execution_evidence_drivers() RETURNS trigger
LANGUAGE plpgsql AS $$
DECLARE v_trip bigint; v_old_trip bigint;
BEGIN
 IF TG_TABLE_NAME='request_stops' THEN
   IF TG_OP='DELETE' THEN
     SELECT trip_id INTO v_trip FROM public.trips WHERE request_id=OLD.request_id;
   ELSE
     SELECT trip_id INTO v_trip FROM public.trips WHERE request_id=NEW.request_id;
   END IF;
   IF TG_OP='UPDATE' THEN SELECT trip_id INTO v_old_trip FROM public.trips WHERE request_id=OLD.request_id; END IF;
 ELSE
   IF TG_OP='DELETE' THEN v_trip=OLD.trip_id; ELSE v_trip=NEW.trip_id; END IF;
   IF TG_OP='UPDATE' THEN v_old_trip=OLD.trip_id; END IF;
 END IF;
 PERFORM d.driver_id FROM public.drivers d
 WHERE EXISTS(SELECT 1 FROM public.trip_assignments a WHERE a.trip_id IN (v_trip,v_old_trip) AND a.driver_id=d.driver_id)
 ORDER BY d.driver_id FOR UPDATE OF d;
 IF TG_OP='DELETE' THEN RETURN OLD; END IF;
 RETURN NEW;
END;
$$;
CREATE TRIGGER trg_lock_trip_execution_evidence BEFORE UPDATE OF actual_start_at,completed_at,status
 ON public.trips FOR EACH ROW EXECUTE FUNCTION public.lock_execution_evidence_drivers();
CREATE TRIGGER trg_lock_stop_execution_evidence BEFORE INSERT OR DELETE OR UPDATE
 ON public.trip_stops FOR EACH ROW EXECUTE FUNCTION public.lock_execution_evidence_drivers();
CREATE TRIGGER trg_lock_request_execution_evidence BEFORE INSERT OR DELETE OR UPDATE
 ON public.request_stops FOR EACH ROW EXECUTE FUNCTION public.lock_execution_evidence_drivers();
CREATE TRIGGER trg_lock_assignment_execution_evidence BEFORE UPDATE
 ON public.trip_assignments FOR EACH ROW EXECUTE FUNCTION public.lock_execution_evidence_drivers();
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
            WHERE a.driver_id=NEW.driver_id AND a.is_current AND t.trip_id<>NEW.trip_id AND t.status<>'COMPLETED' AND NOT public.has_actual_completion(t.trip_id,NEW.driver_id)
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
              AND t.status <> 'COMPLETED' AND NOT public.has_actual_completion(t.trip_id,NEW.driver_id)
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
          AND t.status <> 'COMPLETED' AND NOT public.has_actual_completion(t.trip_id,p_driver_id)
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
