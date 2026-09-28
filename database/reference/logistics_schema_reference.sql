--
-- PostgreSQL database dump
--

\restrict C6F3EdX5mEeMtDlt392kWkPQamCi009zPI06p3LuKJLQsjuiwc4mgbsRwG3ybyL

-- Dumped from database version 18.6
-- Dumped by pg_dump version 18.6

-- Started on 2026-09-29 01:12:18

SET statement_timeout = 0;
SET lock_timeout = 0;
SET idle_in_transaction_session_timeout = 0;
SET transaction_timeout = 0;
SET client_encoding = 'UTF8';
SET standard_conforming_strings = on;
SELECT pg_catalog.set_config('search_path', '', false);
SET check_function_bodies = false;
SET xmloption = content;
SET client_min_messages = warning;
SET row_security = off;

--
-- TOC entry 339 (class 1255 OID 17997)
-- Name: enforce_pickup_before_delivery(); Type: FUNCTION; Schema: public; Owner: postgres
--

CREATE FUNCTION public.enforce_pickup_before_delivery() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE v_request_id bigint;
BEGIN
    IF NEW.stop_type = 'DELIVERY' AND NEW.status <> 'PENDING' THEN
        IF EXISTS (SELECT 1 FROM trip_stops s WHERE s.trip_id=NEW.trip_id AND s.stop_type='PICKUP' AND s.status <> 'COMPLETED') THEN
            RAISE EXCEPTION 'All pickup stops must be completed before delivery starts';
        END IF;
        SELECT request_id INTO v_request_id FROM trips WHERE trip_id=NEW.trip_id;
        IF EXISTS (
            SELECT 1 FROM cargo_lots c
            JOIN trip_stops ps ON ps.trip_id=NEW.trip_id AND ps.request_stop_id=c.pickup_stop_id
            LEFT JOIN stop_cargo_results r ON r.trip_stop_id=ps.trip_stop_id AND r.cargo_lot_id=c.cargo_lot_id
            WHERE c.request_id=v_request_id
              AND (r.stop_cargo_result_id IS NULL OR r.result_status <> 'FULL'
                   OR r.actual_quantity IS DISTINCT FROM r.expected_quantity)
        ) THEN RAISE EXCEPTION 'All cargo must be fully picked up before delivery starts'; END IF;
    END IF;
    RETURN NEW;
END;
$$;


ALTER FUNCTION public.enforce_pickup_before_delivery() OWNER TO postgres;

--
-- TOC entry 314 (class 1255 OID 17969)
-- Name: normalize_and_reset_customer_email(); Type: FUNCTION; Schema: public; Owner: postgres
--

CREATE FUNCTION public.normalize_and_reset_customer_email() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
    NEW.customer_code := upper(trim(NEW.customer_code));
    NEW.email := lower(trim(NEW.email));
    IF TG_OP = 'UPDATE' AND lower(OLD.email) <> NEW.email THEN NEW.email_verified_at := NULL; END IF;
    RETURN NEW;
END;
$$;


ALTER FUNCTION public.normalize_and_reset_customer_email() OWNER TO postgres;

--
-- TOC entry 343 (class 1255 OID 18005)
-- Name: prevent_audit_change(); Type: FUNCTION; Schema: public; Owner: postgres
--

CREATE FUNCTION public.prevent_audit_change() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
    RAISE EXCEPTION 'Audit logs are append-only';
END;
$$;


ALTER FUNCTION public.prevent_audit_change() OWNER TO postgres;

--
-- TOC entry 318 (class 1255 OID 17977)
-- Name: prevent_late_request_cancellation(); Type: FUNCTION; Schema: public; Owner: postgres
--

CREATE FUNCTION public.prevent_late_request_cancellation() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
    IF NEW.status = 'CANCELLED' AND OLD.status <> 'CANCELLED'
       AND EXISTS (SELECT 1 FROM contracts WHERE request_id = NEW.request_id) THEN
        RAISE EXCEPTION 'Request cannot be cancelled after a contract has been created';
    END IF;
    RETURN NEW;
END;
$$;


ALTER FUNCTION public.prevent_late_request_cancellation() OWNER TO postgres;

--
-- TOC entry 331 (class 1255 OID 17983)
-- Name: protect_sent_contract(); Type: FUNCTION; Schema: public; Owner: postgres
--

CREATE FUNCTION public.protect_sent_contract() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
    IF OLD.status <> 'DRAFT' AND (
        NEW.request_id IS DISTINCT FROM OLD.request_id OR
        NEW.quotation_id IS DISTINCT FROM OLD.quotation_id OR
        NEW.version_number IS DISTINCT FROM OLD.version_number OR
        NEW.customer_snapshot IS DISTINCT FROM OLD.customer_snapshot OR
        NEW.total_amount IS DISTINCT FROM OLD.total_amount OR
        NEW.deposit_percentage IS DISTINCT FROM OLD.deposit_percentage OR
        NEW.deposit_amount IS DISTINCT FROM OLD.deposit_amount OR
        NEW.remaining_amount IS DISTINCT FROM OLD.remaining_amount
    ) THEN RAISE EXCEPTION 'Sent contract versions are immutable'; END IF;
    RETURN NEW;
END;
$$;


ALTER FUNCTION public.protect_sent_contract() OWNER TO postgres;

--
-- TOC entry 324 (class 1255 OID 17981)
-- Name: protect_sent_quotation(); Type: FUNCTION; Schema: public; Owner: postgres
--

CREATE FUNCTION public.protect_sent_quotation() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
    IF OLD.status <> 'DRAFT' AND (
        NEW.request_id IS DISTINCT FROM OLD.request_id OR
        NEW.pricing_rule_id IS DISTINCT FROM OLD.pricing_rule_id OR
        NEW.version_number IS DISTINCT FROM OLD.version_number OR
        NEW.subtotal_amount IS DISTINCT FROM OLD.subtotal_amount OR
        NEW.discount_amount IS DISTINCT FROM OLD.discount_amount OR
        NEW.total_amount IS DISTINCT FROM OLD.total_amount OR
        NEW.valid_until IS DISTINCT FROM OLD.valid_until
    ) THEN RAISE EXCEPTION 'Sent quotation versions are immutable'; END IF;
    RETURN NEW;
END;
$$;


ALTER FUNCTION public.protect_sent_quotation() OWNER TO postgres;

--
-- TOC entry 312 (class 1255 OID 17949)
-- Name: set_updated_at_and_version(); Type: FUNCTION; Schema: public; Owner: postgres
--

CREATE FUNCTION public.set_updated_at_and_version() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
    NEW.updated_at := CURRENT_TIMESTAMP;
    NEW.row_version := OLD.row_version + 1;
    RETURN NEW;
END;
$$;


ALTER FUNCTION public.set_updated_at_and_version() OWNER TO postgres;

--
-- TOC entry 338 (class 1255 OID 17995)
-- Name: sync_trip_current_driver(); Type: FUNCTION; Schema: public; Owner: postgres
--

CREATE FUNCTION public.sync_trip_current_driver() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
    UPDATE trips SET current_driver_id = CASE WHEN NEW.is_current THEN NEW.driver_id ELSE NULL END,
        status = CASE WHEN NEW.is_current AND status IN ('WAITING_ASSIGNMENT','AWAITING_DRIVER_RESPONSE') THEN 'ASSIGNED' ELSE status END
    WHERE trip_id = NEW.trip_id;
    RETURN NEW;
END;
$$;


ALTER FUNCTION public.sync_trip_current_driver() OWNER TO postgres;

--
-- TOC entry 336 (class 1255 OID 17991)
-- Name: validate_assignment_offer_response(); Type: FUNCTION; Schema: public; Owner: postgres
--

CREATE FUNCTION public.validate_assignment_offer_response() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
    IF NEW.status = 'ACCEPTED' THEN
        IF NEW.responded_at IS NULL OR NEW.responded_at > NEW.expires_at THEN
            RAISE EXCEPTION 'Assignment offer cannot be accepted after expiry';
        END IF;
    END IF;
    RETURN NEW;
END;
$$;


ALTER FUNCTION public.validate_assignment_offer_response() OWNER TO postgres;

--
-- TOC entry 315 (class 1255 OID 17971)
-- Name: validate_cargo_stops(); Type: FUNCTION; Schema: public; Owner: postgres
--

CREATE FUNCTION public.validate_cargo_stops() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE v_pickup_request bigint; v_delivery_request bigint; v_pickup_type varchar(20); v_delivery_type varchar(20);
BEGIN
    SELECT request_id,stop_type INTO v_pickup_request,v_pickup_type FROM request_stops WHERE request_stop_id = NEW.pickup_stop_id;
    SELECT request_id,stop_type INTO v_delivery_request,v_delivery_type FROM request_stops WHERE request_stop_id = NEW.delivery_stop_id;
    IF v_pickup_request <> NEW.request_id OR v_delivery_request <> NEW.request_id THEN
        RAISE EXCEPTION 'Cargo stops must belong to the same request as the cargo lot';
    END IF;
    IF v_pickup_type <> 'PICKUP' OR v_delivery_type <> 'DELIVERY' THEN
        RAISE EXCEPTION 'Cargo pickup/delivery stop types are invalid';
    END IF;
    RETURN NEW;
END;
$$;


ALTER FUNCTION public.validate_cargo_stops() OWNER TO postgres;

--
-- TOC entry 319 (class 1255 OID 17979)
-- Name: validate_contract_business_rules(); Type: FUNCTION; Schema: public; Owner: postgres
--

CREATE FUNCTION public.validate_contract_business_rules() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE v_quote_request bigint; v_quote_status varchar(30); v_quote_total numeric(18,2);
BEGIN
    SELECT request_id,status,total_amount INTO v_quote_request,v_quote_status,v_quote_total
    FROM quotations WHERE quotation_id = NEW.quotation_id;
    IF v_quote_request IS DISTINCT FROM NEW.request_id THEN
        RAISE EXCEPTION 'Contract and quotation must belong to the same request';
    END IF;
    IF v_quote_status IS DISTINCT FROM 'ACCEPTED' THEN
        RAISE EXCEPTION 'A contract can only be created from an accepted quotation';
    END IF;
    IF v_quote_total IS DISTINCT FROM NEW.total_amount THEN
        RAISE EXCEPTION 'Contract total must equal the accepted quotation total';
    END IF;
    RETURN NEW;
END;
$$;


ALTER FUNCTION public.validate_contract_business_rules() OWNER TO postgres;

--
-- TOC entry 313 (class 1255 OID 17967)
-- Name: validate_driver_account_role(); Type: FUNCTION; Schema: public; Owner: postgres
--

CREATE FUNCTION public.validate_driver_account_role() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE v_role varchar(20); v_status varchar(20); v_vehicle_active boolean;
BEGIN
    SELECT role,status INTO v_role,v_status FROM accounts WHERE account_id = NEW.account_id;
    IF v_role IS DISTINCT FROM 'DRIVER' THEN
        RAISE EXCEPTION 'Driver must reference an account with DRIVER role';
    END IF;
    IF v_status = 'DISABLED' THEN
        RAISE EXCEPTION 'Disabled account cannot be assigned to a Driver';
    END IF;
    IF NEW.vehicle_type_id IS NULL OR NEW.employment_status <> 'ACTIVE' THEN
        NEW.readiness := 'NOT_READY';
    ELSE
        SELECT is_active INTO v_vehicle_active FROM vehicle_types WHERE vehicle_type_id = NEW.vehicle_type_id;
        IF NOT v_vehicle_active THEN RAISE EXCEPTION 'Inactive vehicle type cannot be assigned'; END IF;
    END IF;
    RETURN NEW;
END;
$$;


ALTER FUNCTION public.validate_driver_account_role() OWNER TO postgres;

--
-- TOC entry 341 (class 1255 OID 18001)
-- Name: validate_gps_trip_driver(); Type: FUNCTION; Schema: public; Owner: postgres
--

CREATE FUNCTION public.validate_gps_trip_driver() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM trips t WHERE t.trip_id=NEW.trip_id AND t.current_driver_id=NEW.driver_id) THEN
        RAISE EXCEPTION 'GPS driver must be the current driver of the trip';
    END IF;
    RETURN NEW;
END;
$$;


ALTER FUNCTION public.validate_gps_trip_driver() OWNER TO postgres;

--
-- TOC entry 342 (class 1255 OID 18003)
-- Name: validate_incident_links(); Type: FUNCTION; Schema: public; Owner: postgres
--

CREATE FUNCTION public.validate_incident_links() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE v_role varchar(20); v_driver_account bigint;
BEGIN
    IF NEW.trip_stop_id IS NOT NULL AND NOT EXISTS (
        SELECT 1 FROM trip_stops s WHERE s.trip_stop_id=NEW.trip_stop_id AND s.trip_id=NEW.trip_id
    ) THEN RAISE EXCEPTION 'Incident stop must belong to the incident trip'; END IF;
    IF NEW.reported_by_account_id IS NOT NULL THEN
        SELECT role INTO v_role FROM accounts WHERE account_id=NEW.reported_by_account_id;
        IF v_role='DRIVER' THEN
            SELECT a.account_id INTO v_driver_account FROM trips t JOIN drivers a ON a.driver_id=t.current_driver_id
            WHERE t.trip_id=NEW.trip_id;
            IF v_driver_account IS DISTINCT FROM NEW.reported_by_account_id THEN
                RAISE EXCEPTION 'Only the current trip driver or Admin may report the incident';
            END IF;
        ELSIF v_role IS DISTINCT FROM 'ADMIN' THEN
            RAISE EXCEPTION 'Incident reporter must be Admin or Driver';
        END IF;
    END IF;
    RETURN NEW;
END;
$$;


ALTER FUNCTION public.validate_incident_links() OWNER TO postgres;

--
-- TOC entry 333 (class 1255 OID 17985)
-- Name: validate_payment_business_rules(); Type: FUNCTION; Schema: public; Owner: postgres
--

CREATE FUNCTION public.validate_payment_business_rules() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE v_deposit numeric(18,2); v_remaining numeric(18,2);
BEGIN
    SELECT deposit_amount,remaining_amount INTO v_deposit,v_remaining
    FROM contracts WHERE contract_id = NEW.contract_id;
    IF NEW.purpose = 'DEPOSIT' AND NEW.expected_amount <> v_deposit THEN
        RAISE EXCEPTION 'Deposit expected amount must equal the contract deposit amount';
    ELSIF NEW.purpose = 'FINAL_PAYMENT' AND NEW.expected_amount <> v_remaining THEN
        RAISE EXCEPTION 'Final payment expected amount must equal the contract remaining amount';
    END IF;
    IF NEW.status = 'SUCCEEDED' THEN
        IF NEW.paid_amount IS NULL OR NEW.paid_at IS NULL OR NEW.provider_reference IS NULL THEN
            RAISE EXCEPTION 'Successful payment requires amount, time and provider reference';
        END IF;
        NEW.amount_comparison_status := CASE
            WHEN NEW.paid_amount = NEW.expected_amount THEN 'EXACT'
            WHEN NEW.paid_amount < NEW.expected_amount THEN 'UNDERPAID'
            ELSE 'OVERPAID' END;
    END IF;
    RETURN NEW;
END;
$$;


ALTER FUNCTION public.validate_payment_business_rules() OWNER TO postgres;

--
-- TOC entry 317 (class 1255 OID 17975)
-- Name: validate_request_customer_email(); Type: FUNCTION; Schema: public; Owner: postgres
--

CREATE FUNCTION public.validate_request_customer_email() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE v_verified_at timestamptz; v_customer_status varchar(20);
BEGIN
    SELECT email_verified_at,status INTO v_verified_at,v_customer_status
    FROM customers WHERE customer_id = NEW.customer_id;
    IF v_customer_status IS DISTINCT FROM 'ACTIVE' THEN
        RAISE EXCEPTION 'Transport request requires an active customer';
    END IF;
    IF v_verified_at IS NULL THEN
        RAISE EXCEPTION 'Customer email must be verified before creating a transport request';
    END IF;
    RETURN NEW;
END;
$$;


ALTER FUNCTION public.validate_request_customer_email() OWNER TO postgres;

--
-- TOC entry 335 (class 1255 OID 17989)
-- Name: validate_schedule_entry(); Type: FUNCTION; Schema: public; Owner: postgres
--

CREATE FUNCTION public.validate_schedule_entry() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_start_local timestamp; v_end_local timestamp;
    v_period_start date; v_period_end date;
    v_week_start date; v_hours numeric;
BEGIN
    v_start_local := NEW.start_at AT TIME ZONE 'Asia/Ho_Chi_Minh';
    v_end_local := NEW.end_at AT TIME ZONE 'Asia/Ho_Chi_Minh';
    SELECT period_start,period_end INTO v_period_start,v_period_end
    FROM work_schedules WHERE work_schedule_id = NEW.work_schedule_id;
    IF v_start_local::date < v_period_start OR v_end_local::date > v_period_end THEN
        RAISE EXCEPTION 'Schedule entry must be inside its schedule period';
    END IF;
    IF EXISTS (
        SELECT 1 FROM work_schedule_entries e
        WHERE e.driver_id = NEW.driver_id
          AND e.work_schedule_entry_id <> COALESCE(NEW.work_schedule_entry_id,0)
          AND tstzrange(e.start_at,e.end_at,'[)') && tstzrange(NEW.start_at,NEW.end_at,'[)')
    ) THEN RAISE EXCEPTION 'Driver schedule entries cannot overlap'; END IF;
    IF NEW.entry_type = 'SHIFT' THEN
        IF extract(isodow FROM v_start_local) = 7 OR extract(isodow FROM v_end_local) = 7 THEN
            RAISE EXCEPTION 'Sunday is a company-wide day off';
        END IF;
        IF NEW.shift_type = 'MORNING' AND NOT (
            v_start_local::time = time '06:00' AND v_end_local::time = time '14:00'
            AND v_end_local::date = v_start_local::date) THEN
            RAISE EXCEPTION 'MORNING shift must be 06:00-14:00';
        ELSIF NEW.shift_type = 'AFTERNOON' AND NOT (
            v_start_local::time = time '14:00' AND v_end_local::time = time '22:00'
            AND v_end_local::date = v_start_local::date) THEN
            RAISE EXCEPTION 'AFTERNOON shift must be 14:00-22:00';
        ELSIF NEW.shift_type = 'NIGHT' AND NOT (
            v_start_local::time = time '22:00' AND v_end_local::time = time '06:00'
            AND v_end_local::date = v_start_local::date + 1) THEN
            RAISE EXCEPTION 'NIGHT shift must be 22:00-06:00';
        END IF;
        IF EXISTS (
            SELECT 1 FROM work_schedule_entries e
            WHERE e.driver_id = NEW.driver_id AND e.entry_type = 'SHIFT'
              AND e.work_schedule_entry_id <> COALESCE(NEW.work_schedule_entry_id,0)
              AND e.end_at <= NEW.start_at AND NEW.start_at < e.end_at + interval '12 hours'
        ) OR EXISTS (
            SELECT 1 FROM work_schedule_entries e
            WHERE e.driver_id = NEW.driver_id AND e.entry_type = 'SHIFT'
              AND e.work_schedule_entry_id <> COALESCE(NEW.work_schedule_entry_id,0)
              AND NEW.end_at <= e.start_at AND e.start_at < NEW.end_at + interval '12 hours'
        ) THEN RAISE EXCEPTION 'Driver must have at least 12 hours rest between shifts'; END IF;
        v_week_start := date_trunc('week',v_start_local)::date;
        SELECT COALESCE(sum(extract(epoch FROM (e.end_at-e.start_at))/3600),0)
        INTO v_hours FROM work_schedule_entries e
        WHERE e.driver_id = NEW.driver_id AND e.entry_type = 'SHIFT'
          AND e.work_schedule_entry_id <> COALESCE(NEW.work_schedule_entry_id,0)
          AND date_trunc('week',e.start_at AT TIME ZONE 'Asia/Ho_Chi_Minh')::date = v_week_start;
        v_hours := v_hours + extract(epoch FROM (NEW.end_at-NEW.start_at))/3600;
        IF v_hours > 48 THEN RAISE EXCEPTION 'Driver schedule cannot exceed 48 hours per week'; END IF;
    END IF;
    RETURN NEW;
END;
$$;


ALTER FUNCTION public.validate_schedule_entry() OWNER TO postgres;

--
-- TOC entry 340 (class 1255 OID 17999)
-- Name: validate_stop_cargo_result(); Type: FUNCTION; Schema: public; Owner: postgres
--

CREATE FUNCTION public.validate_stop_cargo_result() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE v_trip_request bigint; v_request_stop bigint; v_stop_type varchar(20);
        v_cargo_request bigint; v_pickup_stop bigint; v_delivery_stop bigint; v_quantity numeric(14,3); v_weight numeric(14,3);
