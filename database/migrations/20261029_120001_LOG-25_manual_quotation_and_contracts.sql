-- LOG-25 consolidated unreleased migration. Caller owns the transaction.
-- Owner confirmed unpublished / not applied to application or shared databases on 2026-10-29.
-- Requires baseline + LOG-17/20/21/23/request-review. No historical backfill.

-- ====================================================================
-- 1. BAO GIA: OPTIONAL PRICING
-- ====================================================================
-- KAN-51: manual quotation pricing is optional. Runner owns transaction.
-- LOG-25 approved extension: manual quotations do not require an automatic pricing rule.
-- Review and apply manually. This file is not executed by application startup.
-- No row rewrite, fake pricing rule, FK removal or source-schema change.
ALTER TABLE public.quotations ALTER COLUMN pricing_rule_id DROP NOT NULL;

-- ====================================================================
-- 2. BAO GIA: WHOLE VND / PREFLIGHT / CONSTRAINTS
-- ====================================================================
-- Source: LOG-25 decisions 2026-10-20, line rounding confirmed 2026-10-23.
-- Review only. Caller owns transaction. Do not rewrite sent quotations.
-- Requires baseline exact-amount CHECK. Stop on legacy differences;
-- operator must resolve them explicitly without silently rounding historical data.
LOCK TABLE public.quotation_charge_items IN ACCESS EXCLUSIVE MODE;
DO $preflight$
DECLARE previous_check text;
BEGIN
    SELECT pg_get_constraintdef(oid) INTO previous_check
    FROM pg_constraint
    WHERE conrelid = 'public.quotation_charge_items'::regclass
      AND conname = 'ck_quote_charge_amount' AND contype = 'c';
    IF previous_check IS NULL OR
       regexp_replace(lower(previous_check), '[[:space:]()]', '', 'g') <> 'checkamount=quantity*unit_price' THEN
        RAISE EXCEPTION 'KAN-51: expected original exact amount CHECK; already applied or incompatible schema. Investigate before proceeding.';
    END IF;
END;
$preflight$;

DO $$
BEGIN
 IF EXISTS (SELECT 1 FROM public.quotation_charge_items
   WHERE unit_price <> trunc(unit_price) OR amount <> trunc(amount)
      OR amount <> round(quantity * unit_price, 0))
 OR EXISTS (SELECT 1 FROM public.quotations
   WHERE subtotal_amount <> trunc(subtotal_amount) OR total_amount <> trunc(total_amount)
      OR discount_amount <> 0) THEN
   RAISE EXCEPTION 'Legacy quotation money requires review; no values were rewritten';
 END IF;
END;
$$;
ALTER TABLE public.quotation_charge_items DROP CONSTRAINT ck_quote_charge_amount;
ALTER TABLE public.quotation_charge_items ADD CONSTRAINT ck_quote_charge_amount CHECK (amount = round(quantity * unit_price, 0));
ALTER TABLE public.quotation_charge_items ADD CONSTRAINT ck_quote_whole_vnd CHECK (unit_price = trunc(unit_price) AND amount = trunc(amount));
ALTER TABLE public.quotations ADD CONSTRAINT ck_quotation_whole_vnd CHECK (subtotal_amount = trunc(subtotal_amount) AND total_amount = trunc(total_amount) AND discount_amount = 0);
-- numeric(18,2) retained. No narrowing/backfill, no new VAT fields or added VAT.

-- ====================================================================
-- 3. OUTBOX / EMAIL / INDEX / TRIGGER
-- ====================================================================
-- Approved A/B: quotation-only durable delivery. Runner owns the transaction.
-- Baseline quotations/email_action_tokens/email_delivery_logs/idempotency_requests required.
CREATE TABLE public.quotation_email_outbox (
    outbox_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    quotation_id bigint NOT NULL REFERENCES public.quotations(quotation_id) ON DELETE RESTRICT,
    token_id bigint NOT NULL REFERENCES public.email_action_tokens(email_action_token_id) ON DELETE RESTRICT,
    email_delivery_log_id bigint NOT NULL REFERENCES public.email_delivery_logs(email_delivery_log_id) ON DELETE RESTRICT,
    command_id bigint NOT NULL UNIQUE REFERENCES public.idempotency_requests(idempotency_request_id) ON DELETE RESTRICT,
    kind varchar(10) NOT NULL CONSTRAINT ck_quote_email_kind CHECK (kind IN ('INITIAL','RESEND')),
    state varchar(12) NOT NULL CONSTRAINT ck_quote_email_state CHECK (state IN ('PENDING','PROCESSING','SENT','FAILED','UNKNOWN','CANCELLED')),
    protected_payload text NOT NULL CONSTRAINT ck_quote_email_payload CHECK (length(protected_payload)>0),
    payload_version smallint NOT NULL CONSTRAINT ck_quote_email_payload_version CHECK (payload_version>0),
    attempt_count integer NOT NULL CONSTRAINT ck_quote_email_attempt_count CHECK (attempt_count>=0),
    claim_generation bigint NOT NULL CONSTRAINT ck_quote_email_generation CHECK (claim_generation>=0),
    claimed_by uuid,
    lease_until timestamptz,
    created_at timestamptz NOT NULL,
    available_at timestamptz NOT NULL,
    completed_at timestamptz,
    error_code varchar(80),
    CONSTRAINT ck_quote_email_lease CHECK ((state='PROCESSING' AND claimed_by IS NOT NULL AND lease_until IS NOT NULL AND completed_at IS NULL)
        OR (state='PENDING' AND claimed_by IS NULL AND lease_until IS NULL AND completed_at IS NULL)
        OR (state IN ('SENT','FAILED','UNKNOWN','CANCELLED') AND claimed_by IS NULL AND lease_until IS NULL AND completed_at IS NOT NULL AND completed_at>=created_at))
);
CREATE UNIQUE INDEX uq_quote_email_initial ON public.quotation_email_outbox(quotation_id) WHERE kind='INITIAL';
CREATE UNIQUE INDEX uq_quote_email_active ON public.quotation_email_outbox(quotation_id) WHERE state IN ('PENDING','PROCESSING');
CREATE INDEX ix_quote_email_ready ON public.quotation_email_outbox(state,available_at);
CREATE INDEX ix_quote_email_history ON public.quotation_email_outbox(quotation_id,created_at);

