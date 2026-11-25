-- Existing trip codes are immutable history. Reserve only the numeric namespace already in use.
CREATE SEQUENCE public.trip_code_seq AS bigint START WITH 1 INCREMENT BY 1 MINVALUE 1 NO MAXVALUE NO CYCLE;
DO $$
DECLARE v_max bigint;
BEGIN
 SELECT max(substring(trip_code FROM 6)::bigint) INTO v_max
 FROM public.trips WHERE trip_code ~ '^TRIP-[0-9]+$';
 IF v_max IS NOT NULL AND v_max>0 THEN PERFORM setval('public.trip_code_seq',v_max,true); END IF;
END;
$$;
CREATE FUNCTION public.next_trip_code() RETURNS text LANGUAGE plpgsql VOLATILE AS $$
DECLARE v_number bigint; v_code text;
BEGIN
 LOOP
  v_number := nextval('public.trip_code_seq');
  v_code := 'TRIP-' || CASE WHEN length(v_number::text)<6 THEN lpad(v_number::text,6,'0') ELSE v_number::text END;
  -- Allows mixed versions during rollout without renumbering a historical code.
  EXIT WHEN NOT EXISTS(SELECT 1 FROM public.trips WHERE trip_code=v_code);
 END LOOP;
 RETURN v_code;
END;
$$;
