#!/bin/sh
# 先导入离线镜像，再按用户指定目录创建数据文件夹，写入挂载与启动参数后启动。
set -eu
cd "$(dirname "$0")"
script_dir=$(pwd)

need_cmd() {
    command -v "$1" >/dev/null 2>&1 || {
        echo "缺少命令：$1"
        exit 1
    }
}

# 读取 .env 中的一项配置。
env_get() {
    key=$1
    if [ -f .env ]; then
        grep "^${key}=" .env | tail -n 1 | cut -d= -f2- || true
    fi
}

# 写入或覆盖 .env 中的一项配置。
env_set() {
    key=$1
    value=$2
    tmp=$(mktemp)
    if [ -f .env ]; then
        grep -v "^${key}=" .env > "$tmp" || true
    fi
    printf '%s=%s\n' "$key" "$value" >> "$tmp"
    mv "$tmp" .env
}

# 交互终端下询问一项配置；非交互时直接使用默认值。
ask() {
    prompt=$1
    default=$2
    answer=""
    if [ -t 0 ]; then
        printf '%s [%s]: ' "$prompt" "$default" >&2
        read -r answer || true
    fi
    if [ -n "$answer" ]; then
        printf '%s\n' "$answer"
    else
        printf '%s\n' "$default"
    fi
}

# 把相对路径转成绝对路径，便于 Compose 绑定挂载。
abs_dir() {
    path=$1
    mkdir -p "$path"
    CDPATH= cd -- "$path" && pwd
}

usage() {
    cat <<'EOF'
用法：
  ./start.sh
  ./start.sh /指定/数据目录
  FILEEXPORT_DATA_DIR=/指定/数据目录 FILEEXPORT_HTTPS_PORT=7443 ./start.sh

启动顺序：docker load 导入镜像 → 创建数据目录 → 写入挂载与启动参数 → Compose 启动。
EOF
}

case "${1:-}" in
    -h|--help)
        usage
        exit 0
        ;;
esac

need_cmd docker
need_cmd openssl
docker compose version >/dev/null

if [ -d ./migrations ] && [ "$(ls -A ./migrations 2>/dev/null)" ]; then
    FILEEXPORT_MIGRATIONS=$script_dir/migrations
else
    FILEEXPORT_MIGRATIONS="$(CDPATH= cd -- ../.. && pwd)/src/Server/Migrations"
fi
FILEEXPORT_VERSION="${FILEEXPORT_VERSION:-0.2.25}"

chmod +x start.sh postgres/init.sh

# 1. 先导入离线镜像，后续步骤不再拉取或构建。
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

# 2. 确定数据目录：命令行 > 环境变量 > 已有 .env > 询问 > 默认 ./data
data_dir="${1:-}"
if [ -z "$data_dir" ]; then
    data_dir="${FILEEXPORT_DATA_DIR:-}"
fi
if [ -z "$data_dir" ]; then
    data_dir=$(env_get FILEEXPORT_DATA_DIR)
fi
default_data=$script_dir/data
if [ -z "$data_dir" ]; then
    data_dir=$(ask "请输入数据目录" "$default_data")
