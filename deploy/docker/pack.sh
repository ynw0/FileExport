#!/bin/sh
# 构建三个镜像并打成可 docker load 的离线压缩包。
set -eu
cd "$(dirname "$0")"
repo=$(CDPATH= cd -- ../.. && pwd)
version="${FILEEXPORT_VERSION:-0.2.24}"
out_dir="${1:-$repo/temp/dist/docker}"
stage="$out_dir/FileExport-docker-$version"
archive="$out_dir/FileExport-docker-$version.tar.gz"
dummy_env=$(mktemp)

need_cmd() {
    command -v "$1" >/dev/null 2>&1 || {
        echo "缺少命令：$1"
        exit 1
    }
}

need_cmd docker
need_cmd tar
docker compose version >/dev/null

cleanup() { rm -f "$dummy_env"; }
trap cleanup EXIT

cat > "$dummy_env" <<EOF
FILEEXPORT_VERSION=$version
FILEEXPORT_MIGRATIONS=$repo/src/Server/Migrations
POSTGRES_PASSWORD=pack
FILEEXPORT_API_PASSWORD=pack
FILEEXPORT_SCAN_PASSWORD=pack
FILEEXPORT_PFX_PASSWORD=pack
FILEEXPORT_TLS_HOSTS=localhost
FILEEXPORT_DATA_DIR=/tmp/fileexport-pack-data
FILEEXPORT_HTTPS_PORT=7443
EOF

export BUILDX_NO_DEFAULT_ATTESTATIONS=1
export DOCKER_BUILDKIT=1

echo "正在拉取 PostgreSQL 17 镜像…"
docker pull postgres:17

echo "正在构建 API 与检测镜像…"
docker compose --env-file "$dummy_env" build api scan

rm -rf "$stage"
mkdir -p "$stage/postgres" "$stage/migrations" "$stage/client"

echo "正在导出镜像…"
docker save -o "$stage/fileexport-images.tar" \
    "postgres:17" \
    "fileexport-api:${version}" \
    "fileexport-scan:${version}"

cp docker-compose.offline.yml "$stage/docker-compose.yml"
cp start.sh seccomp-chromium.json "$stage/"
cp postgres/init.sh "$stage/postgres/"
cp -a "$repo/src/Server/Migrations/." "$stage/migrations/"
if [ ! -f client/client.exe ]; then
    echo "缺少 Windows 客户端安装包 deploy/docker/client/client.exe"
    exit 1
fi
cp client/client.exe "$stage/client/client.exe"
chmod +x "$stage/start.sh" "$stage/postgres/init.sh"

mkdir -p "$out_dir"
rm -f "$archive"
tar -C "$out_dir" -czf "$archive" "FileExport-docker-$version"
echo "离线包已生成：$archive"
ls -lh "$archive" "$stage/fileexport-images.tar"
