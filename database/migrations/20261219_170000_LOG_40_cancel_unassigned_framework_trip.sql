ALTER TABLE public.trips DROP CONSTRAINT trips_status_check;
ALTER TABLE public.trips ADD CONSTRAINT trips_status_check CHECK
 (((status)::text = ANY ((ARRAY['WAITING_ASSIGNMENT'::character varying, 'ASSIGNED'::character varying, 'IN_PROGRESS'::character varying, 'PAUSED'::character varying, 'AWAITING_RECONCILIATION'::character varying, 'COMPLETED'::character varying, 'FAILED'::character varying, 'CANCELLED'::character varying])::text[])));

CREATE FUNCTION public.log40_cancel_trip_guard() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    fa public.customer_framework_agreements%ROWTYPE;
BEGIN
    IF TG_OP = 'UPDATE' AND OLD.status = 'CANCELLED' THEN
        RAISE EXCEPTION USING ERRCODE='P1053', MESSAGE='Chuyến đã hủy.';
    END IF;
    IF NEW.status <> 'CANCELLED' THEN RETURN NEW; END IF;
    IF TG_OP <> 'UPDATE' OR OLD.status <> 'WAITING_ASSIGNMENT'
       OR OLD.current_driver_id IS NOT NULL OR NEW.current_driver_id IS NOT NULL
       OR OLD.actual_start_at IS NOT NULL OR NEW.actual_start_at IS NOT NULL
       OR EXISTS (SELECT FROM public.trip_assignments WHERE trip_id=NEW.trip_id)
       OR EXISTS (SELECT FROM public.trip_stops s LEFT JOIN public.stop_cargo_results v USING(trip_stop_id)
                  WHERE s.trip_id=NEW.trip_id AND (s.status<>'PENDING' OR s.arrived_at IS NOT NULL
                  OR s.service_started_at IS NOT NULL OR s.completed_at IS NOT NULL OR v.result_status<>'PENDING'))
       OR EXISTS (SELECT FROM public.payment_transactions WHERE request_id=NEW.request_id AND status='SUCCESS') THEN
        RAISE EXCEPTION USING ERRCODE='P1053', MESSAGE='Chuyến không đủ điều kiện hủy.';
    END IF;
    SELECT a.* INTO fa FROM public.transport_requests r
      JOIN public.customer_framework_agreements a ON a.agreement_id=r.framework_agreement_id AND a.customer_id=r.customer_id
      WHERE r.request_id=NEW.request_id AND r.status='READY_FOR_DISPATCH' AND r.request_type='NORMAL'
        AND r.parent_request_id IS NULL AND r.approved_at IS NOT NULL AND r.deleted_at IS NULL
      FOR UPDATE OF r FOR SHARE OF a;
    IF NOT FOUND OR NOT (fa.status IN ('SUSPENDED','TERMINATED','EXPIRED')
        OR (fa.status='ACTIVE' AND fa.effective_to<=clock_timestamp())) THEN
        RAISE EXCEPTION USING ERRCODE='P1053', MESSAGE='Không thể hủy theo hiệu lực hợp đồng.';
    END IF;
    RETURN NEW;
END;
$$;
CREATE TRIGGER log40_cancel_trip_guard BEFORE INSERT OR UPDATE ON public.trips
 FOR EACH ROW EXECUTE FUNCTION public.log40_cancel_trip_guard();

-- Cancel trip first to satisfy prevent_late_request_cancellation, then require the paired update at commit.
CREATE FUNCTION public.log40_require_cancelled_request() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NOT EXISTS (SELECT FROM public.transport_requests WHERE request_id=NEW.request_id
                   AND status='CANCELLED' AND cancelled_at IS NOT NULL AND length(trim(cancellation_reason))>0) THEN
        RAISE EXCEPTION USING ERRCODE='P1053', MESSAGE='Phải hủy đồng thời chuyến và đơn.';
    END IF;
    RETURN NULL;
END;
$$;
CREATE CONSTRAINT TRIGGER log40_require_cancelled_request AFTER UPDATE ON public.trips
 DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (NEW.status='CANCELLED')
 EXECUTE FUNCTION public.log40_require_cancelled_request();
