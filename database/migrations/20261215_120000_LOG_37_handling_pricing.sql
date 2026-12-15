-- LOG-37: nullable choices preserve unknown historical handling arrangements.
ALTER TABLE public.request_stops ADD COLUMN handling_provider varchar(20)
    CHECK (handling_provider IS NULL OR handling_provider IN ('CUSTOMER','COMPANY'));
CREATE TABLE public.handling_tariffs (
    tariff_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    effective_from timestamptz NOT NULL UNIQUE,
    bands jsonb NOT NULL CHECK(jsonb_typeof(bands)='array' AND jsonb_array_length(bands)>0),
    created_by_account_id bigint REFERENCES public.accounts(account_id) ON DELETE RESTRICT,
    created_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP
);
-- Initial standard goods / convenient access prices explicitly approved by the user.
INSERT INTO public.handling_tariffs(effective_from,bands) VALUES ('2026-12-15T00:00:00+07:00',
 '[{"ThroughKg":500,"PriceVnd":150000},{"ThroughKg":1000,"PriceVnd":250000},{"ThroughKg":1500,"PriceVnd":350000},{"ThroughKg":2000,"PriceVnd":450000},{"ThroughKg":2500,"PriceVnd":550000}]');
-- Preserve immutable tariff evidence; updates are new versions through the existing idempotent command runner.
CREATE FUNCTION public.protect_tariff_history() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 RAISE EXCEPTION USING ERRCODE='23514', MESSAGE='Bảng giá đã lưu là bất biến; tạo phiên bản mới.';
END;
$$;
CREATE TRIGGER protect_handling_tariff_history BEFORE UPDATE OR DELETE ON public.handling_tariffs FOR EACH ROW EXECUTE FUNCTION public.protect_tariff_history();
CREATE TRIGGER protect_route_tariff_history BEFORE UPDATE OR DELETE ON public.route_tariffs FOR EACH ROW EXECUTE FUNCTION public.protect_tariff_history();
