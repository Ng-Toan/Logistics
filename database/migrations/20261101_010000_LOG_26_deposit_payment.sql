-- Forward-only KAN-58..63 payment foundation. LOG-25 history remains immutable.
ALTER TABLE public.contracts DROP CONSTRAINT contracts_status_check;
ALTER TABLE public.contracts ADD CONSTRAINT contracts_status_check CHECK (status IN
 ('DRAFT','PENDING_CONFIRMATION','ACTIVE','REJECTED','REVISION_REQUESTED','SUPERSEDED','EXPIRED_UNPAID_DEPOSIT'));
ALTER TABLE public.contracts DROP CONSTRAINT ck_contract_accepted_time;
ALTER TABLE public.contracts ADD CONSTRAINT ck_contract_accepted_time CHECK
 (status NOT IN ('ACTIVE','EXPIRED_UNPAID_DEPOSIT') OR accepted_at IS NOT NULL);

CREATE TABLE public.contract_deposit_links (
 contract_id bigint PRIMARY KEY REFERENCES public.contracts(contract_id) ON DELETE RESTRICT,
 token_hash char(64) NOT NULL UNIQUE,
 protected_token text NOT NULL,
 protected_url text NOT NULL,
 created_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP,
 CONSTRAINT ck_deposit_token_hash CHECK (token_hash ~ '^[0-9a-f]{64}$')
);

ALTER TABLE public.payment_transactions ADD COLUMN merchant_reference varchar(100);
ALTER TABLE public.payment_transactions ADD COLUMN gateway_created_at timestamptz;
ALTER TABLE public.payment_transactions ADD COLUMN gateway_expires_at timestamptz;
ALTER TABLE public.payment_transactions ADD COLUMN gateway_ip varchar(45);
ALTER TABLE public.payment_transactions ADD COLUMN payment_url text;
CREATE UNIQUE INDEX uq_payment_merchant_reference ON public.payment_transactions(merchant_reference)
 WHERE merchant_reference IS NOT NULL;
CREATE UNIQUE INDEX uq_payment_one_pending_deposit ON public.payment_transactions(contract_id)
 WHERE purpose='DEPOSIT' AND status='PENDING';
ALTER TABLE public.payment_transactions ADD CONSTRAINT ck_payment_gateway_context CHECK
 (merchant_reference IS NULL OR (gateway_created_at IS NOT NULL AND gateway_expires_at > gateway_created_at
  AND gateway_ip IS NOT NULL AND payment_url IS NOT NULL));

ALTER TABLE public.payment_callback_logs DROP CONSTRAINT payment_callback_logs_callback_type_check;
ALTER TABLE public.payment_callback_logs ADD CONSTRAINT payment_callback_logs_callback_type_check
 CHECK (callback_type IN ('RETURN_URL','IPN','QUERY_DR'));

