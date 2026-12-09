BEGIN;
ALTER TABLE export_request ADD COLUMN supersedes_id uuid UNIQUE REFERENCES export_request(id);
ALTER TABLE export_request ADD CHECK (supersedes_id IS NULL OR supersedes_id <> id);
ALTER TABLE export_request ADD COLUMN cancel_requested_at timestamptz;

ALTER TABLE delivery ADD COLUMN physical_write_started_at timestamptz;
ALTER TABLE delivery ADD COLUMN eject_authorized_at timestamptz;
-- 旧版本没有设备授权记录，按可能已经执行处理，避免升级后误释放已使用的盘。
UPDATE delivery SET physical_write_started_at=started_at,
    eject_authorized_at=CASE WHEN state IN ('ReadyToEject','Delivered') THEN started_at END;
ALTER TABLE delivery DROP CONSTRAINT delivery_state_check;
ALTER TABLE delivery ADD CHECK (state IN ('Writing','ReadyToEject','Delivered','NeedsReview','Canceled'));
ALTER TABLE delivery DROP CONSTRAINT delivery_request_id_key;
CREATE UNIQUE INDEX delivery_one_valid_job ON delivery(request_id) WHERE state <> 'Canceled';
COMMIT;
