BEGIN;
ALTER TABLE app_user ADD COLUMN full_name text;
ALTER TABLE export_request DROP CONSTRAINT export_request_check;
ALTER TABLE export_request ADD COLUMN request_number text, ADD COLUMN signer_name text;

-- 历史申请沿用创建日，按同一用户当日提交顺序编号。
WITH numbered AS (
    SELECT r.id,u.login,to_char(r.created_at AT TIME ZONE 'Asia/Shanghai','YYYYMMDD') AS day,
        row_number() OVER (PARTITION BY r.requester_id,(r.created_at AT TIME ZONE 'Asia/Shanghai')::date
                           ORDER BY r.created_at,r.id) AS serial
    FROM export_request r JOIN app_user u ON u.id=r.requester_id
)
UPDATE export_request r SET request_number=n.day||'-'||n.login||'-'||lpad(n.serial::text,greatest(4,length(n.serial::text)),'0')
FROM numbered n WHERE r.id=n.id;
ALTER TABLE export_request ALTER COLUMN request_number SET NOT NULL;
CREATE UNIQUE INDEX request_number_unique ON export_request(request_number);

CREATE TABLE request_counter (
    user_id uuid NOT NULL, day date NOT NULL, last_number bigint NOT NULL,
    PRIMARY KEY(user_id,day)
);
INSERT INTO request_counter SELECT requester_id,(created_at AT TIME ZONE 'Asia/Shanghai')::date,count(*)
FROM export_request GROUP BY 1,2;
CREATE FUNCTION number_request() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,public AS $$
DECLARE
    issued date := (NEW.created_at AT TIME ZONE 'Asia/Shanghai')::date;
    serial bigint;
BEGIN
    INSERT INTO public.request_counter VALUES(NEW.requester_id,issued,1)
    ON CONFLICT(user_id,day) DO UPDATE SET last_number=request_counter.last_number+1
    RETURNING last_number INTO serial;
    NEW.request_number := to_char(issued,'YYYYMMDD')||'-'||(SELECT login FROM public.app_user WHERE id=NEW.requester_id)
        ||'-'||lpad(serial::text,greatest(4,length(serial::text)),'0');
    RETURN NEW;
END $$;
CREATE TRIGGER assign_request_number BEFORE INSERT ON export_request FOR EACH ROW EXECUTE FUNCTION number_request();

ALTER TABLE approval_notification DROP CONSTRAINT approval_notification_kind_check;
ALTER TABLE approval_notification ADD CHECK (kind IN ('Review','Approved','Rejected'));
INSERT INTO approval_notification(request_id,user_id,kind)
SELECT id,reviewer_id,'Review' FROM export_request WHERE status='Review' ON CONFLICT DO NOTHING;
-- 输出机有独立的登记流水。历史设备使用首次绑定记录，未绑定的旧设备按迁移日登记。
CREATE SEQUENCE station_serial;
ALTER TABLE station ADD COLUMN station_number text;
WITH registered AS (
    SELECT s.id,first_bind.bound_at,first_bind.login
    FROM station s LEFT JOIN LATERAL (
        SELECT b.bound_at,u.login FROM media_binding b
        JOIN binding_audit a ON a.binding_id=b.id AND a.action='Bind'
        JOIN app_user u ON u.id=a.operator_id
        WHERE b.station_id=s.id ORDER BY b.bound_at LIMIT 1
    ) first_bind ON true
)
UPDATE station s SET station_number=to_char(coalesce(r.bound_at,now()) AT TIME ZONE 'Asia/Shanghai','YYYYMMDD')
    ||'-'||coalesce(r.login,current_user)||'-'||to_char(nextval('station_serial'),'FM000000000')
FROM registered r WHERE s.id=r.id;
ALTER TABLE station ALTER COLUMN station_number SET DEFAULT
    (to_char(now() AT TIME ZONE 'Asia/Shanghai','YYYYMMDD')||'-'||current_user||'-'||to_char(nextval('station_serial'),'FM000000000'));
ALTER TABLE station ALTER COLUMN station_number SET NOT NULL;
CREATE UNIQUE INDEX station_number_unique ON station(station_number);
COMMIT;