CREATE TABLE public.quotation_email_attempts (
    attempt_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    outbox_id bigint NOT NULL REFERENCES public.quotation_email_outbox(outbox_id) ON DELETE RESTRICT,
    attempt_number integer NOT NULL CONSTRAINT ck_quote_attempt_number CHECK (attempt_number>0),
    worker_id uuid NOT NULL,
    claim_generation bigint NOT NULL CONSTRAINT ck_quote_attempt_generation CHECK (claim_generation>0),
    started_at timestamptz NOT NULL,
    completed_at timestamptz,
    outcome varchar(12) NOT NULL CONSTRAINT ck_quote_attempt_outcome CHECK (outcome IN ('PROCESSING','SENT','FAILED','UNKNOWN')),
    error_code varchar(80),
    UNIQUE(outbox_id,attempt_number),
    CONSTRAINT ck_quote_attempt_time CHECK ((outcome='PROCESSING' AND completed_at IS NULL) OR (outcome<>'PROCESSING' AND completed_at IS NOT NULL AND completed_at>=started_at))
);

CREATE FUNCTION public.guard_quotation_email_outbox() RETURNS trigger LANGUAGE plpgsql
SET search_path = public, pg_catalog AS $guard$
DECLARE t public.email_action_tokens%ROWTYPE; l public.email_delivery_logs%ROWTYPE;
BEGIN
    IF TG_OP='DELETE' THEN RAISE EXCEPTION 'Quotation delivery history cannot be deleted'; END IF;
    IF TG_OP='UPDATE' THEN
        IF ROW(NEW.quotation_id,NEW.token_id,NEW.email_delivery_log_id,NEW.command_id,NEW.kind,NEW.protected_payload,NEW.payload_version,NEW.created_at)
           IS DISTINCT FROM ROW(OLD.quotation_id,OLD.token_id,OLD.email_delivery_log_id,OLD.command_id,OLD.kind,OLD.protected_payload,OLD.payload_version,OLD.created_at)
        THEN RAISE EXCEPTION 'Quotation delivery identity and payload are immutable'; END IF;
        IF NOT ((OLD.state='PENDING' AND NEW.state IN ('PROCESSING','FAILED','CANCELLED'))
            OR (OLD.state='PROCESSING' AND NEW.state IN ('PROCESSING','SENT','FAILED','UNKNOWN','CANCELLED')))
        THEN RAISE EXCEPTION 'Invalid quotation delivery state transition'; END IF;
        IF NEW.claim_generation<OLD.claim_generation THEN RAISE EXCEPTION 'Claim generation cannot decrease'; END IF;
    END IF;
    SELECT * INTO STRICT t FROM public.email_action_tokens WHERE email_action_token_id=NEW.token_id;
    SELECT * INTO STRICT l FROM public.email_delivery_logs WHERE email_delivery_log_id=NEW.email_delivery_log_id;
    IF t.scope<>'QUOTATION' OR t.related_entity_id<>NEW.quotation_id OR t.email_delivery_log_id<>NEW.email_delivery_log_id
        OR l.email_type<>'QUOTATION' OR l.related_entity_id IS DISTINCT FROM NEW.quotation_id
        OR l.recipient_email<>t.recipient_email THEN RAISE EXCEPTION 'Quotation token/email context mismatch'; END IF;
    RETURN NEW;
END;
$guard$;
CREATE TRIGGER guard_quotation_email_outbox BEFORE INSERT OR UPDATE OR DELETE ON public.quotation_email_outbox
FOR EACH ROW EXECUTE FUNCTION public.guard_quotation_email_outbox();

CREATE FUNCTION public.guard_quotation_email_attempt() RETURNS trigger LANGUAGE plpgsql
SET search_path = public, pg_catalog AS $attempt$
DECLARE job public.quotation_email_outbox%ROWTYPE;
BEGIN
    IF TG_OP='DELETE' THEN RAISE EXCEPTION 'Quotation delivery attempt history cannot be deleted'; END IF;
    IF TG_OP='INSERT' THEN
        SELECT * INTO STRICT job FROM public.quotation_email_outbox WHERE outbox_id=NEW.outbox_id;
        IF job.state<>'PROCESSING' OR job.claimed_by IS DISTINCT FROM NEW.worker_id
            OR job.claim_generation<>NEW.claim_generation OR job.attempt_count<>NEW.attempt_number
            OR NEW.outcome<>'PROCESSING' THEN RAISE EXCEPTION 'Quotation attempt does not own active claim'; END IF;
    END IF;
    IF TG_OP='UPDATE' AND (OLD.outcome<>'PROCESSING' OR ROW(NEW.outbox_id,NEW.attempt_number,NEW.worker_id,NEW.claim_generation,NEW.started_at)
        IS DISTINCT FROM ROW(OLD.outbox_id,OLD.attempt_number,OLD.worker_id,OLD.claim_generation,OLD.started_at))
    THEN RAISE EXCEPTION 'Quotation attempt identity/result is immutable'; END IF;
    RETURN NEW;
END;
$attempt$;
CREATE TRIGGER guard_quotation_email_attempt BEFORE INSERT OR UPDATE OR DELETE ON public.quotation_email_attempts
FOR EACH ROW EXECUTE FUNCTION public.guard_quotation_email_attempt();

