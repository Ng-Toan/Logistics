-- Singleton defaults. Updates use version comparison and are audited by the API.
CREATE TABLE public.system_settings (
    id integer PRIMARY KEY DEFAULT 1 CONSTRAINT ck_system_settings_singleton CHECK (id = 1),
    payload jsonb NOT NULL DEFAULT '{}'::jsonb CHECK (jsonb_typeof(payload) = 'object'),
    version bigint NOT NULL DEFAULT 1 CONSTRAINT ck_system_settings_version CHECK (version > 0),
    updated_at timestamptz NULL
);
INSERT INTO public.system_settings (id) VALUES (1);
-- Capture company presentation at quotation creation; never rebrand historical quotes.
ALTER TABLE public.quotations ADD COLUMN document_branding jsonb NULL CHECK (document_branding IS NULL OR jsonb_typeof(document_branding) = 'object');
