-- LOG-17: run once on an existing database before starting the updated API.
-- New Docker volumes also run this file after the reference schema initializer.
BEGIN;
CREATE TABLE IF NOT EXISTS public.gps_realtime_outbox (
    gps_location_id bigint PRIMARY KEY REFERENCES public.gps_locations(gps_location_id) ON DELETE RESTRICT,
    created_at timestamptz NOT NULL,
    next_attempt_at timestamptz NOT NULL,
    attempt_count integer NOT NULL DEFAULT 0 CHECK (attempt_count >= 0),
    published_at timestamptz NULL
);
CREATE INDEX IF NOT EXISTS ix_gps_realtime_outbox_pending
    ON public.gps_realtime_outbox(next_attempt_at, gps_location_id)
    WHERE published_at IS NULL;
COMMIT;