-- ====================================================================
-- 4. CONTRACT / CURRENT / CONSTRAINTS / GUARDS
-- ====================================================================
-- KAN-50 approved foundation. Review only; caller owns transaction.
-- Requires baseline contracts/quotations/transport_requests/accounts.
-- No backfill: absent pointer with existing contracts means NEEDS_REVIEW.
ALTER TABLE public.contracts DROP CONSTRAINT contracts_quotation_id_key;
ALTER TABLE public.contracts ADD CONSTRAINT uq_contract_request_id UNIQUE (request_id, contract_id);
CREATE TABLE public.current_contracts (
 request_id bigint NOT NULL CONSTRAINT current_contracts_pkey PRIMARY KEY,
 contract_id bigint NOT NULL,
 CONSTRAINT uq_current_contract_id UNIQUE (contract_id),
 CONSTRAINT fk_current_request FOREIGN KEY (request_id) REFERENCES public.transport_requests(request_id) ON DELETE RESTRICT,
 CONSTRAINT fk_current_contract FOREIGN KEY (request_id, contract_id) REFERENCES public.contracts(request_id, contract_id) ON DELETE RESTRICT
);
-- Current selection is an explicit Part 2/admin reconciliation action, never inferred.
-- Serialize pointer/contract mutations through the same Request lock. A pointer cannot
-- conceal another ACTIVE historical row, including legacy rows without a pointer.
CREATE FUNCTION public.kan50_guard_current_contract() RETURNS trigger LANGUAGE plpgsql
SET search_path = public, pg_catalog AS $$
DECLARE r bigint; target bigint;
BEGIN
 r := CASE WHEN TG_OP = 'DELETE' THEN OLD.request_id ELSE NEW.request_id END;
 PERFORM 1 FROM public.transport_requests WHERE request_id = r FOR UPDATE;
 IF TG_TABLE_NAME = 'current_contracts' THEN
   IF TG_OP = 'UPDATE' AND NEW.request_id <> OLD.request_id THEN
     RAISE EXCEPTION 'Current Request identity is immutable' USING ERRCODE = 'P1500';
   END IF;
   target := CASE WHEN TG_OP = 'DELETE' THEN NULL ELSE NEW.contract_id END;
   IF EXISTS (SELECT 1 FROM public.contracts WHERE request_id = r AND status = 'ACTIVE'
              AND contract_id IS DISTINCT FROM target) THEN
     RAISE EXCEPTION 'Resolve existing ACTIVE contract before selecting/removing current' USING ERRCODE = 'P1501';
   END IF;
 ELSE
   IF TG_OP = 'DELETE' THEN
     IF OLD.status <> 'DRAFT' THEN
       RAISE EXCEPTION 'Historical or signed contract cannot be deleted' USING ERRCODE = 'P1511';
     END IF;
     RETURN OLD;
   END IF;
   IF TG_OP = 'UPDATE' AND (NEW.request_id <> OLD.request_id OR NEW.contract_id <> OLD.contract_id) THEN
     RAISE EXCEPTION 'Contract identity is immutable' USING ERRCODE = 'P1500';
   END IF;
   IF NEW.status = 'ACTIVE' AND (NOT EXISTS (
      SELECT 1 FROM public.current_contracts WHERE request_id = r AND contract_id = NEW.contract_id)
      OR EXISTS (SELECT 1 FROM public.contracts WHERE request_id = r AND status = 'ACTIVE' AND contract_id <> NEW.contract_id)) THEN
     RAISE EXCEPTION 'ACTIVE requires explicit current selection and no other ACTIVE contract' USING ERRCODE = 'P1501';
   END IF;
 END IF;
 IF TG_OP = 'DELETE' THEN RETURN OLD; END IF;
 RETURN NEW;
END;
$$;
CREATE TRIGGER trg_kan50_current BEFORE INSERT OR UPDATE OR DELETE ON public.current_contracts
 FOR EACH ROW EXECUTE FUNCTION public.kan50_guard_current_contract();
CREATE TRIGGER trg_kan50_contract_current BEFORE INSERT OR UPDATE OR DELETE ON public.contracts
 FOR EACH ROW EXECUTE FUNCTION public.kan50_guard_current_contract();
-- Existing ambiguous/ACTIVE records remain untouched; future dependent commands must
-- use the current-resolution guard, not infer absence of ACTIVE from a missing pointer.

-- Requires baseline and KAN-51 whole VND. Signing/rejection metadata guards are installed by the following documents migration.
-- No backfill of current, evidence order, confirmations or deposit_due_at.
DO $$
BEGIN
 IF EXISTS (SELECT 1 FROM public.contracts WHERE total_amount <> trunc(total_amount)
    OR deposit_amount <> round(total_amount * deposit_percentage / 100, 0)
    OR remaining_amount <> total_amount - deposit_amount)
 OR EXISTS (SELECT 1 FROM public.current_contracts p JOIN public.contracts c
       ON c.contract_id=p.contract_id WHERE c.status NOT IN ('DRAFT','PENDING_CONFIRMATION','ACTIVE')) THEN
   RAISE EXCEPTION 'Legacy contract/current money requires explicit review; no data rewritten';
 END IF;
