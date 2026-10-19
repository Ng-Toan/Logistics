-- Synthetic SQL verification only; not API/UI acceptance. All fixture tests roll back.
\set ON_ERROR_STOP on
BEGIN ISOLATION LEVEL READ COMMITTED;
SET LOCAL search_path = public, pg_catalog;
SET LOCAL statement_timeout = '30s';
SET LOCAL lock_timeout = '3s';
DO $guard$ BEGIN
    IF current_database() !~ '^test_log21_review_[a-z0-9_]+$' THEN
        RAISE EXCEPTION 'Dedicated test_log21_review_* database required.';
    END IF;
END $guard$;
CREATE TEMP TABLE review_checks (name text PRIMARY KEY);
CREATE TEMP TABLE review_ids (name text PRIMARY KEY, id bigint NOT NULL);
CREATE FUNCTION pg_temp.check_true(ok boolean, label text) RETURNS void LANGUAGE plpgsql AS $$
BEGIN
    IF ok IS DISTINCT FROM true THEN RAISE EXCEPTION 'FAIL: %', label; END IF;
    INSERT INTO pg_temp.review_checks VALUES (label);
END $$;
CREATE FUNCTION pg_temp.expect_error(command text, expected_state text, label text) RETURNS void LANGUAGE plpgsql AS $$
DECLARE caught boolean := false; actual_state text;
BEGIN
    BEGIN
        EXECUTE command;
    EXCEPTION WHEN OTHERS THEN
        GET STACKED DIAGNOSTICS actual_state = RETURNED_SQLSTATE;
        IF actual_state <> expected_state THEN
            RAISE EXCEPTION 'FAIL: %, expected %, actual %: %', label, expected_state, actual_state, SQLERRM;
        END IF;
        caught := true;
    END;
    PERFORM pg_temp.check_true(caught, label);
END $$;
CREATE FUNCTION pg_temp.fixture_id(key text) RETURNS bigint LANGUAGE sql AS $$
    SELECT id FROM pg_temp.review_ids WHERE name=key
$$;
CREATE FUNCTION pg_temp.make_request(tag text, parent bigint DEFAULT NULL, state text DEFAULT 'DRAFT') RETURNS bigint LANGUAGE plpgsql AS $$
DECLARE rid bigint;
BEGIN
    INSERT INTO public.transport_requests(request_code,customer_id,parent_request_id,request_type,source_type,status,cancelled_at,cancellation_reason)
    VALUES(tag,pg_temp.fixture_id('customer'),parent,CASE WHEN parent IS NULL THEN 'NORMAL' ELSE 'REDELIVERY' END,'MANUAL',state,
        CASE WHEN state='CANCELLED' THEN CURRENT_TIMESTAMP END,CASE WHEN state='CANCELLED' THEN 'Synthetic legacy cancellation' END)
    RETURNING request_id INTO rid;
    INSERT INTO public.request_stops(request_id,stop_type,sequence_number,contact_name,contact_phone,address,latitude,longitude)
    VALUES(rid,'PICKUP',1,'Synthetic contact','0900000000','Synthetic pickup address',10.77,106.69),
          (rid,'DELIVERY',2,'Synthetic contact','0900000000','Synthetic delivery address',10.78,106.70);
    RETURN rid;
END $$;
CREATE FUNCTION pg_temp.add_lot(rid bigint, origin bigint DEFAULT NULL, source text DEFAULT NULL, qty numeric DEFAULT 3, stock timestamptz DEFAULT NULL, units text DEFAULT 'bag') RETURNS bigint LANGUAGE plpgsql AS $$
DECLARE lot bigint;
BEGIN
    INSERT INTO public.cargo_lots(request_id,pickup_stop_id,delivery_stop_id,origin_cargo_lot_id,cargo_code,cargo_name,quantity,unit,weight_kg,volume_m3,supplement_source,supplier_stock_confirmed_at)
    SELECT rid,p.request_stop_id,d.request_stop_id,origin,'LOT-'||rid,'Synthetic cargo',qty,units,qty*10,1,source,stock
    FROM public.request_stops p JOIN public.request_stops d ON p.request_id=d.request_id
    WHERE p.request_id=rid AND p.stop_type='PICKUP' AND d.stop_type='DELIVERY'
    RETURNING cargo_lot_id INTO lot;
    RETURN lot;
