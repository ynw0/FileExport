BEGIN;
ALTER TABLE export_request ADD COLUMN purge_started_at timestamptz;
ALTER TABLE export_request ADD COLUMN content_purged_at timestamptz;
ALTER TABLE export_request ADD COLUMN purge_retry_at timestamptz;
ALTER TABLE export_request ADD CHECK (content_purged_at IS NULL OR purge_started_at IS NOT NULL);
CREATE INDEX export_request_purge_pending ON export_request(purge_started_at)
    WHERE purge_started_at IS NOT NULL AND content_purged_at IS NULL;
CREATE INDEX workflow_audit_retention ON workflow_audit(request_id,occurred_at DESC)
    WHERE action IN ('Cancel','Reject','Delivered');
COMMIT;
