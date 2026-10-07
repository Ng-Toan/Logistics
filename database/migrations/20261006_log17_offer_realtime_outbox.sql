-- Apply after the reference schema and LOG-17 GPS outbox migration.
BEGIN;
CREATE TABLE IF NOT EXISTS public.offer_realtime_outbox (
    assignment_offer_id bigint NOT NULL REFERENCES public.assignment_offers(assignment_offer_id) ON DELETE RESTRICT,
    event_kind varchar(32) NOT NULL CHECK (event_kind IN ('NEW_ASSIGNMENT', 'ASSIGNMENT_EXPIRED')),
    created_at timestamptz NOT NULL,
    next_attempt_at timestamptz NOT NULL,
    attempt_count integer NOT NULL DEFAULT 0 CHECK (attempt_count >= 0),
    published_at timestamptz NULL,
    PRIMARY KEY (assignment_offer_id, event_kind)
);
CREATE INDEX IF NOT EXISTS ix_offer_realtime_outbox_pending
    ON public.offer_realtime_outbox(next_attempt_at, assignment_offer_id)
    WHERE published_at IS NULL;
COMMIT;
