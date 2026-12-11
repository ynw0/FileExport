BEGIN;

-- 推进此前因检测结果停留的申请，保留文件检测记录和工作流审计。
WITH changed AS (
    UPDATE export_request SET status='Review' WHERE status='ScanBlocked' RETURNING id
)
INSERT INTO workflow_audit(request_id,action) SELECT id,'Review' FROM changed;

DELETE FROM approval_notification WHERE kind='ScanBlocked';
ALTER TABLE approval_notification DROP CONSTRAINT approval_notification_kind_check;
ALTER TABLE approval_notification ADD CONSTRAINT approval_notification_kind_check CHECK (kind IN ('Approved','Rejected'));
ALTER TABLE export_request DROP CONSTRAINT export_request_status_check;
ALTER TABLE export_request ADD CONSTRAINT export_request_status_check CHECK (status IN
    ('Draft','Scanning','Review','Approved','Rejected','Canceled','Exporting','Delivered','NeedsReview'));

COMMIT;
