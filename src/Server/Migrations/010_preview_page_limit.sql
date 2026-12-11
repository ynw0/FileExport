BEGIN;
-- Match the administrator-configurable page limit introduced in 009.
ALTER TABLE request_file DROP CONSTRAINT IF EXISTS request_file_preview_pages_check;
ALTER TABLE request_file ADD CONSTRAINT request_file_preview_pages_check CHECK (preview_pages BETWEEN 0 AND 512);
COMMIT;
