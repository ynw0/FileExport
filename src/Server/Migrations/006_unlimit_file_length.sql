BEGIN;
ALTER TABLE request_file DROP CONSTRAINT request_file_length_check;
ALTER TABLE request_file ADD CONSTRAINT request_file_length_check CHECK (length > 0);
COMMIT;
