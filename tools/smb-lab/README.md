# SMB（Server Message Block，服务器消息块，Windows 的文件共享协议） 实验环境

阶段 0 需要在**两种 SMB 服务端实现**上实测能力（`docs/v3-NAS与本地文件系统适配层.md` §10）。
Windows 自带的 SMB 服务端（`\\localhost\E$`）算一种，第二种用 WSL（Windows Subsystem for Linux，适用于 Linux 的 Windows 子系统） 里的 Samba。

## 一、启动 Samba 服务端

```bash
wsl -d Ubuntu -u root -- bash tools/smb-lab/setup-wsl-samba.sh
```

脚本会：按发行版代号匹配 apt 源 → 安装 samba → 建 `filesync` 共享与 `probeuser` 用户 → 启动 `smbd`（监听 445）。
输出里的 `\\\\<IP>\\filesync` 就是共享的 UNC（Universal Naming Convention，通用命名约定，即「服务器/共享」形式的网络路径） 路径。

## 二、Windows 侧映射共享

```powershell
powershell -ExecutionPolicy Bypass -File tools/smb-lab/map-share.ps1 -Server <IP>
```

## 三、跑探测与回归用例

```bash
# 探测（报告写到 artifacts/）
dotnet run --project tools/FileSync.Experiments -- endpoint --unc-server <IP> --unc-share filesync --out artifacts/probe-smb-samba.md

# SMB 回归用例（未设置环境变量时整体跳过）
export FILESYNC_PROBE_SMB_ROOT='\\<IP>\filesync'
dotnet test
```

## 四、清理

```bash
wsl -d Ubuntu -u root -- bash -c "pkill -x smbd; rm -f /etc/samba/smb.conf /etc/apt/sources.list.d/filesync-samba.list"
```

## 说明

- WSL 的 IP 在每次 WSL 重启后可能变化，重新跑第一步拿新的 IP。
- 该环境只用于能力探测。真实 NAS（Network Attached Storage，网络附加存储） 硬件不在本机，NAS 侧结论仍需在有设备时复测，
  探测入口与用例完全复用，不需要改动代码。