BEGIN
    SELECT t.request_id,s.request_stop_id,s.stop_type INTO v_trip_request,v_request_stop,v_stop_type
    FROM trip_stops s JOIN trips t ON t.trip_id=s.trip_id WHERE s.trip_stop_id=NEW.trip_stop_id;
    SELECT request_id,pickup_stop_id,delivery_stop_id,quantity,weight_kg
    INTO v_cargo_request,v_pickup_stop,v_delivery_stop,v_quantity,v_weight
    FROM cargo_lots WHERE cargo_lot_id=NEW.cargo_lot_id;
    IF v_trip_request IS DISTINCT FROM v_cargo_request OR
       (v_stop_type='PICKUP' AND v_request_stop IS DISTINCT FROM v_pickup_stop) OR
       (v_stop_type='DELIVERY' AND v_request_stop IS DISTINCT FROM v_delivery_stop) THEN
        RAISE EXCEPTION 'Cargo result must match the trip stop and request';
    END IF;
    IF NEW.expected_quantity <> v_quantity OR NEW.expected_weight_kg <> v_weight THEN
        RAISE EXCEPTION 'Expected cargo values must match the cargo lot';
    END IF;
    IF NEW.result_status='FULL' AND (NEW.actual_quantity IS DISTINCT FROM NEW.expected_quantity OR
       NEW.actual_weight_kg IS DISTINCT FROM NEW.expected_weight_kg) THEN
        RAISE EXCEPTION 'FULL cargo result requires exact quantity and weight';
    END IF;
    RETURN NEW;
END;
$$;


ALTER FUNCTION public.validate_stop_cargo_result() OWNER TO postgres;

--
-- TOC entry 337 (class 1255 OID 17993)
-- Name: validate_trip_assignment(); Type: FUNCTION; Schema: public; Owner: postgres
--

CREATE FUNCTION public.validate_trip_assignment() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    v_offer_trip bigint; v_offer_driver bigint; v_offer_status varchar(20);
    v_trip_start timestamptz; v_trip_end timestamptz; v_trip_started timestamptz;
    v_employment varchar(20); v_readiness varchar(20);
BEGIN
    IF NEW.is_current THEN
        IF NEW.assignment_offer_id IS NULL THEN
            RAISE EXCEPTION 'Current trip assignment requires an accepted assignment offer';
        END IF;
        SELECT trip_id,driver_id,status INTO v_offer_trip,v_offer_driver,v_offer_status
        FROM assignment_offers WHERE assignment_offer_id = NEW.assignment_offer_id;
        IF v_offer_trip IS DISTINCT FROM NEW.trip_id OR v_offer_driver IS DISTINCT FROM NEW.driver_id
           OR v_offer_status IS DISTINCT FROM 'ACCEPTED' THEN
            RAISE EXCEPTION 'Assignment offer must be accepted and match the trip and driver';
        END IF;
        SELECT planned_start_at,planned_end_at,actual_start_at
        INTO v_trip_start,v_trip_end,v_trip_started FROM trips WHERE trip_id = NEW.trip_id;
        SELECT employment_status,readiness INTO v_employment,v_readiness FROM drivers WHERE driver_id = NEW.driver_id;
        IF v_employment IS DISTINCT FROM 'ACTIVE' OR v_readiness IS DISTINCT FROM 'READY' THEN
            RAISE EXCEPTION 'Assigned driver must be active and ready';
        END IF;
        IF NOT EXISTS (
            SELECT 1 FROM work_schedule_entries e JOIN work_schedules s ON s.work_schedule_id=e.work_schedule_id
            WHERE e.driver_id=NEW.driver_id AND e.entry_type='SHIFT' AND s.status='PUBLISHED'
              AND e.start_at <= v_trip_start AND (v_trip_end IS NULL OR e.end_at >= v_trip_end)
        ) THEN RAISE EXCEPTION 'Trip must fit inside the driver published shift'; END IF;
        IF EXISTS (
            SELECT 1 FROM trip_assignments a JOIN trips t ON t.trip_id=a.trip_id
            WHERE a.driver_id=NEW.driver_id AND a.is_current
              AND a.trip_assignment_id <> COALESCE(NEW.trip_assignment_id,0)
              AND tstzrange(t.planned_start_at,COALESCE(t.planned_end_at,t.planned_start_at+interval '8 hours'),'[)')
                  && tstzrange(v_trip_start,COALESCE(v_trip_end,v_trip_start+interval '8 hours'),'[)')
        ) THEN RAISE EXCEPTION 'Driver already has an overlapping trip assignment'; END IF;
        IF v_trip_started IS NOT NULL AND EXISTS (
            SELECT 1 FROM trip_assignments a WHERE a.trip_id=NEW.trip_id
        ) AND NOT EXISTS (
            SELECT 1 FROM incidents i WHERE i.trip_id=NEW.trip_id AND i.status IN ('OPEN','IN_PROGRESS')
        ) THEN RAISE EXCEPTION 'Replacing a driver after departure requires an open incident'; END IF;
    END IF;
    RETURN NEW;
END;
$$;


ALTER FUNCTION public.validate_trip_assignment() OWNER TO postgres;

--
-- TOC entry 334 (class 1255 OID 17987)
-- Name: validate_trip_dispatch_gate(); Type: FUNCTION; Schema: public; Owner: postgres
--

CREATE FUNCTION public.validate_trip_dispatch_gate() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE v_request_status varchar(30);
BEGIN
    SELECT status INTO v_request_status FROM transport_requests WHERE request_id = NEW.request_id;
    IF v_request_status IS DISTINCT FROM 'READY_FOR_DISPATCH' THEN
        RAISE EXCEPTION 'Trip can only be created from a READY_FOR_DISPATCH request';
    END IF;
    IF TG_OP = 'INSERT' AND NEW.current_driver_id IS NOT NULL THEN
        RAISE EXCEPTION 'Trip driver must be set through an accepted assignment offer';
    END IF;
    IF NOT EXISTS (
        SELECT 1 FROM contracts c
        JOIN payment_transactions p ON p.contract_id = c.contract_id
        WHERE c.request_id = NEW.request_id
          AND c.status IN ('AWAITING_DEPOSIT','ACTIVE')
          AND p.purpose = 'DEPOSIT' AND p.status = 'SUCCEEDED'
          AND p.amount_comparison_status = 'EXACT'
          AND p.paid_amount = c.deposit_amount
    ) THEN RAISE EXCEPTION 'Trip requires an accepted contract and exact successful deposit'; END IF;
    RETURN NEW;
END;
$$;


ALTER FUNCTION public.validate_trip_dispatch_gate() OWNER TO postgres;

--
-- TOC entry 316 (class 1255 OID 17973)
-- Name: validate_trip_stop_snapshot(); Type: FUNCTION; Schema: public; Owner: postgres
--

CREATE FUNCTION public.validate_trip_stop_snapshot() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE v_request bigint; v_stop_type varchar(20);
BEGIN
    SELECT request_id INTO v_request FROM trips WHERE trip_id = NEW.trip_id;
    SELECT stop_type INTO v_stop_type FROM request_stops WHERE request_stop_id = NEW.request_stop_id AND request_id = v_request;
    IF v_stop_type IS NULL OR v_stop_type <> NEW.stop_type THEN
        RAISE EXCEPTION 'Trip stop must match a request stop of the trip request';
    END IF;
    RETURN NEW;
END;
$$;


ALTER FUNCTION public.validate_trip_stop_snapshot() OWNER TO postgres;

SET default_tablespace = '';

SET default_table_access_method = heap;

--
-- TOC entry 220 (class 1259 OID 16390)
-- Name: accounts; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.accounts (
    account_id bigint NOT NULL,
    username character varying(100) NOT NULL,
    password_hash character varying(500) NOT NULL,
    role character varying(20) NOT NULL,
    status character varying(20) DEFAULT 'ACTIVE'::character varying NOT NULL,
    must_change_password boolean DEFAULT true NOT NULL,
    temporary_password_expires_at timestamp with time zone,
    failed_login_count integer DEFAULT 0 NOT NULL,
    lockout_end_at timestamp with time zone,
    password_changed_at timestamp with time zone,
    last_login_at timestamp with time zone,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT accounts_failed_login_count_check CHECK ((failed_login_count >= 0)),
    CONSTRAINT accounts_role_check CHECK (((role)::text = ANY ((ARRAY['ADMIN'::character varying, 'DRIVER'::character varying])::text[]))),
    CONSTRAINT accounts_row_version_check CHECK ((row_version >= 0)),
    CONSTRAINT accounts_status_check CHECK (((status)::text = ANY ((ARRAY['ACTIVE'::character varying, 'LOCKED'::character varying, 'DISABLED'::character varying])::text[]))),
    CONSTRAINT ck_accounts_password_hash CHECK ((length(TRIM(BOTH FROM password_hash)) >= 40)),
    CONSTRAINT ck_accounts_temp_password CHECK (((NOT must_change_password) OR (temporary_password_expires_at IS NOT NULL))),
    CONSTRAINT ck_accounts_updated CHECK ((updated_at >= created_at)),
    CONSTRAINT ck_accounts_username CHECK ((length(TRIM(BOTH FROM username)) >= 3))
);


ALTER TABLE public.accounts OWNER TO postgres;

--
-- TOC entry 219 (class 1259 OID 16389)
-- Name: accounts_account_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.accounts ALTER COLUMN account_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.accounts_account_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 283 (class 1259 OID 17447)
-- Name: assignment_offers; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.assignment_offers (
    assignment_offer_id bigint NOT NULL,
    trip_id bigint NOT NULL,
    driver_id bigint NOT NULL,
    status character varying(20) DEFAULT 'PENDING'::character varying NOT NULL,
    offered_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    expires_at timestamp with time zone NOT NULL,
    responded_at timestamp with time zone,
    rejection_reason text,
    schedule_snapshot jsonb NOT NULL,
    row_version bigint DEFAULT 0 NOT NULL,
    CONSTRAINT assignment_offers_schedule_snapshot_check CHECK ((jsonb_typeof(schedule_snapshot) = 'object'::text)),
    CONSTRAINT assignment_offers_status_check CHECK (((status)::text = ANY ((ARRAY['PENDING'::character varying, 'ACCEPTED'::character varying, 'REJECTED'::character varying, 'EXPIRED'::character varying, 'REVOKED'::character varying])::text[]))),
    CONSTRAINT ck_offer_expiry CHECK ((expires_at > offered_at)),
    CONSTRAINT ck_offer_response CHECK (((((status)::text = 'PENDING'::text) AND (responded_at IS NULL)) OR (((status)::text = ANY ((ARRAY['ACCEPTED'::character varying, 'REJECTED'::character varying])::text[])) AND (responded_at IS NOT NULL)) OR ((status)::text = ANY ((ARRAY['EXPIRED'::character varying, 'REVOKED'::character varying])::text[]))))
);


ALTER TABLE public.assignment_offers OWNER TO postgres;

--
-- TOC entry 282 (class 1259 OID 17446)
-- Name: assignment_offers_assignment_offer_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.assignment_offers ALTER COLUMN assignment_offer_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.assignment_offers_assignment_offer_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 295 (class 1259 OID 17651)
-- Name: attachments; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.attachments (
    attachment_id bigint NOT NULL,
    uploaded_by_account_id bigint,
    entity_type character varying(30) NOT NULL,
    entity_id bigint NOT NULL,
    file_name character varying(255) NOT NULL,
    storage_path character varying(1000) NOT NULL,
    content_type character varying(100) NOT NULL,
    file_size_bytes bigint NOT NULL,
    file_hash character varying(128) NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT attachments_entity_id_check CHECK ((entity_id > 0)),
    CONSTRAINT attachments_entity_type_check CHECK (((entity_type)::text = ANY ((ARRAY['INCIDENT'::character varying, 'TRIP_STOP'::character varying, 'RETURN_HANDOVER'::character varying, 'TRIP_RECONCILIATION'::character varying])::text[]))),
    CONSTRAINT attachments_file_size_bytes_check CHECK ((file_size_bytes > 0))
);


ALTER TABLE public.attachments OWNER TO postgres;

--
-- TOC entry 294 (class 1259 OID 17650)
-- Name: attachments_attachment_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.attachments ALTER COLUMN attachment_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.attachments_attachment_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 226 (class 1259 OID 16489)
-- Name: audit_logs; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.audit_logs (
    audit_log_id bigint NOT NULL,
    actor_account_id bigint,
    actor_type character varying(30) NOT NULL,
    action character varying(100) NOT NULL,
    entity_type character varying(50) NOT NULL,
    entity_id bigint,
    description text NOT NULL,
    reason text,
    correlation_id character varying(100),
    ip_address inet,
    user_agent character varying(500),
    metadata jsonb,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT audit_logs_action_check CHECK ((length(TRIM(BOTH FROM action)) > 0)),
    CONSTRAINT audit_logs_actor_type_check CHECK (((actor_type)::text = ANY ((ARRAY['ADMIN'::character varying, 'DRIVER'::character varying, 'SYSTEM'::character varying, 'CUSTOMER_EMAIL'::character varying])::text[]))),
    CONSTRAINT audit_logs_description_check CHECK ((length(TRIM(BOTH FROM description)) > 0)),
    CONSTRAINT audit_logs_entity_id_check CHECK (((entity_id IS NULL) OR (entity_id > 0))),
    CONSTRAINT audit_logs_entity_type_check CHECK ((length(TRIM(BOTH FROM entity_type)) > 0)),
    CONSTRAINT audit_logs_metadata_check CHECK (((metadata IS NULL) OR (jsonb_typeof(metadata) = 'object'::text))),
    CONSTRAINT ck_audit_actor CHECK (((((actor_type)::text = ANY ((ARRAY['ADMIN'::character varying, 'DRIVER'::character varying])::text[])) AND (actor_account_id IS NOT NULL)) OR (((actor_type)::text = ANY ((ARRAY['SYSTEM'::character varying, 'CUSTOMER_EMAIL'::character varying])::text[])) AND (actor_account_id IS NULL))))
);


ALTER TABLE public.audit_logs OWNER TO postgres;

--
-- TOC entry 225 (class 1259 OID 16488)
-- Name: audit_logs_audit_log_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.audit_logs ALTER COLUMN audit_log_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.audit_logs_audit_log_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 249 (class 1259 OID 16882)
-- Name: cargo_lots; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.cargo_lots (
    cargo_lot_id bigint NOT NULL,
    request_id bigint NOT NULL,
    pickup_stop_id bigint NOT NULL,
    delivery_stop_id bigint NOT NULL,
    origin_cargo_lot_id bigint,
    cargo_code character varying(30) NOT NULL,
    cargo_name character varying(200) NOT NULL,
    quantity numeric(14,3) NOT NULL,
    unit character varying(30) NOT NULL,
    weight_kg numeric(14,3) NOT NULL,
    volume_m3 numeric(14,3),
    declared_value numeric(18,2),
    handling_note text,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT cargo_lots_declared_value_check CHECK (((declared_value IS NULL) OR (declared_value >= (0)::numeric))),
    CONSTRAINT cargo_lots_quantity_check CHECK ((quantity > (0)::numeric)),
    CONSTRAINT cargo_lots_volume_m3_check CHECK (((volume_m3 IS NULL) OR (volume_m3 > (0)::numeric))),
    CONSTRAINT cargo_lots_weight_kg_check CHECK ((weight_kg > (0)::numeric)),
    CONSTRAINT ck_cargo_different_stops CHECK ((pickup_stop_id <> delivery_stop_id))
);


ALTER TABLE public.cargo_lots OWNER TO postgres;

--
-- TOC entry 248 (class 1259 OID 16881)
-- Name: cargo_lots_cargo_lot_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.cargo_lots ALTER COLUMN cargo_lot_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.cargo_lots_cargo_lot_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 243 (class 1259 OID 16771)
-- Name: company_calendar; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.company_calendar (
    calendar_date date NOT NULL,
    day_type character varying(30) NOT NULL,
    day_name character varying(200) NOT NULL,
    is_working_day boolean NOT NULL,
    start_time time without time zone,
    end_time time without time zone,
    note text,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_calendar_time CHECK ((((NOT is_working_day) AND (start_time IS NULL) AND (end_time IS NULL)) OR (is_working_day AND (start_time IS NOT NULL) AND (end_time > start_time)))),
    CONSTRAINT ck_calendar_type CHECK (((((day_type)::text = 'HOLIDAY'::text) AND (NOT is_working_day)) OR (((day_type)::text = 'SPECIAL_WORKDAY'::text) AND is_working_day))),
    CONSTRAINT company_calendar_day_name_check CHECK ((length(TRIM(BOTH FROM day_name)) > 0)),
    CONSTRAINT company_calendar_day_type_check CHECK (((day_type)::text = ANY ((ARRAY['HOLIDAY'::character varying, 'SPECIAL_WORKDAY'::character varying])::text[])))
);


ALTER TABLE public.company_calendar OWNER TO postgres;

--
-- TOC entry 265 (class 1259 OID 17161)
-- Name: contract_responses; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.contract_responses (
    contract_response_id bigint NOT NULL,
    contract_id bigint NOT NULL,
    response_type character varying(30) NOT NULL,
    customer_comment text,
    responded_email character varying(255) NOT NULL,
    responded_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    ip_address inet,
    CONSTRAINT ck_contract_response_comment CHECK ((((response_type)::text = 'ACCEPTED'::text) OR (length(TRIM(BOTH FROM customer_comment)) > 0))),
    CONSTRAINT contract_responses_response_type_check CHECK (((response_type)::text = ANY ((ARRAY['ACCEPTED'::character varying, 'REJECTED'::character varying, 'REVISION_REQUESTED'::character varying])::text[])))
);


ALTER TABLE public.contract_responses OWNER TO postgres;

--
-- TOC entry 264 (class 1259 OID 17160)
-- Name: contract_responses_contract_response_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.contract_responses ALTER COLUMN contract_response_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.contract_responses_contract_response_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 263 (class 1259 OID 17109)
-- Name: contracts; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.contracts (
    contract_id bigint NOT NULL,
    contract_number character varying(40) NOT NULL,
    request_id bigint NOT NULL,
    quotation_id bigint NOT NULL,
    version_number integer NOT NULL,
    status character varying(30) DEFAULT 'DRAFT'::character varying NOT NULL,
    customer_snapshot jsonb NOT NULL,
    total_amount numeric(18,2) NOT NULL,
    deposit_percentage numeric(5,2) NOT NULL,
    deposit_amount numeric(18,2) NOT NULL,
    remaining_amount numeric(18,2) NOT NULL,
    sent_at timestamp with time zone,
    accepted_at timestamp with time zone,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_contract_accepted_time CHECK (((((status)::text = ANY ((ARRAY['ACCEPTED'::character varying, 'AWAITING_DEPOSIT'::character varying, 'ACTIVE'::character varying, 'COMPLETED'::character varying])::text[])) AND (accepted_at IS NOT NULL)) OR ((status)::text <> ALL ((ARRAY['ACCEPTED'::character varying, 'AWAITING_DEPOSIT'::character varying, 'ACTIVE'::character varying, 'COMPLETED'::character varying])::text[])))),
    CONSTRAINT ck_contract_amounts CHECK (((deposit_amount + remaining_amount) = total_amount)),
    CONSTRAINT ck_contract_deposit_formula CHECK ((deposit_amount = round(((total_amount * deposit_percentage) / 100.0), 2))),
    CONSTRAINT contracts_customer_snapshot_check CHECK ((jsonb_typeof(customer_snapshot) = 'object'::text)),
    CONSTRAINT contracts_deposit_amount_check CHECK ((deposit_amount >= (0)::numeric)),
    CONSTRAINT contracts_deposit_percentage_check CHECK (((deposit_percentage > (0)::numeric) AND (deposit_percentage < (100)::numeric))),
    CONSTRAINT contracts_remaining_amount_check CHECK ((remaining_amount >= (0)::numeric)),
    CONSTRAINT contracts_status_check CHECK (((status)::text = ANY ((ARRAY['DRAFT'::character varying, 'SENT'::character varying, 'ACCEPTED'::character varying, 'REJECTED'::character varying, 'REVISION_REQUESTED'::character varying, 'AWAITING_DEPOSIT'::character varying, 'ACTIVE'::character varying, 'COMPLETED'::character varying])::text[]))),
    CONSTRAINT contracts_total_amount_check CHECK ((total_amount >= (0)::numeric)),
    CONSTRAINT contracts_version_number_check CHECK ((version_number > 0))
);


ALTER TABLE public.contracts OWNER TO postgres;