END;
$$;
ALTER TABLE public.contracts DROP CONSTRAINT ck_contract_deposit_formula;
ALTER TABLE public.contracts ADD CONSTRAINT ck_contract_deposit_formula CHECK (deposit_amount = round(total_amount * deposit_percentage / 100, 0));
ALTER TABLE public.contracts ADD CONSTRAINT ck_contract_whole_vnd CHECK (total_amount = trunc(total_amount) AND deposit_amount = trunc(deposit_amount) AND remaining_amount = trunc(remaining_amount));
ALTER TABLE public.contracts ADD COLUMN deposit_due_at timestamptz;
ALTER TABLE public.contracts ADD CONSTRAINT ck_contract_deposit_deadline CHECK (deposit_due_at IS NULL OR (sent_at IS NOT NULL AND deposit_due_at = sent_at + interval '48 hours'));
CREATE FUNCTION public.kan50_guard_source_contract() RETURNS trigger LANGUAGE plpgsql
SET search_path = public, pg_catalog AS $$
DECLARE target_status text;
BEGIN
 IF TG_TABLE_NAME = 'current_contracts' THEN
   IF TG_OP <> 'DELETE' THEN
     SELECT status INTO target_status FROM public.contracts WHERE contract_id=NEW.contract_id FOR SHARE;
     IF target_status NOT IN ('DRAFT','PENDING_CONFIRMATION','ACTIVE') THEN
       RAISE EXCEPTION 'Current contract must be DRAFT/PENDING_CONFIRMATION/ACTIVE' USING ERRCODE='P1510';
     END IF;
   END IF;
 ELSE
   IF TG_OP='INSERT' AND NEW.sent_at IS NOT NULL THEN
     RAISE EXCEPTION 'A new contract cannot already have a successful email timestamp' USING ERRCODE='P1512';
   END IF;
   IF TG_OP='UPDATE' THEN
     IF OLD.status='ACTIVE' AND NEW.status IS DISTINCT FROM OLD.status THEN
       RAISE EXCEPTION 'Cannot replace or change an ACTIVE contract' USING ERRCODE='P1511';
     END IF;
     IF OLD.deposit_due_at IS NOT NULL AND NEW.deposit_due_at IS DISTINCT FROM OLD.deposit_due_at THEN
       RAISE EXCEPTION 'Deposit deadline cannot be extended or removed' USING ERRCODE='P1512';
     END IF;
     IF OLD.sent_at IS NOT NULL AND NEW.sent_at IS DISTINCT FROM OLD.sent_at THEN
       RAISE EXCEPTION 'First successful email timestamp is immutable' USING ERRCODE='P1512';
     END IF;
     IF OLD.sent_at IS NULL AND NEW.sent_at IS NOT NULL AND
         (NEW.status <> 'ACTIVE' OR NEW.deposit_due_at IS DISTINCT FROM NEW.sent_at + interval '48 hours') THEN
       RAISE EXCEPTION 'First successful contract email must persist the 48h deadline' USING ERRCODE='P1512';
     END IF;
   END IF;
 END IF;
 IF TG_OP='DELETE' THEN RETURN OLD; END IF;
 RETURN NEW;
END;
$$;
CREATE TRIGGER trg_kan50_source_contract BEFORE INSERT OR UPDATE ON public.contracts
 FOR EACH ROW EXECUTE FUNCTION public.kan50_guard_source_contract();
CREATE TRIGGER trg_kan50_source_current BEFORE INSERT OR UPDATE OR DELETE ON public.current_contracts
 FOR EACH ROW EXECUTE FUNCTION public.kan50_guard_source_contract();

-- Deferred: a replacement transaction can supersede old + change pointer atomically.
CREATE FUNCTION public.kan50_validate_current_final_state() RETURNS trigger LANGUAGE plpgsql
SET search_path = public, pg_catalog AS $$
BEGIN
 IF EXISTS (SELECT 1 FROM public.current_contracts p JOIN public.contracts c ON c.contract_id=p.contract_id
     WHERE p.request_id=NEW.request_id AND c.status NOT IN ('DRAFT','PENDING_CONFIRMATION','ACTIVE')) THEN
   RAISE EXCEPTION 'Current pointer references a historical contract' USING ERRCODE='P1510';
 END IF;
 RETURN NULL;
END;
$$;
CREATE CONSTRAINT TRIGGER trg_kan50_current_final AFTER UPDATE ON public.contracts
 DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION public.kan50_validate_current_final_state();


