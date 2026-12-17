-- 通用 U 盘：一台办公电脑可以登记多只专用盘，每只盘在全系统仍只有一条有效绑定。
BEGIN;
DROP INDEX one_binding_per_station;
CREATE TABLE export_device (
    id uuid PRIMARY KEY,
    asset_tag text NOT NULL,
    hardware_serial text NOT NULL,
    device_instance text NOT NULL,
    vid text NOT NULL,
    pid text NOT NULL,
    enabled boolean NOT NULL DEFAULT true,
    registered_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    CHECK (vid ~ '^[0-9A-F]{4}$'),
    CHECK (pid ~ '^[0-9A-F]{4}$'),
    CHECK (device_instance ~* '^USB\\VID_[0-9A-F]{4}&PID_[0-9A-F]{4}\\[A-Z0-9_-]{1,100}$'),
    CHECK (upper(vid) = substring(upper(device_instance) from 'VID_([0-9A-F]{4})')),
    CHECK (upper(pid) = substring(upper(device_instance) from 'PID_([0-9A-F]{4})')),
    CHECK (upper(hardware_serial) = upper(substring(device_instance from '[^\\]+$')))
);
CREATE UNIQUE INDEX one_export_device_per_serial ON export_device(upper(hardware_serial)) WHERE enabled;
CREATE UNIQUE INDEX one_export_device_per_instance ON export_device(upper(device_instance)) WHERE enabled;
INSERT INTO export_device(id, asset_tag, hardware_serial, device_instance, vid, pid)
SELECT gen_random_uuid(), b.asset_tag, b.hardware_serial, b.device_instance,
    upper(substring(b.device_instance from 'VID_([0-9A-Fa-f]{4})')),
    upper(substring(b.device_instance from 'PID_([0-9A-Fa-f]{4})'))
FROM media_binding b
WHERE b.released_at IS NULL
    AND b.device_instance ~* '^USB\\VID_[0-9A-F]{4}&PID_[0-9A-F]{4}\\[A-Z0-9_-]{1,100}$'
    AND NOT EXISTS (
        SELECT 1 FROM export_device d WHERE upper(d.hardware_serial) = upper(b.hardware_serial));
GRANT SELECT, INSERT, UPDATE, DELETE ON export_device TO fileexport_api;
COMMIT;
