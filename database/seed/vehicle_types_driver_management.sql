-- Accepted initial master data for Driver assignment.
-- The capacities are planning defaults; update them if the actual fleet specifications differ.
BEGIN;

INSERT INTO public.vehicle_types
    (vehicle_type_code, vehicle_type_name, maximum_weight_kg, maximum_volume_m3, description, is_active)
SELECT seed.code, seed.name, seed.weight_kg, seed.volume_m3, seed.description, true
FROM (VALUES
    ('VAN_900KG', 'Van tải nhỏ', 900.000::numeric, 5.000::numeric, 'Tải trọng tham khảo tối đa 900 kg; thể tích tham khảo khoảng 5 m³.'),
    ('TRUCK_1_5T', 'Tải nhẹ 1.5 tấn', 1500.000::numeric, 10.000::numeric, 'Tải trọng tham khảo tối đa 1.500 kg; thể tích tham khảo khoảng 10 m³.'),
    ('TRUCK_2_5T', 'Tải nhẹ 2.5 tấn', 2500.000::numeric, 16.000::numeric, 'Tải trọng tham khảo tối đa 2.500 kg; thể tích tham khảo khoảng 16 m³.')
) AS seed(code, name, weight_kg, volume_m3, description)
WHERE NOT EXISTS (
    SELECT 1 FROM public.vehicle_types existing
    WHERE lower(existing.vehicle_type_code) = lower(seed.code)
       OR lower(existing.vehicle_type_name) = lower(seed.name)
);

COMMIT;
