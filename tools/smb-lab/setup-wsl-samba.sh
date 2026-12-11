#!/usr/bin/env bash
# 在 WSL 发行版内启动一个 Samba 服务端，作为阶段 0 的第二种 SMB 服务端实现。
#
# 用法（Windows 侧）：
#   wsl -d Ubuntu -u root -- bash tools/smb-lab/setup-wsl-samba.sh [用户名] [密码]
#
# 说明：
#   - 必须以 root 运行，smbd 需要绑定 445 端口；Windows 侧用 `wsl -u root` 无需密码。
#   - WSL 的 apt 源可能与发行版代号不一致（源码指向 noble、发行版却是 jammy）。
#     直接 `apt-get install samba` 会装到需要更高 glibc 的版本，导致 smbd 起不来。
#     因此这里按 /etc/os-release 的代号建立匹配的软件源再安装。

set -euo pipefail

SMB_USER="${1:-probeuser}"
SMB_PASS="${2:-probe-pass-123}"
SHARE_NAME="${SHARE_NAME:-filesync}"
SHARE_PATH="${SHARE_PATH:-/srv/filesync-share}"
MIRROR="${MIRROR:-https://mirrors.tuna.tsinghua.edu.cn/ubuntu}"

CODENAME="$(. /etc/os-release && echo "$VERSION_CODENAME")"
if [ -z "$CODENAME" ]; then
    echo "无法从 /etc/os-release 解析发行版代号" >&2
    exit 1
fi

echo "==> 发行版代号: $CODENAME"

cat > /etc/apt/sources.list.d/filesync-samba.list <<LIST
deb [trusted=yes] $MIRROR $CODENAME main universe
deb [trusted=yes] $MIRROR $CODENAME-updates main universe
deb [trusted=yes] $MIRROR $CODENAME-security main universe
LIST

export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -y --no-install-recommends samba samba-common-bin

if ! id "$SMB_USER" >/dev/null 2>&1; then
    useradd -M -s /usr/sbin/nologin "$SMB_USER"
fi

mkdir -p "$SHARE_PATH" /var/lib/samba/private /var/lib/samba/state /var/lib/samba/cache \
         /var/lib/samba/lock /var/run/samba /var/log/samba
chmod 0777 "$SHARE_PATH"

cat > /etc/samba/smb.conf <<CONF
[global]
   workgroup = WORKGROUP
   server string = FileSync Probe Samba
   server role = standalone server
   security = user
   map to guest = never
   smb ports = 445
   disable netbios = yes
   client min protocol = SMB2
   server min protocol = SMB2
   log file = /var/log/samba/log.%m
   log level = 1
   pid directory = /var/run/samba
   state directory = /var/lib/samba/state
   cache directory = /var/lib/samba/cache
   lock directory = /var/lib/samba/lock
   private dir = /var/lib/samba/private
   max log size = 0

[$SHARE_NAME]
   path = $SHARE_PATH
   browseable = yes
   read only = no
   guest ok = no
   valid users = $SMB_USER
   create mask = 0644
   directory mask = 0755
CONF

printf '%s\n%s\n' "$SMB_PASS" "$SMB_PASS" | smbpasswd -a -s "$SMB_USER"

pkill -x smbd >/dev/null 2>&1 || true
# 等待端口释放，避免刚被 kill 的实例仍占用 445 导致新实例 open_sockets_smbd 失败。
for _ in $(seq 1 20); do
    ss -tln 2>/dev/null | grep -q ':445 ' || break
    sleep 0.2
done
/usr/sbin/smbd -D
sleep 1
ss -tln 2>/dev/null | grep -q ':445 ' || { echo "smbd 启动失败，见 /var/log/samba/log.smbd" >&2; exit 1; }

IP="$(hostname -I | awk '{print $1}')"
echo "==> Samba 已启动"
echo "==> 共享名: $SHARE_NAME   UNC: \\\\${IP}\\$SHARE_NAME"
echo "==> 用户名: $SMB_USER"
echo "==> 请在 Windows 侧执行 tools/smb-lab/map-share.ps1 完成凭据映射。"