-- ====================================================================
-- 5. SNAPSHOT / DOCUMENTS / INDEX / TRIGGER
-- ====================================================================
-- KAN-50 approved document foundation. Review only; caller owns transaction.
-- Empty additive tables; no fake snapshots, files or signing evidence for old rows.
CREATE TABLE public.contract_snapshots (
 contract_id bigint NOT NULL CONSTRAINT contract_snapshots_pkey PRIMARY KEY,
 schema_version integer NOT NULL,
 payload jsonb NOT NULL,
 frozen_at timestamptz,
 frozen_by bigint,
 CONSTRAINT ck_snapshot_version CHECK (schema_version > 0),
 CONSTRAINT ck_snapshot_object CHECK (jsonb_typeof(payload) = 'object'),
 CONSTRAINT ck_snapshot_frozen CHECK ((frozen_at IS NULL) = (frozen_by IS NULL)),
 CONSTRAINT fk_contract_snapshots_contract FOREIGN KEY (contract_id) REFERENCES public.contracts(contract_id) ON DELETE RESTRICT,
 CONSTRAINT fk_contract_snapshots_frozen_by FOREIGN KEY (frozen_by) REFERENCES public.accounts(account_id) ON DELETE RESTRICT
);
CREATE TABLE public.contract_document_sets (
 id bigint GENERATED ALWAYS AS IDENTITY CONSTRAINT contract_document_sets_pkey PRIMARY KEY,
 contract_id bigint NOT NULL,
 purpose varchar(30) NOT NULL,
 created_at timestamptz NOT NULL,
 created_by bigint NOT NULL,
 frozen_at timestamptz,
 frozen_by bigint,
 CONSTRAINT uq_contract_document_sets_contract UNIQUE (id, contract_id),
 CONSTRAINT ck_document_purpose CHECK (purpose IN ('EXPORTED_FOR_SIGNATURE','SIGNED_EVIDENCE')),
 CONSTRAINT ck_document_frozen CHECK ((frozen_at IS NULL) = (frozen_by IS NULL)),
 CONSTRAINT fk_contract_document_sets_contract FOREIGN KEY (contract_id) REFERENCES public.contracts(contract_id) ON DELETE RESTRICT,
 CONSTRAINT fk_contract_document_sets_created_by FOREIGN KEY (created_by) REFERENCES public.accounts(account_id) ON DELETE RESTRICT,
 CONSTRAINT fk_contract_document_sets_frozen_by FOREIGN KEY (frozen_by) REFERENCES public.accounts(account_id) ON DELETE RESTRICT
);
CREATE TABLE public.contract_document_files (
 id bigint GENERATED ALWAYS AS IDENTITY CONSTRAINT contract_document_files_pkey PRIMARY KEY,
 position integer,
 set_id bigint NOT NULL,
 contract_id bigint NOT NULL,
 storage_key varchar(500) NOT NULL,
 original_name varchar(255) NOT NULL,
 content_type varchar(150) NOT NULL,
 byte_length bigint NOT NULL,
 sha256 varchar(64) NOT NULL,
 uploaded_at timestamptz NOT NULL,
 uploaded_by bigint NOT NULL,
 CONSTRAINT uq_contract_document_files_contract UNIQUE (id, contract_id),
 CONSTRAINT uq_document_storage_key UNIQUE (storage_key),
 CONSTRAINT ck_file_size CHECK (byte_length > 0),
 CONSTRAINT ck_evidence_position CHECK (position IS NULL OR position > 0),
 CONSTRAINT ck_file_hash CHECK (sha256 ~ '^[0-9a-f]{64}$'),
 CONSTRAINT ck_file_text CHECK (length(btrim(storage_key)) > 0 AND length(btrim(original_name)) > 0 AND length(btrim(content_type)) > 0),
 CONSTRAINT fk_contract_document_files_set_contract FOREIGN KEY (set_id, contract_id) REFERENCES public.contract_document_sets(id, contract_id) ON DELETE RESTRICT,
 CONSTRAINT fk_contract_document_files_uploaded_by FOREIGN KEY (uploaded_by) REFERENCES public.accounts(account_id) ON DELETE RESTRICT
);
CREATE TABLE public.contract_signing_records (
 id bigint GENERATED ALWAYS AS IDENTITY CONSTRAINT contract_signing_records_pkey PRIMARY KEY,
 pages_and_signatures_confirmed boolean,
 contract_id bigint NOT NULL,
 evidence_set_id bigint NOT NULL,
 recorded_by bigint NOT NULL,
 recorded_at timestamptz NOT NULL,
 completed_signing_at timestamptz NOT NULL,
 CONSTRAINT uq_signing_contract UNIQUE (contract_id),
 CONSTRAINT ck_signing_times CHECK (completed_signing_at <= recorded_at),
 CONSTRAINT fk_contract_signing_records_set_contract FOREIGN KEY (evidence_set_id, contract_id) REFERENCES public.contract_document_sets(id, contract_id) ON DELETE RESTRICT,
 CONSTRAINT fk_contract_signing_records_recorded_by FOREIGN KEY (recorded_by) REFERENCES public.accounts(account_id) ON DELETE RESTRICT
);
CREATE TABLE public.contract_pdf_exports (
 id bigint GENERATED ALWAYS AS IDENTITY CONSTRAINT contract_pdf_exports_pkey PRIMARY KEY,
 contract_id bigint NOT NULL,
 document_file_id bigint NOT NULL,
 exported_by bigint NOT NULL,
 exported_at timestamptz NOT NULL,
 CONSTRAINT fk_export_file_contract FOREIGN KEY (document_file_id, contract_id) REFERENCES public.contract_document_files(id, contract_id) ON DELETE RESTRICT,
 CONSTRAINT fk_contract_pdf_exports_exported_by FOREIGN KEY (exported_by) REFERENCES public.accounts(account_id) ON DELETE RESTRICT
);
ALTER TABLE public.contract_responses ADD COLUMN recorded_by bigint;
ALTER TABLE public.contract_responses ADD CONSTRAINT fk_contract_response_recorded_by FOREIGN KEY (recorded_by) REFERENCES public.accounts(account_id) ON DELETE RESTRICT;
-- No backfill: NULL means internal recorder unknown/not applicable (public response).
CREATE FUNCTION public.kan50_guard_frozen_document() RETURNS trigger LANGUAGE plpgsql
SET search_path = public, pg_catalog AS $$
DECLARE parent public.contract_document_sets; old_parent public.contract_document_sets; c bigint;
BEGIN
 IF TG_TABLE_NAME = 'contract_snapshots' THEN
   IF TG_OP <> 'INSERT' AND OLD.frozen_at IS NOT NULL THEN
     RAISE EXCEPTION 'Frozen snapshot is immutable' USING ERRCODE = 'P1502';
   END IF;
   IF TG_OP = 'UPDATE' AND NEW.contract_id <> OLD.contract_id THEN
     RAISE EXCEPTION 'Snapshot identity is immutable' USING ERRCODE = 'P1502';
   END IF;
 ELSIF TG_TABLE_NAME = 'contract_document_sets' THEN
   IF TG_OP <> 'INSERT' AND OLD.frozen_at IS NOT NULL THEN
     RAISE EXCEPTION 'Frozen document set is immutable' USING ERRCODE = 'P1502';
   END IF;
   IF TG_OP = 'UPDATE' AND (NEW.contract_id <> OLD.contract_id OR NEW.id <> OLD.id OR NEW.purpose <> OLD.purpose
       OR NEW.created_at <> OLD.created_at OR NEW.created_by <> OLD.created_by) THEN
     RAISE EXCEPTION 'Document set identity/purpose is immutable' USING ERRCODE = 'P1502';
   END IF;
   IF TG_OP <> 'DELETE' AND NEW.frozen_at IS NOT NULL AND NOT EXISTS (
       SELECT 1 FROM public.contract_document_files WHERE set_id = NEW.id AND contract_id = NEW.contract_id) THEN
     RAISE EXCEPTION 'Cannot freeze an empty document set' USING ERRCODE = 'P1503';
   END IF;
 ELSE
   -- Relinking is never permitted. Lock the parent to serialize file writes with freeze.
   IF TG_OP = 'UPDATE' AND (NEW.set_id <> OLD.set_id OR NEW.contract_id <> OLD.contract_id OR NEW.id <> OLD.id) THEN
     RAISE EXCEPTION 'Document file identity is immutable' USING ERRCODE = 'P1502';
   END IF;
   c := CASE WHEN TG_OP = 'DELETE' THEN OLD.set_id ELSE NEW.set_id END;
   SELECT * INTO parent FROM public.contract_document_sets WHERE id = c FOR UPDATE;
   IF parent.frozen_at IS NOT NULL THEN
     RAISE EXCEPTION 'Files of a frozen set are immutable' USING ERRCODE = 'P1502';
   END IF;
 END IF;
 IF TG_OP = 'DELETE' THEN RETURN OLD; END IF;
 RETURN NEW;
