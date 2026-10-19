-- LOG-23: one Monday-Sunday schedule per week. Review existing rows before applying.
BEGIN;

DO $$
BEGIN
    IF EXISTS (
        SELECT 1 FROM public.work_schedules
        WHERE extract(isodow FROM period_start) <> 1
           OR period_end <> period_start + 6
    ) THEN
        RAISE EXCEPTION 'Existing work_schedules contain non-week periods; resolve them before LOG-23 migration.';
    END IF;
    IF EXISTS (
        SELECT 1 FROM public.work_schedules
        GROUP BY period_start HAVING count(*) > 1
    ) THEN
        RAISE EXCEPTION 'Existing work_schedules contain duplicate weeks; resolve them before LOG-23 migration.';
    END IF;
END $$;

ALTER TABLE public.work_schedules
    ADD CONSTRAINT ck_work_schedules_full_week
    CHECK (extract(isodow FROM period_start) = 1 AND period_end = period_start + 6);

CREATE UNIQUE INDEX ux_work_schedules_week
    ON public.work_schedules (period_start);

COMMIT;