END $$;
CREATE FUNCTION pg_temp.make_source(tag text, warehouse boolean) RETURNS jsonb LANGUAGE plpgsql AS $$
DECLARE rid bigint; lot bigint; q bigint; con bigint; tr bigint; ps bigint; ds bigint; pr bigint; handover bigint;
BEGIN
    rid:=pg_temp.make_request(tag); lot:=pg_temp.add_lot(rid,NULL,NULL,10);
    UPDATE public.transport_requests SET status='READY_FOR_DISPATCH',approved_at=CURRENT_TIMESTAMP WHERE request_id=rid;
    INSERT INTO public.quotations(quotation_number,request_id,pricing_rule_id,version_number,status,subtotal_amount,total_amount,valid_until)
    VALUES('Q-'||tag,rid,pg_temp.fixture_id('pricing'),1,'ACCEPTED',100,100,CURRENT_TIMESTAMP+interval '30 days') RETURNING quotation_id INTO q;
    INSERT INTO public.contracts(contract_number,request_id,quotation_id,version_number,status,customer_snapshot,total_amount,deposit_percentage,deposit_amount,remaining_amount,accepted_at)
    VALUES('C-'||tag,rid,q,1,'ACTIVE','{}',100,50,50,50,CURRENT_TIMESTAMP) RETURNING contract_id INTO con;
    INSERT INTO public.payment_transactions(contract_id,purpose,status,expected_amount,paid_amount,provider_reference,paid_at)
    VALUES(con,'DEPOSIT','SUCCESS',50,50,'SYNTHETIC-'||tag,CURRENT_TIMESTAMP);
    INSERT INTO public.trips(trip_code,request_id,planned_start_at,planned_end_at)
    VALUES('T-'||tag,rid,CURRENT_TIMESTAMP+interval '1 day',CURRENT_TIMESTAMP+interval '1 day 1 hour') RETURNING trip_id INTO tr;
    INSERT INTO public.trip_stops(trip_id,request_stop_id,stop_type,status,planned_sequence,address,latitude,longitude)
    SELECT tr,request_stop_id,'PICKUP','PARTIAL',1,address,latitude,longitude FROM public.request_stops WHERE request_id=rid AND stop_type='PICKUP'
    RETURNING trip_stop_id INTO ps;
    INSERT INTO public.stop_cargo_results(trip_stop_id,cargo_lot_id,expected_quantity,actual_quantity,expected_weight_kg,actual_weight_kg,result_status)
    VALUES(ps,lot,10,CASE WHEN warehouse THEN 7 ELSE 4 END,100,CASE WHEN warehouse THEN 70 ELSE 40 END,'PARTIAL') RETURNING stop_cargo_result_id INTO pr;
    IF warehouse THEN
        INSERT INTO public.trip_stops(trip_id,request_stop_id,stop_type,status,planned_sequence,address,latitude,longitude)
        SELECT tr,request_stop_id,'DELIVERY','PARTIAL',2,address,latitude,longitude FROM public.request_stops WHERE request_id=rid AND stop_type='DELIVERY'
        RETURNING trip_stop_id INTO ds;
        INSERT INTO public.stop_cargo_results(trip_stop_id,cargo_lot_id,expected_quantity,actual_quantity,expected_weight_kg,actual_weight_kg,result_status)
        VALUES(ds,lot,10,4,100,40,'PARTIAL');
        INSERT INTO public.trip_assignments(trip_id,driver_id,is_current,assigned_at,ended_at)
        VALUES(tr,pg_temp.fixture_id('driver'),false,CURRENT_TIMESTAMP-interval '2 hours',CURRENT_TIMESTAMP-interval '1 hour');
        INSERT INTO public.return_handovers(trip_id,driver_id) VALUES(tr,pg_temp.fixture_id('driver')) RETURNING return_handover_id INTO handover;
        INSERT INTO public.return_handover_items(return_handover_id,cargo_lot_id,quantity,condition,reason)
        VALUES(handover,lot,3,'INTACT','Synthetic return');
        UPDATE public.return_handovers SET status='CONFIRMED',handed_over_at=CURRENT_TIMESTAMP-interval '1 hour',confirmed_at=CURRENT_TIMESTAMP WHERE return_handover_id=handover;
    END IF;
    RETURN jsonb_build_object('request',rid,'lot',lot,'trip',tr,'pickup_result',pr,'handover',handover);