-- Keep an expired, signed contract selected as current for history and reconciliation.
CREATE OR REPLACE FUNCTION public.kan50_guard_current_contract() RETURNS trigger LANGUAGE plpgsql
SET search_path = public, pg_catalog AS $$
DECLARE r bigint; target bigint;
BEGIN
 r := CASE WHEN TG_OP = 'DELETE' THEN OLD.request_id ELSE NEW.request_id END;
 PERFORM 1 FROM public.transport_requests WHERE request_id = r FOR UPDATE;
 IF TG_TABLE_NAME = 'current_contracts' THEN
   IF TG_OP = 'UPDATE' AND NEW.request_id <> OLD.request_id THEN
     RAISE EXCEPTION 'Current Request identity is immutable' USING ERRCODE='P1500';
   END IF;
   target := CASE WHEN TG_OP = 'DELETE' THEN NULL ELSE NEW.contract_id END;
   IF EXISTS (SELECT 1 FROM public.contracts WHERE request_id=r
       AND status IN ('ACTIVE','EXPIRED_UNPAID_DEPOSIT') AND contract_id IS DISTINCT FROM target) THEN
     RAISE EXCEPTION 'Signed contract must remain current' USING ERRCODE='P1501';
   END IF;
 ELSE
   IF TG_OP='DELETE' THEN
     IF OLD.status <> 'DRAFT' THEN RAISE EXCEPTION 'Signed contract cannot be deleted' USING ERRCODE='P1511'; END IF;
     RETURN OLD;
   END IF;
   IF TG_OP='UPDATE' AND (NEW.request_id <> OLD.request_id OR NEW.contract_id <> OLD.contract_id) THEN
     RAISE EXCEPTION 'Contract identity is immutable' USING ERRCODE='P1500';
   END IF;
   IF NEW.status IN ('ACTIVE','EXPIRED_UNPAID_DEPOSIT') AND (NOT EXISTS
       (SELECT 1 FROM public.current_contracts WHERE request_id=r AND contract_id=NEW.contract_id)
       OR EXISTS (SELECT 1 FROM public.contracts WHERE request_id=r
         AND status IN ('ACTIVE','EXPIRED_UNPAID_DEPOSIT') AND contract_id<>NEW.contract_id)) THEN
     RAISE EXCEPTION 'Signed contract requires unique current selection' USING ERRCODE='P1501';
   END IF;
 END IF;
 IF TG_OP = 'DELETE' THEN RETURN OLD; END IF;
 RETURN NEW;
END;
$$;

CREATE OR REPLACE FUNCTION public.kan50_guard_source_contract() RETURNS trigger LANGUAGE plpgsql
SET search_path = public, pg_catalog AS $$
DECLARE target_status text;
BEGIN
 IF TG_TABLE_NAME='current_contracts' THEN
   IF TG_OP<>'DELETE' THEN
     SELECT status INTO target_status FROM public.contracts WHERE contract_id=NEW.contract_id FOR SHARE;
     IF target_status NOT IN ('DRAFT','PENDING_CONFIRMATION','ACTIVE','EXPIRED_UNPAID_DEPOSIT') THEN
       RAISE EXCEPTION 'Current contract status invalid' USING ERRCODE='P1510';
     END IF;
   END IF;
 ELSE
   IF TG_OP='INSERT' AND NEW.sent_at IS NOT NULL THEN
     RAISE EXCEPTION 'New contract cannot have sent_at' USING ERRCODE='P1512';
   END IF;
   IF TG_OP='UPDATE' THEN
     IF OLD.accepted_at IS NOT NULL AND NEW.accepted_at IS DISTINCT FROM OLD.accepted_at THEN
       RAISE EXCEPTION 'Signed acceptance timestamp is immutable' USING ERRCODE='P1512';
     END IF;
     IF OLD.status IN ('ACTIVE','EXPIRED_UNPAID_DEPOSIT') AND
       (NEW.deposit_amount IS DISTINCT FROM OLD.deposit_amount
        OR NEW.total_amount IS DISTINCT FROM OLD.total_amount) THEN
       RAISE EXCEPTION 'Signed contract amount is immutable' USING ERRCODE='P1512';
     END IF;
     IF OLD.status='ACTIVE' AND NEW.status IS DISTINCT FROM OLD.status AND NOT
       (NEW.status='EXPIRED_UNPAID_DEPOSIT' AND OLD.deposit_due_at<=CURRENT_TIMESTAMP
        AND NOT EXISTS (SELECT 1 FROM public.payment_transactions p WHERE p.contract_id=OLD.contract_id
          AND p.purpose='DEPOSIT' AND p.status='SUCCESS')) THEN
       RAISE EXCEPTION 'ACTIVE can only expire unpaid after deadline' USING ERRCODE='P1511';
     END IF;
     IF OLD.status='EXPIRED_UNPAID_DEPOSIT' AND NEW.status IS DISTINCT FROM OLD.status THEN
       RAISE EXCEPTION 'Expired contract requires manual reconciliation' USING ERRCODE='P1511';
     END IF;
     IF OLD.deposit_due_at IS NOT NULL AND NEW.deposit_due_at IS DISTINCT FROM OLD.deposit_due_at THEN
       RAISE EXCEPTION 'Deposit deadline is immutable' USING ERRCODE='P1512';
     END IF;
     IF OLD.sent_at IS NOT NULL AND NEW.sent_at IS DISTINCT FROM OLD.sent_at THEN
       RAISE EXCEPTION 'First successful email timestamp is immutable' USING ERRCODE='P1512';
     END IF;
     IF OLD.sent_at IS NULL AND NEW.sent_at IS NOT NULL AND
       (NEW.status<>'ACTIVE' OR NEW.deposit_due_at IS DISTINCT FROM NEW.sent_at+interval '48 hours') THEN
       RAISE EXCEPTION 'First email requires 48 hour deadline' USING ERRCODE='P1512';
     END IF;
   END IF;
 END IF;
 IF TG_OP='DELETE' THEN RETURN OLD; END IF;
 RETURN NEW;
