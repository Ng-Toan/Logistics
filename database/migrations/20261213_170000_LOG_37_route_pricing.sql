CREATE TABLE public.route_tariffs (
    tariff_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    vehicle_type_id bigint NOT NULL REFERENCES public.vehicle_types(vehicle_type_id) ON DELETE RESTRICT,
    effective_from timestamptz NOT NULL,
    bands jsonb NOT NULL CHECK (jsonb_typeof(bands) = 'array' AND jsonb_array_length(bands) > 0),
    extra_stop_vnd numeric(16,0) NOT NULL CHECK (extra_stop_vnd >= 0),
    created_by_account_id bigint REFERENCES public.accounts(account_id) ON DELETE RESTRICT,
    created_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE (vehicle_type_id, effective_from)
);

ALTER TABLE public.quotations ADD COLUMN route_price_basis jsonb;
ALTER TABLE public.quotations ADD CONSTRAINT ck_quotation_route_price_basis
    CHECK (route_price_basis IS NULL OR jsonb_typeof(route_price_basis) = 'object');

ALTER TABLE public.quotation_charge_items DROP CONSTRAINT quotation_charge_items_charge_type_check;
ALTER TABLE public.quotation_charge_items ADD CONSTRAINT quotation_charge_items_charge_type_check
    CHECK (((charge_type)::text = ANY ((ARRAY['WEIGHT'::character varying, 'MINIMUM'::character varying, 'OUTSIDE_AREA'::character varying, 'EXTRA_STOP'::character varying, 'SPECIAL_HANDLING'::character varying, 'DISCOUNT'::character varying, 'ADJUSTMENT'::character varying, 'TRIP_FARE'::character varying])::text[])));

CREATE FUNCTION public.protect_published_route_price_basis() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF OLD.status <> 'DRAFT' AND NEW.route_price_basis IS DISTINCT FROM OLD.route_price_basis THEN
        RAISE EXCEPTION USING ERRCODE = '23514', MESSAGE = 'Tuyến tính cước của báo giá đã phát hành không được thay đổi.';
    END IF;
    RETURN NEW;
END;
$$;
CREATE TRIGGER protect_published_route_price_basis
BEFORE UPDATE OF route_price_basis ON public.quotations
FOR EACH ROW EXECUTE FUNCTION public.protect_published_route_price_basis();
