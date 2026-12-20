CREATE TABLE public.staff_profiles (
    account_id bigint PRIMARY KEY REFERENCES public.accounts(account_id),
    staff_code varchar(30) NOT NULL UNIQUE,
    full_name varchar(200) NOT NULL,
    phone varchar(20),
    email varchar(254),
    department varchar(150),
    job_title varchar(150),
    updated_at timestamptz NOT NULL,
    row_version bigint NOT NULL DEFAULT 0,
    CONSTRAINT staff_profiles_name_nonempty CHECK (length(btrim(full_name)) > 0),
    CONSTRAINT staff_profiles_code_nonempty CHECK (length(btrim(staff_code)) > 0)
);

CREATE TABLE public.staff_notification_reads (
    account_id bigint NOT NULL REFERENCES public.accounts(account_id),
    notification_key varchar(200) NOT NULL,
    read_at timestamptz NOT NULL,
    PRIMARY KEY (account_id, notification_key)
);