END;
$$;

CREATE OR REPLACE FUNCTION public.kan50_validate_current_final_state() RETURNS trigger LANGUAGE plpgsql
SET search_path = public, pg_catalog AS $$
BEGIN
 IF EXISTS (SELECT 1 FROM public.current_contracts p JOIN public.contracts c ON c.contract_id=p.contract_id
    WHERE p.request_id=NEW.request_id AND c.status NOT IN
      ('DRAFT','PENDING_CONFIRMATION','ACTIVE','EXPIRED_UNPAID_DEPOSIT')) THEN
   RAISE EXCEPTION 'Current pointer references historical contract' USING ERRCODE='P1510';
 END IF;
 RETURN NULL;
END;
$$;

-- Existing dispatch trigger checks amount/status. This additional gate requires
-- the exact paid contract to be the explicitly selected current contract.
-- Its name sorts after trg_validate_trip_dispatch so that the existing trigger
-- has already locked and validated the complete Request ancestry.
CREATE FUNCTION public.kan58_guard_current_deposit_trip() RETURNS trigger LANGUAGE plpgsql
SET search_path = public, pg_catalog AS $$
BEGIN
 IF NOT EXISTS (
   WITH RECURSIVE ancestry AS (
     SELECT r.request_id, r.parent_request_id, r.request_type,
            ARRAY[r.request_id]::bigint[] AS path
       FROM public.transport_requests r WHERE r.request_id=NEW.request_id
     UNION ALL
     SELECT parent.request_id, parent.parent_request_id, parent.request_type,
            ancestry.path || parent.request_id
       FROM ancestry JOIN public.transport_requests parent
         ON parent.request_id=ancestry.parent_request_id
      WHERE NOT parent.request_id = ANY(ancestry.path)
   )
   SELECT 1 FROM ancestry root
   JOIN public.current_contracts current_contract ON current_contract.request_id=root.request_id
   JOIN public.contracts c ON c.contract_id=current_contract.contract_id
   JOIN public.payment_transactions p ON p.contract_id=c.contract_id
   WHERE root.request_type='NORMAL' AND root.parent_request_id IS NULL
     AND c.status='ACTIVE' AND c.accepted_at IS NOT NULL
     AND p.purpose='DEPOSIT' AND p.status='SUCCESS'
     AND p.amount_comparison_status='EXACT' AND p.expected_amount=c.deposit_amount
     AND p.paid_amount=c.deposit_amount AND p.paid_at IS NOT NULL
     AND p.provider_reference IS NOT NULL AND length(trim(p.provider_reference))>0
 ) THEN
   RAISE EXCEPTION 'Current signed contract requires confirmed exact deposit'
     USING ERRCODE='P1051';
 END IF;
 RETURN NEW;
END;
$$;
CREATE TRIGGER trg_z_kan58_current_deposit_trip BEFORE INSERT OR UPDATE OF request_id ON public.trips
 FOR EACH ROW EXECUTE FUNCTION public.kan58_guard_current_deposit_trip();
