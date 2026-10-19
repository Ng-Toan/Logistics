-- Approved separate LOG-21 migration. Apply manually after review; never run automatically.
-- Old rows remain NULL: existing coordinates do not prove an Admin Map confirmation.
BEGIN;
ALTER TABLE public.request_stops
    ADD COLUMN location_confirmed_at timestamp with time zone;
COMMENT ON COLUMN public.request_stops.location_confirmed_at IS
    'LOG-21: server timestamp of explicit Admin acknowledgement of the selected location; reset on address/coordinate changes.';
COMMIT;
