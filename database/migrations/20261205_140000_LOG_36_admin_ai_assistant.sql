CREATE TABLE public.ai_conversations (
 id uuid PRIMARY KEY, admin_id bigint NOT NULL REFERENCES public.accounts(account_id),
 request_id bigint REFERENCES public.transport_requests(request_id), request_version bigint, plan jsonb,
 title text NOT NULL CHECK (length(title) BETWEEN 1 AND 200), version bigint NOT NULL CHECK (version > 0),
 lease_id uuid, lease_until timestamptz, created_at timestamptz NOT NULL, updated_at timestamptz NOT NULL,
 CHECK ((request_id IS NULL) = (request_version IS NULL)),
 CHECK ((lease_id IS NULL) = (lease_until IS NULL))
);
CREATE INDEX ix_ai_conversations_owner ON public.ai_conversations(admin_id, updated_at DESC);
CREATE TABLE public.ai_turns (
 id uuid PRIMARY KEY, conversation_id uuid NOT NULL REFERENCES public.ai_conversations(id),
 client_message_id uuid NOT NULL, sequence integer NOT NULL CHECK (sequence > 0),
 user_text text NOT NULL CHECK (length(user_text) BETWEEN 1 AND 8000), answer text,
 status text NOT NULL CHECK (status IN ('Processing','Completed','Failed','Interrupted')),
 error_code text, action text, invocations jsonb NOT NULL, created_at timestamptz NOT NULL,
 UNIQUE(conversation_id, client_message_id), UNIQUE(conversation_id, sequence)
);
CREATE TABLE public.ai_proposals (
 id uuid PRIMARY KEY, conversation_id uuid NOT NULL UNIQUE REFERENCES public.ai_conversations(id),
 version bigint NOT NULL CHECK (version > 0), payload jsonb NOT NULL,
 fingerprint text NOT NULL CHECK (length(fingerprint)=64), validation jsonb NOT NULL, plan jsonb,
 status text NOT NULL CHECK (status IN ('Prepared','Created')),
 confirmed_by bigint REFERENCES public.accounts(account_id), confirmed_at timestamptz,
 created_request_id bigint REFERENCES public.transport_requests(request_id), created_request_code text,
 CHECK ((status='Created' AND confirmed_by IS NOT NULL AND confirmed_at IS NOT NULL
          AND created_request_id IS NOT NULL AND created_request_code IS NOT NULL)
     OR (status='Prepared' AND confirmed_by IS NULL AND confirmed_at IS NULL
          AND created_request_id IS NULL AND created_request_code IS NULL))
);
CREATE UNIQUE INDEX ux_ai_proposal_request ON public.ai_proposals(created_request_id) WHERE created_request_id IS NOT NULL;
CREATE TABLE public.ai_draft_commands (
 id uuid PRIMARY KEY, admin_id bigint NOT NULL REFERENCES public.accounts(account_id),
 proposal_id uuid NOT NULL REFERENCES public.ai_proposals(id), proposal_version bigint NOT NULL,
 fingerprint text NOT NULL CHECK (length(fingerprint)=64), request_id bigint NOT NULL REFERENCES public.transport_requests(request_id),
 request_code text NOT NULL, created_at timestamptz NOT NULL
);
