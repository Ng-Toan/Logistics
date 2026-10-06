BEGIN;

CREATE SEQUENCE public.customer_code_seq
    AS bigint
    START WITH 1
    INCREMENT BY 1
    MINVALUE 1
    MAXVALUE 999999
    NO CYCLE;

-- Tiếp nối mã CUS lớn nhất đã tồn tại.
SELECT setval(
    'public.customer_code_seq',
    GREATEST(
        COALESCE(
            (
                SELECT max(substring(customer_code FROM 4)::bigint)
                FROM public.customers
                WHERE customer_code ~ '^CUS[0-9]{6}$'
            ),
            0
        ),
        1
    ),
    EXISTS (
        SELECT 1
        FROM public.customers
        WHERE customer_code ~ '^CUS[0-9]{6}$'
          AND substring(customer_code FROM 4)::bigint >= 1
    )
);

COMMIT;