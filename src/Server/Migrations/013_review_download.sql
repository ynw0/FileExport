ALTER TABLE workflow_audit ADD COLUMN file_id uuid REFERENCES request_file(id);