END;
$$;
CREATE TRIGGER trg_kan50_snapshot BEFORE INSERT OR UPDATE OR DELETE ON public.contract_snapshots
 FOR EACH ROW EXECUTE FUNCTION public.kan50_guard_frozen_document();
CREATE TRIGGER trg_kan50_set BEFORE INSERT OR UPDATE OR DELETE ON public.contract_document_sets
 FOR EACH ROW EXECUTE FUNCTION public.kan50_guard_frozen_document();
CREATE TRIGGER trg_kan50_file BEFORE INSERT OR UPDATE OR DELETE ON public.contract_document_files
 FOR EACH ROW EXECUTE FUNCTION public.kan50_guard_frozen_document();
CREATE FUNCTION public.kan50_guard_document_record() RETURNS trigger LANGUAGE plpgsql
SET search_path = public, pg_catalog AS $$
DECLARE s public.contract_document_sets; signed_at timestamptz;
BEGIN
 IF TG_OP <> 'INSERT' THEN
   RAISE EXCEPTION 'Export/signing history is immutable' USING ERRCODE = 'P1502';
 END IF;
 IF TG_TABLE_NAME = 'contract_signing_records' THEN
   SELECT accepted_at INTO signed_at FROM public.contracts WHERE contract_id = NEW.contract_id FOR UPDATE;
   SELECT * INTO s FROM public.contract_document_sets WHERE id = NEW.evidence_set_id AND contract_id = NEW.contract_id FOR SHARE;
   IF s.id IS NULL OR s.purpose <> 'SIGNED_EVIDENCE' OR s.frozen_at IS NULL
      OR NOT EXISTS (SELECT 1 FROM public.contract_document_files WHERE set_id = s.id AND contract_id = NEW.contract_id)
      OR signed_at IS DISTINCT FROM NEW.completed_signing_at THEN
     RAISE EXCEPTION 'Signing record requires frozen evidence and matching accepted_at' USING ERRCODE = 'P1503';
   END IF;
 ELSE
   SELECT ds.* INTO s FROM public.contract_document_sets ds JOIN public.contract_document_files f ON f.set_id = ds.id AND f.contract_id = ds.contract_id
    WHERE f.id = NEW.document_file_id AND f.contract_id = NEW.contract_id FOR SHARE OF ds;
   IF s.id IS NULL OR s.purpose <> 'EXPORTED_FOR_SIGNATURE' OR s.frozen_at IS NULL THEN
     RAISE EXCEPTION 'PDF export requires a frozen export document' USING ERRCODE = 'P1503';
   END IF;
 END IF;
 RETURN NEW;
END;
$$;
CREATE TRIGGER trg_kan50_signing BEFORE INSERT OR UPDATE OR DELETE ON public.contract_signing_records
 FOR EACH ROW EXECUTE FUNCTION public.kan50_guard_document_record();
CREATE TRIGGER trg_kan50_export BEFORE INSERT OR UPDATE OR DELETE ON public.contract_pdf_exports
 FOR EACH ROW EXECUTE FUNCTION public.kan50_guard_document_record();
-- accepted_at/sent_at are never rewritten by these migrations or metadata triggers.

CREATE UNIQUE INDEX uq_document_file_position ON public.contract_document_files(set_id, position) WHERE position IS NOT NULL;

