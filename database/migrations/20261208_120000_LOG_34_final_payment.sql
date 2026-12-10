ALTER TABLE public.payment_transactions
 ADD COLUMN confirmed_by_account_id bigint REFERENCES public.accounts(account_id),
 ADD COLUMN collection_requested_by bigint REFERENCES public.accounts(account_id),
 ADD COLUMN command_id uuid,
 DROP CONSTRAINT payment_transactions_provider_check,
 DROP CONSTRAINT ck_payment_success,
 ADD CONSTRAINT payment_transactions_provider_check CHECK ((provider = 'VNPAY_SANDBOX' AND confirmed_by_account_id IS NULL AND command_id IS NULL) OR (provider = 'MANUAL' AND purpose = 'FINAL_PAYMENT' AND status = 'SUCCESS' AND confirmed_by_account_id IS NOT NULL AND command_id IS NOT NULL AND provider_reference IS NULL AND merchant_reference IS NULL AND payment_url IS NULL)),
 ADD CONSTRAINT ck_payment_success CHECK (status <> 'SUCCESS' OR (paid_amount IS NOT NULL AND paid_amount = expected_amount AND paid_at IS NOT NULL AND amount_comparison_status IS NOT NULL AND amount_comparison_status = 'EXACT' AND (provider = 'MANUAL' OR NULLIF(trim(provider_reference),'') IS NOT NULL)));

CREATE UNIQUE INDEX uq_final_command ON public.payment_transactions(command_id) WHERE command_id IS NOT NULL;
CREATE UNIQUE INDEX uq_final_pending ON public.payment_transactions(contract_id) WHERE purpose='FINAL_PAYMENT' AND status='PENDING';

CREATE OR REPLACE FUNCTION public.log33_request_fulfillment_guard() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE data jsonb; v_contract_id bigint; total numeric; paid numeric;
BEGIN
 IF NEW.status IS NOT DISTINCT FROM OLD.status THEN RETURN NEW; END IF;
 IF OLD.status='CLOSED' THEN RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Không mở lại hồ sơ đã đóng bằng thay đổi trạng thái vận chuyển.'; END IF;
 IF OLD.status IN('IN_PROGRESS','COMPLETED') AND NEW.status IN('DRAFT','PENDING_REVIEW','APPROVED','REJECTED','READY_FOR_DISPATCH','DISPATCHED') THEN
  RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Không lùi trạng thái điều phối sau khi đã thực hiện.';
 END IF;
 IF NEW.status IN('DISPATCHED','IN_PROGRESS','COMPLETED','CLOSED') OR OLD.status='DISPATCHED' AND NEW.status='READY_FOR_DISPATCH' THEN
  SELECT payload INTO data FROM public.log33_fulfillment(ARRAY[NEW.request_id]);
  IF NEW.status='DISPATCHED' AND (NOT COALESCE((data->>'scopeDispatched')::boolean,false)
   OR COALESCE((data->>'scopeStarted')::boolean,false) OR jsonb_array_length(data->'issues')>0) THEN
   RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Chưa có phân công hiện hành hợp lệ trước khởi hành.';
  END IF;
  IF OLD.status='DISPATCHED' AND NEW.status='READY_FOR_DISPATCH' AND
   (COALESCE((data->>'scopeDispatched')::boolean,false) OR COALESCE((data->>'scopeStarted')::boolean,false) OR jsonb_array_length(data->'issues')>0) THEN
   RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Vẫn có phân công, tác nghiệp hoặc căn cứ cần đối chiếu; không lùi về sẵn sàng.';
  END IF;
  IF NEW.status IN('IN_PROGRESS','COMPLETED','CLOSED') AND
   (NOT COALESCE((data->>'scopeStarted')::boolean,false) OR (NEW.status IN('COMPLETED','CLOSED') AND
   (NOT COALESCE((data->>'scopeObligationsComplete')::boolean,false) OR NOT COALESCE((data->>'scopeTripsCompleted')::boolean,false)
    OR jsonb_array_length(data->'issues')>0))) THEN
   RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Chưa đủ căn cứ nghĩa vụ hàng và hoàn tất vận hành.';
  END IF;
  IF NEW.status='CLOSED' THEN
   IF OLD.status<>'COMPLETED' OR (data->>'rootRequestId')::bigint IS DISTINCT FROM NEW.request_id
    OR NOT COALESCE((data->>'currentContractActive')::boolean,false) THEN
    RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Chỉ đóng yêu cầu gốc đã hoàn thành với hợp đồng hiện hành hợp lệ.';
   END IF;
   v_contract_id:=(data->>'currentContractId')::bigint;
   SELECT c.total_amount INTO total FROM public.contracts c WHERE c.contract_id=v_contract_id FOR UPDATE;
   SELECT COALESCE(sum(p.paid_amount),0) INTO paid FROM public.payment_transactions p
    WHERE p.contract_id=v_contract_id AND p.status='SUCCESS' AND p.amount_comparison_status='EXACT'
     AND p.paid_amount=p.expected_amount AND p.paid_amount>0 AND p.paid_at IS NOT NULL
     AND ((p.provider='MANUAL' AND p.confirmed_by_account_id IS NOT NULL) OR NULLIF(trim(p.provider_reference),'') IS NOT NULL);
   IF total IS NULL OR total<=0 OR paid<total THEN
    RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Chưa xác nhận đủ thực thu hợp lệ; không được đóng yêu cầu.';
   END IF;
  END IF;
 END IF;
 RETURN NEW;
