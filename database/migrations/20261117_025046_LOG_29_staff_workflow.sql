ALTER TABLE public.accounts DROP CONSTRAINT accounts_role_check;
ALTER TABLE public.accounts ADD CONSTRAINT accounts_role_check CHECK (role IN ('ADMIN','DRIVER','STAFF'));
ALTER TABLE public.audit_logs DROP CONSTRAINT audit_logs_actor_type_check, DROP CONSTRAINT ck_audit_actor;
ALTER TABLE public.audit_logs
    ADD CONSTRAINT audit_logs_actor_type_check CHECK (actor_type IN ('ADMIN','DRIVER','STAFF','SYSTEM','CUSTOMER_EMAIL')),
    ADD CONSTRAINT ck_audit_actor CHECK (
        (actor_type IN ('ADMIN','DRIVER','STAFF') AND actor_account_id IS NOT NULL)
        OR (actor_type IN ('SYSTEM','CUSTOMER_EMAIL') AND actor_account_id IS NULL)
    );

ALTER TABLE public.customers ADD COLUMN created_by_account_id bigint REFERENCES public.accounts(account_id) ON DELETE RESTRICT;
ALTER TABLE public.transport_requests ADD COLUMN created_by_account_id bigint REFERENCES public.accounts(account_id) ON DELETE RESTRICT;
ALTER TABLE public.quotations ADD COLUMN created_by_account_id bigint REFERENCES public.accounts(account_id) ON DELETE RESTRICT;
ALTER TABLE public.contracts ADD COLUMN created_by_account_id bigint REFERENCES public.accounts(account_id) ON DELETE RESTRICT;
ALTER TABLE public.trips ADD COLUMN created_by_account_id bigint REFERENCES public.accounts(account_id) ON DELETE RESTRICT;
CREATE INDEX ix_transport_requests_creator ON public.transport_requests (created_by_account_id, created_at DESC, request_id DESC) WHERE deleted_at IS NULL;

ALTER TABLE public.quotations
    ADD COLUMN internal_review_status varchar(20) NOT NULL DEFAULT 'NOT_SUBMITTED',
    ADD COLUMN internal_review_submitted_by bigint REFERENCES public.accounts(account_id) ON DELETE RESTRICT,
    ADD COLUMN internal_review_submitted_at timestamptz,
    ADD COLUMN internal_review_decided_by bigint REFERENCES public.accounts(account_id) ON DELETE RESTRICT,
    ADD COLUMN internal_review_decided_at timestamptz,
    ADD COLUMN internal_review_return_reason varchar(4000),
    ADD COLUMN internal_review_legacy_release boolean NOT NULL DEFAULT false,
    ADD CONSTRAINT quotations_internal_review_status_check CHECK (
        internal_review_status IN ('NOT_SUBMITTED','PENDING_REVIEW','APPROVED','RETURNED')
        AND (internal_review_submitted_by IS NOT NULL) = (internal_review_status <> 'NOT_SUBMITTED')
        AND (internal_review_submitted_at IS NOT NULL) = (internal_review_status <> 'NOT_SUBMITTED')
        AND (internal_review_decided_by IS NOT NULL) = (internal_review_status IN ('APPROVED','RETURNED'))
        AND (internal_review_decided_at IS NOT NULL) = (internal_review_status IN ('APPROVED','RETURNED'))
        AND (internal_review_return_reason IS NOT NULL) = (internal_review_status = 'RETURNED')
        AND (internal_review_return_reason IS NULL OR length(btrim(internal_review_return_reason)) > 0)
        AND (internal_review_decided_at IS NULL OR internal_review_decided_at >= internal_review_submitted_at)
        AND (NOT internal_review_legacy_release OR internal_review_status = 'NOT_SUBMITTED')
    );

ALTER TABLE public.contracts
    ADD COLUMN internal_review_status varchar(20) NOT NULL DEFAULT 'NOT_SUBMITTED',
    ADD COLUMN internal_review_submitted_by bigint REFERENCES public.accounts(account_id) ON DELETE RESTRICT,
    ADD COLUMN internal_review_submitted_at timestamptz,
    ADD COLUMN internal_review_decided_by bigint REFERENCES public.accounts(account_id) ON DELETE RESTRICT,
    ADD COLUMN internal_review_decided_at timestamptz,
    ADD COLUMN internal_review_return_reason varchar(4000),
    ADD COLUMN internal_review_legacy_release boolean NOT NULL DEFAULT false,
    ADD CONSTRAINT contracts_internal_review_status_check CHECK (
        internal_review_status IN ('NOT_SUBMITTED','PENDING_REVIEW','APPROVED','RETURNED')
        AND (internal_review_submitted_by IS NOT NULL) = (internal_review_status <> 'NOT_SUBMITTED')
        AND (internal_review_submitted_at IS NOT NULL) = (internal_review_status <> 'NOT_SUBMITTED')
        AND (internal_review_decided_by IS NOT NULL) = (internal_review_status IN ('APPROVED','RETURNED'))
        AND (internal_review_decided_at IS NOT NULL) = (internal_review_status IN ('APPROVED','RETURNED'))
        AND (internal_review_return_reason IS NOT NULL) = (internal_review_status = 'RETURNED')
        AND (internal_review_return_reason IS NULL OR length(btrim(internal_review_return_reason)) > 0)
        AND (internal_review_decided_at IS NULL OR internal_review_decided_at >= internal_review_submitted_at)
        AND (NOT internal_review_legacy_release OR internal_review_status = 'NOT_SUBMITTED')
    );

-- Identify records already released before internal review existed.
-- Backfill only the new marker under the transaction's exclusive table locks.
-- Existing row triggers would bump RowVersion or revalidate historical rows.
ALTER TABLE public.quotations DISABLE TRIGGER USER;
ALTER TABLE public.contracts DISABLE TRIGGER USER;
UPDATE public.quotations SET internal_review_legacy_release = true
WHERE sent_at IS NOT NULL OR status IN ('SENT','ACCEPTED','REJECTED','REVISION_REQUESTED','SUPERSEDED');
UPDATE public.contracts c SET internal_review_legacy_release = true
WHERE c.status IN ('PENDING_CONFIRMATION','ACTIVE','REJECTED','REVISION_REQUESTED','SUPERSEDED','EXPIRED_UNPAID_DEPOSIT')
   OR c.sent_at IS NOT NULL OR c.accepted_at IS NOT NULL
   OR EXISTS (SELECT 1 FROM public.contract_pdf_exports e WHERE e.contract_id = c.contract_id);


ALTER TABLE public.contracts ENABLE TRIGGER USER;
ALTER TABLE public.quotations ENABLE TRIGGER USER;