--
-- TOC entry 262 (class 1259 OID 17108)
-- Name: contracts_contract_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.contracts ALTER COLUMN contract_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.contracts_contract_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 232 (class 1259 OID 16585)
-- Name: customer_email_verification_tokens; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.customer_email_verification_tokens (
    verification_token_id bigint CONSTRAINT customer_email_verification_toke_verification_token_id_not_null NOT NULL,
    customer_id bigint NOT NULL,
    email character varying(255) NOT NULL,
    token_hash character varying(128) NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    expires_at timestamp with time zone NOT NULL,
    used_at timestamp with time zone,
    invalidated_at timestamp with time zone,
    requested_ip_address inet,
    used_ip_address inet,
    CONSTRAINT ck_customer_token_expiry CHECK ((expires_at > created_at)),
    CONSTRAINT ck_customer_token_final CHECK ((NOT ((used_at IS NOT NULL) AND (invalidated_at IS NOT NULL)))),
    CONSTRAINT ck_customer_token_used CHECK (((used_at IS NULL) OR ((used_at >= created_at) AND (used_at <= expires_at)))),
    CONSTRAINT customer_email_verification_tokens_token_hash_check CHECK ((length(TRIM(BOTH FROM token_hash)) >= 40))
);


ALTER TABLE public.customer_email_verification_tokens OWNER TO postgres;

--
-- TOC entry 231 (class 1259 OID 16584)
-- Name: customer_email_verification_tokens_verification_token_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.customer_email_verification_tokens ALTER COLUMN verification_token_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.customer_email_verification_tokens_verification_token_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 230 (class 1259 OID 16553)
-- Name: customers; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.customers (
    customer_id bigint NOT NULL,
    customer_code character varying(30) NOT NULL,
    customer_name character varying(200) NOT NULL,
    customer_type character varying(20) NOT NULL,
    tax_code character varying(13),
    phone character varying(20) NOT NULL,
    email character varying(255) NOT NULL,
    email_verified_at timestamp with time zone,
    status character varying(20) DEFAULT 'ACTIVE'::character varying NOT NULL,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_customer_tax CHECK (((((customer_type)::text = 'INDIVIDUAL'::text) AND (tax_code IS NULL)) OR (((customer_type)::text = 'BUSINESS'::text) AND ((tax_code)::text ~ '^[0-9]{10}([0-9]{3})?$'::text)))),
    CONSTRAINT customers_customer_name_check CHECK ((length(TRIM(BOTH FROM customer_name)) >= 2)),
    CONSTRAINT customers_customer_type_check CHECK (((customer_type)::text = ANY ((ARRAY['INDIVIDUAL'::character varying, 'BUSINESS'::character varying])::text[]))),
    CONSTRAINT customers_email_check CHECK (((email)::text ~ '^[^[:space:]@]+@[^[:space:]@]+\.[^[:space:]@]+$'::text)),
    CONSTRAINT customers_phone_check CHECK (((phone)::text ~ '^\+?[0-9]{9,15}$'::text)),
    CONSTRAINT customers_row_version_check CHECK ((row_version >= 0)),
    CONSTRAINT customers_status_check CHECK (((status)::text = ANY ((ARRAY['ACTIVE'::character varying, 'INACTIVE'::character varying])::text[])))
);


ALTER TABLE public.customers OWNER TO postgres;

--
-- TOC entry 229 (class 1259 OID 16552)
-- Name: customers_customer_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.customers ALTER COLUMN customer_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.customers_customer_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 311 (class 1259 OID 17905)
-- Name: dispatch_recommendations; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.dispatch_recommendations (
    dispatch_recommendation_id bigint NOT NULL,
    trip_id bigint NOT NULL,
    driver_id bigint NOT NULL,
    rank_number integer NOT NULL,
    total_score numeric(8,4) NOT NULL,
    schedule_score numeric(8,4) NOT NULL,
    capacity_score numeric(8,4) NOT NULL,
    distance_score numeric(8,4) NOT NULL,
    workload_score numeric(8,4) NOT NULL,
    explanation jsonb NOT NULL,
    model_version character varying(50) NOT NULL,
    generated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    selected_by_admin boolean DEFAULT false NOT NULL,
    CONSTRAINT dispatch_recommendations_capacity_score_check CHECK (((capacity_score >= (0)::numeric) AND (capacity_score <= (100)::numeric))),
    CONSTRAINT dispatch_recommendations_distance_score_check CHECK (((distance_score >= (0)::numeric) AND (distance_score <= (100)::numeric))),
    CONSTRAINT dispatch_recommendations_explanation_check CHECK ((jsonb_typeof(explanation) = 'object'::text)),
    CONSTRAINT dispatch_recommendations_rank_number_check CHECK ((rank_number > 0)),
    CONSTRAINT dispatch_recommendations_schedule_score_check CHECK (((schedule_score >= (0)::numeric) AND (schedule_score <= (100)::numeric))),
    CONSTRAINT dispatch_recommendations_total_score_check CHECK (((total_score >= (0)::numeric) AND (total_score <= (100)::numeric))),
    CONSTRAINT dispatch_recommendations_workload_score_check CHECK (((workload_score >= (0)::numeric) AND (workload_score <= (100)::numeric)))
);


ALTER TABLE public.dispatch_recommendations OWNER TO postgres;

--
-- TOC entry 310 (class 1259 OID 17904)
-- Name: dispatch_recommendations_dispatch_recommendation_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.dispatch_recommendations ALTER COLUMN dispatch_recommendation_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.dispatch_recommendations_dispatch_recommendation_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 238 (class 1259 OID 16664)
-- Name: drivers; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.drivers (
    driver_id bigint NOT NULL,
    account_id bigint NOT NULL,
    vehicle_type_id bigint,
    driver_code character varying(30) NOT NULL,
    full_name character varying(200) NOT NULL,
    phone character varying(20) NOT NULL,
    email character varying(255),
    license_number character varying(50) NOT NULL,
    license_expires_at date NOT NULL,
    employment_status character varying(20) DEFAULT 'ACTIVE'::character varying NOT NULL,
    readiness character varying(20) DEFAULT 'NOT_READY'::character varying NOT NULL,
    hired_at date,
    terminated_at date,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_driver_employment_ready CHECK ((((employment_status)::text = 'ACTIVE'::text) OR ((readiness)::text = 'NOT_READY'::text))),
    CONSTRAINT ck_driver_termination CHECK (((((employment_status)::text = 'TERMINATED'::text) AND (terminated_at IS NOT NULL) AND (hired_at IS NOT NULL) AND (terminated_at >= hired_at)) OR (((employment_status)::text <> 'TERMINATED'::text) AND (terminated_at IS NULL)))),
    CONSTRAINT ck_driver_vehicle_ready CHECK (((vehicle_type_id IS NOT NULL) OR ((readiness)::text = 'NOT_READY'::text))),
    CONSTRAINT drivers_employment_status_check CHECK (((employment_status)::text = ANY ((ARRAY['ACTIVE'::character varying, 'ON_LEAVE'::character varying, 'TERMINATED'::character varying])::text[]))),
    CONSTRAINT drivers_full_name_check CHECK ((length(TRIM(BOTH FROM full_name)) >= 2)),
    CONSTRAINT drivers_phone_check CHECK (((phone)::text ~ '^\+?[0-9]{9,15}$'::text)),
    CONSTRAINT drivers_readiness_check CHECK (((readiness)::text = ANY ((ARRAY['NOT_READY'::character varying, 'UNAVAILABLE'::character varying, 'READY'::character varying])::text[])))
);


ALTER TABLE public.drivers OWNER TO postgres;

--
-- TOC entry 237 (class 1259 OID 16663)
-- Name: drivers_driver_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.drivers ALTER COLUMN driver_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.drivers_driver_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 273 (class 1259 OID 17277)
-- Name: email_action_tokens; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.email_action_tokens (
    email_action_token_id bigint NOT NULL,
    email_delivery_log_id bigint NOT NULL,
    scope character varying(20) NOT NULL,
    related_entity_id bigint NOT NULL,
    recipient_email character varying(255) NOT NULL,
    token_hash character varying(128) NOT NULL,
    expires_at timestamp with time zone NOT NULL,
    used_at timestamp with time zone,
    selected_action character varying(30),
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_email_action_expiry CHECK ((expires_at > created_at)),
    CONSTRAINT ck_email_action_used CHECK ((((used_at IS NULL) AND (selected_action IS NULL)) OR ((used_at >= created_at) AND (used_at <= expires_at) AND (selected_action IS NOT NULL)))),
    CONSTRAINT email_action_tokens_related_entity_id_check CHECK ((related_entity_id > 0)),
    CONSTRAINT email_action_tokens_scope_check CHECK (((scope)::text = ANY ((ARRAY['QUOTATION'::character varying, 'CONTRACT'::character varying])::text[]))),
    CONSTRAINT email_action_tokens_selected_action_check CHECK (((selected_action)::text = ANY ((ARRAY['ACCEPTED'::character varying, 'REJECTED'::character varying, 'REVISION_REQUESTED'::character varying])::text[]))),
    CONSTRAINT email_action_tokens_token_hash_check CHECK ((length(TRIM(BOTH FROM token_hash)) >= 40))
);


ALTER TABLE public.email_action_tokens OWNER TO postgres;

--
-- TOC entry 272 (class 1259 OID 17276)
-- Name: email_action_tokens_email_action_token_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.email_action_tokens ALTER COLUMN email_action_token_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.email_action_tokens_email_action_token_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 267 (class 1259 OID 17184)
-- Name: email_delivery_logs; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.email_delivery_logs (
    email_delivery_log_id bigint NOT NULL,
    customer_id bigint,
    email_type character varying(30) NOT NULL,
    recipient_email character varying(255) NOT NULL,
    template_name character varying(100) NOT NULL,
    related_entity_type character varying(50),
    related_entity_id bigint,
    status character varying(20) DEFAULT 'PENDING'::character varying NOT NULL,
    attempt_count integer DEFAULT 0 NOT NULL,
    provider_message_id character varying(200),
    error_message text,
    sent_at timestamp with time zone,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_email_delivery_reference CHECK ((((related_entity_type IS NULL) AND (related_entity_id IS NULL)) OR ((length(TRIM(BOTH FROM related_entity_type)) > 0) AND (related_entity_id > 0)))),
    CONSTRAINT ck_email_delivery_result CHECK (((((status)::text = 'SENT'::text) AND (sent_at IS NOT NULL) AND (error_message IS NULL)) OR (((status)::text = 'FAILED'::text) AND (length(TRIM(BOTH FROM error_message)) > 0)) OR ((status)::text = 'PENDING'::text))),
    CONSTRAINT email_delivery_logs_attempt_count_check CHECK ((attempt_count >= 0)),
    CONSTRAINT email_delivery_logs_email_type_check CHECK (((email_type)::text = ANY ((ARRAY['EMAIL_VERIFICATION'::character varying, 'QUOTATION'::character varying, 'CONTRACT'::character varying, 'PAYMENT'::character varying, 'TRIP_UPDATE'::character varying, 'SYSTEM'::character varying])::text[]))),
    CONSTRAINT email_delivery_logs_status_check CHECK (((status)::text = ANY ((ARRAY['PENDING'::character varying, 'SENT'::character varying, 'FAILED'::character varying])::text[])))
);


ALTER TABLE public.email_delivery_logs OWNER TO postgres;

--
-- TOC entry 266 (class 1259 OID 17183)
-- Name: email_delivery_logs_email_delivery_log_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.email_delivery_logs ALTER COLUMN email_delivery_log_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.email_delivery_logs_email_delivery_log_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 291 (class 1259 OID 17577)
-- Name: gps_locations; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.gps_locations (
    gps_location_id bigint NOT NULL,
    trip_id bigint NOT NULL,
    driver_id bigint NOT NULL,
    latitude numeric(9,6) NOT NULL,
    longitude numeric(9,6) NOT NULL,
    accuracy_meters numeric(10,2),
    speed_kph numeric(10,2),
    heading_degrees numeric(6,2),
    source character varying(20) NOT NULL,
    recorded_at timestamp with time zone NOT NULL,
    received_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_gps_receive CHECK ((received_at >= recorded_at)),
    CONSTRAINT gps_locations_accuracy_meters_check CHECK (((accuracy_meters IS NULL) OR (accuracy_meters >= (0)::numeric))),
    CONSTRAINT gps_locations_heading_degrees_check CHECK (((heading_degrees IS NULL) OR ((heading_degrees >= (0)::numeric) AND (heading_degrees <= (360)::numeric)))),
    CONSTRAINT gps_locations_latitude_check CHECK (((latitude >= ('-90'::integer)::numeric) AND (latitude <= (90)::numeric))),
    CONSTRAINT gps_locations_longitude_check CHECK (((longitude >= ('-180'::integer)::numeric) AND (longitude <= (180)::numeric))),
    CONSTRAINT gps_locations_source_check CHECK (((source)::text = ANY ((ARRAY['REAL'::character varying, 'SIMULATED'::character varying])::text[]))),
    CONSTRAINT gps_locations_speed_kph_check CHECK (((speed_kph IS NULL) OR (speed_kph >= (0)::numeric)))
);


ALTER TABLE public.gps_locations OWNER TO postgres;

--
-- TOC entry 290 (class 1259 OID 17576)
-- Name: gps_locations_gps_location_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.gps_locations ALTER COLUMN gps_location_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.gps_locations_gps_location_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 228 (class 1259 OID 16518)
-- Name: idempotency_requests; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.idempotency_requests (
    idempotency_request_id bigint NOT NULL,
    account_id bigint,
    idempotency_key character varying(150) NOT NULL,
    http_method character varying(10) NOT NULL,
    request_path character varying(500) NOT NULL,
    request_hash character varying(128) NOT NULL,
    processing_status character varying(20) DEFAULT 'PROCESSING'::character varying NOT NULL,
    response_status_code integer,
    response_body jsonb,
    locked_until timestamp with time zone,
    expires_at timestamp with time zone NOT NULL,
    completed_at timestamp with time zone,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_idempotency_expiry CHECK ((expires_at > created_at)),
    CONSTRAINT ck_idempotency_result CHECK (((((processing_status)::text = 'PROCESSING'::text) AND (response_status_code IS NULL) AND (completed_at IS NULL)) OR (((processing_status)::text = ANY ((ARRAY['COMPLETED'::character varying, 'FAILED'::character varying])::text[])) AND (response_status_code IS NOT NULL) AND (completed_at >= created_at)))),
    CONSTRAINT idempotency_requests_http_method_check CHECK (((http_method)::text = ANY ((ARRAY['POST'::character varying, 'PUT'::character varying, 'PATCH'::character varying, 'DELETE'::character varying])::text[]))),
    CONSTRAINT idempotency_requests_idempotency_key_check CHECK ((length(TRIM(BOTH FROM idempotency_key)) >= 8)),
    CONSTRAINT idempotency_requests_processing_status_check CHECK (((processing_status)::text = ANY ((ARRAY['PROCESSING'::character varying, 'COMPLETED'::character varying, 'FAILED'::character varying])::text[]))),
    CONSTRAINT idempotency_requests_request_hash_check CHECK ((length(TRIM(BOTH FROM request_hash)) >= 40)),
    CONSTRAINT idempotency_requests_request_path_check CHECK (("left"((request_path)::text, 1) = '/'::text)),
    CONSTRAINT idempotency_requests_response_status_code_check CHECK (((response_status_code >= 100) AND (response_status_code <= 599)))
);


ALTER TABLE public.idempotency_requests OWNER TO postgres;

--
-- TOC entry 227 (class 1259 OID 16517)
-- Name: idempotency_requests_idempotency_request_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.idempotency_requests ALTER COLUMN idempotency_request_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.idempotency_requests_idempotency_request_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 251 (class 1259 OID 16929)
-- Name: import_batches; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.import_batches (
    import_batch_id bigint NOT NULL,
    file_name character varying(255) NOT NULL,
    file_hash character varying(128) NOT NULL,
    mapping_configuration jsonb NOT NULL,
    status character varying(20) DEFAULT 'UPLOADED'::character varying NOT NULL,
    total_rows integer DEFAULT 0 NOT NULL,
    valid_rows integer DEFAULT 0 NOT NULL,
    invalid_rows integer DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    completed_at timestamp with time zone,
    CONSTRAINT ck_import_counts CHECK (((valid_rows + invalid_rows) <= total_rows)),
    CONSTRAINT import_batches_invalid_rows_check CHECK ((invalid_rows >= 0)),
    CONSTRAINT import_batches_mapping_configuration_check CHECK ((jsonb_typeof(mapping_configuration) = 'object'::text)),
    CONSTRAINT import_batches_status_check CHECK (((status)::text = ANY ((ARRAY['UPLOADED'::character varying, 'VALIDATED'::character varying, 'IMPORTED'::character varying, 'FAILED'::character varying, 'CANCELLED'::character varying])::text[]))),
    CONSTRAINT import_batches_total_rows_check CHECK ((total_rows >= 0)),
    CONSTRAINT import_batches_valid_rows_check CHECK ((valid_rows >= 0))
);


ALTER TABLE public.import_batches OWNER TO postgres;

--
-- TOC entry 250 (class 1259 OID 16928)
-- Name: import_batches_import_batch_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.import_batches ALTER COLUMN import_batch_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.import_batches_import_batch_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 253 (class 1259 OID 16958)
-- Name: import_rows; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.import_rows (
    import_row_id bigint NOT NULL,
    import_batch_id bigint NOT NULL,
    row_number integer NOT NULL,
    raw_data jsonb NOT NULL,
    normalized_data jsonb,
    validation_status character varying(20) NOT NULL,
    error_message text,
    created_request_id bigint,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_import_row_error CHECK (((((validation_status)::text = 'INVALID'::text) AND (length(TRIM(BOTH FROM error_message)) > 0)) OR ((validation_status)::text <> 'INVALID'::text))),
    CONSTRAINT ck_import_row_request CHECK (((((validation_status)::text = 'IMPORTED'::text) AND (created_request_id IS NOT NULL)) OR ((validation_status)::text <> 'IMPORTED'::text))),
    CONSTRAINT import_rows_row_number_check CHECK ((row_number > 0)),
    CONSTRAINT import_rows_validation_status_check CHECK (((validation_status)::text = ANY ((ARRAY['PENDING'::character varying, 'VALID'::character varying, 'INVALID'::character varying, 'IMPORTED'::character varying])::text[])))
);


ALTER TABLE public.import_rows OWNER TO postgres;

--
-- TOC entry 252 (class 1259 OID 16957)
-- Name: import_rows_import_row_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.import_rows ALTER COLUMN import_row_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.import_rows_import_row_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 293 (class 1259 OID 17611)
-- Name: incidents; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.incidents (
    incident_id bigint NOT NULL,
    trip_id bigint NOT NULL,
    trip_stop_id bigint,
    reported_by_account_id bigint,
    incident_type character varying(30) NOT NULL,
    severity character varying(20) NOT NULL,
    status character varying(20) DEFAULT 'OPEN'::character varying NOT NULL,
    description text NOT NULL,
    resolution text,
    reported_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    resolved_at timestamp with time zone,
    row_version bigint DEFAULT 0 NOT NULL,
    CONSTRAINT ck_incident_resolution CHECK (((((status)::text = 'RESOLVED'::text) AND (resolved_at IS NOT NULL) AND (length(TRIM(BOTH FROM resolution)) > 0)) OR ((status)::text <> 'RESOLVED'::text))),
    CONSTRAINT incidents_description_check CHECK ((length(TRIM(BOTH FROM description)) > 0)),
    CONSTRAINT incidents_incident_type_check CHECK (((incident_type)::text = ANY ((ARRAY['TRAFFIC'::character varying, 'ACCIDENT'::character varying, 'VEHICLE_BREAKDOWN'::character varying, 'DELIVERY_FAILED'::character varying, 'OTHER'::character varying])::text[]))),
    CONSTRAINT incidents_severity_check CHECK (((severity)::text = ANY ((ARRAY['LOW'::character varying, 'MEDIUM'::character varying, 'HIGH'::character varying, 'CRITICAL'::character varying])::text[]))),
    CONSTRAINT incidents_status_check CHECK (((status)::text = ANY ((ARRAY['OPEN'::character varying, 'IN_PROGRESS'::character varying, 'RESOLVED'::character varying])::text[])))
);


ALTER TABLE public.incidents OWNER TO postgres;

--
-- TOC entry 292 (class 1259 OID 17610)
-- Name: incidents_incident_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.incidents ALTER COLUMN incident_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.incidents_incident_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 224 (class 1259 OID 16459)
-- Name: notifications; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.notifications (
    notification_id bigint NOT NULL,
    account_id bigint NOT NULL,
    notification_type character varying(30) NOT NULL,
    title character varying(200) NOT NULL,
    message text NOT NULL,
    related_entity_type character varying(50),
    related_entity_id bigint,
    is_read boolean DEFAULT false NOT NULL,
    read_at timestamp with time zone,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_notification_read CHECK ((((NOT is_read) AND (read_at IS NULL)) OR (is_read AND (read_at >= created_at)))),
    CONSTRAINT ck_notification_reference CHECK ((((related_entity_type IS NULL) AND (related_entity_id IS NULL)) OR ((length(TRIM(BOTH FROM related_entity_type)) > 0) AND (related_entity_id > 0)))),
    CONSTRAINT notifications_message_check CHECK ((length(TRIM(BOTH FROM message)) > 0)),
    CONSTRAINT notifications_notification_type_check CHECK (((notification_type)::text = ANY ((ARRAY['ACCOUNT'::character varying, 'ASSIGNMENT'::character varying, 'SCHEDULE'::character varying, 'TRIP'::character varying, 'INCIDENT'::character varying, 'PAYMENT'::character varying, 'SYSTEM'::character varying])::text[]))),
    CONSTRAINT notifications_title_check CHECK ((length(TRIM(BOTH FROM title)) > 0))
);


