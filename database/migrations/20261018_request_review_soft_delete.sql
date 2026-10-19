-- Request review / draft soft delete: schema + existing guards only.
-- Manual, one-shot upgrade. Run with psql -X -v ON_ERROR_STOP=1 -f <this file>.
-- Re-run intentionally FAILS before changing anything. No IF NOT EXISTS masking drift.
-- Deploy schema/functions together before enabling any new application action.
-- Failure: transaction rolls back; inspect baseline/timeout, do not continue a failed session.
-- After real review/delete data exists: forward fix only; never auto-drop columns or revive rows.
BEGIN;
SET LOCAL lock_timeout = '5s';
SET LOCAL statement_timeout = '60s';
SET LOCAL idle_in_transaction_session_timeout = '120s';
SET LOCAL search_path = public, pg_catalog;
-- Serialize manual deployments of this migration without changing global configuration.
SELECT pg_advisory_xact_lock(20261018, 1201);
DO $preflight$
BEGIN
    IF to_regclass('public.transport_requests') IS NULL OR to_regclass('public.accounts') IS NULL
       OR to_regclass('public.cargo_lots') IS NULL OR to_regclass('public.request_stops') IS NULL THEN
        RAISE EXCEPTION 'Request review migration: required baseline tables are missing.';
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema='public'
        AND table_name='transport_requests' AND column_name IN
        ('approved_by_account_id','rejected_at','rejected_by_account_id','rejection_reason','deleted_at','deleted_by_account_id')) THEN
        RAISE EXCEPTION 'Request review migration: already applied or partially incompatible review columns; one-shot migration, investigate first.';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema='public' AND table_name='transport_requests' AND column_name='approved_at' AND data_type='timestamp with time zone' AND is_nullable='YES')
       OR NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema='public' AND table_name='transport_requests' AND column_name='row_version' AND data_type='bigint' AND is_nullable='NO')
       OR NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema='public' AND table_name='accounts' AND column_name='account_id' AND data_type='bigint' AND is_nullable='NO')
       OR NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema='public' AND table_name='request_stops' AND column_name='location_confirmed_at' AND data_type='timestamp with time zone') THEN
        RAISE EXCEPTION 'Request review migration: incompatible column baseline; requires audited schema including LOG-21.';
    END IF;
    -- Validate every baseline column used by the affected guards, not just object names.
    IF EXISTS (SELECT 1 FROM (VALUES
        ('accounts','account_id','bigint',true),
        ('accounts','username','character varying(100)',true),
        ('accounts','password_hash','character varying(500)',true),
        ('accounts','role','character varying(20)',true),
        ('accounts','status','character varying(20)',true),
        ('accounts','must_change_password','boolean',true),
        ('accounts','temporary_password_expires_at','timestamp with time zone',false),
        ('accounts','failed_login_count','integer',true),
        ('accounts','lockout_end_at','timestamp with time zone',false),
        ('accounts','password_changed_at','timestamp with time zone',false),
        ('accounts','last_login_at','timestamp with time zone',false),
        ('accounts','row_version','bigint',true),
        ('accounts','created_at','timestamp with time zone',true),
        ('accounts','updated_at','timestamp with time zone',true),
        ('cargo_lots','cargo_lot_id','bigint',true),
        ('cargo_lots','request_id','bigint',true),
        ('cargo_lots','pickup_stop_id','bigint',true),
        ('cargo_lots','delivery_stop_id','bigint',true),
        ('cargo_lots','origin_cargo_lot_id','bigint',false),
        ('cargo_lots','cargo_code','character varying(30)',true),
        ('cargo_lots','cargo_name','character varying(200)',true),
        ('cargo_lots','quantity','numeric(14,3)',true),
        ('cargo_lots','unit','character varying(30)',true),
        ('cargo_lots','weight_kg','numeric(14,3)',true),
        ('cargo_lots','volume_m3','numeric(14,3)',false),
        ('cargo_lots','declared_value','numeric(18,2)',false),
        ('cargo_lots','handling_note','text',false),
        ('cargo_lots','created_at','timestamp with time zone',true),
        ('cargo_lots','supplement_source','character varying(20)',false),
        ('cargo_lots','supplier_stock_confirmed_at','timestamp with time zone',false),
        ('contracts','contract_id','bigint',true),
        ('contracts','contract_number','character varying(40)',true),
        ('contracts','request_id','bigint',true),
        ('contracts','quotation_id','bigint',true),
        ('contracts','version_number','integer',true),
        ('contracts','status','character varying(30)',true),
        ('contracts','customer_snapshot','jsonb',true),
        ('contracts','total_amount','numeric(18,2)',true),
        ('contracts','deposit_percentage','numeric(5,2)',true),
        ('contracts','deposit_amount','numeric(18,2)',true),
        ('contracts','remaining_amount','numeric(18,2)',true),
        ('contracts','sent_at','timestamp with time zone',false),
        ('contracts','accepted_at','timestamp with time zone',false),
        ('contracts','row_version','bigint',true),
        ('contracts','created_at','timestamp with time zone',true),
        ('contracts','updated_at','timestamp with time zone',true),
        ('payment_transactions','payment_transaction_id','bigint',true),
        ('payment_transactions','contract_id','bigint',true),
        ('payment_transactions','purpose','character varying(30)',true),
        ('payment_transactions','provider','character varying(30)',true),
        ('payment_transactions','status','character varying(30)',true),
        ('payment_transactions','amount_comparison_status','character varying(20)',false),
        ('payment_transactions','expected_amount','numeric(18,2)',true),
        ('payment_transactions','paid_amount','numeric(18,2)',false),
        ('payment_transactions','provider_reference','character varying(100)',false),
        ('payment_transactions','failure_code','character varying(50)',false),
        ('payment_transactions','failure_message','text',false),
        ('payment_transactions','paid_at','timestamp with time zone',false),
        ('payment_transactions','row_version','bigint',true),
        ('payment_transactions','created_at','timestamp with time zone',true),
        ('payment_transactions','updated_at','timestamp with time zone',true),
        ('quotations','quotation_id','bigint',true),
        ('quotations','quotation_number','character varying(40)',true),
        ('quotations','request_id','bigint',true),
        ('quotations','pricing_rule_id','bigint',true),
        ('quotations','version_number','integer',true),
        ('quotations','status','character varying(30)',true),
        ('quotations','subtotal_amount','numeric(18,2)',true),
        ('quotations','discount_amount','numeric(18,2)',true),
        ('quotations','total_amount','numeric(18,2)',true),
        ('quotations','valid_until','timestamp with time zone',true),
        ('quotations','sent_at','timestamp with time zone',false),
        ('quotations','row_version','bigint',true),
        ('quotations','created_at','timestamp with time zone',true),
        ('quotations','updated_at','timestamp with time zone',true),
        ('request_stops','request_stop_id','bigint',true),
        ('request_stops','request_id','bigint',true),
        ('request_stops','supplier_id','bigint',false),
        ('request_stops','stop_type','character varying(20)',true),
        ('request_stops','sequence_number','integer',true),
        ('request_stops','contact_name','character varying(150)',true),
        ('request_stops','contact_phone','character varying(20)',true),
        ('request_stops','address','text',true),
        ('request_stops','latitude','numeric(9,6)',true),
        ('request_stops','longitude','numeric(9,6)',true),
        ('request_stops','window_start_at','timestamp with time zone',false),
        ('request_stops','window_end_at','timestamp with time zone',false),
        ('request_stops','note','text',false),
        ('request_stops','created_at','timestamp with time zone',true),
        ('request_stops','location_confirmed_at','timestamp with time zone',false),
        ('return_handover_items','return_handover_item_id','bigint',true),
        ('return_handover_items','return_handover_id','bigint',true),
        ('return_handover_items','cargo_lot_id','bigint',true),
        ('return_handover_items','quantity','numeric(14,3)',true),
        ('return_handover_items','condition','character varying(20)',true),
        ('return_handover_items','reason','text',true),
        ('return_handover_items','note','text',false),
        ('return_handovers','return_handover_id','bigint',true),
        ('return_handovers','trip_id','bigint',true),
        ('return_handovers','driver_id','bigint',true),
        ('return_handovers','status','character varying(20)',true),
        ('return_handovers','handed_over_at','timestamp with time zone',false),
        ('return_handovers','confirmed_at','timestamp with time zone',false),
        ('return_handovers','note','text',false),
        ('return_handovers','row_version','bigint',true),
        ('return_handovers','created_at','timestamp with time zone',true),
        ('stop_cargo_results','stop_cargo_result_id','bigint',true),
        ('stop_cargo_results','trip_stop_id','bigint',true),
        ('stop_cargo_results','cargo_lot_id','bigint',true),
        ('stop_cargo_results','expected_quantity','numeric(14,3)',true),
        ('stop_cargo_results','actual_quantity','numeric(14,3)',false),
        ('stop_cargo_results','expected_weight_kg','numeric(14,3)',true),
        ('stop_cargo_results','actual_weight_kg','numeric(14,3)',false),
        ('stop_cargo_results','result_status','character varying(20)',true),
        ('stop_cargo_results','note','text',false),
        ('transport_requests','request_id','bigint',true),
        ('transport_requests','request_code','character varying(30)',true),
        ('transport_requests','customer_id','bigint',true),
        ('transport_requests','parent_request_id','bigint',false),
        ('transport_requests','request_type','character varying(20)',true),
        ('transport_requests','source_type','character varying(20)',true),
        ('transport_requests','status','character varying(30)',true),
        ('transport_requests','total_weight_kg','numeric(14,3)',true),
        ('transport_requests','total_volume_m3','numeric(14,3)',true),
        ('transport_requests','geographic_status','character varying(20)',true),
        ('transport_requests','geographic_override_reason','text',false),
        ('transport_requests','requested_pickup_at','timestamp with time zone',false),
        ('transport_requests','requested_delivery_at','timestamp with time zone',false),
        ('transport_requests','approved_at','timestamp with time zone',false),
        ('transport_requests','cancelled_at','timestamp with time zone',false),
        ('transport_requests','cancellation_reason','text',false),
        ('transport_requests','row_version','bigint',true),
        ('transport_requests','created_at','timestamp with time zone',true),
        ('transport_requests','updated_at','timestamp with time zone',true),
        ('trip_stops','trip_stop_id','bigint',true),
        ('trip_stops','trip_id','bigint',true),
        ('trip_stops','request_stop_id','bigint',true),
        ('trip_stops','stop_type','character varying(20)',true),
        ('trip_stops','status','character varying(20)',true),
        ('trip_stops','planned_sequence','integer',true),
        ('trip_stops','actual_sequence','integer',false),
        ('trip_stops','address','text',true),
        ('trip_stops','latitude','numeric(9,6)',true),
        ('trip_stops','longitude','numeric(9,6)',true),
        ('trip_stops','eta','timestamp with time zone',false),
        ('trip_stops','arrived_at','timestamp with time zone',false),
        ('trip_stops','service_started_at','timestamp with time zone',false),
        ('trip_stops','completed_at','timestamp with time zone',false),
        ('trip_stops','failure_reason','text',false),
        ('trip_stops','row_version','bigint',true),
        ('trip_stops','created_at','timestamp with time zone',true),
        ('trip_stops','updated_at','timestamp with time zone',true),
        ('trips','trip_id','bigint',true),
        ('trips','trip_code','character varying(30)',true),
        ('trips','request_id','bigint',true),
        ('trips','current_driver_id','bigint',false),
        ('trips','status','character varying(30)',true),
        ('trips','planned_start_at','timestamp with time zone',true),
        ('trips','planned_end_at','timestamp with time zone',false),
        ('trips','actual_start_at','timestamp with time zone',false),
        ('trips','completed_at','timestamp with time zone',false),
        ('trips','planned_distance_km','numeric(12,3)',false),
        ('trips','actual_distance_km','numeric(12,3)',false),
        ('trips','row_version','bigint',true),
        ('trips','created_at','timestamp with time zone',true),
        ('trips','updated_at','timestamp with time zone',true)
    ) expected(table_name,column_name,type_name,not_null)
    LEFT JOIN pg_catalog.pg_namespace n ON n.nspname='public'
    LEFT JOIN pg_catalog.pg_class c ON c.relnamespace=n.oid AND c.relname=expected.table_name
    LEFT JOIN pg_catalog.pg_attribute a ON a.attrelid=c.oid AND a.attname=expected.column_name AND a.attnum>0 AND NOT a.attisdropped
    WHERE a.attname IS NULL OR pg_catalog.format_type(a.atttypid,a.atttypmod)<>expected.type_name
       OR a.attnotnull<>expected.not_null) THEN
        RAISE EXCEPTION 'Request review migration: incompatible column baseline (type/nullability); compare audited schema.';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_language l ON l.oid=p.prolang
        WHERE p.oid=to_regprocedure('public.validate_supplement_cargo_allocation()') AND l.lanname='plpgsql'
          AND p.prorettype='trigger'::regtype AND p.prokind='f'
          AND NOT p.prosecdef AND NOT p.proisstrict AND NOT p.proleakproof
          AND p.provolatile='v' AND p.proparallel='u' AND p.procost=100
          AND p.proconfig IS NOT DISTINCT FROM NULL::text[]
          AND md5(btrim(regexp_replace(p.prosrc, '\s+', ' ', 'g')))='52fa2e6d71a1bc3abc3257a1cf085e80') THEN
        RAISE EXCEPTION 'Request review migration: incompatible function validate_supplement_cargo_allocation; compare the audited baseline before proceeding.';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_language l ON l.oid=p.prolang
        WHERE p.oid=to_regprocedure('public.validate_trip_dispatch_gate()') AND l.lanname='plpgsql'
          AND p.prorettype='trigger'::regtype AND p.prokind='f'
          AND NOT p.prosecdef AND NOT p.proisstrict AND NOT p.proleakproof
          AND p.provolatile='v' AND p.proparallel='u' AND p.procost=100
          AND p.proconfig IS NOT DISTINCT FROM ARRAY['search_path=public, pg_catalog']::text[]
          AND md5(btrim(regexp_replace(p.prosrc, '\s+', ' ', 'g')))='4b1eafd44016a9a5ca5c9d80dee01bb4') THEN
        RAISE EXCEPTION 'Request review migration: incompatible function validate_trip_dispatch_gate; compare the audited baseline before proceeding.';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_language l ON l.oid=p.prolang
        WHERE p.oid=to_regprocedure('public.protect_allocated_pickup_result()') AND l.lanname='plpgsql'
          AND p.prorettype='trigger'::regtype AND p.prokind='f'
          AND NOT p.prosecdef AND NOT p.proisstrict AND NOT p.proleakproof
          AND p.provolatile='v' AND p.proparallel='u' AND p.procost=100
          AND p.proconfig IS NOT DISTINCT FROM NULL::text[]
          AND md5(btrim(regexp_replace(p.prosrc, '\s+', ' ', 'g')))='445231c3747d7c5ca59b3f05475f3c52') THEN
        RAISE EXCEPTION 'Request review migration: incompatible function protect_allocated_pickup_result; compare the audited baseline before proceeding.';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_language l ON l.oid=p.prolang
        WHERE p.oid=to_regprocedure('public.protect_trip_cargo_manifest()') AND l.lanname='plpgsql'
          AND p.prorettype='trigger'::regtype AND p.prokind='f'
          AND NOT p.prosecdef AND NOT p.proisstrict AND NOT p.proleakproof
          AND p.provolatile='v' AND p.proparallel='u' AND p.procost=100
          AND p.proconfig IS NOT DISTINCT FROM NULL::text[]
          AND md5(btrim(regexp_replace(p.prosrc, '\s+', ' ', 'g')))='c4877e15a64afb2d89480e16f3c11bf3') THEN
        RAISE EXCEPTION 'Request review migration: incompatible function protect_trip_cargo_manifest; compare the audited baseline before proceeding.';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_language l ON l.oid=p.prolang
        WHERE p.oid=to_regprocedure('public.validate_original_financial_request()') AND l.lanname='plpgsql'
          AND p.prorettype='trigger'::regtype AND p.prokind='f'
          AND NOT p.prosecdef AND NOT p.proisstrict AND NOT p.proleakproof
          AND p.provolatile='v' AND p.proparallel='u' AND p.procost=100
          AND p.proconfig IS NOT DISTINCT FROM NULL::text[]
          AND md5(btrim(regexp_replace(p.prosrc, '\s+', ' ', 'g')))='088420c4c940d5ae2a1d08bb3da8d8ff') THEN
        RAISE EXCEPTION 'Request review migration: incompatible function validate_original_financial_request; compare the audited baseline before proceeding.';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_trigger t WHERE t.tgrelid='public.cargo_lots'::regclass AND t.tgname='trg_a_protect_trip_cargo_manifest' AND NOT t.tgisinternal AND t.tgenabled='O' AND t.tgtype=31 AND t.tgqual IS NULL AND t.tgfoid=to_regprocedure('public.protect_trip_cargo_manifest()')) THEN
        RAISE EXCEPTION 'Request review migration: incompatible trigger cargo_lots.trg_a_protect_trip_cargo_manifest.';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_trigger t WHERE t.tgrelid='public.cargo_lots'::regclass AND t.tgname='trg_validate_supplement_cargo_allocation' AND NOT t.tgisinternal AND t.tgenabled='O' AND t.tgtype=23 AND t.tgqual IS NULL AND t.tgfoid=to_regprocedure('public.validate_supplement_cargo_allocation()')) THEN
        RAISE EXCEPTION 'Request review migration: incompatible trigger cargo_lots.trg_validate_supplement_cargo_allocation.';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_trigger t WHERE t.tgrelid='public.contracts'::regclass AND t.tgname='trg_a_original_financial_request' AND NOT t.tgisinternal AND t.tgenabled='O' AND t.tgtype=23 AND t.tgqual IS NULL AND t.tgfoid=to_regprocedure('public.validate_original_financial_request()')) THEN
        RAISE EXCEPTION 'Request review migration: incompatible trigger contracts.trg_a_original_financial_request.';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_trigger t WHERE t.tgrelid='public.quotations'::regclass AND t.tgname='trg_a_original_financial_request' AND NOT t.tgisinternal AND t.tgenabled='O' AND t.tgtype=23 AND t.tgqual IS NULL AND t.tgfoid=to_regprocedure('public.validate_original_financial_request()')) THEN
        RAISE EXCEPTION 'Request review migration: incompatible trigger quotations.trg_a_original_financial_request.';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_trigger t WHERE t.tgrelid='public.stop_cargo_results'::regclass AND t.tgname='trg_protect_allocated_pickup_result' AND NOT t.tgisinternal AND t.tgenabled='O' AND t.tgtype=31 AND t.tgqual IS NULL AND t.tgfoid=to_regprocedure('public.protect_allocated_pickup_result()')) THEN
        RAISE EXCEPTION 'Request review migration: incompatible trigger stop_cargo_results.trg_protect_allocated_pickup_result.';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_trigger t WHERE t.tgrelid='public.trips'::regclass AND t.tgname='trg_validate_trip_dispatch' AND NOT t.tgisinternal AND t.tgenabled='O' AND t.tgtype=23 AND t.tgqual IS NULL AND t.tgfoid=to_regprocedure('public.validate_trip_dispatch_gate()')) THEN
        RAISE EXCEPTION 'Request review migration: incompatible trigger trips.trg_validate_trip_dispatch.';
    END IF;
