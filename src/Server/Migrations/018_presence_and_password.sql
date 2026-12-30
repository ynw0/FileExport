BEGIN;
-- 记录账号最近活动，供新建申请时显示审批人是否在线。
ALTER TABLE app_user ADD COLUMN last_seen_at timestamptz;
-- 仍使用初始密码的账号，登录后必须先改密。
ALTER TABLE app_user ADD COLUMN must_change_password boolean NOT NULL DEFAULT false;
COMMIT;
