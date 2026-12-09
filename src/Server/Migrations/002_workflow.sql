BEGIN;
ALTER TABLE user_role DROP CONSTRAINT user_role_role_check;
ALTER TABLE user_role ADD CHECK (role IN ('Applicant','Approver','Admin','Auditor'));
CREATE TABLE account_audit (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    actor_id uuid NOT NULL REFERENCES app_user(id),
    target_id uuid NOT NULL REFERENCES app_user(id),
    enabled boolean NOT NULL,
    roles text[] NOT NULL,
    occurred_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
CREATE TABLE user_session (
    token_hash bytea PRIMARY KEY,
    user_id uuid NOT NULL REFERENCES app_user(id),
    expires_at timestamptz NOT NULL
);
CREATE INDEX user_session_expiration ON user_session(expires_at);

CREATE TABLE export_request (
    id uuid PRIMARY KEY,
    requester_id uuid NOT NULL REFERENCES app_user(id),
    reviewer_id uuid NOT NULL REFERENCES app_user(id),
    recipient text NOT NULL,
    purpose text NOT NULL,
    status text NOT NULL CHECK (status IN
        ('Draft','Scanning','ScanBlocked','Review','Approved','Rejected','Canceled','Exporting','Delivered','NeedsReview')),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    decision_message text,
    decided_at timestamptz,
    CHECK (requester_id <> reviewer_id)
);
CREATE INDEX export_request_owner ON export_request(requester_id, created_at DESC);
CREATE INDEX export_request_reviewer ON export_request(reviewer_id, created_at DESC);
CREATE TABLE request_file (
    id uuid PRIMARY KEY,
    storage_id uuid NOT NULL UNIQUE,
    request_id uuid NOT NULL REFERENCES export_request(id),
    file_name text NOT NULL,
    length bigint NOT NULL CHECK (length BETWEEN 1 AND 52428800),
    sha256 text NOT NULL CHECK (length(sha256)=64),
    scan_status text NOT NULL DEFAULT 'Pending' CHECK (scan_status IN ('Pending','Complete','Incomplete')),
    scan_message text,
    rule_version integer,
    findings jsonb,
    preview_key uuid,
    preview_pages integer NOT NULL DEFAULT 0 CHECK (preview_pages BETWEEN 0 AND 128),
    UNIQUE(request_id,id)
);
CREATE UNIQUE INDEX request_file_name ON request_file(request_id,lower(file_name));
CREATE INDEX pending_scan ON request_file(request_id) WHERE scan_status='Pending';

CREATE TABLE delivery (
    id uuid PRIMARY KEY,
    request_id uuid NOT NULL UNIQUE REFERENCES export_request(id),
    binding_id uuid NOT NULL REFERENCES media_binding(id),
    station_id uuid NOT NULL REFERENCES station(id),
    actor_id uuid NOT NULL REFERENCES app_user(id),
    state text NOT NULL CHECK (state IN ('Writing','ReadyToEject','Delivered','NeedsReview')),
    started_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
CREATE TABLE delivery_item (
    delivery_id uuid NOT NULL REFERENCES delivery(id),
    file_id uuid NOT NULL REFERENCES request_file(id),
    verified_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY(delivery_id,file_id)
);
CREATE TABLE workflow_audit (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    request_id uuid NOT NULL REFERENCES export_request(id),
    actor_id uuid REFERENCES app_user(id),
    delivery_id uuid REFERENCES delivery(id),
    action text NOT NULL,
    occurred_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
CREATE TABLE media_return (
    id uuid PRIMARY KEY REFERENCES delivery(id),
    started_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    completed_at timestamptz,
    succeeded boolean
);
COMMIT;
