#!/bin/sh
# 导入离线镜像后，用一份 Compose 启动并完成初始配置。
set -eu
cd "$(dirname "$0")"

need_cmd() {
    command -v "$1" >/dev/null 2>&1 || {
        echo "缺少命令：$1"
        exit 1
    }
}

need_cmd docker
need_cmd openssl
docker compose version >/dev/null

if [ -d ./migrations ] && [ "$(ls -A ./migrations 2>/dev/null)" ]; then
    FILEEXPORT_MIGRATIONS=./migrations
else
    FILEEXPORT_MIGRATIONS="$(CDPATH= cd -- ../.. && pwd)/src/Server/Migrations"
fi
export FILEEXPORT_MIGRATIONS
export FILEEXPORT_VERSION="${FILEEXPORT_VERSION:-0.2.24}"

chmod +x start.sh postgres/init.sh
mkdir -p client certs

if [ ! -f ./fileexport-images.tar ]; then
    echo "缺少镜像包 fileexport-images.tar"
    exit 1
fi
echo "正在导入镜像：docker load -i fileexport-images.tar"
docker load -i ./fileexport-images.tar

for image in "postgres:17" "fileexport-api:${FILEEXPORT_VERSION}" "fileexport-scan:${FILEEXPORT_VERSION}"; do
    if ! docker image inspect "$image" >/dev/null 2>&1; then
        echo "docker load 之后仍缺少镜像 $image"
        exit 1
    fi
done

if [ ! -f .env ]; then
    umask 077
    hosts=$(hostname)
    for ip in $(hostname -I 2>/dev/null || true); do
        hosts="$hosts,$ip"
    done
    cat > .env <<EOF
FILEEXPORT_VERSION=$FILEEXPORT_VERSION
FILEEXPORT_MIGRATIONS=$FILEEXPORT_MIGRATIONS
POSTGRES_PASSWORD=$(openssl rand -hex 24)
FILEEXPORT_API_PASSWORD=$(openssl rand -hex 24)
FILEEXPORT_SCAN_PASSWORD=$(openssl rand -hex 24)
FILEEXPORT_PFX_PASSWORD=$(openssl rand -hex 24)
FILEEXPORT_TLS_HOSTS=$hosts
FILEEXPORT_ADMIN_PASSWORD=$(openssl rand -hex 12)
EOF
fi

# 已导入镜像后禁止再构建或拉取。
docker compose --env-file .env up -d --no-build --pull never

i=0
until docker compose --env-file .env exec -T api curl -kfsS https://127.0.0.1:7443/health/ready >/dev/null 2>&1; do
    i=$((i + 1))
    if [ "$i" -ge 90 ]; then
        echo "API 未能在预期时间内就绪。"
        docker compose --env-file .env ps
        docker compose --env-file .env logs --tail 80
        exit 1
    fi
    sleep 2
done

admin_password=$(grep '^FILEEXPORT_ADMIN_PASSWORD=' .env | cut -d= -f2-)
if ! docker compose --env-file .env exec -T postgres psql -U postgres -d fileexport -tAc "SELECT EXISTS(SELECT 1 FROM user_role WHERE role='Admin')" | grep -q t; then
    printf '%s\n' "$admin_password" | docker compose --env-file .env exec -T api /opt/file-export/server/Server provision admin admin
    echo "管理员账号 admin 已创建，口令写在 .env 的 FILEEXPORT_ADMIN_PASSWORD。"
fi

echo "管理网页：https://$(hostname):7443/"
echo "也可使用证书中的局域网 IP 访问 7443 端口。"