ALTER TABLE public.notifications OWNER TO postgres;

--
-- TOC entry 223 (class 1259 OID 16458)
-- Name: notifications_notification_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.notifications ALTER COLUMN notification_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.notifications_notification_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 275 (class 1259 OID 17305)
-- Name: payment_adjustments; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.payment_adjustments (
    payment_adjustment_id bigint NOT NULL,
    payment_transaction_id bigint NOT NULL,
    adjustment_type character varying(30) NOT NULL,
    status character varying(20) DEFAULT 'PENDING'::character varying NOT NULL,
    amount numeric(18,2) NOT NULL,
    reason text NOT NULL,
    resolution_note text,
    resolved_at timestamp with time zone,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_payment_adjustment_resolution CHECK (((((status)::text = 'PENDING'::text) AND (resolved_at IS NULL)) OR (((status)::text = ANY ((ARRAY['RESOLVED'::character varying, 'REJECTED'::character varying])::text[])) AND (resolved_at IS NOT NULL) AND (length(TRIM(BOTH FROM resolution_note)) > 0)))),
    CONSTRAINT payment_adjustments_adjustment_type_check CHECK (((adjustment_type)::text = ANY ((ARRAY['UNDERPAYMENT'::character varying, 'OVERPAYMENT'::character varying, 'REFUND'::character varying, 'MANUAL_CORRECTION'::character varying])::text[]))),
    CONSTRAINT payment_adjustments_amount_check CHECK ((amount > (0)::numeric)),
    CONSTRAINT payment_adjustments_reason_check CHECK ((length(TRIM(BOTH FROM reason)) > 0)),
    CONSTRAINT payment_adjustments_status_check CHECK (((status)::text = ANY ((ARRAY['PENDING'::character varying, 'RESOLVED'::character varying, 'REJECTED'::character varying])::text[])))
);


ALTER TABLE public.payment_adjustments OWNER TO postgres;

--
-- TOC entry 274 (class 1259 OID 17304)
-- Name: payment_adjustments_payment_adjustment_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.payment_adjustments ALTER COLUMN payment_adjustment_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.payment_adjustments_payment_adjustment_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 271 (class 1259 OID 17250)
-- Name: payment_callback_logs; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.payment_callback_logs (
    payment_callback_log_id bigint NOT NULL,
    payment_transaction_id bigint,
    callback_type character varying(20) NOT NULL,
    provider_event_key character varying(150) NOT NULL,
    raw_payload jsonb NOT NULL,
    is_signature_valid boolean NOT NULL,
    is_duplicate boolean DEFAULT false NOT NULL,
    processing_status character varying(20) NOT NULL,
    error_message text,
    received_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    processed_at timestamp with time zone,
    CONSTRAINT payment_callback_logs_callback_type_check CHECK (((callback_type)::text = ANY ((ARRAY['RETURN_URL'::character varying, 'IPN'::character varying])::text[]))),
    CONSTRAINT payment_callback_logs_processing_status_check CHECK (((processing_status)::text = ANY ((ARRAY['RECEIVED'::character varying, 'PROCESSED'::character varying, 'REJECTED'::character varying, 'FAILED'::character varying])::text[])))
);


ALTER TABLE public.payment_callback_logs OWNER TO postgres;

--
-- TOC entry 270 (class 1259 OID 17249)
-- Name: payment_callback_logs_payment_callback_log_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.payment_callback_logs ALTER COLUMN payment_callback_log_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.payment_callback_logs_payment_callback_log_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 269 (class 1259 OID 17212)
-- Name: payment_transactions; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.payment_transactions (
    payment_transaction_id bigint NOT NULL,
    contract_id bigint NOT NULL,
    purpose character varying(30) NOT NULL,
    provider character varying(30) DEFAULT 'VNPAY_SANDBOX'::character varying NOT NULL,
    status character varying(30) DEFAULT 'PENDING'::character varying NOT NULL,
    amount_comparison_status character varying(20),
    expected_amount numeric(18,2) NOT NULL,
    paid_amount numeric(18,2),
    provider_reference character varying(100),
    failure_code character varying(50),
    failure_message text,
    paid_at timestamp with time zone,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_payment_failure CHECK ((((status)::text <> 'FAILED'::text) OR (length(TRIM(BOTH FROM failure_message)) > 0))),
    CONSTRAINT ck_payment_success CHECK (((((status)::text = 'SUCCEEDED'::text) AND (paid_amount IS NOT NULL) AND (paid_at IS NOT NULL) AND (amount_comparison_status IS NOT NULL)) OR ((status)::text <> 'SUCCEEDED'::text))),
    CONSTRAINT payment_transactions_amount_comparison_status_check CHECK (((amount_comparison_status)::text = ANY ((ARRAY['EXACT'::character varying, 'UNDERPAID'::character varying, 'OVERPAID'::character varying])::text[]))),
    CONSTRAINT payment_transactions_expected_amount_check CHECK ((expected_amount > (0)::numeric)),
    CONSTRAINT payment_transactions_paid_amount_check CHECK (((paid_amount IS NULL) OR (paid_amount >= (0)::numeric))),
    CONSTRAINT payment_transactions_provider_check CHECK (((provider)::text = 'VNPAY_SANDBOX'::text)),
    CONSTRAINT payment_transactions_purpose_check CHECK (((purpose)::text = ANY ((ARRAY['DEPOSIT'::character varying, 'FINAL_PAYMENT'::character varying, 'ADDITIONAL_FEE'::character varying])::text[]))),
    CONSTRAINT payment_transactions_status_check CHECK (((status)::text = ANY ((ARRAY['PENDING'::character varying, 'PROCESSING'::character varying, 'SUCCEEDED'::character varying, 'FAILED'::character varying, 'CANCELLED'::character varying])::text[])))
);


ALTER TABLE public.payment_transactions OWNER TO postgres;

--
-- TOC entry 268 (class 1259 OID 17211)
-- Name: payment_transactions_payment_transaction_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.payment_transactions ALTER COLUMN payment_transaction_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.payment_transactions_payment_transaction_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 307 (class 1259 OID 17832)
-- Name: payroll_items; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.payroll_items (
    payroll_item_id bigint NOT NULL,
    payroll_period_id bigint NOT NULL,
    driver_id bigint NOT NULL,
    total_approved_distance_km numeric(14,3) DEFAULT 0 NOT NULL,
    rate_per_km numeric(18,2) NOT NULL,
    gross_amount numeric(18,2) NOT NULL,
    adjustment_amount numeric(18,2) DEFAULT 0 NOT NULL,
    net_amount numeric(18,2) NOT NULL,
    status character varying(20) DEFAULT 'DRAFT'::character varying NOT NULL,
    paid_at timestamp with time zone,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_payroll_item_paid CHECK (((((status)::text = 'PAID'::text) AND (paid_at IS NOT NULL)) OR ((status)::text <> 'PAID'::text))),
    CONSTRAINT ck_payroll_item_total CHECK ((net_amount = (gross_amount + adjustment_amount))),
    CONSTRAINT payroll_items_gross_amount_check CHECK ((gross_amount >= (0)::numeric)),
    CONSTRAINT payroll_items_net_amount_check CHECK ((net_amount >= (0)::numeric)),
    CONSTRAINT payroll_items_rate_per_km_check CHECK ((rate_per_km >= (0)::numeric)),
    CONSTRAINT payroll_items_status_check CHECK (((status)::text = ANY ((ARRAY['DRAFT'::character varying, 'APPROVED'::character varying, 'PAID'::character varying])::text[]))),
    CONSTRAINT payroll_items_total_approved_distance_km_check CHECK ((total_approved_distance_km >= (0)::numeric))
);


ALTER TABLE public.payroll_items OWNER TO postgres;

--
-- TOC entry 306 (class 1259 OID 17831)
-- Name: payroll_items_payroll_item_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.payroll_items ALTER COLUMN payroll_item_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.payroll_items_payroll_item_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 305 (class 1259 OID 17809)
-- Name: payroll_periods; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.payroll_periods (
    payroll_period_id bigint NOT NULL,
    period_code character varying(30) NOT NULL,
    period_start date NOT NULL,
    period_end date NOT NULL,
    status character varying(20) DEFAULT 'DRAFT'::character varying NOT NULL,
    calculated_at timestamp with time zone,
    approved_at timestamp with time zone,
    paid_at timestamp with time zone,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT payroll_periods_check CHECK ((period_end >= period_start)),
    CONSTRAINT payroll_periods_status_check CHECK (((status)::text = ANY ((ARRAY['DRAFT'::character varying, 'CALCULATED'::character varying, 'APPROVED'::character varying, 'PAID'::character varying])::text[])))
);


ALTER TABLE public.payroll_periods OWNER TO postgres;

--
-- TOC entry 304 (class 1259 OID 17808)
-- Name: payroll_periods_payroll_period_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.payroll_periods ALTER COLUMN payroll_period_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.payroll_periods_payroll_period_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 309 (class 1259 OID 17871)
-- Name: payroll_segments; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.payroll_segments (
    payroll_segment_id bigint NOT NULL,
    payroll_item_id bigint NOT NULL,
    trip_assignment_id bigint NOT NULL,
    trip_id bigint NOT NULL,
    approved_distance_km numeric(12,3) NOT NULL,
    rate_per_km numeric(18,2) NOT NULL,
    amount numeric(18,2) NOT NULL,
    CONSTRAINT ck_payroll_segment_amount CHECK ((amount = (approved_distance_km * rate_per_km))),
    CONSTRAINT payroll_segments_amount_check CHECK ((amount >= (0)::numeric)),
    CONSTRAINT payroll_segments_approved_distance_km_check CHECK ((approved_distance_km >= (0)::numeric)),
    CONSTRAINT payroll_segments_rate_per_km_check CHECK ((rate_per_km >= (0)::numeric))
);


ALTER TABLE public.payroll_segments OWNER TO postgres;

--
-- TOC entry 308 (class 1259 OID 17870)
-- Name: payroll_segments_payroll_segment_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.payroll_segments ALTER COLUMN payroll_segment_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.payroll_segments_payroll_segment_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 255 (class 1259 OID 16989)
-- Name: pricing_rules; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.pricing_rules (
    pricing_rule_id bigint NOT NULL,
    rule_code character varying(30) NOT NULL,
    price_per_kg numeric(18,2) NOT NULL,
    minimum_charge numeric(18,2) DEFAULT 0 NOT NULL,
    outside_area_surcharge numeric(18,2) DEFAULT 0 NOT NULL,
    extra_stop_charge numeric(18,2) DEFAULT 0 NOT NULL,
    effective_from timestamp with time zone NOT NULL,
    effective_to timestamp with time zone,
    is_active boolean DEFAULT true NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_pricing_period CHECK (((effective_to IS NULL) OR (effective_to > effective_from))),
    CONSTRAINT pricing_rules_extra_stop_charge_check CHECK ((extra_stop_charge >= (0)::numeric)),
    CONSTRAINT pricing_rules_minimum_charge_check CHECK ((minimum_charge >= (0)::numeric)),
    CONSTRAINT pricing_rules_outside_area_surcharge_check CHECK ((outside_area_surcharge >= (0)::numeric)),
    CONSTRAINT pricing_rules_price_per_kg_check CHECK ((price_per_kg >= (0)::numeric))
);


ALTER TABLE public.pricing_rules OWNER TO postgres;

--
-- TOC entry 254 (class 1259 OID 16988)
-- Name: pricing_rules_pricing_rule_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.pricing_rules ALTER COLUMN pricing_rule_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.pricing_rules_pricing_rule_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 259 (class 1259 OID 17061)
-- Name: quotation_charge_items; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.quotation_charge_items (
    quotation_charge_item_id bigint NOT NULL,
    quotation_id bigint NOT NULL,
    charge_type character varying(30) NOT NULL,
    description character varying(250) NOT NULL,
    quantity numeric(14,3) NOT NULL,
    unit_price numeric(18,2) NOT NULL,
    amount numeric(18,2) NOT NULL,
    sequence_number integer NOT NULL,
    CONSTRAINT ck_quote_charge_amount CHECK ((amount = (quantity * unit_price))),
    CONSTRAINT quotation_charge_items_charge_type_check CHECK (((charge_type)::text = ANY ((ARRAY['WEIGHT'::character varying, 'MINIMUM'::character varying, 'OUTSIDE_AREA'::character varying, 'EXTRA_STOP'::character varying, 'SPECIAL_HANDLING'::character varying, 'DISCOUNT'::character varying, 'ADJUSTMENT'::character varying])::text[]))),
    CONSTRAINT quotation_charge_items_quantity_check CHECK ((quantity > (0)::numeric)),
    CONSTRAINT quotation_charge_items_sequence_number_check CHECK ((sequence_number > 0))
);


ALTER TABLE public.quotation_charge_items OWNER TO postgres;

--
-- TOC entry 258 (class 1259 OID 17060)
-- Name: quotation_charge_items_quotation_charge_item_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.quotation_charge_items ALTER COLUMN quotation_charge_item_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.quotation_charge_items_quotation_charge_item_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 261 (class 1259 OID 17086)
-- Name: quotation_responses; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.quotation_responses (
    quotation_response_id bigint NOT NULL,
    quotation_id bigint NOT NULL,
    response_type character varying(30) NOT NULL,
    customer_comment text,
    responded_email character varying(255) NOT NULL,
    responded_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    ip_address inet,
    CONSTRAINT ck_quote_response_comment CHECK ((((response_type)::text = 'ACCEPTED'::text) OR (length(TRIM(BOTH FROM customer_comment)) > 0))),
    CONSTRAINT quotation_responses_response_type_check CHECK (((response_type)::text = ANY ((ARRAY['ACCEPTED'::character varying, 'REJECTED'::character varying, 'REVISION_REQUESTED'::character varying])::text[])))
);


ALTER TABLE public.quotation_responses OWNER TO postgres;

--
-- TOC entry 260 (class 1259 OID 17085)
-- Name: quotation_responses_quotation_response_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.quotation_responses ALTER COLUMN quotation_response_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.quotation_responses_quotation_response_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 257 (class 1259 OID 17016)
-- Name: quotations; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.quotations (
    quotation_id bigint NOT NULL,
    quotation_number character varying(40) NOT NULL,
    request_id bigint NOT NULL,
    pricing_rule_id bigint NOT NULL,
    version_number integer NOT NULL,
    status character varying(30) DEFAULT 'DRAFT'::character varying NOT NULL,
    subtotal_amount numeric(18,2) NOT NULL,
    discount_amount numeric(18,2) DEFAULT 0 NOT NULL,
    total_amount numeric(18,2) NOT NULL,
    valid_until timestamp with time zone NOT NULL,
    sent_at timestamp with time zone,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_quotation_total CHECK ((total_amount = (subtotal_amount - discount_amount))),
    CONSTRAINT ck_quotation_valid CHECK ((valid_until > created_at)),
    CONSTRAINT quotations_discount_amount_check CHECK ((discount_amount >= (0)::numeric)),
    CONSTRAINT quotations_status_check CHECK (((status)::text = ANY ((ARRAY['DRAFT'::character varying, 'SENT'::character varying, 'ACCEPTED'::character varying, 'REJECTED'::character varying, 'REVISION_REQUESTED'::character varying, 'EXPIRED'::character varying, 'SUPERSEDED'::character varying])::text[]))),
    CONSTRAINT quotations_subtotal_amount_check CHECK ((subtotal_amount >= (0)::numeric)),
    CONSTRAINT quotations_total_amount_check CHECK ((total_amount >= (0)::numeric)),
    CONSTRAINT quotations_version_number_check CHECK ((version_number > 0))
);


ALTER TABLE public.quotations OWNER TO postgres;

--
-- TOC entry 256 (class 1259 OID 17015)
-- Name: quotations_quotation_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.quotations ALTER COLUMN quotation_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.quotations_quotation_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 222 (class 1259 OID 16425)
-- Name: refresh_tokens; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.refresh_tokens (
    refresh_token_id bigint NOT NULL,
    account_id bigint NOT NULL,
    token_hash character varying(128) NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    expires_at timestamp with time zone NOT NULL,
    revoked_at timestamp with time zone,
    revoke_reason character varying(250),
    replaced_by_token_id bigint,
    device_name character varying(200),
    ip_address inet,
    user_agent character varying(500),
    CONSTRAINT ck_refresh_expiry CHECK ((expires_at > created_at)),
    CONSTRAINT ck_refresh_hash CHECK ((length(TRIM(BOTH FROM token_hash)) >= 40)),
    CONSTRAINT ck_refresh_reason CHECK ((((revoked_at IS NULL) AND (revoke_reason IS NULL)) OR ((revoked_at IS NOT NULL) AND (length(TRIM(BOTH FROM revoke_reason)) > 0)))),
    CONSTRAINT ck_refresh_replaced CHECK (((replaced_by_token_id IS NULL) OR ((revoked_at IS NOT NULL) AND (replaced_by_token_id <> refresh_token_id)))),
    CONSTRAINT ck_refresh_revoked CHECK (((revoked_at IS NULL) OR (revoked_at >= created_at)))
);


ALTER TABLE public.refresh_tokens OWNER TO postgres;

--
-- TOC entry 221 (class 1259 OID 16424)
-- Name: refresh_tokens_refresh_token_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.refresh_tokens ALTER COLUMN refresh_token_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.refresh_tokens_refresh_token_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 247 (class 1259 OID 16843)
-- Name: request_stops; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.request_stops (
    request_stop_id bigint NOT NULL,
    request_id bigint NOT NULL,
    supplier_id bigint,
    stop_type character varying(20) NOT NULL,
    sequence_number integer NOT NULL,
    contact_name character varying(150) NOT NULL,
    contact_phone character varying(20) NOT NULL,
    address text NOT NULL,
    latitude numeric(9,6) NOT NULL,
    longitude numeric(9,6) NOT NULL,
    window_start_at timestamp with time zone,
    window_end_at timestamp with time zone,
    note text,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_request_stop_window CHECK ((((window_start_at IS NULL) AND (window_end_at IS NULL)) OR ((window_start_at IS NOT NULL) AND (window_end_at > window_start_at)))),
    CONSTRAINT request_stops_address_check CHECK ((length(TRIM(BOTH FROM address)) >= 5)),
    CONSTRAINT request_stops_contact_phone_check CHECK (((contact_phone)::text ~ '^\+?[0-9]{9,15}$'::text)),
    CONSTRAINT request_stops_latitude_check CHECK (((latitude >= ('-90'::integer)::numeric) AND (latitude <= (90)::numeric))),
    CONSTRAINT request_stops_longitude_check CHECK (((longitude >= ('-180'::integer)::numeric) AND (longitude <= (180)::numeric))),
    CONSTRAINT request_stops_sequence_number_check CHECK ((sequence_number > 0)),
    CONSTRAINT request_stops_stop_type_check CHECK (((stop_type)::text = ANY ((ARRAY['PICKUP'::character varying, 'DELIVERY'::character varying])::text[])))
);


ALTER TABLE public.request_stops OWNER TO postgres;

--
-- TOC entry 246 (class 1259 OID 16842)
-- Name: request_stops_request_stop_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.request_stops ALTER COLUMN request_stop_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.request_stops_request_stop_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 299 (class 1259 OID 17713)
-- Name: return_handover_items; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.return_handover_items (
    return_handover_item_id bigint NOT NULL,
    return_handover_id bigint NOT NULL,
    cargo_lot_id bigint NOT NULL,
    quantity numeric(14,3) NOT NULL,
    condition character varying(20) NOT NULL,
    reason text NOT NULL,
    note text,
    CONSTRAINT return_handover_items_condition_check CHECK (((condition)::text = ANY ((ARRAY['INTACT'::character varying, 'DAMAGED'::character varying, 'MISSING_PARTS'::character varying])::text[]))),
    CONSTRAINT return_handover_items_quantity_check CHECK ((quantity > (0)::numeric)),
    CONSTRAINT return_handover_items_reason_check CHECK ((length(TRIM(BOTH FROM reason)) > 0))
);


ALTER TABLE public.return_handover_items OWNER TO postgres;

