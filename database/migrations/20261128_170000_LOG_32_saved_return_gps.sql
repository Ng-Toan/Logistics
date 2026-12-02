-- LOG-32: GPS may continue only for the saved, unfinished depot return.
-- No assignment is reopened and no operational history is rewritten.
CREATE OR REPLACE FUNCTION public.validate_gps_trip_driver() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
 IF TG_OP='UPDATE' THEN
  IF NEW IS DISTINCT FROM OLD THEN
   RAISE EXCEPTION USING ERRCODE='P1131',MESSAGE='Không được sửa nội dung GPS đã lưu; mỗi lần đo phải tạo bản ghi mới.';
  END IF;
  RETURN NEW;
 END IF;
 PERFORM 1 FROM public.trips WHERE trip_id=NEW.trip_id FOR UPDATE;
 PERFORM 1 FROM public.drivers WHERE driver_id=NEW.driver_id FOR UPDATE;
 IF NOT EXISTS (
  SELECT 1 FROM public.trips t JOIN public.drivers d ON d.driver_id=NEW.driver_id
  JOIN public.accounts account ON account.account_id=d.account_id
  WHERE t.trip_id=NEW.trip_id AND d.employment_status='ACTIVE'
   AND account.role='DRIVER' AND account.status='ACTIVE' AND NOT account.must_change_password
   AND t.actual_start_at IS NOT NULL
   AND (
    (t.current_driver_id=NEW.driver_id AND t.work_completed_at IS NULL AND t.status IN ('IN_PROGRESS','PAUSED')
     AND EXISTS(SELECT 1 FROM public.trip_assignments a WHERE a.trip_id=t.trip_id
      AND a.driver_id=NEW.driver_id AND a.is_current AND a.ended_at IS NULL))
    OR
    (t.work_completed_at IS NOT NULL AND t.depot_return_started_at IS NOT NULL AND t.depot_returned_at IS NULL
     AND t.depot_return_driver_id=NEW.driver_id AND t.work_end_source LIKE 'TripStop:%'
     AND t.depot_latitude IS NOT NULL AND t.depot_longitude IS NOT NULL
     AND public.has_actual_completion(t.trip_id,NEW.driver_id)
     AND NOT public.company_work_unresolved(t.trip_id)
     AND public.is_current_depot_return_source(t.trip_id,NEW.driver_id)
     AND EXISTS(SELECT 1 FROM public.trip_assignments a WHERE a.trip_id=t.trip_id
      AND a.driver_id=NEW.driver_id AND NOT a.is_current AND a.started_at=t.actual_start_at AND a.ended_at=t.work_completed_at)
     AND NOT EXISTS(SELECT 1 FROM public.trip_assignments a JOIN public.trips other ON other.trip_id=a.trip_id
      WHERE a.driver_id=NEW.driver_id AND a.trip_id<>t.trip_id AND a.is_current
       AND (other.actual_start_at IS NOT NULL OR (a.connection_source_trip_id=t.trip_id AND a.connection_mode='Direct'))))
   )
 ) THEN
  RAISE EXCEPTION USING ERRCODE='P1130',MESSAGE='GPS cần phân công đang thực hiện hoặc nguồn về Kho đã bắt đầu, đúng tài xế và chưa kết thúc.';
 END IF;
 RETURN NEW;
END $$;
