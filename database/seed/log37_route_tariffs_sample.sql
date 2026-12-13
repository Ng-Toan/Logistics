-- Optional LOG-37 sample tariff. Apply the route pricing migration first.
WITH sample(code, prices, extra) AS (
    VALUES
    ('VAN_900KG', ARRAY[180000,230000,320000,410000,495000,580000,660000,780000,900000], 30000),
    ('TRUCK_1_5T', ARRAY[240000,310000,430000,540000,650000,750000,850000,1030000,1210000], 35000),
    ('TRUCK_2_5T', ARRAY[320000,400000,510000,635000,770000,880000,1000000,1240000,1480000], 50000)
)
INSERT INTO public.route_tariffs(vehicle_type_id, effective_from, bands, extra_stop_vnd)
SELECT v.vehicle_type_id, '2026-12-13T00:00:00+07:00'::timestamptz,
    (SELECT jsonb_agg(jsonb_build_object('ThroughKm', u.km, 'FareVnd', u.fare) ORDER BY u.km)
     FROM unnest(ARRAY[5,10,20,30,40,50,60,80,100], sample.prices) AS u(km, fare)), sample.extra
FROM sample JOIN public.vehicle_types v ON v.vehicle_type_code = sample.code
WHERE NOT EXISTS (SELECT 1 FROM public.route_tariffs t WHERE t.vehicle_type_id = v.vehicle_type_id)
ON CONFLICT (vehicle_type_id, effective_from) DO NOTHING;