--
-- TOC entry 298 (class 1259 OID 17712)
-- Name: return_handover_items_return_handover_item_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.return_handover_items ALTER COLUMN return_handover_item_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.return_handover_items_return_handover_item_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 297 (class 1259 OID 17682)
-- Name: return_handovers; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.return_handovers (
    return_handover_id bigint NOT NULL,
    trip_id bigint NOT NULL,
    driver_id bigint NOT NULL,
    status character varying(20) DEFAULT 'PENDING'::character varying NOT NULL,
    handed_over_at timestamp with time zone,
    confirmed_at timestamp with time zone,
    note text,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_return_handover_time CHECK (((confirmed_at IS NULL) OR ((handed_over_at IS NOT NULL) AND (confirmed_at >= handed_over_at)))),
    CONSTRAINT return_handovers_status_check CHECK (((status)::text = ANY ((ARRAY['PENDING'::character varying, 'HANDED_OVER'::character varying, 'CONFIRMED'::character varying, 'DISPUTED'::character varying])::text[])))
);


ALTER TABLE public.return_handovers OWNER TO postgres;

--
-- TOC entry 296 (class 1259 OID 17681)
-- Name: return_handovers_return_handover_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.return_handovers ALTER COLUMN return_handover_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.return_handovers_return_handover_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 289 (class 1259 OID 17550)
-- Name: route_plan_stops; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.route_plan_stops (
    route_plan_stop_id bigint NOT NULL,
    route_plan_id bigint NOT NULL,
    trip_stop_id bigint NOT NULL,
    sequence_number integer NOT NULL,
    estimated_arrival_at timestamp with time zone,
    distance_from_previous_km numeric(12,3),
    duration_from_previous_minutes integer,
    CONSTRAINT route_plan_stops_distance_from_previous_km_check CHECK (((distance_from_previous_km IS NULL) OR (distance_from_previous_km >= (0)::numeric))),
    CONSTRAINT route_plan_stops_duration_from_previous_minutes_check CHECK (((duration_from_previous_minutes IS NULL) OR (duration_from_previous_minutes >= 0))),
    CONSTRAINT route_plan_stops_sequence_number_check CHECK ((sequence_number > 0))
);


ALTER TABLE public.route_plan_stops OWNER TO postgres;

--
-- TOC entry 288 (class 1259 OID 17549)
-- Name: route_plan_stops_route_plan_stop_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.route_plan_stops ALTER COLUMN route_plan_stop_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.route_plan_stops_route_plan_stop_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 287 (class 1259 OID 17519)
-- Name: route_plans; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.route_plans (
    route_plan_id bigint NOT NULL,
    trip_id bigint NOT NULL,
    version_number integer NOT NULL,
    status character varying(20) DEFAULT 'DRAFT'::character varying NOT NULL,
    provider character varying(30) NOT NULL,
    total_distance_km numeric(12,3) NOT NULL,
    estimated_duration_minutes integer NOT NULL,
    route_polyline text,
    reason text,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT route_plans_estimated_duration_minutes_check CHECK ((estimated_duration_minutes >= 0)),
    CONSTRAINT route_plans_provider_check CHECK (((provider)::text = ANY ((ARRAY['MANUAL'::character varying, 'GOOGLE_ROUTES'::character varying, 'SIMULATION'::character varying])::text[]))),
    CONSTRAINT route_plans_status_check CHECK (((status)::text = ANY ((ARRAY['DRAFT'::character varying, 'ACTIVE'::character varying, 'SUPERSEDED'::character varying])::text[]))),
    CONSTRAINT route_plans_total_distance_km_check CHECK ((total_distance_km >= (0)::numeric)),
    CONSTRAINT route_plans_version_number_check CHECK ((version_number > 0))
);


ALTER TABLE public.route_plans OWNER TO postgres;

--
-- TOC entry 286 (class 1259 OID 17518)
-- Name: route_plans_route_plan_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.route_plans ALTER COLUMN route_plan_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.route_plans_route_plan_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 281 (class 1259 OID 17415)
-- Name: stop_cargo_results; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.stop_cargo_results (
    stop_cargo_result_id bigint NOT NULL,
    trip_stop_id bigint NOT NULL,
    cargo_lot_id bigint NOT NULL,
    expected_quantity numeric(14,3) NOT NULL,
    actual_quantity numeric(14,3),
    expected_weight_kg numeric(14,3) NOT NULL,
    actual_weight_kg numeric(14,3),
    result_status character varying(20) DEFAULT 'PENDING'::character varying NOT NULL,
    note text,
    CONSTRAINT stop_cargo_results_actual_quantity_check CHECK (((actual_quantity IS NULL) OR (actual_quantity >= (0)::numeric))),
    CONSTRAINT stop_cargo_results_actual_weight_kg_check CHECK (((actual_weight_kg IS NULL) OR (actual_weight_kg >= (0)::numeric))),
    CONSTRAINT stop_cargo_results_expected_quantity_check CHECK ((expected_quantity > (0)::numeric)),
    CONSTRAINT stop_cargo_results_expected_weight_kg_check CHECK ((expected_weight_kg > (0)::numeric)),
    CONSTRAINT stop_cargo_results_result_status_check CHECK (((result_status)::text = ANY ((ARRAY['PENDING'::character varying, 'FULL'::character varying, 'PARTIAL'::character varying, 'MISSING'::character varying, 'DAMAGED'::character varying, 'REFUSED'::character varying])::text[])))
);


ALTER TABLE public.stop_cargo_results OWNER TO postgres;

--
-- TOC entry 280 (class 1259 OID 17414)
-- Name: stop_cargo_results_stop_cargo_result_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.stop_cargo_results ALTER COLUMN stop_cargo_result_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.stop_cargo_results_stop_cargo_result_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 234 (class 1259 OID 16612)
-- Name: suppliers; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.suppliers (
    supplier_id bigint NOT NULL,
    supplier_code character varying(30) NOT NULL,
    supplier_name character varying(200) NOT NULL,
    contact_name character varying(150),
    phone character varying(20) NOT NULL,
    email character varying(255),
    address text NOT NULL,
    status character varying(20) DEFAULT 'ACTIVE'::character varying NOT NULL,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT suppliers_address_check CHECK ((length(TRIM(BOTH FROM address)) >= 5)),
    CONSTRAINT suppliers_email_check CHECK (((email IS NULL) OR ((email)::text ~ '^[^[:space:]@]+@[^[:space:]@]+\.[^[:space:]@]+$'::text))),
    CONSTRAINT suppliers_phone_check CHECK (((phone)::text ~ '^\+?[0-9]{9,15}$'::text)),
    CONSTRAINT suppliers_status_check CHECK (((status)::text = ANY ((ARRAY['ACTIVE'::character varying, 'INACTIVE'::character varying])::text[]))),
    CONSTRAINT suppliers_supplier_name_check CHECK ((length(TRIM(BOTH FROM supplier_name)) >= 2))
);


ALTER TABLE public.suppliers OWNER TO postgres;

--
-- TOC entry 233 (class 1259 OID 16611)
-- Name: suppliers_supplier_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.suppliers ALTER COLUMN supplier_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.suppliers_supplier_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 245 (class 1259 OID 16793)
-- Name: transport_requests; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.transport_requests (
    request_id bigint NOT NULL,
    request_code character varying(30) NOT NULL,
    customer_id bigint NOT NULL,
    parent_request_id bigint,
    request_type character varying(20) DEFAULT 'STANDARD'::character varying NOT NULL,
    source_type character varying(20) NOT NULL,
    status character varying(30) DEFAULT 'DRAFT'::character varying NOT NULL,
    total_weight_kg numeric(14,3) DEFAULT 0 NOT NULL,
    total_volume_m3 numeric(14,3) DEFAULT 0 NOT NULL,
    geographic_status character varying(20) DEFAULT 'IN_AREA'::character varying NOT NULL,
    geographic_override_reason text,
    requested_pickup_at timestamp with time zone,
    requested_delivery_at timestamp with time zone,
    approved_at timestamp with time zone,
    cancelled_at timestamp with time zone,
    cancellation_reason text,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_request_cancel CHECK (((((status)::text = 'CANCELLED'::text) AND (cancelled_at IS NOT NULL) AND (length(TRIM(BOTH FROM cancellation_reason)) > 0)) OR ((status)::text <> 'CANCELLED'::text))),
    CONSTRAINT ck_request_geo_override CHECK ((((geographic_status)::text <> 'OVERRIDDEN'::text) OR (length(TRIM(BOTH FROM geographic_override_reason)) > 0))),
    CONSTRAINT ck_request_parent CHECK (((((request_type)::text = 'STANDARD'::text) AND (parent_request_id IS NULL)) OR (((request_type)::text = 'REDELIVERY'::text) AND (parent_request_id IS NOT NULL)))),
    CONSTRAINT transport_requests_geographic_status_check CHECK (((geographic_status)::text = ANY ((ARRAY['IN_AREA'::character varying, 'OUTSIDE_WARNING'::character varying, 'OVERRIDDEN'::character varying])::text[]))),
    CONSTRAINT transport_requests_request_type_check CHECK (((request_type)::text = ANY ((ARRAY['STANDARD'::character varying, 'REDELIVERY'::character varying])::text[]))),
    CONSTRAINT transport_requests_source_type_check CHECK (((source_type)::text = ANY ((ARRAY['MANUAL'::character varying, 'EXCEL'::character varying, 'FIXED_FORM'::character varying])::text[]))),
    CONSTRAINT transport_requests_status_check CHECK (((status)::text = ANY ((ARRAY['DRAFT'::character varying, 'PENDING_REVIEW'::character varying, 'REVISION_REQUIRED'::character varying, 'APPROVED'::character varying, 'QUOTED'::character varying, 'QUOTE_ACCEPTED'::character varying, 'CONTRACT_CREATED'::character varying, 'AWAITING_DEPOSIT'::character varying, 'READY_FOR_DISPATCH'::character varying, 'IN_PROGRESS'::character varying, 'COMPLETED'::character varying, 'CANCELLED'::character varying])::text[]))),
    CONSTRAINT transport_requests_total_volume_m3_check CHECK ((total_volume_m3 >= (0)::numeric)),
    CONSTRAINT transport_requests_total_weight_kg_check CHECK ((total_weight_kg >= (0)::numeric))
);


ALTER TABLE public.transport_requests OWNER TO postgres;

--
-- TOC entry 244 (class 1259 OID 16792)
-- Name: transport_requests_request_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.transport_requests ALTER COLUMN request_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.transport_requests_request_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 285 (class 1259 OID 17482)
-- Name: trip_assignments; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.trip_assignments (
    trip_assignment_id bigint NOT NULL,
    trip_id bigint NOT NULL,
    driver_id bigint NOT NULL,
    assignment_offer_id bigint,
    assigned_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    started_at timestamp with time zone,
    ended_at timestamp with time zone,
    unassigned_at timestamp with time zone,
    unassignment_reason text,
    is_current boolean DEFAULT true NOT NULL,
    approved_distance_km numeric(12,3),
    CONSTRAINT ck_assignment_end CHECK ((((is_current = true) AND (ended_at IS NULL) AND (unassigned_at IS NULL) AND (unassignment_reason IS NULL)) OR ((is_current = false) AND (ended_at IS NOT NULL) AND (ended_at >= assigned_at) AND (((unassigned_at IS NULL) AND (unassignment_reason IS NULL)) OR ((unassigned_at IS NOT NULL) AND (unassigned_at >= assigned_at) AND (length(TRIM(BOTH FROM unassignment_reason)) > 0)))))),
    CONSTRAINT ck_assignment_start CHECK (((started_at IS NULL) OR (started_at >= assigned_at))),
    CONSTRAINT trip_assignments_approved_distance_km_check CHECK (((approved_distance_km IS NULL) OR (approved_distance_km >= (0)::numeric)))
);


ALTER TABLE public.trip_assignments OWNER TO postgres;

--
-- TOC entry 284 (class 1259 OID 17481)
-- Name: trip_assignments_trip_assignment_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.trip_assignments ALTER COLUMN trip_assignment_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.trip_assignments_trip_assignment_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 303 (class 1259 OID 17779)
-- Name: trip_expenses; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.trip_expenses (
    trip_expense_id bigint NOT NULL,
    trip_id bigint NOT NULL,
    expense_type character varying(30) NOT NULL,
    amount numeric(18,2) NOT NULL,
    description text NOT NULL,
    incurred_at timestamp with time zone NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    row_version bigint DEFAULT 0 NOT NULL,
    CONSTRAINT trip_expenses_amount_check CHECK ((amount > (0)::numeric)),
    CONSTRAINT trip_expenses_description_check CHECK ((length(TRIM(BOTH FROM description)) > 0)),
    CONSTRAINT trip_expenses_expense_type_check CHECK (((expense_type)::text = ANY ((ARRAY['FUEL'::character varying, 'TOLL'::character varying, 'PARKING'::character varying, 'REPAIR'::character varying, 'OTHER'::character varying])::text[]))),
    CONSTRAINT trip_expenses_row_version_check CHECK ((row_version >= 0))
);


ALTER TABLE public.trip_expenses OWNER TO postgres;

--
-- TOC entry 302 (class 1259 OID 17778)
-- Name: trip_expenses_trip_expense_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.trip_expenses ALTER COLUMN trip_expense_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.trip_expenses_trip_expense_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 301 (class 1259 OID 17742)
-- Name: trip_reconciliations; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.trip_reconciliations (
    trip_reconciliation_id bigint NOT NULL,
    trip_id bigint NOT NULL,
    status character varying(20) DEFAULT 'PENDING'::character varying NOT NULL,
    successful_stop_count integer DEFAULT 0 NOT NULL,
    failed_stop_count integer DEFAULT 0 NOT NULL,
    returned_cargo_count integer DEFAULT 0 NOT NULL,
    approved_distance_km numeric(12,3),
    note text,
    approved_at timestamp with time zone,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_reconciliation_approval CHECK (((((status)::text = 'APPROVED'::text) AND (approved_at IS NOT NULL) AND (approved_distance_km IS NOT NULL)) OR ((status)::text <> 'APPROVED'::text))),
    CONSTRAINT trip_reconciliations_approved_distance_km_check CHECK (((approved_distance_km IS NULL) OR (approved_distance_km >= (0)::numeric))),
    CONSTRAINT trip_reconciliations_failed_stop_count_check CHECK ((failed_stop_count >= 0)),
    CONSTRAINT trip_reconciliations_returned_cargo_count_check CHECK ((returned_cargo_count >= 0)),
    CONSTRAINT trip_reconciliations_status_check CHECK (((status)::text = ANY ((ARRAY['PENDING'::character varying, 'IN_REVIEW'::character varying, 'APPROVED'::character varying, 'REJECTED'::character varying])::text[]))),
    CONSTRAINT trip_reconciliations_successful_stop_count_check CHECK ((successful_stop_count >= 0))
);


ALTER TABLE public.trip_reconciliations OWNER TO postgres;

--
-- TOC entry 300 (class 1259 OID 17741)
-- Name: trip_reconciliations_trip_reconciliation_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.trip_reconciliations ALTER COLUMN trip_reconciliation_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.trip_reconciliations_trip_reconciliation_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 279 (class 1259 OID 17370)
-- Name: trip_stops; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.trip_stops (
    trip_stop_id bigint NOT NULL,
    trip_id bigint NOT NULL,
    request_stop_id bigint NOT NULL,
    stop_type character varying(20) NOT NULL,
    status character varying(20) DEFAULT 'PENDING'::character varying NOT NULL,
    planned_sequence integer NOT NULL,
    actual_sequence integer,
    address text NOT NULL,
    latitude numeric(9,6) NOT NULL,
    longitude numeric(9,6) NOT NULL,
    eta timestamp with time zone,
    arrived_at timestamp with time zone,
    service_started_at timestamp with time zone,
    completed_at timestamp with time zone,
    failure_reason text,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_trip_stop_failure CHECK ((((status)::text <> 'FAILED'::text) OR (length(TRIM(BOTH FROM failure_reason)) > 0))),
    CONSTRAINT trip_stops_actual_sequence_check CHECK (((actual_sequence IS NULL) OR (actual_sequence > 0))),
    CONSTRAINT trip_stops_latitude_check CHECK (((latitude >= ('-90'::integer)::numeric) AND (latitude <= (90)::numeric))),
    CONSTRAINT trip_stops_longitude_check CHECK (((longitude >= ('-180'::integer)::numeric) AND (longitude <= (180)::numeric))),
    CONSTRAINT trip_stops_planned_sequence_check CHECK ((planned_sequence > 0)),
    CONSTRAINT trip_stops_status_check CHECK (((status)::text = ANY ((ARRAY['PENDING'::character varying, 'ARRIVED'::character varying, 'IN_SERVICE'::character varying, 'COMPLETED'::character varying, 'PARTIAL'::character varying, 'FAILED'::character varying])::text[]))),
    CONSTRAINT trip_stops_stop_type_check CHECK (((stop_type)::text = ANY ((ARRAY['PICKUP'::character varying, 'DELIVERY'::character varying])::text[])))
);


ALTER TABLE public.trip_stops OWNER TO postgres;

--
-- TOC entry 278 (class 1259 OID 17369)
-- Name: trip_stops_trip_stop_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.trip_stops ALTER COLUMN trip_stop_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.trip_stops_trip_stop_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 277 (class 1259 OID 17332)
-- Name: trips; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.trips (
    trip_id bigint NOT NULL,
    trip_code character varying(30) NOT NULL,
    request_id bigint NOT NULL,
    current_driver_id bigint,
    status character varying(30) DEFAULT 'WAITING_ASSIGNMENT'::character varying NOT NULL,
    planned_start_at timestamp with time zone NOT NULL,
    planned_end_at timestamp with time zone,
    actual_start_at timestamp with time zone,
    completed_at timestamp with time zone,
    planned_distance_km numeric(12,3),
    actual_distance_km numeric(12,3),
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_trip_actual_time CHECK (((completed_at IS NULL) OR ((actual_start_at IS NOT NULL) AND (completed_at >= actual_start_at)))),
    CONSTRAINT ck_trip_planned_time CHECK (((planned_end_at IS NULL) OR (planned_end_at > planned_start_at))),
    CONSTRAINT trips_actual_distance_km_check CHECK (((actual_distance_km IS NULL) OR (actual_distance_km >= (0)::numeric))),
    CONSTRAINT trips_planned_distance_km_check CHECK (((planned_distance_km IS NULL) OR (planned_distance_km >= (0)::numeric))),
    CONSTRAINT trips_status_check CHECK (((status)::text = ANY ((ARRAY['WAITING_ASSIGNMENT'::character varying, 'AWAITING_DRIVER_RESPONSE'::character varying, 'ASSIGNED'::character varying, 'IN_PROGRESS'::character varying, 'PAUSED'::character varying, 'AWAITING_RECONCILIATION'::character varying, 'COMPLETED'::character varying])::text[])))
);


ALTER TABLE public.trips OWNER TO postgres;

--
-- TOC entry 276 (class 1259 OID 17331)
-- Name: trips_trip_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.trips ALTER COLUMN trip_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.trips_trip_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 236 (class 1259 OID 16639)
-- Name: vehicle_types; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.vehicle_types (
    vehicle_type_id bigint NOT NULL,
    vehicle_type_code character varying(30) NOT NULL,
    vehicle_type_name character varying(100) NOT NULL,
    maximum_weight_kg numeric(12,3) NOT NULL,
    maximum_volume_m3 numeric(12,3) NOT NULL,
    description text,
    is_active boolean DEFAULT true NOT NULL,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT vehicle_types_maximum_volume_m3_check CHECK ((maximum_volume_m3 > (0)::numeric)),
    CONSTRAINT vehicle_types_maximum_weight_kg_check CHECK ((maximum_weight_kg > (0)::numeric))
);


ALTER TABLE public.vehicle_types OWNER TO postgres;

--
-- TOC entry 235 (class 1259 OID 16638)
-- Name: vehicle_types_vehicle_type_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.vehicle_types ALTER COLUMN vehicle_type_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.vehicle_types_vehicle_type_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 242 (class 1259 OID 16736)
-- Name: work_schedule_entries; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.work_schedule_entries (
    work_schedule_entry_id bigint NOT NULL,
    work_schedule_id bigint NOT NULL,
    driver_id bigint NOT NULL,
    entry_type character varying(20) NOT NULL,
    shift_type character varying(20),
    start_at timestamp with time zone NOT NULL,
    end_at timestamp with time zone NOT NULL,
    note text,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_schedule_entry_shift CHECK (((((entry_type)::text = 'SHIFT'::text) AND ((shift_type)::text = ANY ((ARRAY['MORNING'::character varying, 'AFTERNOON'::character varying, 'NIGHT'::character varying])::text[]))) OR (((entry_type)::text = ANY ((ARRAY['LEAVE'::character varying, 'DAY_OFF'::character varying])::text[])) AND (shift_type IS NULL)))),
    CONSTRAINT work_schedule_entries_check CHECK ((end_at > start_at)),
    CONSTRAINT work_schedule_entries_entry_type_check CHECK (((entry_type)::text = ANY ((ARRAY['SHIFT'::character varying, 'LEAVE'::character varying, 'DAY_OFF'::character varying])::text[])))
);


