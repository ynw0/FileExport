#!/bin/sh
# 生成口令后用一份 Compose 启动三个容器，并初始化管理员。
set -eu
cd "$(dirname "$0")"
if [ ! -f .env ]; then
    umask 077
    hosts=$(hostname)
    for ip in $(hostname -I 2>/dev/null || true); do
        hosts="$hosts,$ip"
    done
    cat > .env <<EOF
POSTGRES_PASSWORD=$(openssl rand -hex 24)
FILEEXPORT_API_PASSWORD=$(openssl rand -hex 24)
FILEEXPORT_SCAN_PASSWORD=$(openssl rand -hex 24)
FILEEXPORT_PFX_PASSWORD=$(openssl rand -hex 24)
FILEEXPORT_TLS_HOSTS=$hosts
FILEEXPORT_ADMIN_PASSWORD=$(openssl rand -hex 12)
EOF
fi
mkdir -p client certs
chmod +x start.sh api/entrypoint.sh scan/entrypoint.sh postgres/init.sh
docker compose up -d --build
i=0
until docker compose exec -T api curl -kfsS https://127.0.0.1:7443/health/ready >/dev/null 2>&1; do
    i=$((i + 1))
    if [ "$i" -ge 60 ]; then
        echo "API 未能在预期时间内就绪。"
        docker compose ps
        exit 1
    fi
    sleep 2
done
admin_password=$(grep '^FILEEXPORT_ADMIN_PASSWORD=' .env | cut -d= -f2-)
if ! docker compose exec -T postgres psql -U postgres -d fileexport -tAc "SELECT EXISTS(SELECT 1 FROM user_role WHERE role='Admin')" | grep -q t; then
    printf '%s\n' "$admin_password" | docker compose exec -T api /opt/file-export/server/Server provision admin admin
    echo "管理员账号 admin 已创建，口令写在 deploy/docker/.env 的 FILEEXPORT_ADMIN_PASSWORD。"
fi
echo "管理网页：https://$(hostname):7443/"