END $$;

CREATE TABLE public.final_payment_emails (
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
 contract_id bigint NOT NULL REFERENCES public.contracts(contract_id),
 actor bigint NOT NULL REFERENCES public.accounts(account_id),
 command_id uuid NOT NULL UNIQUE,
 recipient text NOT NULL,
 state text NOT NULL CHECK (state IN ('SENDING','SENT','FAILED','UNKNOWN')),
 error_code text,
 created_at timestamptz NOT NULL DEFAULT now(),
 completed_at timestamptz
);
CREATE INDEX ix_final_payment_emails_contract ON public.final_payment_emails(contract_id,id);

CREATE OR REPLACE FUNCTION public.validate_payment_business_rules() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
DECLARE
    v_deposit numeric(18,2);
    v_remaining numeric(18,2);
    v_expected numeric(18,2);
BEGIN
    -- Giữ dữ liệu giao dịch thành công để không làm sai
    -- điều kiện tạo chuyến hoặc ghi nhận thanh toán.
    IF TG_OP = 'UPDATE' THEN
        IF OLD.status = 'SUCCESS' THEN
            IF NEW.contract_id IS DISTINCT FROM OLD.contract_id
               OR NEW.purpose IS DISTINCT FROM OLD.purpose
               OR NEW.provider IS DISTINCT FROM OLD.provider
               OR NEW.status IS DISTINCT FROM OLD.status
               OR NEW.expected_amount IS DISTINCT FROM OLD.expected_amount
               OR NEW.paid_amount IS DISTINCT FROM OLD.paid_amount
               OR NEW.provider_reference IS DISTINCT FROM OLD.provider_reference
               OR NEW.paid_at IS DISTINCT FROM OLD.paid_at
               OR NEW.confirmed_by_account_id IS DISTINCT FROM OLD.confirmed_by_account_id
               OR NEW.collection_requested_by IS DISTINCT FROM OLD.collection_requested_by
               OR NEW.command_id IS DISTINCT FROM OLD.command_id THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1043',
                    MESSAGE =
                    'Không được thay đổi dữ liệu thanh toán đã thành công.';
            END IF;
        END IF;
    END IF;

    SELECT deposit_amount, remaining_amount
    INTO v_deposit, v_remaining
    FROM public.contracts
    WHERE contract_id = NEW.contract_id
    FOR SHARE;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Không tìm thấy hợp đồng thanh toán.';
    END IF;

    CASE NEW.purpose
        WHEN 'DEPOSIT' THEN
            v_expected := v_deposit;
        WHEN 'FINAL_PAYMENT' THEN
            SELECT c.total_amount - COALESCE((SELECT sum(p.paid_amount) FROM public.payment_transactions p
              WHERE p.contract_id=c.contract_id AND p.payment_transaction_id IS DISTINCT FROM NEW.payment_transaction_id
              AND p.status='SUCCESS' AND p.amount_comparison_status='EXACT' AND p.paid_amount=p.expected_amount
              AND p.paid_at IS NOT NULL AND p.paid_amount>0
              AND (p.provider='MANUAL' OR NULLIF(trim(p.provider_reference),'') IS NOT NULL)),0)
            INTO v_expected FROM public.contracts c WHERE c.contract_id=NEW.contract_id;
        ELSE
            RAISE EXCEPTION USING
                ERRCODE = 'P1040',
                MESSAGE =
                'Phạm vi hiện tại chỉ có cọc và thanh toán phần còn lại.';
    END CASE;

    IF NEW.expected_amount IS DISTINCT FROM v_expected THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1041',
            MESSAGE =
            'Số tiền yêu cầu thanh toán phải khớp hợp đồng.';
    END IF;

    IF NEW.status = 'SUCCESS' THEN
        IF NEW.paid_amount IS DISTINCT FROM NEW.expected_amount THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1042',
                MESSAGE =
                'Chỉ ghi thành công khi số tiền nhận đúng số tiền yêu cầu.';
        END IF;

        IF NEW.paid_at IS NULL
           OR (NEW.provider <> 'MANUAL' AND NULLIF(trim(NEW.provider_reference),'') IS NULL) THEN
            RAISE EXCEPTION
                'Thanh toán thành công phải có thời điểm và mã giao dịch.';
        END IF;

        NEW.amount_comparison_status := 'EXACT';
    ELSE
        -- Chưa thành công thì chưa kết luận đã nhận đúng tiền.
        NEW.amount_comparison_status := NULL;
    END IF;

    RETURN NEW;
END;
$$;