ALTER TABLE public.work_schedule_entries OWNER TO postgres;

--
-- TOC entry 241 (class 1259 OID 16735)
-- Name: work_schedule_entries_work_schedule_entry_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.work_schedule_entries ALTER COLUMN work_schedule_entry_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.work_schedule_entries_work_schedule_entry_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 240 (class 1259 OID 16714)
-- Name: work_schedules; Type: TABLE; Schema: public; Owner: postgres
--

CREATE TABLE public.work_schedules (
    work_schedule_id bigint NOT NULL,
    schedule_code character varying(30) NOT NULL,
    period_start date NOT NULL,
    period_end date NOT NULL,
    status character varying(20) DEFAULT 'DRAFT'::character varying NOT NULL,
    published_at timestamp with time zone,
    row_version bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    updated_at timestamp with time zone DEFAULT CURRENT_TIMESTAMP NOT NULL,
    CONSTRAINT ck_schedule_published CHECK (((((status)::text = 'DRAFT'::text) AND (published_at IS NULL)) OR (((status)::text = ANY ((ARRAY['PUBLISHED'::character varying, 'ARCHIVED'::character varying])::text[])) AND (published_at IS NOT NULL)))),
    CONSTRAINT work_schedules_check CHECK ((period_end >= period_start)),
    CONSTRAINT work_schedules_status_check CHECK (((status)::text = ANY ((ARRAY['DRAFT'::character varying, 'PUBLISHED'::character varying, 'ARCHIVED'::character varying])::text[])))
);


ALTER TABLE public.work_schedules OWNER TO postgres;

--
-- TOC entry 239 (class 1259 OID 16713)
-- Name: work_schedules_work_schedule_id_seq; Type: SEQUENCE; Schema: public; Owner: postgres
--

ALTER TABLE public.work_schedules ALTER COLUMN work_schedule_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.work_schedules_work_schedule_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);


--
-- TOC entry 5475 (class 2606 OID 16420)
-- Name: accounts accounts_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.accounts
    ADD CONSTRAINT accounts_pkey PRIMARY KEY (account_id);


--
-- TOC entry 5621 (class 2606 OID 17468)
-- Name: assignment_offers assignment_offers_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.assignment_offers
    ADD CONSTRAINT assignment_offers_pkey PRIMARY KEY (assignment_offer_id);


--
-- TOC entry 5649 (class 2606 OID 17670)
-- Name: attachments attachments_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.attachments
    ADD CONSTRAINT attachments_pkey PRIMARY KEY (attachment_id);


--
-- TOC entry 5490 (class 2606 OID 16509)
-- Name: audit_logs audit_logs_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.audit_logs
    ADD CONSTRAINT audit_logs_pkey PRIMARY KEY (audit_log_id);


--
-- TOC entry 5545 (class 2606 OID 16904)
-- Name: cargo_lots cargo_lots_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.cargo_lots
    ADD CONSTRAINT cargo_lots_pkey PRIMARY KEY (cargo_lot_id);


--
-- TOC entry 5533 (class 2606 OID 16791)
-- Name: company_calendar company_calendar_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.company_calendar
    ADD CONSTRAINT company_calendar_pkey PRIMARY KEY (calendar_date);


--
-- TOC entry 5583 (class 2606 OID 17177)
-- Name: contract_responses contract_responses_contract_id_key; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.contract_responses
    ADD CONSTRAINT contract_responses_contract_id_key UNIQUE (contract_id);


--
-- TOC entry 5585 (class 2606 OID 17175)
-- Name: contract_responses contract_responses_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.contract_responses
    ADD CONSTRAINT contract_responses_pkey PRIMARY KEY (contract_response_id);


--
-- TOC entry 5575 (class 2606 OID 17145)
-- Name: contracts contracts_contract_number_key; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.contracts
    ADD CONSTRAINT contracts_contract_number_key UNIQUE (contract_number);


--
-- TOC entry 5577 (class 2606 OID 17143)
-- Name: contracts contracts_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.contracts
    ADD CONSTRAINT contracts_pkey PRIMARY KEY (contract_id);


--
-- TOC entry 5579 (class 2606 OID 17147)
-- Name: contracts contracts_quotation_id_key; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.contracts
    ADD CONSTRAINT contracts_quotation_id_key UNIQUE (quotation_id);


--
-- TOC entry 5503 (class 2606 OID 16602)
-- Name: customer_email_verification_tokens customer_email_verification_tokens_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.customer_email_verification_tokens
    ADD CONSTRAINT customer_email_verification_tokens_pkey PRIMARY KEY (verification_token_id);


--
-- TOC entry 5505 (class 2606 OID 16604)
-- Name: customer_email_verification_tokens customer_email_verification_tokens_token_hash_key; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.customer_email_verification_tokens
    ADD CONSTRAINT customer_email_verification_tokens_token_hash_key UNIQUE (token_hash);


--
-- TOC entry 5498 (class 2606 OID 16580)
-- Name: customers customers_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.customers
    ADD CONSTRAINT customers_pkey PRIMARY KEY (customer_id);


--
-- TOC entry 5684 (class 2606 OID 17933)
-- Name: dispatch_recommendations dispatch_recommendations_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.dispatch_recommendations
    ADD CONSTRAINT dispatch_recommendations_pkey PRIMARY KEY (dispatch_recommendation_id);


--
-- TOC entry 5515 (class 2606 OID 16696)
-- Name: drivers drivers_account_id_key; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.drivers
    ADD CONSTRAINT drivers_account_id_key UNIQUE (account_id);


--
-- TOC entry 5517 (class 2606 OID 16698)
-- Name: drivers drivers_phone_key; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.drivers
    ADD CONSTRAINT drivers_phone_key UNIQUE (phone);


--
-- TOC entry 5519 (class 2606 OID 16694)
-- Name: drivers drivers_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.drivers
    ADD CONSTRAINT drivers_pkey PRIMARY KEY (driver_id);


--
-- TOC entry 5598 (class 2606 OID 17296)
-- Name: email_action_tokens email_action_tokens_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.email_action_tokens
    ADD CONSTRAINT email_action_tokens_pkey PRIMARY KEY (email_action_token_id);


--
-- TOC entry 5600 (class 2606 OID 17298)
-- Name: email_action_tokens email_action_tokens_token_hash_key; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.email_action_tokens
    ADD CONSTRAINT email_action_tokens_token_hash_key UNIQUE (token_hash);


--
-- TOC entry 5587 (class 2606 OID 17205)
-- Name: email_delivery_logs email_delivery_logs_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.email_delivery_logs
    ADD CONSTRAINT email_delivery_logs_pkey PRIMARY KEY (email_delivery_log_id);


--
-- TOC entry 5642 (class 2606 OID 17597)
-- Name: gps_locations gps_locations_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.gps_locations
    ADD CONSTRAINT gps_locations_pkey PRIMARY KEY (gps_location_id);


--
-- TOC entry 5494 (class 2606 OID 16544)
-- Name: idempotency_requests idempotency_requests_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.idempotency_requests
    ADD CONSTRAINT idempotency_requests_pkey PRIMARY KEY (idempotency_request_id);


--
-- TOC entry 5550 (class 2606 OID 16955)
-- Name: import_batches import_batches_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.import_batches
    ADD CONSTRAINT import_batches_pkey PRIMARY KEY (import_batch_id);


--
-- TOC entry 5553 (class 2606 OID 16975)
-- Name: import_rows import_rows_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.import_rows
    ADD CONSTRAINT import_rows_pkey PRIMARY KEY (import_row_id);


--
-- TOC entry 5646 (class 2606 OID 17633)
-- Name: incidents incidents_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.incidents
    ADD CONSTRAINT incidents_pkey PRIMARY KEY (incident_id);


--
-- TOC entry 5488 (class 2606 OID 16481)
-- Name: notifications notifications_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.notifications
    ADD CONSTRAINT notifications_pkey PRIMARY KEY (notification_id);


--
-- TOC entry 5602 (class 2606 OID 17325)
-- Name: payment_adjustments payment_adjustments_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.payment_adjustments
    ADD CONSTRAINT payment_adjustments_pkey PRIMARY KEY (payment_adjustment_id);


--
-- TOC entry 5594 (class 2606 OID 17268)
-- Name: payment_callback_logs payment_callback_logs_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.payment_callback_logs
    ADD CONSTRAINT payment_callback_logs_pkey PRIMARY KEY (payment_callback_log_id);


--
-- TOC entry 5590 (class 2606 OID 17240)
-- Name: payment_transactions payment_transactions_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.payment_transactions
    ADD CONSTRAINT payment_transactions_pkey PRIMARY KEY (payment_transaction_id);


--
-- TOC entry 5676 (class 2606 OID 17857)
-- Name: payroll_items payroll_items_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.payroll_items
    ADD CONSTRAINT payroll_items_pkey PRIMARY KEY (payroll_item_id);


--
-- TOC entry 5671 (class 2606 OID 17829)
-- Name: payroll_periods payroll_periods_period_code_key; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.payroll_periods
    ADD CONSTRAINT payroll_periods_period_code_key UNIQUE (period_code);


--
-- TOC entry 5673 (class 2606 OID 17827)
-- Name: payroll_periods payroll_periods_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.payroll_periods
    ADD CONSTRAINT payroll_periods_pkey PRIMARY KEY (payroll_period_id);


--
-- TOC entry 5680 (class 2606 OID 17886)
-- Name: payroll_segments payroll_segments_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.payroll_segments
    ADD CONSTRAINT payroll_segments_pkey PRIMARY KEY (payroll_segment_id);


--
-- TOC entry 5682 (class 2606 OID 17888)
-- Name: payroll_segments payroll_segments_trip_assignment_id_key; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.payroll_segments
    ADD CONSTRAINT payroll_segments_trip_assignment_id_key UNIQUE (trip_assignment_id);


--
-- TOC entry 5557 (class 2606 OID 17012)
-- Name: pricing_rules pricing_rules_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.pricing_rules
    ADD CONSTRAINT pricing_rules_pkey PRIMARY KEY (pricing_rule_id);


--
-- TOC entry 5559 (class 2606 OID 17014)
-- Name: pricing_rules pricing_rules_rule_code_key; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.pricing_rules
    ADD CONSTRAINT pricing_rules_rule_code_key UNIQUE (rule_code);


--
-- TOC entry 5567 (class 2606 OID 17077)
-- Name: quotation_charge_items quotation_charge_items_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.quotation_charge_items
    ADD CONSTRAINT quotation_charge_items_pkey PRIMARY KEY (quotation_charge_item_id);


--
-- TOC entry 5571 (class 2606 OID 17100)
-- Name: quotation_responses quotation_responses_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.quotation_responses
    ADD CONSTRAINT quotation_responses_pkey PRIMARY KEY (quotation_response_id);


--
-- TOC entry 5573 (class 2606 OID 17102)
-- Name: quotation_responses quotation_responses_quotation_id_key; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.quotation_responses
    ADD CONSTRAINT quotation_responses_quotation_id_key UNIQUE (quotation_id);


--
-- TOC entry 5561 (class 2606 OID 17045)
-- Name: quotations quotations_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.quotations
    ADD CONSTRAINT quotations_pkey PRIMARY KEY (quotation_id);


--
-- TOC entry 5563 (class 2606 OID 17047)
-- Name: quotations quotations_quotation_number_key; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.quotations
    ADD CONSTRAINT quotations_quotation_number_key UNIQUE (quotation_number);


--
-- TOC entry 5481 (class 2606 OID 16442)
-- Name: refresh_tokens refresh_tokens_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.refresh_tokens
    ADD CONSTRAINT refresh_tokens_pkey PRIMARY KEY (refresh_token_id);


--
-- TOC entry 5483 (class 2606 OID 16446)
-- Name: refresh_tokens refresh_tokens_replaced_by_token_id_key; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.refresh_tokens
    ADD CONSTRAINT refresh_tokens_replaced_by_token_id_key UNIQUE (replaced_by_token_id);


--
-- TOC entry 5485 (class 2606 OID 16444)
-- Name: refresh_tokens refresh_tokens_token_hash_key; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.refresh_tokens
    ADD CONSTRAINT refresh_tokens_token_hash_key UNIQUE (token_hash);


--
-- TOC entry 5541 (class 2606 OID 16867)
-- Name: request_stops request_stops_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.request_stops
    ADD CONSTRAINT request_stops_pkey PRIMARY KEY (request_stop_id);


--
-- TOC entry 5660 (class 2606 OID 17728)
-- Name: return_handover_items return_handover_items_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.return_handover_items
    ADD CONSTRAINT return_handover_items_pkey PRIMARY KEY (return_handover_item_id);


--
-- TOC entry 5656 (class 2606 OID 17699)
-- Name: return_handovers return_handovers_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.return_handovers
    ADD CONSTRAINT return_handovers_pkey PRIMARY KEY (return_handover_id);


--
-- TOC entry 5658 (class 2606 OID 17701)
-- Name: return_handovers return_handovers_trip_id_key; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.return_handovers
    ADD CONSTRAINT return_handovers_trip_id_key UNIQUE (trip_id);


--
-- TOC entry 5636 (class 2606 OID 17561)
-- Name: route_plan_stops route_plan_stops_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.route_plan_stops
    ADD CONSTRAINT route_plan_stops_pkey PRIMARY KEY (route_plan_stop_id);


--
-- TOC entry 5631 (class 2606 OID 17540)
-- Name: route_plans route_plans_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.route_plans
    ADD CONSTRAINT route_plans_pkey PRIMARY KEY (route_plan_id);


--
-- TOC entry 5617 (class 2606 OID 17433)
-- Name: stop_cargo_results stop_cargo_results_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.stop_cargo_results
    ADD CONSTRAINT stop_cargo_results_pkey PRIMARY KEY (stop_cargo_result_id);


--
-- TOC entry 5508 (class 2606 OID 16636)
-- Name: suppliers suppliers_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.suppliers
    ADD CONSTRAINT suppliers_pkey PRIMARY KEY (supplier_id);


--
-- TOC entry 5536 (class 2606 OID 16828)
-- Name: transport_requests transport_requests_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.transport_requests
    ADD CONSTRAINT transport_requests_pkey PRIMARY KEY (request_id);


--
-- TOC entry 5538 (class 2606 OID 16830)
-- Name: transport_requests transport_requests_request_code_key; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.transport_requests
    ADD CONSTRAINT transport_requests_request_code_key UNIQUE (request_code);


--
-- TOC entry 5626 (class 2606 OID 17500)
-- Name: trip_assignments trip_assignments_assignment_offer_id_key; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.trip_assignments
    ADD CONSTRAINT trip_assignments_assignment_offer_id_key UNIQUE (assignment_offer_id);


--
-- TOC entry 5628 (class 2606 OID 17498)
-- Name: trip_assignments trip_assignments_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.trip_assignments
    ADD CONSTRAINT trip_assignments_pkey PRIMARY KEY (trip_assignment_id);


--
-- TOC entry 5669 (class 2606 OID 17801)
-- Name: trip_expenses trip_expenses_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.trip_expenses
    ADD CONSTRAINT trip_expenses_pkey PRIMARY KEY (trip_expense_id);


--
-- TOC entry 5664 (class 2606 OID 17770)
-- Name: trip_reconciliations trip_reconciliations_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.trip_reconciliations
    ADD CONSTRAINT trip_reconciliations_pkey PRIMARY KEY (trip_reconciliation_id);


--
-- TOC entry 5666 (class 2606 OID 17772)
-- Name: trip_reconciliations trip_reconciliations_trip_id_key; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.trip_reconciliations
    ADD CONSTRAINT trip_reconciliations_trip_id_key UNIQUE (trip_id);


--
-- TOC entry 5611 (class 2606 OID 17399)
-- Name: trip_stops trip_stops_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.trip_stops
    ADD CONSTRAINT trip_stops_pkey PRIMARY KEY (trip_stop_id);


--
-- TOC entry 5613 (class 2606 OID 17401)
-- Name: trip_stops trip_stops_request_stop_id_key; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.trip_stops
    ADD CONSTRAINT trip_stops_request_stop_id_key UNIQUE (request_stop_id);


--
-- TOC entry 5605 (class 2606 OID 17353)
-- Name: trips trips_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.trips
    ADD CONSTRAINT trips_pkey PRIMARY KEY (trip_id);


--
-- TOC entry 5607 (class 2606 OID 17357)
-- Name: trips trips_request_id_key; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.trips
    ADD CONSTRAINT trips_request_id_key UNIQUE (request_id);


--
-- TOC entry 5609 (class 2606 OID 17355)
-- Name: trips trips_trip_code_key; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.trips
    ADD CONSTRAINT trips_trip_code_key UNIQUE (trip_code);


--
-- TOC entry 5652 (class 2606 OID 17674)
-- Name: attachments uq_attachment_hash_entity; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.attachments
    ADD CONSTRAINT uq_attachment_hash_entity UNIQUE (entity_type, entity_id, file_hash);


--
-- TOC entry 5654 (class 2606 OID 17672)
-- Name: attachments uq_attachment_storage; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.attachments
    ADD CONSTRAINT uq_attachment_storage UNIQUE (storage_path);


--
-- TOC entry 5548 (class 2606 OID 16906)
-- Name: cargo_lots uq_cargo_code; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.cargo_lots
    ADD CONSTRAINT uq_cargo_code UNIQUE (request_id, cargo_code);


--
-- TOC entry 5581 (class 2606 OID 17149)
-- Name: contracts uq_contract_version; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.contracts
    ADD CONSTRAINT uq_contract_version UNIQUE (request_id, version_number);


--
-- TOC entry 5686 (class 2606 OID 17937)
-- Name: dispatch_recommendations uq_dispatch_driver; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.dispatch_recommendations
    ADD CONSTRAINT uq_dispatch_driver UNIQUE (trip_id, driver_id);


--
-- TOC entry 5688 (class 2606 OID 17935)
-- Name: dispatch_recommendations uq_dispatch_rank; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.dispatch_recommendations
    ADD CONSTRAINT uq_dispatch_rank UNIQUE (trip_id, rank_number);


--
-- TOC entry 5555 (class 2606 OID 16977)
-- Name: import_rows uq_import_row; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.import_rows
    ADD CONSTRAINT uq_import_row UNIQUE (import_batch_id, row_number);


--
-- TOC entry 5596 (class 2606 OID 17270)
-- Name: payment_callback_logs uq_payment_callback_event; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.payment_callback_logs
    ADD CONSTRAINT uq_payment_callback_event UNIQUE (callback_type, provider_event_key);


--
-- TOC entry 5678 (class 2606 OID 17859)
-- Name: payroll_items uq_payroll_driver; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.payroll_items
    ADD CONSTRAINT uq_payroll_driver UNIQUE (payroll_period_id, driver_id);


--
-- TOC entry 5565 (class 2606 OID 17049)
-- Name: quotations uq_quotation_version; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.quotations
    ADD CONSTRAINT uq_quotation_version UNIQUE (request_id, version_number);


--
-- TOC entry 5569 (class 2606 OID 17079)
-- Name: quotation_charge_items uq_quote_charge_sequence; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.quotation_charge_items
    ADD CONSTRAINT uq_quote_charge_sequence UNIQUE (quotation_id, sequence_number);


--
-- TOC entry 5543 (class 2606 OID 16869)
-- Name: request_stops uq_request_stop_sequence; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.request_stops
    ADD CONSTRAINT uq_request_stop_sequence UNIQUE (request_id, sequence_number);


--
-- TOC entry 5662 (class 2606 OID 17730)
-- Name: return_handover_items uq_return_cargo; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.return_handover_items
    ADD CONSTRAINT uq_return_cargo UNIQUE (return_handover_id, cargo_lot_id);


--
-- TOC entry 5638 (class 2606 OID 17565)
-- Name: route_plan_stops uq_route_sequence; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.route_plan_stops
    ADD CONSTRAINT uq_route_sequence UNIQUE (route_plan_id, sequence_number);


--
-- TOC entry 5640 (class 2606 OID 17563)
-- Name: route_plan_stops uq_route_stop; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.route_plan_stops
    ADD CONSTRAINT uq_route_stop UNIQUE (route_plan_id, trip_stop_id);


--
-- TOC entry 5633 (class 2606 OID 17542)
-- Name: route_plans uq_route_version; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.route_plans
    ADD CONSTRAINT uq_route_version UNIQUE (trip_id, version_number);


--
-- TOC entry 5529 (class 2606 OID 16759)
-- Name: work_schedule_entries uq_schedule_entry; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.work_schedule_entries
    ADD CONSTRAINT uq_schedule_entry UNIQUE (work_schedule_id, driver_id, start_at, end_at);


