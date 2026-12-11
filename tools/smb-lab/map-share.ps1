param(
    [Parameter(Mandatory = $true)][string]$Server,
    [string]$Share = 'filesync',
    [string]$User = 'probeuser',
    [string]$Password = 'probe-pass-123'
)

# 在 Windows 侧映射 WSL 里的 Samba 共享，并把凭据交给 SMB 重定向器。
# cmdkey 保存的凭据会被重定向器用于 UNC 认证，避免每次手动输入密码。

cmdkey /add:$Server /user:$User /pass:$Password | Out-Null

$unc = '\\' + $Server + '\' + $Share
net use $unc /persistent:no 2>&1 | Out-String | Write-Output

if (-not (Test-Path $unc)) {
    Write-Error "映射失败: $unc 不可访问"
    exit 1
}

Write-Output "UNC=$unc"
Write-Output "FILESYNC_PROBE_SMB_ROOT=$unc"
