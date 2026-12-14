BEGIN;
ALTER TABLE system_settings
    ADD COLUMN IF NOT EXISTS scan_file_timeout_seconds integer NOT NULL DEFAULT 900 CHECK (scan_file_timeout_seconds BETWEEN 60 AND 7200),
    ADD COLUMN IF NOT EXISTS archive_max_depth integer NOT NULL DEFAULT 4 CHECK (archive_max_depth BETWEEN 1 AND 8),
    ADD COLUMN IF NOT EXISTS ocr_min_confidence integer NOT NULL DEFAULT 55 CHECK (ocr_min_confidence BETWEEN 55 AND 95);

-- The retention worker runs under the scanner identity. Grant only the
-- columns it needs to determine whether a terminal request may be purged.
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname='fileexport_scan') THEN
        GRANT SELECT (request_id,occurred_at,action) ON public.workflow_audit TO fileexport_scan;
        GRANT SELECT (id,request_id,binding_id) ON public.delivery TO fileexport_scan;
        GRANT SELECT (id,released_at) ON public.media_binding TO fileexport_scan;
        GRANT SELECT (id,succeeded) ON public.media_return TO fileexport_scan;
    END IF;
END $$;
COMMIT;
