BEGIN;
-- 保留原绑定及借出记录，历史设备需由管理员补采磁盘子实例。
ALTER TABLE export_device ADD COLUMN disk_instance text;
COMMIT;
