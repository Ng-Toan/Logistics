CREATE TABLE public.driver_salary_rates (
    driver_id bigint NOT NULL REFERENCES public.drivers(driver_id) ON DELETE RESTRICT,
    effective_month date NOT NULL CHECK (extract(day FROM effective_month) = 1),
    monthly_vnd numeric(16,0) NOT NULL CHECK (monthly_vnd > 0),
    night_premium_rate numeric(6,4) NOT NULL DEFAULT 0.30 CHECK (night_premium_rate >= 0.30),
    created_by bigint NOT NULL REFERENCES public.accounts(account_id) ON DELETE RESTRICT,
    created_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (driver_id, effective_month)
);

CREATE TABLE public.driver_attendance (
    schedule_entry_id bigint NOT NULL REFERENCES public.work_schedule_entries(work_schedule_entry_id) ON DELETE RESTRICT,
    work_date date NOT NULL,
    schedule_version bigint NOT NULL,
    work_start timestamptz,
    work_end timestamptz,
    paid_leave_start timestamptz,
    paid_leave_end timestamptz,
    reason text,
    confirmed_by bigint NOT NULL REFERENCES public.accounts(account_id) ON DELETE RESTRICT,
    confirmed_at timestamptz NOT NULL,
    version bigint NOT NULL DEFAULT 0,
    PRIMARY KEY (schedule_entry_id, work_date),
    CHECK ((work_start IS NULL AND work_end IS NULL) OR
           (work_start IS NOT NULL AND work_end IS NOT NULL AND work_end > work_start)),
    CHECK ((paid_leave_start IS NULL AND paid_leave_end IS NULL) OR
           (paid_leave_start IS NOT NULL AND paid_leave_end IS NOT NULL AND paid_leave_end > paid_leave_start)),
    CHECK (work_end IS NULL OR paid_leave_end IS NULL OR work_end <= paid_leave_start OR paid_leave_end <= work_start)
);

CREATE TABLE public.driver_payroll_statements (
    statement_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    driver_id bigint NOT NULL REFERENCES public.drivers(driver_id) ON DELETE RESTRICT,
    month_start date NOT NULL CHECK (extract(day FROM month_start) = 1),
    standard_hours numeric(6,2) NOT NULL CHECK (standard_hours BETWEEN 1 AND 744),
    status text NOT NULL CHECK (status IN ('DRAFT', 'APPROVED', 'PAID')),
    snapshot jsonb NOT NULL CHECK (jsonb_typeof(snapshot) = 'object'),
    version bigint NOT NULL DEFAULT 0,
    approved_at timestamptz,
    paid_at timestamptz,
    UNIQUE (driver_id, month_start),
    CHECK ((status = 'DRAFT') = (approved_at IS NULL)),
    CHECK ((status = 'PAID') = (paid_at IS NOT NULL))
);

CREATE TABLE public.driver_payroll_supplements (
    supplement_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    statement_id bigint NOT NULL REFERENCES public.driver_payroll_statements(statement_id) ON DELETE RESTRICT,
    amount_vnd numeric(16,0) NOT NULL CHECK (amount_vnd > 0),
    reason text NOT NULL CHECK (length(trim(reason)) BETWEEN 1 AND 500),
    operation_id uuid NOT NULL UNIQUE,
    recorded_by bigint NOT NULL REFERENCES public.accounts(account_id) ON DELETE RESTRICT,
    recorded_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP
);
CREATE INDEX ix_driver_payroll_supplements_statement ON public.driver_payroll_supplements(statement_id);

CREATE FUNCTION public.protect_paid_driver_payroll() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF OLD.status = 'PAID' THEN
        RAISE EXCEPTION USING ERRCODE = '23514', MESSAGE = 'Phiếu lương đã trả phải giữ nguyên.';
    END IF;
    IF TG_OP = 'DELETE' THEN RETURN OLD; END IF;
    RETURN NEW;
END;
$$;
CREATE TRIGGER protect_paid_driver_payroll BEFORE UPDATE OR DELETE ON public.driver_payroll_statements
FOR EACH ROW EXECUTE FUNCTION public.protect_paid_driver_payroll();