END;
$preflight$;

ALTER TABLE public.transport_requests
    ADD COLUMN approved_by_account_id bigint NULL,
    ADD COLUMN rejected_at timestamptz NULL,
    ADD COLUMN rejected_by_account_id bigint NULL,
    ADD COLUMN rejection_reason text NULL,
    ADD COLUMN deleted_at timestamptz NULL,
    ADD COLUMN deleted_by_account_id bigint NULL,
    ADD CONSTRAINT transport_requests_approved_by_account_id_fkey
        FOREIGN KEY (approved_by_account_id) REFERENCES public.accounts(account_id) ON DELETE RESTRICT,
    ADD CONSTRAINT transport_requests_rejected_by_account_id_fkey
        FOREIGN KEY (rejected_by_account_id) REFERENCES public.accounts(account_id) ON DELETE RESTRICT,
    ADD CONSTRAINT transport_requests_deleted_by_account_id_fkey
        FOREIGN KEY (deleted_by_account_id) REFERENCES public.accounts(account_id) ON DELETE RESTRICT,
    ADD CONSTRAINT ck_request_approval_metadata
        CHECK (approved_by_account_id IS NULL OR approved_at IS NOT NULL),
    ADD CONSTRAINT ck_request_deletion_metadata
        CHECK ((deleted_at IS NULL AND deleted_by_account_id IS NULL)
            OR (deleted_at IS NOT NULL AND deleted_by_account_id IS NOT NULL AND status = 'DRAFT')),
    ADD CONSTRAINT ck_request_rejection_metadata
        CHECK ((rejected_at IS NULL AND rejected_by_account_id IS NULL AND rejection_reason IS NULL)
            OR (rejected_at IS NOT NULL AND rejected_by_account_id IS NOT NULL AND rejection_reason IS NOT NULL
                AND length(btrim(rejection_reason,
                    U&'\0009\000A\000B\000C\000D\0020\0085\00A0\1680\2000\2001\2002\2003\2004\2005\2006\2007\2008\2009\200A\2028\2029\202F\205F\3000')) > 0));
