#!/bin/sh
# 检测进程与 API 共用文件库。
set -eu
mkdir -p /var/lib/file-export/library
exec /opt/file-export/server/Server scan
