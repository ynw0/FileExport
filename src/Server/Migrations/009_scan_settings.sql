BEGIN;
ALTER TABLE system_settings
    ADD COLUMN IF NOT EXISTS default_file_system text NOT NULL DEFAULT 'NTFS' CHECK (default_file_system IN ('NTFS','exFAT','FAT32')),
    ADD COLUMN IF NOT EXISTS scan_timeout_seconds integer NOT NULL DEFAULT 45 CHECK (scan_timeout_seconds BETWEEN 5 AND 1800),
    ADD COLUMN IF NOT EXISTS preview_max_pages integer NOT NULL DEFAULT 128 CHECK (preview_max_pages BETWEEN 1 AND 512),
    ADD COLUMN IF NOT EXISTS archive_max_members integer NOT NULL DEFAULT 200 CHECK (archive_max_members BETWEEN 1 AND 2000),
    ADD COLUMN IF NOT EXISTS archive_max_mib integer NOT NULL DEFAULT 512 CHECK (archive_max_mib BETWEEN 1 AND 8192),
    ADD COLUMN IF NOT EXISTS scan_keywords text[] NOT NULL DEFAULT ARRAY['绝密★','机密★','秘密★','工作秘密','绝密','机密','秘密','内部'],
    ADD COLUMN IF NOT EXISTS rule_version integer NOT NULL DEFAULT 1;
COMMIT;