--
-- TOC entry 5619 (class 2606 OID 17435)
-- Name: stop_cargo_results uq_stop_cargo; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.stop_cargo_results
    ADD CONSTRAINT uq_stop_cargo UNIQUE (trip_stop_id, cargo_lot_id);


--
-- TOC entry 5615 (class 2606 OID 17403)
-- Name: trip_stops uq_trip_stop_sequence; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.trip_stops
    ADD CONSTRAINT uq_trip_stop_sequence UNIQUE (trip_id, planned_sequence);


--
-- TOC entry 5513 (class 2606 OID 16660)
-- Name: vehicle_types vehicle_types_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.vehicle_types
    ADD CONSTRAINT vehicle_types_pkey PRIMARY KEY (vehicle_type_id);


--
-- TOC entry 5531 (class 2606 OID 16757)
-- Name: work_schedule_entries work_schedule_entries_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.work_schedule_entries
    ADD CONSTRAINT work_schedule_entries_pkey PRIMARY KEY (work_schedule_entry_id);


--
-- TOC entry 5526 (class 2606 OID 16733)
-- Name: work_schedules work_schedules_pkey; Type: CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.work_schedules
    ADD CONSTRAINT work_schedules_pkey PRIMARY KEY (work_schedule_id);


--
-- TOC entry 5476 (class 1259 OID 16423)
-- Name: ix_accounts_role_status; Type: INDEX; Schema: public; Owner: postgres
--

CREATE INDEX ix_accounts_role_status ON public.accounts USING btree (role, status);


--
-- TOC entry 5650 (class 1259 OID 17680)
-- Name: ix_attachments_entity; Type: INDEX; Schema: public; Owner: postgres
--

CREATE INDEX ix_attachments_entity ON public.attachments USING btree (entity_type, entity_id);


--
-- TOC entry 5491 (class 1259 OID 16516)
-- Name: ix_audit_actor; Type: INDEX; Schema: public; Owner: postgres
--

CREATE INDEX ix_audit_actor ON public.audit_logs USING btree (actor_account_id, created_at DESC);


--
-- TOC entry 5492 (class 1259 OID 16515)
-- Name: ix_audit_entity; Type: INDEX; Schema: public; Owner: postgres
--

CREATE INDEX ix_audit_entity ON public.audit_logs USING btree (entity_type, entity_id, created_at DESC);


--
-- TOC entry 5546 (class 1259 OID 16927)
-- Name: ix_cargo_request; Type: INDEX; Schema: public; Owner: postgres
--

CREATE INDEX ix_cargo_request ON public.cargo_lots USING btree (request_id, pickup_stop_id, delivery_stop_id);


--
-- TOC entry 5624 (class 1259 OID 17517)
-- Name: ix_driver_current_assignment; Type: INDEX; Schema: public; Owner: postgres
--

CREATE INDEX ix_driver_current_assignment ON public.trip_assignments USING btree (driver_id, is_current, assigned_at);


--
-- TOC entry 5520 (class 1259 OID 16712)
-- Name: ix_drivers_availability; Type: INDEX; Schema: public; Owner: postgres
--

CREATE INDEX ix_drivers_availability ON public.drivers USING btree (employment_status, readiness, vehicle_type_id);


--
-- TOC entry 5667 (class 1259 OID 17807)
-- Name: ix_expenses_trip; Type: INDEX; Schema: public; Owner: postgres
--

CREATE INDEX ix_expenses_trip ON public.trip_expenses USING btree (trip_id, incurred_at);


--
-- TOC entry 5643 (class 1259 OID 17609)
-- Name: ix_gps_driver_time; Type: INDEX; Schema: public; Owner: postgres
--

CREATE INDEX ix_gps_driver_time ON public.gps_locations USING btree (driver_id, recorded_at DESC);


--
-- TOC entry 5644 (class 1259 OID 17608)
-- Name: ix_gps_trip_time; Type: INDEX; Schema: public; Owner: postgres
--

CREATE INDEX ix_gps_trip_time ON public.gps_locations USING btree (trip_id, recorded_at DESC);


--
-- TOC entry 5647 (class 1259 OID 17649)
-- Name: ix_incidents_trip_status; Type: INDEX; Schema: public; Owner: postgres
--

CREATE INDEX ix_incidents_trip_status ON public.incidents USING btree (trip_id, status, reported_at DESC);


--
-- TOC entry 5486 (class 1259 OID 16487)
-- Name: ix_notifications_unread; Type: INDEX; Schema: public; Owner: postgres
--

CREATE INDEX ix_notifications_unread ON public.notifications USING btree (account_id, created_at DESC) WHERE (NOT is_read);


--
-- TOC entry 5588 (class 1259 OID 17248)
-- Name: ix_payments_contract; Type: INDEX; Schema: public; Owner: postgres
--

CREATE INDEX ix_payments_contract ON public.payment_transactions USING btree (contract_id, purpose, status);


--
-- TOC entry 5479 (class 1259 OID 16457)
-- Name: ix_refresh_account_active; Type: INDEX; Schema: public; Owner: postgres
--

CREATE INDEX ix_refresh_account_active ON public.refresh_tokens USING btree (account_id, expires_at) WHERE (revoked_at IS NULL);


--
-- TOC entry 5539 (class 1259 OID 16880)
-- Name: ix_request_stops_request_type; Type: INDEX; Schema: public; Owner: postgres
--

CREATE INDEX ix_request_stops_request_type ON public.request_stops USING btree (request_id, stop_type, sequence_number);


--
-- TOC entry 5534 (class 1259 OID 16841)
-- Name: ix_requests_customer_status; Type: INDEX; Schema: public; Owner: postgres
--

CREATE INDEX ix_requests_customer_status ON public.transport_requests USING btree (customer_id, status, created_at DESC);


--
-- TOC entry 5527 (class 1259 OID 16770)
-- Name: ix_schedule_entries_driver; Type: INDEX; Schema: public; Owner: postgres
--

CREATE INDEX ix_schedule_entries_driver ON public.work_schedule_entries USING btree (driver_id, start_at, end_at);


--
-- TOC entry 5603 (class 1259 OID 17368)
-- Name: ix_trips_driver_status; Type: INDEX; Schema: public; Owner: postgres
--

CREATE INDEX ix_trips_driver_status ON public.trips USING btree (current_driver_id, status, planned_start_at);


--
-- TOC entry 5477 (class 1259 OID 16422)
-- Name: ux_accounts_single_admin; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_accounts_single_admin ON public.accounts USING btree (role) WHERE ((role)::text = 'ADMIN'::text);


--
-- TOC entry 5478 (class 1259 OID 16421)
-- Name: ux_accounts_username; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_accounts_username ON public.accounts USING btree (lower((username)::text));


--
-- TOC entry 5506 (class 1259 OID 16610)
-- Name: ux_customer_pending_token; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_customer_pending_token ON public.customer_email_verification_tokens USING btree (customer_id) WHERE ((used_at IS NULL) AND (invalidated_at IS NULL));


--
-- TOC entry 5499 (class 1259 OID 16581)
-- Name: ux_customers_code; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_customers_code ON public.customers USING btree (lower((customer_code)::text));


--
-- TOC entry 5500 (class 1259 OID 16582)
-- Name: ux_customers_email; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_customers_email ON public.customers USING btree (lower((email)::text));


--
-- TOC entry 5501 (class 1259 OID 16583)
-- Name: ux_customers_tax; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_customers_tax ON public.customers USING btree (tax_code) WHERE (tax_code IS NOT NULL);


--
-- TOC entry 5689 (class 1259 OID 17948)
-- Name: ux_dispatch_selected; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_dispatch_selected ON public.dispatch_recommendations USING btree (trip_id) WHERE selected_by_admin;


--
-- TOC entry 5521 (class 1259 OID 16709)
-- Name: ux_drivers_code; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_drivers_code ON public.drivers USING btree (lower((driver_code)::text));


--
-- TOC entry 5522 (class 1259 OID 16711)
-- Name: ux_drivers_email; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_drivers_email ON public.drivers USING btree (lower((email)::text)) WHERE (email IS NOT NULL);


--
-- TOC entry 5523 (class 1259 OID 16710)
-- Name: ux_drivers_license; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_drivers_license ON public.drivers USING btree (lower((license_number)::text));


--
-- TOC entry 5495 (class 1259 OID 16550)
-- Name: ux_idempotency_account; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_idempotency_account ON public.idempotency_requests USING btree (account_id, http_method, request_path, idempotency_key) WHERE (account_id IS NOT NULL);


--
-- TOC entry 5496 (class 1259 OID 16551)
-- Name: ux_idempotency_system; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_idempotency_system ON public.idempotency_requests USING btree (http_method, request_path, idempotency_key) WHERE (account_id IS NULL);


--
-- TOC entry 5551 (class 1259 OID 16956)
-- Name: ux_import_file_hash; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_import_file_hash ON public.import_batches USING btree (file_hash) WHERE ((status)::text = 'IMPORTED'::text);


--
-- TOC entry 5622 (class 1259 OID 17480)
-- Name: ux_offer_one_pending_driver; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_offer_one_pending_driver ON public.assignment_offers USING btree (driver_id) WHERE ((status)::text = 'PENDING'::text);


--
-- TOC entry 5623 (class 1259 OID 17479)
-- Name: ux_offer_one_pending_trip; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_offer_one_pending_trip ON public.assignment_offers USING btree (trip_id) WHERE ((status)::text = 'PENDING'::text);


--
-- TOC entry 5591 (class 1259 OID 17247)
-- Name: ux_payment_one_exact_success; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_payment_one_exact_success ON public.payment_transactions USING btree (contract_id, purpose) WHERE (((status)::text = 'SUCCEEDED'::text) AND ((amount_comparison_status)::text = 'EXACT'::text));


--
-- TOC entry 5592 (class 1259 OID 17246)
-- Name: ux_payment_provider_reference; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_payment_provider_reference ON public.payment_transactions USING btree (provider, provider_reference) WHERE (provider_reference IS NOT NULL);


--
-- TOC entry 5674 (class 1259 OID 17830)
-- Name: ux_payroll_period_range; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_payroll_period_range ON public.payroll_periods USING btree (period_start, period_end);


--
-- TOC entry 5634 (class 1259 OID 17548)
-- Name: ux_route_active; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_route_active ON public.route_plans USING btree (trip_id) WHERE ((status)::text = 'ACTIVE'::text);


--
-- TOC entry 5509 (class 1259 OID 16637)
-- Name: ux_suppliers_code; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_suppliers_code ON public.suppliers USING btree (lower((supplier_code)::text));


--
-- TOC entry 5629 (class 1259 OID 17516)
-- Name: ux_trip_current_assignment; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_trip_current_assignment ON public.trip_assignments USING btree (trip_id) WHERE is_current;


--
-- TOC entry 5510 (class 1259 OID 16661)
-- Name: ux_vehicle_types_code; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_vehicle_types_code ON public.vehicle_types USING btree (lower((vehicle_type_code)::text));


--
-- TOC entry 5511 (class 1259 OID 16662)
-- Name: ux_vehicle_types_name; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_vehicle_types_name ON public.vehicle_types USING btree (lower((vehicle_type_name)::text));


--
-- TOC entry 5524 (class 1259 OID 16734)
-- Name: ux_work_schedules_code; Type: INDEX; Schema: public; Owner: postgres
--

CREATE UNIQUE INDEX ux_work_schedules_code ON public.work_schedules USING btree (lower((schedule_code)::text));


--
-- TOC entry 5755 (class 2620 OID 17950)
-- Name: accounts trg_accounts_version; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_accounts_version BEFORE UPDATE ON public.accounts FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5756 (class 2620 OID 18007)
-- Name: audit_logs trg_audit_no_delete; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_audit_no_delete BEFORE DELETE ON public.audit_logs FOR EACH ROW EXECUTE FUNCTION public.prevent_audit_change();


--
-- TOC entry 5757 (class 2620 OID 18006)
-- Name: audit_logs trg_audit_no_update; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_audit_no_update BEFORE UPDATE ON public.audit_logs FOR EACH ROW EXECUTE FUNCTION public.prevent_audit_change();


--
-- TOC entry 5767 (class 2620 OID 17957)
-- Name: company_calendar trg_calendar_version; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_calendar_version BEFORE UPDATE ON public.company_calendar FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5774 (class 2620 OID 17960)
-- Name: contracts trg_contracts_version; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_contracts_version BEFORE UPDATE ON public.contracts FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5758 (class 2620 OID 17951)
-- Name: customers trg_customers_version; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_customers_version BEFORE UPDATE ON public.customers FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5762 (class 2620 OID 17954)
-- Name: drivers trg_drivers_version; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_drivers_version BEFORE UPDATE ON public.drivers FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5759 (class 2620 OID 17970)
-- Name: customers trg_normalize_customer; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_normalize_customer BEFORE INSERT OR UPDATE ON public.customers FOR EACH ROW EXECUTE FUNCTION public.normalize_and_reset_customer_email();


--
-- TOC entry 5777 (class 2620 OID 17961)
-- Name: payment_transactions trg_payments_version; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_payments_version BEFORE UPDATE ON public.payment_transactions FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5792 (class 2620 OID 17965)
-- Name: payroll_periods trg_payroll_periods_version; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_payroll_periods_version BEFORE UPDATE ON public.payroll_periods FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5781 (class 2620 OID 17998)
-- Name: trip_stops trg_pickup_before_delivery; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_pickup_before_delivery BEFORE INSERT OR UPDATE OF status ON public.trip_stops FOR EACH ROW EXECUTE FUNCTION public.enforce_pickup_before_delivery();


--
-- TOC entry 5775 (class 2620 OID 17984)
-- Name: contracts trg_protect_sent_contract; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_protect_sent_contract BEFORE UPDATE ON public.contracts FOR EACH ROW EXECUTE FUNCTION public.protect_sent_contract();


--
-- TOC entry 5772 (class 2620 OID 17982)
-- Name: quotations trg_protect_sent_quotation; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_protect_sent_quotation BEFORE UPDATE ON public.quotations FOR EACH ROW EXECUTE FUNCTION public.protect_sent_quotation();


--
-- TOC entry 5773 (class 2620 OID 17959)
-- Name: quotations trg_quotations_version; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_quotations_version BEFORE UPDATE ON public.quotations FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5790 (class 2620 OID 17964)
-- Name: trip_reconciliations trg_reconciliations_version; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_reconciliations_version BEFORE UPDATE ON public.trip_reconciliations FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5768 (class 2620 OID 17978)
-- Name: transport_requests trg_request_cancel_cutoff; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_request_cancel_cutoff BEFORE UPDATE OF status ON public.transport_requests FOR EACH ROW EXECUTE FUNCTION public.prevent_late_request_cancellation();


--
-- TOC entry 5769 (class 2620 OID 17976)
-- Name: transport_requests trg_request_verified_customer; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_request_verified_customer BEFORE INSERT OR UPDATE OF customer_id ON public.transport_requests FOR EACH ROW EXECUTE FUNCTION public.validate_request_customer_email();


--
-- TOC entry 5770 (class 2620 OID 17958)
-- Name: transport_requests trg_requests_version; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_requests_version BEFORE UPDATE ON public.transport_requests FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5765 (class 2620 OID 17956)
-- Name: work_schedule_entries trg_schedule_entries_version; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_schedule_entries_version BEFORE UPDATE ON public.work_schedule_entries FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5764 (class 2620 OID 17955)
-- Name: work_schedules trg_schedules_version; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_schedules_version BEFORE UPDATE ON public.work_schedules FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5760 (class 2620 OID 17952)
-- Name: suppliers trg_suppliers_version; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_suppliers_version BEFORE UPDATE ON public.suppliers FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5786 (class 2620 OID 17996)
-- Name: trip_assignments trg_sync_trip_current_driver; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_sync_trip_current_driver AFTER INSERT OR UPDATE OF is_current, driver_id ON public.trip_assignments FOR EACH ROW EXECUTE FUNCTION public.sync_trip_current_driver();


--
-- TOC entry 5791 (class 2620 OID 17966)
-- Name: trip_expenses trg_trip_expenses_version; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_trip_expenses_version BEFORE UPDATE ON public.trip_expenses FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5782 (class 2620 OID 17963)
-- Name: trip_stops trg_trip_stops_version; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_trip_stops_version BEFORE UPDATE ON public.trip_stops FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5779 (class 2620 OID 17962)
-- Name: trips trg_trips_version; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_trips_version BEFORE UPDATE ON public.trips FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5771 (class 2620 OID 17972)
-- Name: cargo_lots trg_validate_cargo_stops; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_validate_cargo_stops BEFORE INSERT OR UPDATE ON public.cargo_lots FOR EACH ROW EXECUTE FUNCTION public.validate_cargo_stops();


--
-- TOC entry 5776 (class 2620 OID 17980)
-- Name: contracts trg_validate_contract; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_validate_contract BEFORE INSERT OR UPDATE ON public.contracts FOR EACH ROW EXECUTE FUNCTION public.validate_contract_business_rules();


--
-- TOC entry 5763 (class 2620 OID 17968)
-- Name: drivers trg_validate_driver; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_validate_driver BEFORE INSERT OR UPDATE ON public.drivers FOR EACH ROW EXECUTE FUNCTION public.validate_driver_account_role();


--
-- TOC entry 5788 (class 2620 OID 18002)
-- Name: gps_locations trg_validate_gps_driver; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_validate_gps_driver BEFORE INSERT OR UPDATE ON public.gps_locations FOR EACH ROW EXECUTE FUNCTION public.validate_gps_trip_driver();


--
-- TOC entry 5789 (class 2620 OID 18004)
-- Name: incidents trg_validate_incident_links; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_validate_incident_links BEFORE INSERT OR UPDATE ON public.incidents FOR EACH ROW EXECUTE FUNCTION public.validate_incident_links();


--
-- TOC entry 5785 (class 2620 OID 17992)
-- Name: assignment_offers trg_validate_offer_response; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_validate_offer_response BEFORE INSERT OR UPDATE ON public.assignment_offers FOR EACH ROW EXECUTE FUNCTION public.validate_assignment_offer_response();


--
-- TOC entry 5778 (class 2620 OID 17986)
-- Name: payment_transactions trg_validate_payment; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_validate_payment BEFORE INSERT OR UPDATE ON public.payment_transactions FOR EACH ROW EXECUTE FUNCTION public.validate_payment_business_rules();


--
-- TOC entry 5766 (class 2620 OID 17990)
-- Name: work_schedule_entries trg_validate_schedule_entry; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_validate_schedule_entry BEFORE INSERT OR UPDATE ON public.work_schedule_entries FOR EACH ROW EXECUTE FUNCTION public.validate_schedule_entry();


--
-- TOC entry 5784 (class 2620 OID 18000)
-- Name: stop_cargo_results trg_validate_stop_cargo_result; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_validate_stop_cargo_result BEFORE INSERT OR UPDATE ON public.stop_cargo_results FOR EACH ROW EXECUTE FUNCTION public.validate_stop_cargo_result();


--
-- TOC entry 5787 (class 2620 OID 17994)
-- Name: trip_assignments trg_validate_trip_assignment; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_validate_trip_assignment BEFORE INSERT OR UPDATE ON public.trip_assignments FOR EACH ROW EXECUTE FUNCTION public.validate_trip_assignment();


--
-- TOC entry 5780 (class 2620 OID 17988)
-- Name: trips trg_validate_trip_dispatch; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_validate_trip_dispatch BEFORE INSERT OR UPDATE OF request_id ON public.trips FOR EACH ROW EXECUTE FUNCTION public.validate_trip_dispatch_gate();


--
-- TOC entry 5783 (class 2620 OID 17974)
-- Name: trip_stops trg_validate_trip_stop; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_validate_trip_stop BEFORE INSERT OR UPDATE ON public.trip_stops FOR EACH ROW EXECUTE FUNCTION public.validate_trip_stop_snapshot();


--
-- TOC entry 5761 (class 2620 OID 17953)
-- Name: vehicle_types trg_vehicle_types_version; Type: TRIGGER; Schema: public; Owner: postgres
--

CREATE TRIGGER trg_vehicle_types_version BEFORE UPDATE ON public.vehicle_types FOR EACH ROW EXECUTE FUNCTION public.set_updated_at_and_version();


--
-- TOC entry 5728 (class 2606 OID 17474)
-- Name: assignment_offers assignment_offers_driver_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.assignment_offers
    ADD CONSTRAINT assignment_offers_driver_id_fkey FOREIGN KEY (driver_id) REFERENCES public.drivers(driver_id) ON DELETE RESTRICT;


--
-- TOC entry 5729 (class 2606 OID 17469)
-- Name: assignment_offers assignment_offers_trip_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.assignment_offers
    ADD CONSTRAINT assignment_offers_trip_id_fkey FOREIGN KEY (trip_id) REFERENCES public.trips(trip_id) ON DELETE RESTRICT;


