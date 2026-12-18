BEGIN;
-- 检测进行中的百分比。不引用 request_file，避免和检测事务里的行锁互相等待。
CREATE TABLE scan_live_progress (
    file_id uuid PRIMARY KEY,
    percent smallint NOT NULL CHECK (percent BETWEEN 0 AND 100),
    detail text NOT NULL DEFAULT ''
);
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname='fileexport_scan') THEN
        GRANT SELECT,INSERT,UPDATE,DELETE ON public.scan_live_progress TO fileexport_scan;
    END IF;
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname='fileexport_api') THEN
        GRANT SELECT ON public.scan_live_progress TO fileexport_api;
    END IF;
END $$;
COMMIT;
