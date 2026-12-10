BEGIN;
CREATE TABLE system_settings (
    id integer PRIMARY KEY CHECK (id=1),
    system_name text NOT NULL DEFAULT '文件外发管控' CHECK (length(system_name) BETWEEN 1 AND 80),
    retention_days integer CHECK (retention_days BETWEEN 0 AND 36500)
);
INSERT INTO system_settings(id) VALUES(1);
CREATE TABLE management_audit (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    actor_id uuid NOT NULL REFERENCES app_user(id),
    action text NOT NULL,
    detail text NOT NULL,
    occurred_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
CREATE TABLE service_heartbeat (
    name text PRIMARY KEY,
    seen_at timestamptz NOT NULL
);
ALTER TABLE station ADD COLUMN last_seen_at timestamptz;
COMMIT;