CREATE FUNCTION public.kan50_guard_evidence_source() RETURNS trigger LANGUAGE plpgsql
SET search_path = public, pg_catalog AS $$
DECLARE state text; purpose text; file_count bigint; file_bytes numeric; request bigint;
BEGIN
 SELECT request_id INTO request FROM public.contracts WHERE contract_id=NEW.contract_id;
 PERFORM 1 FROM public.transport_requests WHERE request_id=request FOR UPDATE;
 SELECT status INTO state FROM public.contracts WHERE contract_id=NEW.contract_id FOR UPDATE;
 IF TG_TABLE_NAME='contract_signing_records' THEN
   IF state <> 'PENDING_CONFIRMATION' OR NEW.pages_and_signatures_confirmed IS NOT TRUE OR NOT EXISTS (
     SELECT 1 FROM public.current_contracts WHERE contract_id=NEW.contract_id) OR NOT EXISTS (
     SELECT 1 FROM public.accounts WHERE account_id=NEW.recorded_by AND role='ADMIN') THEN
     RAISE EXCEPTION 'Signing requires current pending contract, Admin and explicit confirmation' USING ERRCODE='P1514';
   END IF;
   IF EXISTS (SELECT 1 FROM public.contract_document_files WHERE set_id=NEW.evidence_set_id AND position IS NULL) THEN
     RAISE EXCEPTION 'Legacy evidence order requires review' USING ERRCODE='P1515';
   END IF;
 ELSE
   SELECT s.purpose INTO purpose FROM public.contract_document_sets s WHERE s.id=NEW.set_id;
   IF state='ACTIVE' THEN
     RAISE EXCEPTION 'Cannot change ACTIVE evidence' USING ERRCODE='P1511';
   END IF;
   IF NEW.position IS NULL THEN RAISE EXCEPTION 'File order is required' USING ERRCODE='P1515'; END IF;
   IF purpose='SIGNED_EVIDENCE' THEN
     IF NEW.content_type NOT IN ('application/pdf','image/jpeg','image/png') OR NEW.byte_length>5000000 THEN
       RAISE EXCEPTION 'Evidence type/size is not allowed' USING ERRCODE='P1515';
     END IF;
     SELECT count(*),coalesce(sum(f.byte_length),0) INTO file_count,file_bytes
      FROM public.contract_document_files f JOIN public.contract_document_sets s ON s.id=f.set_id
      WHERE f.contract_id=NEW.contract_id AND s.purpose='SIGNED_EVIDENCE' AND f.id IS DISTINCT FROM NEW.id;
     IF file_count+1>10 OR file_bytes+NEW.byte_length>10000000 THEN
       RAISE EXCEPTION 'Evidence exceeds 10 files or 10 MB' USING ERRCODE='P1515';
     END IF;
   END IF;
 END IF;
 RETURN NEW;
END;
$$;
CREATE TRIGGER trg_aa_kan50_evidence_source BEFORE INSERT OR UPDATE ON public.contract_document_files
 FOR EACH ROW EXECUTE FUNCTION public.kan50_guard_evidence_source();
CREATE TRIGGER trg_aa_kan50_signing_source BEFORE INSERT ON public.contract_signing_records
 FOR EACH ROW EXECUTE FUNCTION public.kan50_guard_evidence_source();

CREATE FUNCTION public.kan50_guard_active_document() RETURNS trigger LANGUAGE plpgsql
SET search_path = public, pg_catalog AS $$
DECLARE c bigint; request bigint;
BEGIN
 c := CASE WHEN TG_OP='DELETE' THEN OLD.contract_id ELSE NEW.contract_id END;
 SELECT request_id INTO request FROM public.contracts WHERE contract_id=c;
 PERFORM 1 FROM public.transport_requests WHERE request_id=request FOR UPDATE;
 PERFORM 1 FROM public.contracts WHERE contract_id=c AND status='ACTIVE' FOR UPDATE;
 IF FOUND THEN RAISE EXCEPTION 'ACTIVE documents are immutable' USING ERRCODE='P1511'; END IF;
 IF TG_OP='DELETE' THEN RETURN OLD; END IF;
 RETURN NEW;
END;
$$;
CREATE TRIGGER trg_aa_kan50_active_set BEFORE INSERT OR UPDATE OR DELETE ON public.contract_document_sets
 FOR EACH ROW EXECUTE FUNCTION public.kan50_guard_active_document();
CREATE TRIGGER trg_aa_kan50_active_snapshot BEFORE INSERT OR UPDATE OR DELETE ON public.contract_snapshots
 FOR EACH ROW EXECUTE FUNCTION public.kan50_guard_active_document();
CREATE TRIGGER trg_aa_kan50_active_file_delete BEFORE DELETE ON public.contract_document_files
 FOR EACH ROW EXECUTE FUNCTION public.kan50_guard_active_document();
-- Actual decoding/content inspection and authenticated file delivery remain Part 2.
-- SMTP recovery and payment expiry are not executed in this migration.

-- These guards depend on recorded_by/signing tables introduced in THIS migration,
-- avoiding forward references from the version/current foundation migration.
CREATE FUNCTION public.kan50_guard_contract_confirmation() RETURNS trigger LANGUAGE plpgsql
SET search_path = public, pg_catalog AS $$
BEGIN
     IF OLD.status IS DISTINCT FROM NEW.status AND NEW.status='REJECTED' AND NOT EXISTS (
       SELECT 1 FROM public.contract_responses r JOIN public.accounts a ON a.account_id=r.recorded_by
       WHERE r.contract_id=NEW.contract_id AND r.response_type='REJECTED'
         AND length(btrim(r.customer_comment))>0 AND a.role='ADMIN') THEN
       RAISE EXCEPTION 'Rejection requires an Admin recorder and reason' USING ERRCODE='P1513';
     END IF;
     IF OLD.status IS DISTINCT FROM NEW.status AND NEW.status='ACTIVE' AND NOT EXISTS (
       SELECT 1 FROM public.contract_signing_records r WHERE r.contract_id=NEW.contract_id
         AND r.completed_signing_at=NEW.accepted_at AND r.pages_and_signatures_confirmed IS TRUE) THEN
       RAISE EXCEPTION 'ACTIVE requires confirmed signing evidence' USING ERRCODE='P1514';
     END IF;
 RETURN NEW;
END;
$$;
CREATE TRIGGER trg_kan50_contract_confirmation BEFORE UPDATE ON public.contracts
 FOR EACH ROW EXECUTE FUNCTION public.kan50_guard_contract_confirmation();