END $$;
DO $tests$
DECLARE admin_id bigint; driver_account bigint; driver_id bigint; cid bigint; price bigint;
    s jsonb; s2 jsonb; r1 bigint; r2 bigint; r3 bigint; r4 bigint; r5 bigint; r6 bigint;
    l1 bigint; l2 bigint; l3 bigint; l4 bigint; trial bigint; before_children text; after_children text;
    old_version bigint; trip_id bigint; h bigint; stop_id bigint; rejected bigint; deleted bigint;
BEGIN
    INSERT INTO public.accounts(username,password_hash,role,must_change_password)
    VALUES('schema-test-admin',repeat('x',60),'ADMIN',false) RETURNING account_id INTO admin_id;
    INSERT INTO public.accounts(username,password_hash,role,must_change_password)
    VALUES('schema-test-driver',repeat('x',60),'DRIVER',false) RETURNING account_id INTO driver_account;
    INSERT INTO public.drivers(account_id,driver_code,full_name,phone,license_number,license_expires_at)
    VALUES(driver_account,'SCHEMA-DRIVER','Synthetic Driver','0900000000','SYNTHETIC-LICENSE',CURRENT_DATE+365) RETURNING public.drivers.driver_id INTO driver_id;
    INSERT INTO pg_temp.review_ids VALUES('driver',driver_id);
    INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at)
    VALUES('SCHEMA-TEST','Synthetic Customer','INDIVIDUAL','0900000000','schema-test@example.invalid',CURRENT_TIMESTAMP) RETURNING customer_id INTO cid;
    INSERT INTO pg_temp.review_ids VALUES('customer',cid);
    INSERT INTO public.pricing_rules(rule_code,price_per_kg,effective_from) VALUES('SCHEMA-TEST',1,CURRENT_TIMESTAMP) RETURNING pricing_rule_id INTO price;
    INSERT INTO pg_temp.review_ids VALUES('pricing',price);
    r1:=pg_temp.make_request('META');
    PERFORM pg_temp.expect_error(format('UPDATE public.transport_requests SET deleted_at=now() WHERE request_id=%s',r1),'23514','delete tuple: missing actor rejected');
    PERFORM pg_temp.expect_error(format('UPDATE public.transport_requests SET deleted_by_account_id=%s WHERE request_id=%s',admin_id,r1),'23514','delete tuple: missing time rejected');
    PERFORM pg_temp.expect_error(format('UPDATE public.transport_requests SET status=''APPROVED'',deleted_at=now(),deleted_by_account_id=%s WHERE request_id=%s',admin_id,r1),'23514','only Draft may be tombstone');
    PERFORM pg_temp.expect_error(format('UPDATE public.transport_requests SET approved_by_account_id=%s WHERE request_id=%s',admin_id,r1),'23514','approval actor requires time');
    PERFORM pg_temp.expect_error(format('UPDATE public.transport_requests SET approved_at=now(),approved_by_account_id=9223372036854775807 WHERE request_id=%s',r1),'23503','approval actor FK');
    PERFORM pg_temp.expect_error(format('UPDATE public.transport_requests SET deleted_at=now(),deleted_by_account_id=9223372036854775807 WHERE request_id=%s',r1),'23503','delete actor FK');
    PERFORM pg_temp.expect_error(format('UPDATE public.transport_requests SET rejected_at=now(),rejected_by_account_id=9223372036854775807,rejection_reason=''valid'' WHERE request_id=%s',r1),'23503','reject actor FK');
    PERFORM pg_temp.expect_error(format('UPDATE public.transport_requests SET rejected_at=now() WHERE request_id=%s',r1),'23514','reject tuple incomplete');
    PERFORM pg_temp.expect_error(format('UPDATE public.transport_requests SET rejection_reason=''valid'' WHERE request_id=%s',r1),'23514','reject reason without actor/time rejected');
    PERFORM pg_temp.expect_error(format('UPDATE public.transport_requests SET rejected_at=now(),rejected_by_account_id=%s,rejection_reason=U&''\0009\000A\00A0\2003\3000'' WHERE request_id=%s',admin_id,r1),'23514','Unicode-only whitespace reject reason rejected');
    UPDATE public.transport_requests SET approved_at=now(),approved_by_account_id=admin_id,status='APPROVED' WHERE request_id=r1;
    UPDATE public.transport_requests SET status='READY_FOR_DISPATCH' WHERE request_id=r1;
    PERFORM pg_temp.check_true((SELECT approved_by_account_id=admin_id FROM public.transport_requests WHERE request_id=r1),'approval metadata survives later state');
    r2:=pg_temp.make_request('REJECT-META');
    UPDATE public.transport_requests SET status='REJECTED',rejected_at=now(),rejected_by_account_id=admin_id,rejection_reason=repeat(U&'\+01F600',500) WHERE request_id=r2;
    PERFORM pg_temp.check_true((SELECT length(rejection_reason)=500 FROM public.transport_requests WHERE request_id=r2),'no misleading SQL length CHECK: 500 emoji = 1000 UTF16 units; future service enforces 500 units');
    PERFORM pg_temp.expect_error(format('DELETE FROM public.accounts WHERE account_id=%s',admin_id),'23001','referenced actor cannot be hard deleted');
    s:=pg_temp.make_source('SOURCE-WITH-RETURN',true);
    s2:=pg_temp.make_source('SOURCE-UNCOLLECTED',false);
    r1:=pg_temp.make_request('UN-ARCHIVE',(s->>'request')::bigint); l1:=pg_temp.add_lot(r1,(s->>'lot')::bigint,'UNCOLLECTED',3);
    r2:=pg_temp.make_request('UN-REPLACE',(s->>'request')::bigint);
    PERFORM pg_temp.expect_error(format('SELECT pg_temp.add_lot(%s,%s,''UNCOLLECTED'',1)',r2,s->>'lot'),'P1240','active Draft consumes UNCOLLECTED quota');
    SELECT md5(string_agg(v::text,'' ORDER BY v::text)) INTO before_children FROM (
        SELECT to_jsonb(c) v FROM public.cargo_lots c WHERE request_id=r1 UNION ALL SELECT to_jsonb(p) FROM public.request_stops p WHERE request_id=r1) q;
    SELECT row_version INTO old_version FROM public.transport_requests WHERE request_id=r1;
    UPDATE public.transport_requests SET deleted_at=now(),deleted_by_account_id=admin_id WHERE request_id=r1;
    SELECT md5(string_agg(v::text,'' ORDER BY v::text)) INTO after_children FROM (
        SELECT to_jsonb(c) v FROM public.cargo_lots c WHERE request_id=r1 UNION ALL SELECT to_jsonb(p) FROM public.request_stops p WHERE request_id=r1) q;
    PERFORM pg_temp.check_true(before_children=after_children,'soft delete preserves exact stops/lots including IDs');
    PERFORM pg_temp.check_true((SELECT status='DRAFT' AND row_version=old_version+1 FROM public.transport_requests WHERE request_id=r1),'soft delete retains Draft and increments existing version');
    PERFORM pg_temp.expect_error(format('UPDATE public.cargo_lots SET handling_note=''changed'' WHERE cargo_lot_id=%s',l1),'P0001','deleted owner cargo write blocked');
    PERFORM pg_temp.expect_error(format('SELECT pg_temp.add_lot(%s,%s,''UNCOLLECTED'',1)',r1,s->>'lot'),'P0001','deleted owner new allocation blocked');
    PERFORM pg_temp.expect_error(format('INSERT INTO public.trips(trip_code,request_id,planned_start_at) VALUES(''T-DELETED'',%s,now())',r1),'P0001','dispatch deleted target blocked before eligibility');
    l2:=pg_temp.add_lot(r2,(s->>'lot')::bigint,'UNCOLLECTED',3);
    UPDATE public.transport_requests SET status='READY_FOR_DISPATCH',approved_at=now() WHERE request_id=r2;
    PERFORM pg_temp.expect_error(format('INSERT INTO public.trips(trip_code,request_id,planned_start_at) VALUES(''T-NO-STOCK'',%s,now())',r2),'P1264','UNCOLLECTED stock confirmation still required');
    UPDATE public.cargo_lots SET supplier_stock_confirmed_at=now() WHERE cargo_lot_id=l2;
    INSERT INTO public.trips(trip_code,request_id,planned_start_at) VALUES('T-UN-REPLACE',r2,now());
    PERFORM pg_temp.check_true((SELECT count(*)=1 FROM public.trips WHERE request_id=r2),'dispatch SUM excludes archived UNCOLLECTED, no false overflow');
    r3:=pg_temp.make_request('WR-ARCHIVE',(s->>'request')::bigint); l3:=pg_temp.add_lot(r3,(s->>'lot')::bigint,'WAREHOUSE_RETURN',3);
    r4:=pg_temp.make_request('WR-REPLACE',(s->>'request')::bigint);
    PERFORM pg_temp.expect_error(format('SELECT pg_temp.add_lot(%s,%s,''WAREHOUSE_RETURN'',1)',r4,s->>'lot'),'P1240','warehouse quota separate from UNCOLLECTED');
    BEGIN
        UPDATE public.transport_requests SET deleted_at=now(),deleted_by_account_id=admin_id WHERE request_id=r3;
        trial:=pg_temp.add_lot(r4,(s->>'lot')::bigint,'WAREHOUSE_RETURN',3);
        RAISE EXCEPTION USING ERRCODE='Z0001',MESSAGE='force rollback subtransaction';
    EXCEPTION WHEN SQLSTATE 'Z0001' THEN NULL;
    END;
    PERFORM pg_temp.check_true((SELECT deleted_at IS NULL FROM public.transport_requests WHERE request_id=r3),'rollback restores tombstone metadata');
    PERFORM pg_temp.check_true(NOT EXISTS(SELECT 1 FROM public.cargo_lots WHERE request_id=r4),'rollback removes attempted replacement allocation');
    PERFORM pg_temp.expect_error(format('SELECT pg_temp.add_lot(%s,%s,''WAREHOUSE_RETURN'',1)',r4,s->>'lot'),'P1240','rollback restores original warehouse reservation');
    UPDATE public.transport_requests SET deleted_at=now(),deleted_by_account_id=admin_id WHERE request_id=r3;
    l4:=pg_temp.add_lot(r4,(s->>'lot')::bigint,'WAREHOUSE_RETURN',3);
    UPDATE public.transport_requests SET status='READY_FOR_DISPATCH',approved_at=now() WHERE request_id=r4;
    INSERT INTO public.trips(trip_code,request_id,planned_start_at) VALUES('T-WR-REPLACE',r4,now());
    PERFORM pg_temp.check_true((SELECT count(*)=1 FROM public.trips WHERE request_id=r4),'dispatch SUM excludes archived WAREHOUSE_RETURN');
    PERFORM pg_temp.expect_error(format('UPDATE public.cargo_lots SET quantity=2 WHERE cargo_lot_id=%s',s->>'lot'),'P1253','source manifest remains immutable after Trip');
    PERFORM pg_temp.expect_error(format('UPDATE public.stop_cargo_results SET note=''changed'' WHERE stop_cargo_result_id=%s',s->>'pickup_result'),'P1242','active allocation still protects pickup result');
    PERFORM pg_temp.expect_error(format('DELETE FROM public.return_handovers WHERE return_handover_id=%s',s->>'handover'),'P1223','confirmed warehouse history cannot be deleted');
    PERFORM pg_temp.expect_error(format('UPDATE public.return_handover_items SET quantity=1 WHERE return_handover_id=%s',s->>'handover'),'P1203','confirmed warehouse items remain immutable');
    -- Isolate allocation guard from confirmed-return/result-history guards.
    r5:=pg_temp.make_request('PICKUP-ARCHIVE',(s2->>'request')::bigint); trial:=pg_temp.add_lot(r5,(s2->>'lot')::bigint,'UNCOLLECTED',6);
    PERFORM pg_temp.expect_error(format('UPDATE public.stop_cargo_results SET note=''changed'' WHERE stop_cargo_result_id=%s',s2->>'pickup_result'),'P1242','active allocation guard isolated');
    UPDATE public.transport_requests SET deleted_at=now(),deleted_by_account_id=admin_id WHERE request_id=r5;
    UPDATE public.stop_cargo_results SET note='Synthetic corrected note' WHERE stop_cargo_result_id=(s2->>'pickup_result')::bigint;
    PERFORM pg_temp.check_true(FOUND,'archived-only allocation no longer freezes pickup result by quota guard');
    INSERT INTO public.trip_stops(trip_id,request_stop_id,stop_type,status,planned_sequence,address,latitude,longitude)
    SELECT (s2->>'trip')::bigint,request_stop_id,'DELIVERY','PENDING',2,address,latitude,longitude FROM public.request_stops WHERE request_id=(s2->>'request')::bigint AND stop_type='DELIVERY'
    RETURNING trip_stop_id INTO stop_id;
    INSERT INTO public.stop_cargo_results(trip_stop_id,cargo_lot_id,expected_quantity,actual_quantity,expected_weight_kg,actual_weight_kg,result_status)
    VALUES(stop_id,(s2->>'lot')::bigint,10,0,100,0,'MISSING');
    PERFORM pg_temp.expect_error(format('DELETE FROM public.stop_cargo_results WHERE stop_cargo_result_id=%s',s2->>'pickup_result'),'P1401','delivery zero result still protects pickup history after release');
    r6:=pg_temp.make_request('STOCK-REJECTED',(s2->>'request')::bigint); l4:=pg_temp.add_lot(r6,(s2->>'lot')::bigint,'UNCOLLECTED',2,now());
    PERFORM pg_temp.expect_error(format('UPDATE public.cargo_lots SET quantity=1 WHERE cargo_lot_id=%s',l4),'P1231','quantity change requires clearing previous stock confirmation');
    UPDATE public.transport_requests SET status='REJECTED' WHERE request_id=r6;
    rejected:=pg_temp.make_request('LEGACY-CANCELLED',(s2->>'request')::bigint,'CANCELLED');
    trial:=pg_temp.add_lot(rejected,(s2->>'lot')::bigint,'UNCOLLECTED',4);
    r5:=pg_temp.make_request('QUOTA-OVERFLOW',(s2->>'request')::bigint);
    PERFORM pg_temp.expect_error(format('SELECT pg_temp.add_lot(%s,%s,''UNCOLLECTED'',1)',r5,s2->>'lot'),'P1240','non-deleted Rejected and legacy Cancelled still reserve quota');
    PERFORM pg_temp.expect_error(format('SELECT pg_temp.add_lot(%s,%s,''UNCOLLECTED'',1,NULL,''box'')',r5,s2->>'lot'),'P1236','unit consistency retained');
    deleted:=pg_temp.make_request('FINANCIAL-DELETED');
    UPDATE public.transport_requests SET deleted_at=now(),deleted_by_account_id=admin_id WHERE request_id=deleted;
    PERFORM pg_temp.expect_error(format('INSERT INTO public.quotations(quotation_number,request_id,pricing_rule_id,version_number,subtotal_amount,total_amount,valid_until) VALUES(''Q-DELETED'',%s,%s,1,100,100,now()+interval ''1 day'')',deleted,price),'P0001','new quotation link to deleted root blocked');
    PERFORM pg_temp.expect_error(format('UPDATE public.quotations SET request_id=%s WHERE request_id=%s',deleted,s->>'request'),'P0001','financial relink to deleted root blocked');
    -- Deliberately inconsistent SQL-only legacy fixture to exercise deleted-ancestor guards.
    -- Future backend must reject this deletion because the source already has Trip/dependencies.
    UPDATE public.transport_requests SET status='DRAFT',deleted_at=now(),deleted_by_account_id=admin_id WHERE request_id=(s2->>'request')::bigint;
    UPDATE public.transport_requests SET status='READY_FOR_DISPATCH',approved_at=now() WHERE request_id=r6;
    PERFORM pg_temp.expect_error(format('INSERT INTO public.trips(trip_code,request_id,planned_start_at) VALUES(''T-DELETED-ANCESTOR'',%s,now())',r6),'P0001','dispatch deleted ancestor blocked');
    PERFORM pg_temp.expect_error(format('SELECT pg_temp.add_lot(%s,%s,''UNCOLLECTED'',1)',r5,s2->>'lot'),'P1235','allocation deleted source owner blocked');
END $tests$;
SELECT json_build_object('passed',count(*),'checks',json_agg(name ORDER BY name)) FROM pg_temp.review_checks;
ROLLBACK;
