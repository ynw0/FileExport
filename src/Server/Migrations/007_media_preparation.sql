BEGIN;
ALTER TABLE media_binding ADD COLUMN file_system text NOT NULL DEFAULT 'FAT32'
    CHECK (file_system IN ('NTFS','exFAT','FAT32'));
CREATE TABLE media_preparation (
    id uuid PRIMARY KEY,
    station_id uuid NOT NULL REFERENCES station(id),
    previous_binding_id uuid REFERENCES media_binding(id),
    operator_id uuid NOT NULL REFERENCES app_user(id),
    device_instance text NOT NULL,
    hardware_serial text NOT NULL,
    asset_tag text NOT NULL,
    file_system text NOT NULL CHECK (file_system IN ('NTFS','exFAT','FAT32')),
    capacity_bytes bigint NOT NULL CHECK (capacity_bytes>=0),
    state text NOT NULL CHECK (state IN ('Pending','Complete','Canceled')),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    completed_at timestamptz,
    finished_by uuid REFERENCES app_user(id),
    CHECK ((state<>'Pending') = (completed_at IS NOT NULL)),
    CHECK ((state<>'Pending') = (finished_by IS NOT NULL))
);
CREATE UNIQUE INDEX one_pending_media_station ON media_preparation(station_id) WHERE state='Pending';
CREATE UNIQUE INDEX one_pending_media_serial ON media_preparation(upper(hardware_serial)) WHERE state='Pending';
CREATE UNIQUE INDEX one_pending_media_asset ON media_preparation(asset_tag) WHERE state='Pending';
COMMIT;
