-- LOG-35 extends existing incident records without rewriting historical reports.
ALTER TABLE public.incidents
    DROP CONSTRAINT incidents_incident_type_check,
    ADD CONSTRAINT incidents_incident_type_check CHECK
        (incident_type IN ('TRAFFIC', 'ACCIDENT', 'VEHICLE_BREAKDOWN', 'DELIVERY_FAILED', 'STOP_ISSUE', 'OTHER')),
    ADD COLUMN related_driver_id bigint REFERENCES public.drivers(driver_id) ON DELETE RESTRICT,
    ADD COLUMN continuation_status varchar(20),
    ADD COLUMN injury_status varchar(20),
    ADD COLUMN creation_request_id uuid,
    ADD COLUMN latitude numeric(9,6),
    ADD COLUMN longitude numeric(9,6),
    ADD COLUMN location_recorded_at timestamptz,
    ADD CONSTRAINT ck_incident_continuation_status CHECK
        (continuation_status IS NULL OR continuation_status IN ('CAN_CONTINUE', 'CANNOT_CONTINUE', 'UNKNOWN')),
    ADD CONSTRAINT ck_incident_injury_status CHECK
        (injury_status IS NULL OR injury_status IN ('YES', 'NO', 'UNKNOWN')),
    ADD CONSTRAINT ck_incident_location CHECK (
        (latitude IS NULL AND longitude IS NULL AND location_recorded_at IS NULL) OR
        (latitude IS NOT NULL AND longitude IS NOT NULL AND latitude BETWEEN -90 AND 90 AND longitude BETWEEN -180 AND 180 AND location_recorded_at IS NOT NULL
            AND NOT (latitude = 0 AND longitude = 0))
    );

CREATE UNIQUE INDEX uq_incident_create_request
    ON public.incidents (reported_by_account_id, creation_request_id)
    WHERE creation_request_id IS NOT NULL;

CREATE TABLE public.incident_updates (
    incident_update_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    incident_id bigint NOT NULL REFERENCES public.incidents(incident_id) ON DELETE RESTRICT,
    author_account_id bigint NOT NULL REFERENCES public.accounts(account_id) ON DELETE RESTRICT,
    request_id uuid NOT NULL,
    description text NOT NULL CHECK (length(trim(description)) > 0),
    created_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE (author_account_id, request_id)
);

CREATE INDEX ix_incident_updates_incident ON public.incident_updates(incident_id, created_at, incident_update_id);

CREATE FUNCTION public.log35_guard_incident() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    current_driver bigint;
BEGIN
    IF TG_OP = 'INSERT' AND NEW.creation_request_id IS NOT NULL THEN
        SELECT current_driver_id INTO current_driver FROM public.trips WHERE trip_id = NEW.trip_id FOR UPDATE;
        IF NEW.related_driver_id IS NULL OR NEW.related_driver_id IS DISTINCT FROM current_driver THEN
            RAISE EXCEPTION USING ERRCODE = 'P3501', MESSAGE = 'Tài xế liên quan không khớp với phân công hiện tại.';
        END IF;
        IF NEW.incident_type = 'STOP_ISSUE' AND NEW.trip_stop_id IS NULL THEN
            RAISE EXCEPTION USING ERRCODE = 'P3502', MESSAGE = 'Cần điểm liên quan cho sự cố tại điểm.';
        END IF;
    ELSIF TG_OP = 'UPDATE' THEN
        IF NEW.related_driver_id IS DISTINCT FROM OLD.related_driver_id
            OR NEW.creation_request_id IS DISTINCT FROM OLD.creation_request_id THEN
            RAISE EXCEPTION USING ERRCODE = 'P3503', MESSAGE = 'Không được thay đổi thông tin gốc của sự cố.';
        END IF;
        IF NEW.status IS DISTINCT FROM OLD.status AND NOT (
            (OLD.status = 'OPEN' AND NEW.status = 'IN_PROGRESS') OR
            (OLD.status = 'IN_PROGRESS' AND NEW.status = 'RESOLVED')
        ) THEN
            RAISE EXCEPTION USING ERRCODE = 'P3504', MESSAGE = 'Chuyển trạng thái sự cố không hợp lệ.';
        END IF;
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER trg_log35_guard_incident BEFORE INSERT OR UPDATE ON public.incidents
FOR EACH ROW EXECUTE FUNCTION public.log35_guard_incident();

CREATE FUNCTION public.log35_guard_incident_update() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    current_status varchar(20);
BEGIN
    SELECT status INTO current_status FROM public.incidents WHERE incident_id = NEW.incident_id FOR UPDATE;
    IF current_status = 'RESOLVED' THEN
        RAISE EXCEPTION USING ERRCODE = 'P3505', MESSAGE = 'Sự cố đã đóng, không thể bổ sung.';
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER trg_log35_guard_incident_update BEFORE INSERT ON public.incident_updates
FOR EACH ROW EXECUTE FUNCTION public.log35_guard_incident_update();