fi
case "$data_dir" in
    /*) ;;
    *) data_dir=$script_dir/$data_dir ;;
esac
data_dir=$(abs_dir "$data_dir")

# 3. 按数据目录创建挂载用文件夹。
mkdir -p \
    "$data_dir/postgres" \
    "$data_dir/library" \
    "$data_dir/certs" \
    "$data_dir/client"
if [ -f ./client/client.exe ] && [ ! -f "$data_dir/client/client.exe" ]; then
    cp ./client/client.exe "$data_dir/client/client.exe"
fi
if [ ! -f "$data_dir/client/client.exe" ]; then
    echo "缺少 Windows 客户端安装包：$data_dir/client/client.exe"
    exit 1
fi
echo "数据目录已就绪：$data_dir"
echo "  数据库：$data_dir/postgres"
echo "  文件库：$data_dir/library"
echo "  证书：$data_dir/certs"
echo "  客户端：$data_dir/client"

# 4. 配置启动参数，并写入 Compose 使用的 .env。
https_port="${FILEEXPORT_HTTPS_PORT:-}"
if [ -z "$https_port" ]; then
    https_port=$(env_get FILEEXPORT_HTTPS_PORT)
fi
if [ -z "$https_port" ]; then
    https_port=$(ask "请输入对外 HTTPS 端口" "7443")
fi
case "$https_port" in
    ''|*[!0-9]*)
        echo "HTTPS 端口必须是数字：$https_port"
        exit 1
        ;;
esac

tls_hosts="${FILEEXPORT_TLS_HOSTS:-}"
if [ -z "$tls_hosts" ]; then
    tls_hosts=$(env_get FILEEXPORT_TLS_HOSTS)
fi
if [ -z "$tls_hosts" ]; then
    tls_hosts=$(hostname)
    for ip in $(hostname -I 2>/dev/null || true); do
        tls_hosts="$tls_hosts,$ip"
    done
    tls_hosts=$(ask "请输入证书主机名和 IP，逗号分隔" "$tls_hosts")
fi

umask 077
if [ ! -f .env ]; then
    : > .env
fi

env_set FILEEXPORT_VERSION "$FILEEXPORT_VERSION"
env_set FILEEXPORT_MIGRATIONS "$FILEEXPORT_MIGRATIONS"
env_set FILEEXPORT_DATA_DIR "$data_dir"
env_set FILEEXPORT_HTTPS_PORT "$https_port"
env_set FILEEXPORT_TLS_HOSTS "$tls_hosts"

if [ -z "$(env_get POSTGRES_PASSWORD)" ]; then
    env_set POSTGRES_PASSWORD "$(openssl rand -hex 24)"
fi
if [ -z "$(env_get FILEEXPORT_API_PASSWORD)" ]; then
    env_set FILEEXPORT_API_PASSWORD "$(openssl rand -hex 24)"
fi
if [ -z "$(env_get FILEEXPORT_SCAN_PASSWORD)" ]; then
    env_set FILEEXPORT_SCAN_PASSWORD "$(openssl rand -hex 24)"
fi
if [ -z "$(env_get FILEEXPORT_PFX_PASSWORD)" ]; then
    env_set FILEEXPORT_PFX_PASSWORD "$(openssl rand -hex 24)"
fi

admin_password="${FILEEXPORT_ADMIN_PASSWORD:-}"
if [ -z "$admin_password" ]; then
    admin_password=$(env_get FILEEXPORT_ADMIN_PASSWORD)
fi
if [ -z "$admin_password" ]; then
    admin_password=$(openssl rand -hex 12)
    if [ -t 0 ]; then
        typed=$(ask "请输入管理员 admin 口令，直接回车则使用随机口令" "$admin_password")
        admin_password=$typed
    fi
fi
# 管理员口令不要求复杂度和最短长度，但不能为空，最多 256 个字符。
if [ -z "$admin_password" ] || [ "${#admin_password}" -gt 256 ]; then
    echo "管理员口令不能为空，最多 256 个字符。"
    exit 1
fi
env_set FILEEXPORT_ADMIN_PASSWORD "$admin_password"
chmod 600 .env

echo "启动参数："
echo "  数据目录：$data_dir"
echo "  HTTPS 端口：$https_port"
echo "  证书主机：$tls_hosts"
echo "  挂载：postgres、library、certs、client"

# 5. 已导入镜像后禁止再构建或拉取。
docker compose --env-file .env up -d --no-build --pull never

# 已有数据库不会再次执行首次初始化，启动时补上尚未登记的迁移。
apply_migrations() {
    docker compose --env-file .env exec -T postgres psql -U postgres -d fileexport -v ON_ERROR_STOP=1 <<'SQL'
CREATE TABLE IF NOT EXISTS schema_migration (
    filename text PRIMARY KEY,
    applied_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
SQL
    recorded=$(docker compose --env-file .env exec -T postgres psql -U postgres -d fileexport -tAc "SELECT count(*) FROM schema_migration")
    if [ "$recorded" = "0" ]; then
        # 旧库已经执行过当前包之前的迁移，只把尚未落地的新脚本留待执行。
        has_disk=$(docker compose --env-file .env exec -T postgres psql -U postgres -d fileexport -tAc "SELECT EXISTS(SELECT 1 FROM information_schema.columns WHERE table_name='export_device' AND column_name='disk_instance')")
        has_presence=$(docker compose --env-file .env exec -T postgres psql -U postgres -d fileexport -tAc "SELECT EXISTS(SELECT 1 FROM information_schema.columns WHERE table_name='app_user' AND column_name='must_change_password')")
        for file in $(ls ./migrations/*.sql | sort); do
            name=$(basename "$file")
            if [ "$name" = "017_export_disk_instance.sql" ] && [ "$has_disk" != "t" ]; then
                continue
            fi
            if [ "$name" = "018_presence_and_password.sql" ] && [ "$has_presence" != "t" ]; then
                continue
            fi
            docker compose --env-file .env exec -T postgres psql -U postgres -d fileexport -v ON_ERROR_STOP=1 \
                -c "INSERT INTO schema_migration(filename) VALUES ('$name') ON CONFLICT DO NOTHING"
        done
    fi
    for file in $(ls ./migrations/*.sql | sort); do
        name=$(basename "$file")
        applied=$(docker compose --env-file .env exec -T postgres psql -U postgres -d fileexport -tAc "SELECT EXISTS(SELECT 1 FROM schema_migration WHERE filename='$name')")
        if [ "$applied" != "t" ]; then
            echo "正在执行数据库迁移：$name"
            docker compose --env-file .env exec -T postgres psql -U postgres -d fileexport -v ON_ERROR_STOP=1 < "$file"
            docker compose --env-file .env exec -T postgres psql -U postgres -d fileexport -v ON_ERROR_STOP=1 \
                -c "INSERT INTO schema_migration(filename) VALUES ('$name')"
        fi
    done
}
i=0
until docker compose --env-file .env exec -T postgres pg_isready -U postgres >/dev/null 2>&1; do
    i=$((i + 1))
    if [ "$i" -ge 60 ]; then
        echo "数据库未能在预期时间内就绪。"
        docker compose --env-file .env ps
        exit 1
    fi
    sleep 2
done
apply_migrations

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

admin_password=$(env_get FILEEXPORT_ADMIN_PASSWORD)
if ! docker compose --env-file .env exec -T postgres psql -U postgres -d fileexport -tAc "SELECT EXISTS(SELECT 1 FROM user_role WHERE role='Admin')" | grep -q t; then
    printf '%s\n' "$admin_password" | docker compose --env-file .env exec -T api /opt/file-export/server/Server provision admin admin
    echo "管理员账号 admin 已创建，口令写在 .env 的 FILEEXPORT_ADMIN_PASSWORD。"
fi

echo "管理网页：https://$(hostname):${https_port}/"
echo "也可使用证书中的局域网 IP 访问 ${https_port} 端口。"
