BEGIN;
-- 待核对可以恢复为再次导出，不再只能挂失或隔离退役。
DO $$
DECLARE name text;
BEGIN
    SELECT conname INTO name FROM pg_constraint
    WHERE conrelid = 'public.binding_audit'::regclass AND contype = 'c'
      AND pg_get_constraintdef(oid) LIKE '%''Quarantine''%'
      AND pg_get_constraintdef(oid) NOT LIKE '%operation_id%';
    IF name IS NULL THEN
        RAISE EXCEPTION '找不到介质处置动作约束';
    END IF;
    EXECUTE format('ALTER TABLE binding_audit DROP CONSTRAINT %I', name);
END $$;
ALTER TABLE binding_audit ADD CONSTRAINT binding_audit_action_check
    CHECK (action IN ('Bind','Release','ReportLost','Quarantine','Restore'));
COMMIT;
