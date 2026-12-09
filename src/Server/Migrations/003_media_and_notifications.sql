BEGIN;

-- 退役后允许输出机换盘，但硬件序列号和资产号仍占用，防止旧盘被重新登记。
ALTER TABLE media_binding DROP CONSTRAINT media_binding_check;
ALTER TABLE media_binding ADD CONSTRAINT media_binding_release_state CHECK (
    released_at IS NULL OR (state = 'Available' AND checkout_id IS NULL) OR state IN ('Lost','NeedsReview')
);
DROP INDEX one_binding_per_serial;
DROP INDEX one_binding_per_asset;
CREATE UNIQUE INDEX one_binding_per_serial ON media_binding(hardware_serial)
    WHERE released_at IS NULL OR state IN ('Lost','NeedsReview');
CREATE UNIQUE INDEX one_binding_per_asset ON media_binding(asset_tag)
    WHERE released_at IS NULL OR state IN ('Lost','NeedsReview');

ALTER TABLE binding_audit DROP CONSTRAINT binding_audit_action_check;
ALTER TABLE binding_audit ADD CHECK (action IN ('Bind','Release','ReportLost','Quarantine'));
ALTER TABLE binding_audit ADD COLUMN operation_id uuid UNIQUE;
ALTER TABLE binding_audit ADD COLUMN reason text;
ALTER TABLE binding_audit ADD CHECK (
    action IN ('Bind','Release') OR (operation_id IS NOT NULL AND length(btrim(reason)) > 0 AND reason IS NOT NULL)
);
CREATE INDEX delivery_by_binding ON delivery(binding_id,started_at DESC,id);

CREATE TABLE approval_notification (
    request_id uuid PRIMARY KEY REFERENCES export_request(id),
    user_id uuid NOT NULL REFERENCES app_user(id),
    kind text NOT NULL CHECK (kind IN ('Approved','Rejected','ScanBlocked')),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    read_at timestamptz
);
CREATE INDEX approval_notification_by_user ON approval_notification(user_id,created_at DESC,request_id);
CREATE INDEX approval_notification_unread ON approval_notification(user_id) WHERE read_at IS NULL;

-- 原有流程在审计中保留决定，恢复历史通知，包括后来撤销或已领取的批准。
INSERT INTO approval_notification(request_id,user_id,kind,created_at)
SELECT DISTINCT ON (r.id) r.id,r.requester_id,
    CASE e.action WHEN 'Approve' THEN 'Approved' WHEN 'Reject' THEN 'Rejected' ELSE 'ScanBlocked' END,
    e.occurred_at
FROM export_request r JOIN workflow_audit e ON e.request_id=r.id
WHERE e.action IN ('Approve','Reject','ScanBlocked')
ORDER BY r.id,e.occurred_at DESC,e.id DESC;

COMMIT;