-- Deliberately no length CHECK: PostgreSQL counts Unicode characters, .NET String.Length
-- counts UTF-16 code units. Future backend/UI enforce the agreed 500-code-unit limit.
-- Legacy APPROVED/REJECTED may retain missing actor/time/reason. No metadata backfill.
-- Approval metadata can persist into READY_FOR_DISPATCH/IN_PROGRESS/etc.

CREATE OR REPLACE FUNCTION public.validate_supplement_cargo_allocation() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_origin_request bigint;
    v_origin_quantity numeric;
    v_origin_unit text;
    v_origin_pickup bigint;

    v_request_type text;
    v_parent_request bigint;
    v_customer bigint;
    v_origin_customer bigint;

    v_trip_id bigint;
    v_received numeric;
    v_available numeric;
    v_allocated numeric;
BEGIN
    -- Chỉnh ghi chú/tên hàng không phải phân bổ lại nguồn.
    IF TG_OP = 'UPDATE' THEN
        IF NEW.cargo_lot_id IS DISTINCT FROM OLD.cargo_lot_id THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1230',
                MESSAGE = 'Không được đổi định danh lô hàng.';
        END IF;

        IF NEW.request_id IS NOT DISTINCT FROM OLD.request_id
           AND NEW.origin_cargo_lot_id
                IS NOT DISTINCT FROM OLD.origin_cargo_lot_id
           AND NEW.supplement_source
                IS NOT DISTINCT FROM OLD.supplement_source
           AND NEW.quantity IS NOT DISTINCT FROM OLD.quantity
           AND NEW.unit IS NOT DISTINCT FROM OLD.unit
           AND NEW.supplier_stock_confirmed_at
                IS NOT DISTINCT FROM OLD.supplier_stock_confirmed_at
        THEN
            RETURN NEW;
        END IF;

        -- Không chuyển một lô đã lưu sang nguồn/yêu cầu khác.
        IF NEW.request_id IS DISTINCT FROM OLD.request_id
           OR NEW.origin_cargo_lot_id
                IS DISTINCT FROM OLD.origin_cargo_lot_id
           OR NEW.supplement_source
                IS DISTINCT FROM OLD.supplement_source
        THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1230',
                MESSAGE =
                    'Không được đổi yêu cầu hoặc nguồn của lô đã lưu; hãy xóa lô chưa sử dụng và tạo lại.';
        END IF;

        -- Xác nhận cũ không được dùng cho số lượng mới.
        IF NEW.quantity IS DISTINCT FROM OLD.quantity
           AND NEW.supplier_stock_confirmed_at IS NOT NULL
        THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1231',
                MESSAGE =
                    'Khi đổi số lượng, phải xóa xác nhận tồn cũ rồi xác nhận lại.';
        END IF;
    END IF;

    SELECT request_type, parent_request_id, customer_id
    INTO v_request_type, v_parent_request, v_customer
    FROM public.transport_requests
    WHERE request_id = NEW.request_id
      AND deleted_at IS NULL;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1232',
            MESSAGE = 'Không tìm thấy yêu cầu của lô hàng.';
    END IF;

    IF NEW.origin_cargo_lot_id IS NULL THEN
        IF v_request_type IS DISTINCT FROM 'NORMAL' THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1232',
                MESSAGE = 'Lô của yêu cầu bổ sung phải có lô nguồn.';
        END IF;

        RETURN NEW;
    END IF;

    IF current_setting('transaction_isolation') <> 'read committed' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1233',
            MESSAGE =
                'Phân bổ hàng bổ sung phải dùng giao dịch READ COMMITTED.';
    END IF;

    IF NEW.origin_cargo_lot_id = NEW.cargo_lot_id THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1234',
            MESSAGE = 'Lô hàng không được lấy chính nó làm nguồn.';
    END IF;

    -- Mọi thao tác phân bổ cùng nguồn phải đi qua khóa này.
    SELECT request_id, quantity, unit, pickup_stop_id
    INTO v_origin_request, v_origin_quantity,
         v_origin_unit, v_origin_pickup
    FROM public.cargo_lots
    WHERE cargo_lot_id = NEW.origin_cargo_lot_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1234',
            MESSAGE = 'Không tìm thấy lô nguồn.';
    END IF;

    IF v_request_type IS DISTINCT FROM 'REDELIVERY'
       OR v_parent_request IS DISTINCT FROM v_origin_request
    THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1235',
            MESSAGE =
                'Yêu cầu bổ sung phải liên kết trực tiếp với yêu cầu chứa lô nguồn.';
    END IF;

    SELECT customer_id
    INTO v_origin_customer
    FROM public.transport_requests
    WHERE request_id = v_origin_request
      AND deleted_at IS NULL;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING ERRCODE = 'P1235',
            MESSAGE = 'Yêu cầu nguồn không tồn tại hoặc đã xóa mềm.';
    END IF;

    IF v_customer IS DISTINCT FROM v_origin_customer THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1235',
            MESSAGE =
                'Yêu cầu bổ sung phải thuộc cùng khách hàng với yêu cầu nguồn.';
    END IF;

    IF NEW.unit IS DISTINCT FROM v_origin_unit THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1236',
            MESSAGE = 'Lô bổ sung phải dùng cùng đơn vị với lô nguồn.';
    END IF;

    SELECT trip_id
    INTO v_trip_id
    FROM public.trips
    WHERE request_id = v_origin_request;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1237',
            MESSAGE = 'Lô nguồn chưa có chuyến để xác định hàng còn lại.';
    END IF;

    IF NEW.supplement_source = 'UNCOLLECTED' THEN
        -- Tất cả điểm lấy dự kiến phải đã xử lý.
        -- Điểm chưa được tạo trong trip_stops cũng bị chặn.
        IF EXISTS (
            SELECT 1
            FROM public.request_stops p
            WHERE p.request_id = v_origin_request
              AND p.stop_type = 'PICKUP'
              AND NOT EXISTS (
                  SELECT 1
                  FROM public.trip_stops s
                  WHERE s.trip_id = v_trip_id
                    AND s.request_stop_id = p.request_stop_id
                    AND s.stop_type = 'PICKUP'
                    AND s.status IN ('COMPLETED', 'PARTIAL', 'FAILED')
              )
        ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1238',
                MESSAGE =
                    'Phải xử lý toàn bộ điểm lấy trước khi phân bổ phần chưa lấy.';
        END IF;

        -- Không suy diễn kết quả thiếu thành đã lấy 0.
        IF NOT EXISTS (
            SELECT 1
            FROM public.stop_cargo_results r
            JOIN public.trip_stops s
              ON s.trip_stop_id = r.trip_stop_id
            WHERE s.trip_id = v_trip_id
              AND s.request_stop_id = v_origin_pickup
              AND s.stop_type = 'PICKUP'
              AND r.cargo_lot_id = NEW.origin_cargo_lot_id
              AND r.result_status <> 'PENDING'
              AND r.actual_quantity IS NOT NULL
        ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1238',
                MESSAGE = 'Lô nguồn chưa có kết quả lấy hàng hợp lệ.';
        END IF;

        SELECT COALESCE(SUM(r.actual_quantity), 0)
        INTO v_received
        FROM public.stop_cargo_results r
        JOIN public.trip_stops s
          ON s.trip_stop_id = r.trip_stop_id
        WHERE s.trip_id = v_trip_id
          AND s.stop_type = 'PICKUP'
          AND r.cargo_lot_id = NEW.origin_cargo_lot_id
          AND r.result_status <> 'PENDING';

        v_available := v_origin_quantity - v_received;

    ELSIF NEW.supplement_source = 'WAREHOUSE_RETURN' THEN
        SELECT COALESCE(SUM(i.quantity), 0)
        INTO v_available
        FROM public.return_handover_items i
        JOIN public.return_handovers h
          ON h.return_handover_id = i.return_handover_id
        WHERE h.trip_id = v_trip_id
          AND h.status = 'CONFIRMED'
          AND h.confirmed_at IS NOT NULL
          AND i.cargo_lot_id = NEW.origin_cargo_lot_id;

    ELSE
        RAISE EXCEPTION USING
            ERRCODE = 'P1239',
            MESSAGE = 'Nguồn hàng bổ sung không hợp lệ.';
    END IF;

    -- Tính riêng hai nguồn; không trộn hàng tại NCC với hàng ở kho.
    SELECT COALESCE(SUM(c.quantity), 0)
    INTO v_allocated
    FROM public.cargo_lots c
    JOIN public.transport_requests owner_request
      ON owner_request.request_id = c.request_id
     AND owner_request.deleted_at IS NULL
    WHERE c.origin_cargo_lot_id = NEW.origin_cargo_lot_id
      AND c.supplement_source = NEW.supplement_source
      AND c.cargo_lot_id <> NEW.cargo_lot_id;

    IF NEW.quantity IS NULL
       OR NEW.quantity <= 0
       OR v_allocated + NEW.quantity > v_available
    THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1240',
            MESSAGE = format(
                'Vượt nguồn %s: có %s, đã phân bổ %s, đang yêu cầu %s.',
                NEW.supplement_source,
                v_available,
                v_allocated,
                NEW.quantity
            );
    END IF;

    RETURN NEW;
END;
$$;

CREATE OR REPLACE FUNCTION public.validate_trip_dispatch_gate() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'public', 'pg_catalog'
    AS $$
DECLARE
    v_request public.transport_requests%ROWTYPE;
    v_ancestor public.transport_requests%ROWTYPE;
    v_root_id bigint;
    v_next_id bigint;
    v_seen bigint[];

    v_source record;
    v_source_trip bigint;
    v_received numeric;
    v_available numeric;
    v_allocated numeric;
BEGIN
    IF TG_OP = 'UPDATE' THEN
        IF NEW.request_id IS DISTINCT FROM OLD.request_id THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1053',
                MESSAGE = 'Không được chuyển chuyến sang yêu cầu khác.';
        END IF;

        RETURN NEW;
    END IF;

    IF current_setting('transaction_isolation')
            <> 'read committed' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1260',
            MESSAGE = 'Tạo chuyến phải dùng READ COMMITTED.';
    END IF;

    SELECT *
    INTO v_request
    FROM public.transport_requests
    WHERE request_id = NEW.request_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Không tìm thấy yêu cầu vận chuyển.';
    END IF;

    IF v_request.deleted_at IS NOT NULL THEN
        RAISE EXCEPTION 'REQUEST_DELETED: Không được tạo chuyến từ yêu cầu đã xóa mềm.';
    END IF;

    IF v_request.status IS DISTINCT FROM 'READY_FOR_DISPATCH'
       OR v_request.approved_at IS NULL THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1050',
            MESSAGE = 'Yêu cầu phải đã duyệt và sẵn sàng điều phối.';
    END IF;

    IF NEW.current_driver_id IS NOT NULL THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1052',
            MESSAGE =
                'Tạo chuyến trước, phân công Driver qua đề nghị đã chấp thuận.';
    END IF;

    IF NOT EXISTS (
        SELECT 1
        FROM public.cargo_lots
        WHERE request_id = NEW.request_id
    ) THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1261',
            MESSAGE = 'Không được tạo chuyến không có lô hàng.';
    END IF;

    IF v_request.request_type = 'NORMAL' THEN
        IF v_request.parent_request_id IS NOT NULL
           OR EXISTS (
               SELECT 1
               FROM public.cargo_lots
               WHERE request_id = NEW.request_id
                 AND (
                     origin_cargo_lot_id IS NOT NULL
                     OR supplement_source IS NOT NULL
                 )
           ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1262',
                MESSAGE = 'Yêu cầu thông thường không được chứa nguồn bổ sung.';
        END IF;

        v_root_id := NEW.request_id;

    ELSIF v_request.request_type = 'REDELIVERY' THEN
        IF v_request.parent_request_id IS NULL THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1262',
                MESSAGE = 'Yêu cầu bổ sung phải có yêu cầu cha.';
        END IF;

        -- Tìm yêu cầu STANDARD gốc, đồng thời chặn vòng lặp.
        v_next_id := v_request.parent_request_id;
        v_seen := ARRAY[NEW.request_id];

        LOOP
            IF v_next_id = ANY(v_seen) THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1263',
                    MESSAGE = 'Chuỗi yêu cầu bổ sung có vòng lặp.';
            END IF;

            v_seen := array_append(v_seen, v_next_id);

            SELECT *
            INTO v_ancestor
            FROM public.transport_requests
            WHERE request_id = v_next_id
            FOR UPDATE;

            IF NOT FOUND THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1263',
                    MESSAGE = 'Không tìm thấy yêu cầu trong chuỗi nguồn.';
            END IF;

            IF v_ancestor.deleted_at IS NOT NULL THEN
                RAISE EXCEPTION 'REQUEST_DELETED: Chuỗi nguồn chứa yêu cầu đã xóa mềm.';
            END IF;

            IF v_ancestor.customer_id
                    IS DISTINCT FROM v_request.customer_id THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1263',
                    MESSAGE = 'Chuỗi bổ sung phải thuộc cùng khách hàng.';
            END IF;

            IF v_ancestor.request_type = 'NORMAL'
               AND v_ancestor.parent_request_id IS NULL THEN
                v_root_id := v_ancestor.request_id;
                EXIT;
            END IF;

            IF v_ancestor.request_type IS DISTINCT FROM 'REDELIVERY'
               OR v_ancestor.parent_request_id IS NULL THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1263',
                    MESSAGE = 'Chuỗi yêu cầu nguồn không hợp lệ.';
            END IF;

            v_next_id := v_ancestor.parent_request_id;
        END LOOP;

        IF EXISTS (
            SELECT 1
            FROM public.cargo_lots c
            LEFT JOIN public.cargo_lots o
              ON o.cargo_lot_id = c.origin_cargo_lot_id
            WHERE c.request_id = NEW.request_id
              AND (
                  o.cargo_lot_id IS NULL
                  OR o.request_id
                       IS DISTINCT FROM v_request.parent_request_id
                  OR c.unit IS DISTINCT FROM o.unit
                  OR c.supplement_source IS NULL
                  OR c.supplement_source NOT IN (
                      'UNCOLLECTED', 'WAREHOUSE_RETURN'
                  )
                  OR (
                      c.supplement_source = 'UNCOLLECTED'
                      AND c.supplier_stock_confirmed_at IS NULL
                  )
              )
        ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1264',
                MESSAGE =
                    'Lô bổ sung sai nguồn, sai đơn vị hoặc chưa xác nhận hàng còn tại nhà cung cấp.';
        END IF;

        -- Khóa các lô nguồn theo thứ tự định danh.
        PERFORM o.cargo_lot_id
        FROM public.cargo_lots o
        WHERE o.cargo_lot_id IN (
            SELECT c.origin_cargo_lot_id
            FROM public.cargo_lots c
            WHERE c.request_id = NEW.request_id
        )
        ORDER BY o.cargo_lot_id
        FOR UPDATE;

        FOR v_source IN
            SELECT DISTINCT
                o.cargo_lot_id,
                o.request_id,
                o.quantity,
                o.pickup_stop_id,
                c.supplement_source
            FROM public.cargo_lots c
            JOIN public.cargo_lots o
              ON o.cargo_lot_id = c.origin_cargo_lot_id
            WHERE c.request_id = NEW.request_id
            ORDER BY o.cargo_lot_id, c.supplement_source
        LOOP
            SELECT trip_id
            INTO v_source_trip
            FROM public.trips
            WHERE request_id = v_source.request_id;

            IF NOT FOUND THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1265',
                    MESSAGE = 'Yêu cầu nguồn chưa có chuyến.';
            END IF;

            IF v_source.supplement_source = 'UNCOLLECTED' THEN
                IF EXISTS (
                    SELECT 1
                    FROM public.request_stops p
                    WHERE p.request_id = v_source.request_id
                      AND p.stop_type = 'PICKUP'
                      AND NOT EXISTS (
                          SELECT 1
                          FROM public.trip_stops s
                          WHERE s.trip_id = v_source_trip
                            AND s.request_stop_id = p.request_stop_id
                            AND s.stop_type = 'PICKUP'
                            AND s.status IN (
                                'COMPLETED', 'PARTIAL', 'FAILED'
                            )
                      )
                ) OR NOT EXISTS (
                    SELECT 1
                    FROM public.stop_cargo_results r
                    JOIN public.trip_stops s
                      ON s.trip_stop_id = r.trip_stop_id
                    WHERE s.trip_id = v_source_trip
                      AND s.request_stop_id = v_source.pickup_stop_id
                      AND s.stop_type = 'PICKUP'
                      AND r.cargo_lot_id = v_source.cargo_lot_id
                      AND r.result_status <> 'PENDING'
                      AND r.actual_quantity IS NOT NULL
                ) THEN
                    RAISE EXCEPTION USING
                        ERRCODE = 'P1265',
                        MESSAGE = 'Nguồn chưa lấy chưa được xử lý đầy đủ.';
                END IF;

                SELECT COALESCE(SUM(r.actual_quantity), 0)
                INTO v_received
                FROM public.stop_cargo_results r
                JOIN public.trip_stops s
                  ON s.trip_stop_id = r.trip_stop_id
                WHERE s.trip_id = v_source_trip
                  AND s.stop_type = 'PICKUP'
                  AND r.cargo_lot_id = v_source.cargo_lot_id
                  AND r.result_status <> 'PENDING';

                v_available := v_source.quantity - v_received;
            ELSE
                SELECT COALESCE(SUM(i.quantity), 0)
                INTO v_available
                FROM public.return_handover_items i
                JOIN public.return_handovers h
                  ON h.return_handover_id = i.return_handover_id
                WHERE h.trip_id = v_source_trip
                  AND h.status = 'CONFIRMED'
                  AND h.confirmed_at IS NOT NULL
                  AND i.cargo_lot_id = v_source.cargo_lot_id;
            END IF;

            SELECT COALESCE(SUM(c.quantity), 0)
            INTO v_allocated
            FROM public.cargo_lots c
            JOIN public.transport_requests owner_request
              ON owner_request.request_id = c.request_id
             AND owner_request.deleted_at IS NULL
            WHERE c.origin_cargo_lot_id = v_source.cargo_lot_id
              AND c.supplement_source = v_source.supplement_source;

            IF v_allocated > v_available THEN
                RAISE EXCEPTION USING
                    ERRCODE = 'P1266',
                    MESSAGE = 'Tổng lượng bổ sung vượt nguồn hàng hiện có.';
            END IF;
        END LOOP;

    ELSE
        RAISE EXCEPTION USING
            ERRCODE = 'P1262',
            MESSAGE = 'Loại yêu cầu không hợp lệ.';
    END IF;

    -- Cả hai nhánh đều kiểm tra hợp đồng/cọc trên yêu cầu STANDARD gốc.
    IF NOT EXISTS (
        SELECT 1
        FROM public.contracts c
        JOIN public.payment_transactions p
          ON p.contract_id = c.contract_id
        WHERE c.request_id = v_root_id
          AND c.status = 'ACTIVE'
          AND c.accepted_at IS NOT NULL
          AND p.purpose = 'DEPOSIT'
          AND p.status = 'SUCCESS'
          AND p.amount_comparison_status = 'EXACT'
          AND p.expected_amount = c.deposit_amount
          AND p.paid_amount = c.deposit_amount
          AND p.paid_at IS NOT NULL
          AND p.provider_reference IS NOT NULL
          AND length(trim(p.provider_reference)) > 0
    ) THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1051',
            MESSAGE =
                'Cần hợp đồng gốc đã chấp thuận và cọc thành công hợp lệ.';
    END IF;

    RETURN NEW;
END;
$$;

CREATE OR REPLACE FUNCTION public.protect_allocated_pickup_result() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_cargo_id bigint;
    v_stop_id bigint;
    v_stop_type text;
BEGIN
    IF TG_OP = 'UPDATE' THEN
        IF NEW IS NOT DISTINCT FROM OLD THEN
            RETURN NEW;
        END IF;
    END IF;

    IF TG_OP = 'DELETE' THEN
        v_cargo_id := OLD.cargo_lot_id;
        v_stop_id := OLD.trip_stop_id;
    ELSE
        v_cargo_id := NEW.cargo_lot_id;
        v_stop_id := NEW.trip_stop_id;
    END IF;

    SELECT stop_type
    INTO v_stop_type
    FROM public.trip_stops
    WHERE trip_stop_id = v_stop_id;

    IF v_stop_type = 'PICKUP' THEN
        IF current_setting('transaction_isolation')
                <> 'read committed' THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1241',
                MESSAGE =
                    'Ghi kết quả lấy hàng phải dùng READ COMMITTED.';
        END IF;

        PERFORM 1
        FROM public.cargo_lots
        WHERE cargo_lot_id = v_cargo_id
        FOR UPDATE;

        IF EXISTS (
            SELECT 1
            FROM public.cargo_lots c
            JOIN public.transport_requests owner_request
              ON owner_request.request_id = c.request_id
             AND owner_request.deleted_at IS NULL
            WHERE c.origin_cargo_lot_id = v_cargo_id
              AND c.supplement_source = 'UNCOLLECTED'
        ) THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1242',
                MESSAGE =
                    'Phần chưa lấy đã được phân bổ; không được thêm, sửa hoặc xóa kết quả lấy của lô nguồn.';
        END IF;
    END IF;

    IF TG_OP = 'DELETE' THEN
        RETURN OLD;
    END IF;

    RETURN NEW;
END;
$$;

CREATE OR REPLACE FUNCTION public.protect_trip_cargo_manifest() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_request_id bigint;
    v_deleted_at timestamptz;
BEGIN
    IF TG_OP = 'UPDATE' THEN
        IF NEW IS NOT DISTINCT FROM OLD THEN
            RETURN NEW;
        END IF;

        IF NEW.request_id IS DISTINCT FROM OLD.request_id THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1250',
                MESSAGE = 'Không được chuyển lô đã lưu sang yêu cầu khác.';
        END IF;
    END IF;

    IF TG_OP = 'DELETE' THEN
        v_request_id := OLD.request_id;
    ELSE
        v_request_id := NEW.request_id;
    END IF;

    IF current_setting('transaction_isolation')
            <> 'read committed' THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1251',
            MESSAGE = 'Ghi lô hàng phải dùng READ COMMITTED.';
    END IF;

    SELECT deleted_at INTO v_deleted_at
    FROM public.transport_requests
    WHERE request_id = v_request_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1252',
            MESSAGE = 'Không tìm thấy yêu cầu của lô hàng.';
    END IF;

    IF v_deleted_at IS NOT NULL THEN
        RAISE EXCEPTION 'REQUEST_DELETED: Không được ghi lô của yêu cầu đã xóa mềm.';
    END IF;

    IF EXISTS (
        SELECT 1
        FROM public.trips
        WHERE request_id = v_request_id
    ) THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1253',
            MESSAGE =
                'Yêu cầu đã có chuyến; không được thêm, sửa hoặc xóa lô hàng.';
    END IF;

    IF TG_OP = 'DELETE' THEN
        RETURN OLD;
    END IF;

    RETURN NEW;
END;
$$;

CREATE OR REPLACE FUNCTION public.validate_original_financial_request() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_type text;
    v_parent bigint;
    v_status text;
    v_deleted_at timestamptz;
BEGIN
    SELECT request_type, parent_request_id, status, deleted_at
    INTO v_type, v_parent, v_status, v_deleted_at
    FROM public.transport_requests
    WHERE request_id = NEW.request_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1270',
            MESSAGE = 'Không tìm thấy yêu cầu của báo giá/hợp đồng.';
    END IF;

    IF v_deleted_at IS NOT NULL THEN
        RAISE EXCEPTION 'REQUEST_DELETED: Không được ghi báo giá/hợp đồng của yêu cầu đã xóa mềm.';
    END IF;

    IF v_type IS DISTINCT FROM 'NORMAL'
       OR v_parent IS NOT NULL THEN
        RAISE EXCEPTION USING
            ERRCODE = 'P1271',
            MESSAGE =
                'Yêu cầu bổ sung dùng hợp đồng gốc; không lập báo giá hoặc hợp đồng riêng.';
    END IF;

    -- Chỉ truy cập accepted_at khi đang xử lý bảng contracts.
    IF TG_TABLE_NAME = 'contracts' THEN
        IF NEW.accepted_at IS NOT NULL
           AND v_status = 'CANCELLED' THEN
            RAISE EXCEPTION USING
                ERRCODE = 'P1272',
                MESSAGE =
                    'Không được ghi nhận chấp thuận hợp đồng cho yêu cầu đã hủy.';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;

COMMIT;
