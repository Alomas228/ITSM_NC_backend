BEGIN;

CREATE TABLE IF NOT EXISTS itsm_tenant_bootstrap (
    tenant_id uuid PRIMARY KEY CHECK (tenant_id <> '00000000-0000-0000-0000-000000000000'),
    enabled boolean NOT NULL DEFAULT true,
    reservation_id uuid,
    reserved_at timestamptz,
    reserved_by uuid,
    first_administrator_id uuid,
    CHECK (
        (reservation_id IS NULL AND reserved_at IS NULL AND reserved_by IS NULL)
        OR (reservation_id IS NOT NULL AND reserved_at IS NOT NULL AND reserved_by IS NOT NULL)
    ),
    CHECK (first_administrator_id IS NULL OR reservation_id IS NOT NULL)
);

COMMIT;
