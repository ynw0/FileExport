#!/bin/sh
# 首次启动时生成本机 CA 与 HTTPS 证书，再启动 API。
set -eu
certs=/certs
hosts="${FILEEXPORT_TLS_HOSTS:-DAIMA}"
if [ ! -f "$certs/server.pfx" ]; then
    mkdir -p "$certs"
    openssl req -x509 -newkey rsa:2048 -sha256 -days 730 -nodes \
        -subj "/CN=FileExport Docker CA" \
        -keyout "$certs/ca.key" -out "$certs/ca.cer"
    san=""
    oldifs=$IFS
    IFS=,
    for host in $hosts; do
        host=$(echo "$host" | tr -d ' ')
        [ -n "$host" ] || continue
        case "$host" in
            *[!0-9.]*) san="${san}DNS:${host}," ;;
            *) san="${san}IP:${host}," ;;
        esac
    done
    IFS=$oldifs
    san="${san%,}"
    openssl req -newkey rsa:2048 -sha256 -nodes -subj "/CN=FileExport" \
        -keyout "$certs/server.key" -out "$certs/server.csr"
    printf "subjectAltName=%s\nextendedKeyUsage=serverAuth\n" "$san" > "$certs/server.ext"
    openssl x509 -req -in "$certs/server.csr" -CA "$certs/ca.cer" -CAkey "$certs/ca.key" \
        -CAcreateserial -days 365 -sha256 -extfile "$certs/server.ext" -out "$certs/server.cer"
    openssl pkcs12 -export -inkey "$certs/server.key" -in "$certs/server.cer" -certfile "$certs/ca.cer" \
        -out "$certs/server.pfx" -passout "pass:${FILEEXPORT_PFX_PASSWORD}"
    chown -R fileexport:fileexport "$certs"
    chmod 640 "$certs/server.pfx" "$certs/ca.key" "$certs/server.key"
fi
# 每次启动都从证书目录恢复 CA，供客户端下载写入站点配置。
if [ -f "$certs/ca.cer" ]; then
    cp "$certs/ca.cer" /opt/file-export/FileExport-Root.cer
    chown fileexport:fileexport /opt/file-export/FileExport-Root.cer
fi
if [ -f /opt/file-export/client/client.exe ]; then
    mkdir -p /opt/file-export/server/Downloads
    cp /opt/file-export/client/client.exe /opt/file-export/server/Downloads/client.exe
    chown fileexport:fileexport /opt/file-export/server/Downloads/client.exe
fi
mkdir -p /var/lib/file-export/library
chown -R fileexport:fileexport /var/lib/file-export
exec runuser -u fileexport -- /opt/file-export/server/Server