--
-- TOC entry 5741 (class 2606 OID 17675)
-- Name: attachments attachments_uploaded_by_account_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.attachments
    ADD CONSTRAINT attachments_uploaded_by_account_id_fkey FOREIGN KEY (uploaded_by_account_id) REFERENCES public.accounts(account_id) ON DELETE RESTRICT;


--
-- TOC entry 5693 (class 2606 OID 16510)
-- Name: audit_logs audit_logs_actor_account_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.audit_logs
    ADD CONSTRAINT audit_logs_actor_account_id_fkey FOREIGN KEY (actor_account_id) REFERENCES public.accounts(account_id) ON DELETE RESTRICT;


--
-- TOC entry 5704 (class 2606 OID 16917)
-- Name: cargo_lots cargo_lots_delivery_stop_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.cargo_lots
    ADD CONSTRAINT cargo_lots_delivery_stop_id_fkey FOREIGN KEY (delivery_stop_id) REFERENCES public.request_stops(request_stop_id) ON DELETE RESTRICT;


--
-- TOC entry 5705 (class 2606 OID 16922)
-- Name: cargo_lots cargo_lots_origin_cargo_lot_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.cargo_lots
    ADD CONSTRAINT cargo_lots_origin_cargo_lot_id_fkey FOREIGN KEY (origin_cargo_lot_id) REFERENCES public.cargo_lots(cargo_lot_id) ON DELETE RESTRICT;


--
-- TOC entry 5706 (class 2606 OID 16912)
-- Name: cargo_lots cargo_lots_pickup_stop_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.cargo_lots
    ADD CONSTRAINT cargo_lots_pickup_stop_id_fkey FOREIGN KEY (pickup_stop_id) REFERENCES public.request_stops(request_stop_id) ON DELETE RESTRICT;


--
-- TOC entry 5707 (class 2606 OID 16907)
-- Name: cargo_lots cargo_lots_request_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.cargo_lots
    ADD CONSTRAINT cargo_lots_request_id_fkey FOREIGN KEY (request_id) REFERENCES public.transport_requests(request_id) ON DELETE RESTRICT;


--
-- TOC entry 5716 (class 2606 OID 17178)
-- Name: contract_responses contract_responses_contract_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.contract_responses
    ADD CONSTRAINT contract_responses_contract_id_fkey FOREIGN KEY (contract_id) REFERENCES public.contracts(contract_id) ON DELETE RESTRICT;


--
-- TOC entry 5714 (class 2606 OID 17155)
-- Name: contracts contracts_quotation_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.contracts
    ADD CONSTRAINT contracts_quotation_id_fkey FOREIGN KEY (quotation_id) REFERENCES public.quotations(quotation_id) ON DELETE RESTRICT;


--
-- TOC entry 5715 (class 2606 OID 17150)
-- Name: contracts contracts_request_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.contracts
    ADD CONSTRAINT contracts_request_id_fkey FOREIGN KEY (request_id) REFERENCES public.transport_requests(request_id) ON DELETE RESTRICT;


--
-- TOC entry 5695 (class 2606 OID 16605)
-- Name: customer_email_verification_tokens customer_email_verification_tokens_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.customer_email_verification_tokens
    ADD CONSTRAINT customer_email_verification_tokens_customer_id_fkey FOREIGN KEY (customer_id) REFERENCES public.customers(customer_id) ON DELETE RESTRICT;


--
-- TOC entry 5753 (class 2606 OID 17943)
-- Name: dispatch_recommendations dispatch_recommendations_driver_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.dispatch_recommendations
    ADD CONSTRAINT dispatch_recommendations_driver_id_fkey FOREIGN KEY (driver_id) REFERENCES public.drivers(driver_id) ON DELETE RESTRICT;


--
-- TOC entry 5754 (class 2606 OID 17938)
-- Name: dispatch_recommendations dispatch_recommendations_trip_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.dispatch_recommendations
    ADD CONSTRAINT dispatch_recommendations_trip_id_fkey FOREIGN KEY (trip_id) REFERENCES public.trips(trip_id) ON DELETE RESTRICT;


--
-- TOC entry 5696 (class 2606 OID 16699)
-- Name: drivers drivers_account_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.drivers
    ADD CONSTRAINT drivers_account_id_fkey FOREIGN KEY (account_id) REFERENCES public.accounts(account_id) ON DELETE RESTRICT;


--
-- TOC entry 5697 (class 2606 OID 16704)
-- Name: drivers drivers_vehicle_type_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.drivers
    ADD CONSTRAINT drivers_vehicle_type_id_fkey FOREIGN KEY (vehicle_type_id) REFERENCES public.vehicle_types(vehicle_type_id) ON DELETE RESTRICT;


--
-- TOC entry 5720 (class 2606 OID 17299)
-- Name: email_action_tokens email_action_tokens_email_delivery_log_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.email_action_tokens
    ADD CONSTRAINT email_action_tokens_email_delivery_log_id_fkey FOREIGN KEY (email_delivery_log_id) REFERENCES public.email_delivery_logs(email_delivery_log_id) ON DELETE RESTRICT;


--
-- TOC entry 5717 (class 2606 OID 17206)
-- Name: email_delivery_logs email_delivery_logs_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.email_delivery_logs
    ADD CONSTRAINT email_delivery_logs_customer_id_fkey FOREIGN KEY (customer_id) REFERENCES public.customers(customer_id) ON DELETE RESTRICT;


--
-- TOC entry 5736 (class 2606 OID 17603)
-- Name: gps_locations gps_locations_driver_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.gps_locations
    ADD CONSTRAINT gps_locations_driver_id_fkey FOREIGN KEY (driver_id) REFERENCES public.drivers(driver_id) ON DELETE RESTRICT;


--
-- TOC entry 5737 (class 2606 OID 17598)
-- Name: gps_locations gps_locations_trip_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.gps_locations
    ADD CONSTRAINT gps_locations_trip_id_fkey FOREIGN KEY (trip_id) REFERENCES public.trips(trip_id) ON DELETE RESTRICT;


--
-- TOC entry 5694 (class 2606 OID 16545)
-- Name: idempotency_requests idempotency_requests_account_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.idempotency_requests
    ADD CONSTRAINT idempotency_requests_account_id_fkey FOREIGN KEY (account_id) REFERENCES public.accounts(account_id) ON DELETE RESTRICT;


--
-- TOC entry 5708 (class 2606 OID 16983)
-- Name: import_rows import_rows_created_request_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.import_rows
    ADD CONSTRAINT import_rows_created_request_id_fkey FOREIGN KEY (created_request_id) REFERENCES public.transport_requests(request_id) ON DELETE RESTRICT;


--
-- TOC entry 5709 (class 2606 OID 16978)
-- Name: import_rows import_rows_import_batch_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.import_rows
    ADD CONSTRAINT import_rows_import_batch_id_fkey FOREIGN KEY (import_batch_id) REFERENCES public.import_batches(import_batch_id) ON DELETE RESTRICT;


--
-- TOC entry 5738 (class 2606 OID 17644)
-- Name: incidents incidents_reported_by_account_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.incidents
    ADD CONSTRAINT incidents_reported_by_account_id_fkey FOREIGN KEY (reported_by_account_id) REFERENCES public.accounts(account_id) ON DELETE RESTRICT;


--
-- TOC entry 5739 (class 2606 OID 17634)
-- Name: incidents incidents_trip_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.incidents
    ADD CONSTRAINT incidents_trip_id_fkey FOREIGN KEY (trip_id) REFERENCES public.trips(trip_id) ON DELETE RESTRICT;


--
-- TOC entry 5740 (class 2606 OID 17639)
-- Name: incidents incidents_trip_stop_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.incidents
    ADD CONSTRAINT incidents_trip_stop_id_fkey FOREIGN KEY (trip_stop_id) REFERENCES public.trip_stops(trip_stop_id) ON DELETE RESTRICT;


--
-- TOC entry 5692 (class 2606 OID 16482)
-- Name: notifications notifications_account_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.notifications
    ADD CONSTRAINT notifications_account_id_fkey FOREIGN KEY (account_id) REFERENCES public.accounts(account_id) ON DELETE RESTRICT;


--
-- TOC entry 5721 (class 2606 OID 17326)
-- Name: payment_adjustments payment_adjustments_payment_transaction_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.payment_adjustments
    ADD CONSTRAINT payment_adjustments_payment_transaction_id_fkey FOREIGN KEY (payment_transaction_id) REFERENCES public.payment_transactions(payment_transaction_id) ON DELETE RESTRICT;


--
-- TOC entry 5719 (class 2606 OID 17271)
-- Name: payment_callback_logs payment_callback_logs_payment_transaction_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.payment_callback_logs
    ADD CONSTRAINT payment_callback_logs_payment_transaction_id_fkey FOREIGN KEY (payment_transaction_id) REFERENCES public.payment_transactions(payment_transaction_id) ON DELETE RESTRICT;


--
-- TOC entry 5718 (class 2606 OID 17241)
-- Name: payment_transactions payment_transactions_contract_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.payment_transactions
    ADD CONSTRAINT payment_transactions_contract_id_fkey FOREIGN KEY (contract_id) REFERENCES public.contracts(contract_id) ON DELETE RESTRICT;


--
-- TOC entry 5748 (class 2606 OID 17865)
-- Name: payroll_items payroll_items_driver_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.payroll_items
    ADD CONSTRAINT payroll_items_driver_id_fkey FOREIGN KEY (driver_id) REFERENCES public.drivers(driver_id) ON DELETE RESTRICT;


--
-- TOC entry 5749 (class 2606 OID 17860)
-- Name: payroll_items payroll_items_payroll_period_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.payroll_items
    ADD CONSTRAINT payroll_items_payroll_period_id_fkey FOREIGN KEY (payroll_period_id) REFERENCES public.payroll_periods(payroll_period_id) ON DELETE RESTRICT;


--
-- TOC entry 5750 (class 2606 OID 17889)
-- Name: payroll_segments payroll_segments_payroll_item_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.payroll_segments
    ADD CONSTRAINT payroll_segments_payroll_item_id_fkey FOREIGN KEY (payroll_item_id) REFERENCES public.payroll_items(payroll_item_id) ON DELETE RESTRICT;


--
-- TOC entry 5751 (class 2606 OID 17894)
-- Name: payroll_segments payroll_segments_trip_assignment_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.payroll_segments
    ADD CONSTRAINT payroll_segments_trip_assignment_id_fkey FOREIGN KEY (trip_assignment_id) REFERENCES public.trip_assignments(trip_assignment_id) ON DELETE RESTRICT;


--
-- TOC entry 5752 (class 2606 OID 17899)
-- Name: payroll_segments payroll_segments_trip_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.payroll_segments
    ADD CONSTRAINT payroll_segments_trip_id_fkey FOREIGN KEY (trip_id) REFERENCES public.trips(trip_id) ON DELETE RESTRICT;


--
-- TOC entry 5712 (class 2606 OID 17080)
-- Name: quotation_charge_items quotation_charge_items_quotation_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.quotation_charge_items
    ADD CONSTRAINT quotation_charge_items_quotation_id_fkey FOREIGN KEY (quotation_id) REFERENCES public.quotations(quotation_id) ON DELETE RESTRICT;


--
-- TOC entry 5713 (class 2606 OID 17103)
-- Name: quotation_responses quotation_responses_quotation_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.quotation_responses
    ADD CONSTRAINT quotation_responses_quotation_id_fkey FOREIGN KEY (quotation_id) REFERENCES public.quotations(quotation_id) ON DELETE RESTRICT;


--
-- TOC entry 5710 (class 2606 OID 17055)
-- Name: quotations quotations_pricing_rule_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.quotations
    ADD CONSTRAINT quotations_pricing_rule_id_fkey FOREIGN KEY (pricing_rule_id) REFERENCES public.pricing_rules(pricing_rule_id) ON DELETE RESTRICT;


--
-- TOC entry 5711 (class 2606 OID 17050)
-- Name: quotations quotations_request_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.quotations
    ADD CONSTRAINT quotations_request_id_fkey FOREIGN KEY (request_id) REFERENCES public.transport_requests(request_id) ON DELETE RESTRICT;


--
-- TOC entry 5690 (class 2606 OID 16447)
-- Name: refresh_tokens refresh_tokens_account_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.refresh_tokens
    ADD CONSTRAINT refresh_tokens_account_id_fkey FOREIGN KEY (account_id) REFERENCES public.accounts(account_id) ON DELETE RESTRICT;


--
-- TOC entry 5691 (class 2606 OID 16452)
-- Name: refresh_tokens refresh_tokens_replaced_by_token_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.refresh_tokens
    ADD CONSTRAINT refresh_tokens_replaced_by_token_id_fkey FOREIGN KEY (replaced_by_token_id) REFERENCES public.refresh_tokens(refresh_token_id) ON DELETE SET NULL;


--
-- TOC entry 5702 (class 2606 OID 16870)
-- Name: request_stops request_stops_request_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.request_stops
    ADD CONSTRAINT request_stops_request_id_fkey FOREIGN KEY (request_id) REFERENCES public.transport_requests(request_id) ON DELETE RESTRICT;


--
-- TOC entry 5703 (class 2606 OID 16875)
-- Name: request_stops request_stops_supplier_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.request_stops
    ADD CONSTRAINT request_stops_supplier_id_fkey FOREIGN KEY (supplier_id) REFERENCES public.suppliers(supplier_id) ON DELETE RESTRICT;


--
-- TOC entry 5744 (class 2606 OID 17736)
-- Name: return_handover_items return_handover_items_cargo_lot_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.return_handover_items
    ADD CONSTRAINT return_handover_items_cargo_lot_id_fkey FOREIGN KEY (cargo_lot_id) REFERENCES public.cargo_lots(cargo_lot_id) ON DELETE RESTRICT;


--
-- TOC entry 5745 (class 2606 OID 17731)
-- Name: return_handover_items return_handover_items_return_handover_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.return_handover_items
    ADD CONSTRAINT return_handover_items_return_handover_id_fkey FOREIGN KEY (return_handover_id) REFERENCES public.return_handovers(return_handover_id) ON DELETE RESTRICT;


--
-- TOC entry 5742 (class 2606 OID 17707)
-- Name: return_handovers return_handovers_driver_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.return_handovers
    ADD CONSTRAINT return_handovers_driver_id_fkey FOREIGN KEY (driver_id) REFERENCES public.drivers(driver_id) ON DELETE RESTRICT;


--
-- TOC entry 5743 (class 2606 OID 17702)
-- Name: return_handovers return_handovers_trip_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.return_handovers
    ADD CONSTRAINT return_handovers_trip_id_fkey FOREIGN KEY (trip_id) REFERENCES public.trips(trip_id) ON DELETE RESTRICT;


--
-- TOC entry 5734 (class 2606 OID 17566)
-- Name: route_plan_stops route_plan_stops_route_plan_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.route_plan_stops
    ADD CONSTRAINT route_plan_stops_route_plan_id_fkey FOREIGN KEY (route_plan_id) REFERENCES public.route_plans(route_plan_id) ON DELETE RESTRICT;


--
-- TOC entry 5735 (class 2606 OID 17571)
-- Name: route_plan_stops route_plan_stops_trip_stop_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.route_plan_stops
    ADD CONSTRAINT route_plan_stops_trip_stop_id_fkey FOREIGN KEY (trip_stop_id) REFERENCES public.trip_stops(trip_stop_id) ON DELETE RESTRICT;


--
-- TOC entry 5733 (class 2606 OID 17543)
-- Name: route_plans route_plans_trip_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.route_plans
    ADD CONSTRAINT route_plans_trip_id_fkey FOREIGN KEY (trip_id) REFERENCES public.trips(trip_id) ON DELETE RESTRICT;


--
-- TOC entry 5726 (class 2606 OID 17441)
-- Name: stop_cargo_results stop_cargo_results_cargo_lot_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.stop_cargo_results
    ADD CONSTRAINT stop_cargo_results_cargo_lot_id_fkey FOREIGN KEY (cargo_lot_id) REFERENCES public.cargo_lots(cargo_lot_id) ON DELETE RESTRICT;


--
-- TOC entry 5727 (class 2606 OID 17436)
-- Name: stop_cargo_results stop_cargo_results_trip_stop_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.stop_cargo_results
    ADD CONSTRAINT stop_cargo_results_trip_stop_id_fkey FOREIGN KEY (trip_stop_id) REFERENCES public.trip_stops(trip_stop_id) ON DELETE RESTRICT;


--
-- TOC entry 5700 (class 2606 OID 16831)
-- Name: transport_requests transport_requests_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.transport_requests
    ADD CONSTRAINT transport_requests_customer_id_fkey FOREIGN KEY (customer_id) REFERENCES public.customers(customer_id) ON DELETE RESTRICT;


--
-- TOC entry 5701 (class 2606 OID 16836)
-- Name: transport_requests transport_requests_parent_request_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.transport_requests
    ADD CONSTRAINT transport_requests_parent_request_id_fkey FOREIGN KEY (parent_request_id) REFERENCES public.transport_requests(request_id) ON DELETE RESTRICT;


--
-- TOC entry 5730 (class 2606 OID 17511)
-- Name: trip_assignments trip_assignments_assignment_offer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.trip_assignments
    ADD CONSTRAINT trip_assignments_assignment_offer_id_fkey FOREIGN KEY (assignment_offer_id) REFERENCES public.assignment_offers(assignment_offer_id) ON DELETE RESTRICT;


--
-- TOC entry 5731 (class 2606 OID 17506)
-- Name: trip_assignments trip_assignments_driver_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.trip_assignments
    ADD CONSTRAINT trip_assignments_driver_id_fkey FOREIGN KEY (driver_id) REFERENCES public.drivers(driver_id) ON DELETE RESTRICT;


--
-- TOC entry 5732 (class 2606 OID 17501)
-- Name: trip_assignments trip_assignments_trip_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.trip_assignments
    ADD CONSTRAINT trip_assignments_trip_id_fkey FOREIGN KEY (trip_id) REFERENCES public.trips(trip_id) ON DELETE RESTRICT;


--
-- TOC entry 5747 (class 2606 OID 17802)
-- Name: trip_expenses trip_expenses_trip_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.trip_expenses
    ADD CONSTRAINT trip_expenses_trip_id_fkey FOREIGN KEY (trip_id) REFERENCES public.trips(trip_id) ON DELETE RESTRICT;


--
-- TOC entry 5746 (class 2606 OID 17773)
-- Name: trip_reconciliations trip_reconciliations_trip_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.trip_reconciliations
    ADD CONSTRAINT trip_reconciliations_trip_id_fkey FOREIGN KEY (trip_id) REFERENCES public.trips(trip_id) ON DELETE RESTRICT;


--
-- TOC entry 5724 (class 2606 OID 17409)
-- Name: trip_stops trip_stops_request_stop_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.trip_stops
    ADD CONSTRAINT trip_stops_request_stop_id_fkey FOREIGN KEY (request_stop_id) REFERENCES public.request_stops(request_stop_id) ON DELETE RESTRICT;


--
-- TOC entry 5725 (class 2606 OID 17404)
-- Name: trip_stops trip_stops_trip_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.trip_stops
    ADD CONSTRAINT trip_stops_trip_id_fkey FOREIGN KEY (trip_id) REFERENCES public.trips(trip_id) ON DELETE RESTRICT;


--
-- TOC entry 5722 (class 2606 OID 17363)
-- Name: trips trips_current_driver_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.trips
    ADD CONSTRAINT trips_current_driver_id_fkey FOREIGN KEY (current_driver_id) REFERENCES public.drivers(driver_id) ON DELETE RESTRICT;


--
-- TOC entry 5723 (class 2606 OID 17358)
-- Name: trips trips_request_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.trips
    ADD CONSTRAINT trips_request_id_fkey FOREIGN KEY (request_id) REFERENCES public.transport_requests(request_id) ON DELETE RESTRICT;


--
-- TOC entry 5698 (class 2606 OID 16765)
-- Name: work_schedule_entries work_schedule_entries_driver_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.work_schedule_entries
    ADD CONSTRAINT work_schedule_entries_driver_id_fkey FOREIGN KEY (driver_id) REFERENCES public.drivers(driver_id) ON DELETE RESTRICT;


--
-- TOC entry 5699 (class 2606 OID 16760)
-- Name: work_schedule_entries work_schedule_entries_work_schedule_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: postgres
--

ALTER TABLE ONLY public.work_schedule_entries
    ADD CONSTRAINT work_schedule_entries_work_schedule_id_fkey FOREIGN KEY (work_schedule_id) REFERENCES public.work_schedules(work_schedule_id) ON DELETE RESTRICT;


-- Completed on 2026-09-29 01:12:18

--
-- PostgreSQL database dump complete
--

\unrestrict C6F3EdX5mEeMtDlt392kWkPQamCi009zPI06p3LuKJLQsjuiwc4mgbsRwG3ybyL

