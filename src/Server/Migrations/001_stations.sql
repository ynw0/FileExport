-- 部署时由数据库管理员执行一次。事务失败会回滚整个版本。
BEGIN;
CREATE TABLE app_user (
    id uuid PRIMARY KEY,
    login text NOT NULL UNIQUE,
    password_hash text NOT NULL,
    enabled boolean NOT NULL DEFAULT true
);
CREATE TABLE user_role (
    user_id uuid NOT NULL REFERENCES app_user(id),
    role text NOT NULL CHECK (role IN ('Applicant', 'Approver', 'Admin')),
    PRIMARY KEY (user_id, role)
);
CREATE TABLE station (
    id uuid PRIMARY KEY,
    certificate_sha256 text NOT NULL UNIQUE,
    enabled boolean NOT NULL DEFAULT true
);
CREATE TABLE media_binding (
    id uuid PRIMARY KEY,
    station_id uuid NOT NULL REFERENCES station(id),
    asset_tag text NOT NULL,
    device_instance text NOT NULL,
    hardware_serial text NOT NULL,
    state text NOT NULL CHECK (state IN
        ('Unknown','Available','Writing','CheckedOut','Cleaning','Lost','NeedsReview')),
    checkout_id uuid,
    bound_at timestamptz NOT NULL DEFAULT now(),
    released_at timestamptz,
    CHECK (released_at IS NULL OR (state = 'Available' AND checkout_id IS NULL)),
    CHECK (state <> 'Available' OR checkout_id IS NULL),
    CHECK (state <> 'CheckedOut' OR checkout_id IS NOT NULL)
);
-- 释放后保留历史；并发登记同一只盘时数据库只接受一笔。
CREATE UNIQUE INDEX one_binding_per_station ON media_binding(station_id) WHERE released_at IS NULL;
CREATE UNIQUE INDEX one_binding_per_serial ON media_binding(hardware_serial) WHERE released_at IS NULL;
CREATE UNIQUE INDEX one_binding_per_asset ON media_binding(asset_tag) WHERE released_at IS NULL;
CREATE TABLE binding_audit (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    binding_id uuid NOT NULL REFERENCES media_binding(id),
    operator_id uuid NOT NULL REFERENCES app_user(id),
    action text NOT NULL CHECK (action IN ('Bind','Release')),
    occurred_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
COMMIT;
