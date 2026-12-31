#!/bin/sh
# 首次初始化业务库、应用账号并按编号执行迁移。
set -eu
psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname postgres <<SQL
CREATE ROLE fileexport_api LOGIN PASSWORD '${FILEEXPORT_API_PASSWORD}';
CREATE ROLE fileexport_scan LOGIN PASSWORD '${FILEEXPORT_SCAN_PASSWORD}';
CREATE DATABASE fileexport;
SQL
psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname fileexport <<'SQL'
CREATE TABLE IF NOT EXISTS schema_migration (
    filename text PRIMARY KEY,
    applied_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
SQL
for file in $(ls /migrations/*.sql | sort); do
    psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname fileexport -f "$file"
    psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname fileexport \
        -c "INSERT INTO schema_migration(filename) VALUES ('$(basename "$file")')"
done
psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname fileexport <<'SQL'
REVOKE ALL ON DATABASE fileexport FROM PUBLIC;
GRANT CONNECT ON DATABASE fileexport TO fileexport_api, fileexport_scan;
GRANT USAGE ON SCHEMA public TO fileexport_api, fileexport_scan;
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO fileexport_api;
GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO fileexport_api, fileexport_scan;
GRANT SELECT, UPDATE ON export_request, request_file TO fileexport_scan;
GRANT SELECT, INSERT, UPDATE, DELETE ON scan_live_progress TO fileexport_scan;
GRANT INSERT ON workflow_audit, approval_notification TO fileexport_scan;
GRANT SELECT (request_id, occurred_at, action) ON workflow_audit TO fileexport_scan;
GRANT SELECT (id, request_id, binding_id) ON delivery TO fileexport_scan;
GRANT SELECT (id, released_at) ON media_binding TO fileexport_scan;
GRANT SELECT (id, succeeded) ON media_return TO fileexport_scan;
GRANT SELECT ON system_settings TO fileexport_scan;
GRANT SELECT, INSERT, UPDATE ON service_heartbeat TO fileexport_scan;
SQL
