-- Forward-only correction: the original LOG-31 migration has already been used by review.
CREATE FUNCTION public.company_work_unresolved(p_trip bigint) RETURNS boolean LANGUAGE sql STABLE AS $$
 SELECT COALESCE((SELECT
   (EXISTS(SELECT 1 FROM public.return_handovers h WHERE h.trip_id=t.trip_id)
     AND (t.work_completed_at IS NULL OR EXISTS(SELECT 1 FROM public.return_handovers h WHERE h.trip_id=t.trip_id
       AND (h.status NOT IN ('HANDED_OVER','CONFIRMED') OR h.company_address IS NULL
         OR h.handed_over_at IS DISTINCT FROM t.work_completed_at
         OR h.company_latitude IS DISTINCT FROM t.work_end_latitude OR h.company_longitude IS DISTINCT FROM t.work_end_longitude))))
   OR (t.actual_start_at IS NOT NULL AND t.work_completed_at IS NULL AND t.completed_at IS NULL
     AND (t.customer_completed_at IS NOT NULL OR EXISTS(SELECT 1 FROM public.stop_cargo_results r JOIN public.trip_stops s ON s.trip_stop_id=r.trip_stop_id WHERE s.trip_id=t.trip_id))
     AND EXISTS(SELECT 1 FROM public.trip_stops s WHERE s.trip_id=t.trip_id)
     AND NOT EXISTS(SELECT 1 FROM public.trip_stops s WHERE s.trip_id=t.trip_id
       AND (s.status NOT IN ('COMPLETED','PARTIAL','FAILED') OR s.completed_at IS NULL)))
   OR (t.work_completed_at IS NOT NULL AND NOT EXISTS(SELECT 1 FROM public.trip_assignments a
      WHERE a.trip_id=t.trip_id AND public.has_actual_completion(t.trip_id,a.driver_id)))
 FROM public.trips t WHERE t.trip_id=p_trip),false);
$$;

-- PostgreSQL trigger functions cannot call another trigger function directly; retain the
-- entire prior validator and add the extra check through a separate BEFORE trigger.
CREATE FUNCTION public.guard_assignment_company_work() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF TG_OP='INSERT' AND NEW.is_current THEN
  PERFORM 1 FROM public.drivers WHERE driver_id=NEW.driver_id FOR UPDATE;
  IF EXISTS(SELECT 1 FROM public.trip_assignments a WHERE a.driver_id=NEW.driver_id
      AND a.trip_id<>NEW.trip_id AND public.company_work_unresolved(a.trip_id)) THEN
    RAISE EXCEPTION USING ERRCODE='P3106',MESSAGE='Related trip has unresolved company handover or work completion evidence.';
  END IF;
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER trg_assignment_company_work BEFORE INSERT ON public.trip_assignments
 FOR EACH ROW EXECUTE FUNCTION public.guard_assignment_company_work();

CREATE OR REPLACE FUNCTION public.validate_assigned_trip_time() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE v_driver bigint; v_completion timestamptz;
BEGIN
 IF (NEW.planned_start_at,NEW.planned_end_at,NEW.execution_start_at,NEW.execution_completion_at,NEW.occupied_until,NEW.planning_basis,NEW.planning_snapshot)
 IS NOT DISTINCT FROM (OLD.planned_start_at,OLD.planned_end_at,OLD.execution_start_at,OLD.execution_completion_at,OLD.occupied_until,OLD.planning_basis,OLD.planning_snapshot) THEN RETURN NEW; END IF;
 SELECT driver_id INTO v_driver FROM public.trip_assignments WHERE trip_id=OLD.trip_id AND is_current;
 IF v_driver IS NULL THEN RETURN NEW; END IF;
 PERFORM 1 FROM public.drivers WHERE driver_id=v_driver FOR UPDATE;
 IF OLD.status<>'ASSIGNED' OR NEW.status<>'ASSIGNED' OR OLD.actual_start_at IS NOT NULL
   OR NEW.actual_start_at IS NOT NULL OR OLD.work_completed_at IS NOT NULL OR NEW.work_completed_at IS NOT NULL
   OR OLD.completed_at IS NOT NULL OR NEW.completed_at IS NOT NULL OR OLD.customer_completed_at IS NOT NULL OR NEW.customer_completed_at IS NOT NULL
   OR NEW.current_driver_id IS DISTINCT FROM OLD.current_driver_id OR NEW.current_driver_id IS DISTINCT FROM v_driver
   OR EXISTS(SELECT 1 FROM public.trip_assignments WHERE trip_id=OLD.trip_id AND is_current AND (started_at IS NOT NULL OR ended_at IS NOT NULL))
   OR EXISTS(SELECT 1 FROM public.trip_stops WHERE trip_id=OLD.trip_id AND (status<>'PENDING' OR arrived_at IS NOT NULL OR completed_at IS NOT NULL OR service_started_at IS NOT NULL))
   OR EXISTS(SELECT 1 FROM public.stop_cargo_results r JOIN public.trip_stops s ON s.trip_stop_id=r.trip_stop_id WHERE s.trip_id=OLD.trip_id)
   OR EXISTS(SELECT 1 FROM public.return_handovers WHERE trip_id=OLD.trip_id)
 THEN RAISE EXCEPTION USING ERRCODE='P3107',MESSAGE='Only an assigned trip with no actual work can be replanned.'; END IF;
 IF NEW.execution_start_at IS NULL OR NEW.execution_start_at<=CURRENT_TIMESTAMP
   OR NEW.planned_start_at IS DISTINCT FROM NEW.execution_start_at OR NEW.planned_end_at IS DISTINCT FROM NEW.execution_completion_at
   OR NOT EXISTS(SELECT 1 FROM public.drivers d JOIN public.accounts a ON a.account_id=d.account_id
       JOIN public.vehicle_types v ON v.vehicle_type_id=d.vehicle_type_id WHERE d.driver_id=v_driver
       AND d.employment_status='ACTIVE' AND a.role='DRIVER' AND a.status='ACTIVE' AND NOT a.must_change_password
       AND v.is_active AND d.license_expires_at>=(NEW.execution_completion_at AT TIME ZONE 'Asia/Ho_Chi_Minh')::date)
   OR NOT EXISTS(SELECT 1 FROM public.work_schedule_entries e JOIN public.work_schedules w ON w.work_schedule_id=e.work_schedule_id
       WHERE e.driver_id=v_driver AND e.entry_type='SHIFT' AND w.status='PUBLISHED'
         AND e.start_at<=NEW.execution_start_at AND e.end_at>=NEW.execution_completion_at)
 THEN RAISE EXCEPTION USING ERRCODE='P3107',MESSAGE='Replanned trip requires future valid execution, driver resources and published shift.'; END IF;
 IF EXISTS(SELECT 1 FROM public.trip_assignments a JOIN public.trips t ON t.trip_id=a.trip_id
    WHERE a.driver_id=v_driver AND a.trip_id<>OLD.trip_id AND
      (public.company_work_unresolved(t.trip_id) OR (a.is_current AND NOT public.has_actual_completion(t.trip_id,v_driver)
       AND (t.execution_start_at IS NULL OR t.occupied_until IS NULL OR t.occupied_until<=CURRENT_TIMESTAMP
        OR tstzrange(t.execution_start_at,t.occupied_until,'[)') && tstzrange(NEW.execution_start_at,NEW.occupied_until,'[)')))))
 THEN RAISE EXCEPTION USING ERRCODE='P3106',MESSAGE='Related trip is unresolved or overlaps the new plan.'; END IF;
 RETURN NEW;
END $$;