-- ====================================================================
-- 6. CONTRACT EMAIL OUTBOX / ATTEMPTS (separate from LOG-20)
-- ====================================================================
CREATE TABLE public.contract_email_jobs (
 id bigint GENERATED ALWAYS AS IDENTITY CONSTRAINT contract_email_jobs_pkey PRIMARY KEY,
 contract_id bigint NOT NULL,
 CONSTRAINT uq_contract_email_contract UNIQUE(contract_id),
 CONSTRAINT fk_contract_email_contract FOREIGN KEY(contract_id) REFERENCES public.contracts(contract_id) ON DELETE RESTRICT,
 protected_payload text NOT NULL CHECK(length(protected_payload)>0),
 protected_link text,
 state varchar(20) NOT NULL DEFAULT 'PENDING' CHECK(state IN ('PENDING','PROCESSING','SENT','FAILED','UNKNOWN')),
 attempt_count integer NOT NULL DEFAULT 0 CHECK(attempt_count>=0),
 cycle_attempt integer NOT NULL DEFAULT 0 CHECK(cycle_attempt BETWEEN 0 AND 4),
 available_at timestamptz NOT NULL,
 worker_id uuid, generation bigint NOT NULL DEFAULT 0 CHECK(generation>=0), lease_until timestamptz,
 first_sent_at timestamptz, error_code varchar(100), created_at timestamptz NOT NULL,
 CONSTRAINT ck_contract_email_sent CHECK(state<>'SENT' OR first_sent_at IS NOT NULL),
 CONSTRAINT ck_contract_email_lease CHECK ((state='PROCESSING')=(worker_id IS NOT NULL AND lease_until IS NOT NULL))
);
CREATE INDEX ix_contract_email_ready ON public.contract_email_jobs(state,available_at);
CREATE TABLE public.contract_email_attempts (
 id bigint GENERATED ALWAYS AS IDENTITY CONSTRAINT contract_email_attempts_pkey PRIMARY KEY,
 job_id bigint NOT NULL,
 CONSTRAINT fk_contract_email_attempt_job FOREIGN KEY(job_id) REFERENCES public.contract_email_jobs(id) ON DELETE RESTRICT,
 number integer NOT NULL CHECK(number>0), worker_id uuid NOT NULL, generation bigint NOT NULL CHECK(generation>0),
 started_at timestamptz NOT NULL, completed_at timestamptz, transport_success_at timestamptz,
 outcome varchar(20) NOT NULL DEFAULT 'PROCESSING' CHECK(outcome IN ('PROCESSING','SENT','FAILED','UNKNOWN')),
 error_code varchar(100), transient_failure boolean NOT NULL DEFAULT false,
 CONSTRAINT uq_contract_email_attempt_number UNIQUE(job_id,number),
 CONSTRAINT ck_contract_attempt_success CHECK(transport_success_at IS NULL OR outcome='SENT')
);
CREATE FUNCTION public.log25_guard_contract_email() RETURNS trigger LANGUAGE plpgsql
SET search_path=public,pg_catalog AS $$
BEGIN
 IF TG_OP='DELETE' THEN RAISE EXCEPTION 'Email history cannot be deleted' USING ERRCODE='P1550'; END IF;
 IF TG_TABLE_NAME='contract_email_jobs' THEN
  IF TG_OP='INSERT' AND NOT EXISTS(SELECT 1 FROM public.contracts WHERE contract_id=NEW.contract_id AND status='ACTIVE') THEN
   RAISE EXCEPTION 'Contract email requires ACTIVE signed contract' USING ERRCODE='P1550';
  END IF;
  IF TG_OP='UPDATE' AND (NEW.contract_id<>OLD.contract_id OR NEW.protected_payload<>OLD.protected_payload
     OR NEW.created_at<>OLD.created_at OR (OLD.protected_link IS NOT NULL AND NEW.protected_link IS DISTINCT FROM OLD.protected_link)
     OR (OLD.first_sent_at IS NOT NULL AND NEW.first_sent_at IS DISTINCT FROM OLD.first_sent_at)) THEN
   RAISE EXCEPTION 'Email payload/link/first success are immutable' USING ERRCODE='P1550';
  END IF;
 ELSE
  IF NOT EXISTS(SELECT 1 FROM public.contract_email_jobs j WHERE j.id=NEW.job_id AND j.state='PROCESSING'
    AND j.worker_id=NEW.worker_id AND j.generation=NEW.generation AND j.attempt_count=NEW.number) THEN
   RAISE EXCEPTION 'Attempt does not own the current claim' USING ERRCODE='P1552';
  END IF;
  IF TG_OP='UPDATE' AND (OLD.completed_at IS NOT NULL OR NEW.job_id<>OLD.job_id OR NEW.number<>OLD.number
    OR NEW.worker_id<>OLD.worker_id OR NEW.generation<>OLD.generation OR NEW.started_at<>OLD.started_at) THEN
   RAISE EXCEPTION 'Completed attempt is immutable' USING ERRCODE='P1550';
  END IF;
 END IF;
 RETURN NEW;
END;
$$;
CREATE TRIGGER trg_log25_contract_email BEFORE INSERT OR UPDATE OR DELETE ON public.contract_email_jobs FOR EACH ROW EXECUTE FUNCTION public.log25_guard_contract_email();
CREATE TRIGGER trg_log25_contract_attempt BEFORE INSERT OR UPDATE OR DELETE ON public.contract_email_attempts FOR EACH ROW EXECUTE FUNCTION public.log25_guard_contract_email();
CREATE FUNCTION public.log25_require_activation_job() RETURNS trigger LANGUAGE plpgsql
SET search_path=public,pg_catalog AS $$
BEGIN
 IF OLD.status IS DISTINCT FROM NEW.status AND NEW.status='ACTIVE' AND NOT EXISTS(SELECT 1 FROM public.contract_email_jobs WHERE contract_id=NEW.contract_id) THEN
  RAISE EXCEPTION 'Activation and durable email job must commit together' USING ERRCODE='P1551';
 END IF;
 RETURN NULL;
END;
$$;
CREATE CONSTRAINT TRIGGER trg_log25_activation_job AFTER UPDATE ON public.contracts DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION public.log25_require_activation_job();
-- No data migration, fake evidence, automatic current selection or email is performed.
