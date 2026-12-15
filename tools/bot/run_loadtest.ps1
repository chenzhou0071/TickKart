# Task 14 压测启动与资源采样：N 房 × M bot 跑指定秒数，同时采样 skynet 进程 CPU/RSS（top）与 ss -s。
# 用法（默认 10 房 × 4 bot × 600s）：
#   powershell -ExecutionPolicy Bypass -File tools\bot\run_loadtest.ps1
# 可选参数：-Rooms 10 -BotsPerRoom 4 -Seconds 600 -HostAddr <WSL IP> -UdpHost <WSL IP>
#           -TcpPort 9001 -ProgressSec 10 -SampleSec 15 -OutDir runtime-data\logs -Tag t14_loadtest
#           -Distro Ubuntu -WslUser <wsl-user>（默认用该发行版默认用户）
# 前置：WSL 内 skynet 服务端已启动；tools\bot\build\tickkart_loadtest.exe 已构建。
param(
    [int]$Rooms = 10,
    [int]$BotsPerRoom = 4,
    [int]$Seconds = 600,
    [int]$TcpPort = 9001,
    [string]$HostAddr = "",
    [string]$UdpHost = "",
    [int]$ProgressSec = 10,
    [int]$SampleSec = 15,
    [string]$OutDir = "runtime-data\logs",
    [string]$Tag = "t14_loadtest",
    [string]$LoadtestExe = "tools\bot\build\tickkart_loadtest.exe",
    [string]$Distro = "Ubuntu",
    [string]$WslUser = ""
)
$ErrorActionPreference = "Stop"
$Root = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
Set-Location $Root
if (-not $UdpHost) { $UdpHost = $HostAddr }

# 通过 base64 传 bash 脚本，避开 PowerShell -> wsl.exe 的多层引号/变量转义问题
function Invoke-WslBash([string]$Script) {
    $Script = $Script -replace "`r`n", "`n"   # 统一 LF，避免 CRLF 破坏 bash 语法
    $b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($Script))
    $oldEap = $ErrorActionPreference
    $ErrorActionPreference = "Continue"   # PS5.1 下 wsl 的 stderr 警告会变成终止错误，这里局部降级并丢弃 stderr
    try {
        $wslArgs = @("-d", $Distro)
        if ($WslUser) { $wslArgs += @("-u", $WslUser) }
        $wslArgs += @("bash", "-lc", "echo $b64 | base64 -d | bash")
        $out = & wsl @wslArgs 2>$null
    } finally {
        $ErrorActionPreference = $oldEap
    }
    return $out
}

if (-not (Test-Path $LoadtestExe)) {
    throw "loadtest exe not found: $LoadtestExe (先运行 cmake --build tools\bot\build)"
}
if (-not (Test-Path $OutDir)) { New-Item -ItemType Directory -Force -Path $OutDir | Out-Null }

if (-not $HostAddr) {
    $ipScript = @'
hostname -I | awk '{print $1}'
'@
    $iplines = Invoke-WslBash $ipScript
    $HostAddr = (($iplines | Where-Object { $_ -match '^\d+\.\d+\.\d+\.\d+$' }) | Select-Object -First 1)
    if (-not $HostAddr) { throw "failed to detect WSL IP; pass -HostAddr" }
}
if (-not $UdpHost) { $UdpHost = $HostAddr }

$pidLines = Invoke-WslBash "pgrep -x skynet | head -n 1"
$skynetPid = (($pidLines | Where-Object { $_ -match '^\d+$' }) | Select-Object -First 1)
if (-not $skynetPid) { throw "skynet process not found in WSL ($Distro); start the server first" }

# 采样脚本：top 第二次快照取瞬时 %CPU/RES(KiB)，并输出 ss -s 汇总
$sampleScript = @'
pid=$(pgrep -x skynet | head -n 1)
if [ -z "$pid" ]; then echo "NOSKYNET"; exit 0; fi
top -b -n 2 -d 1 -p "$pid" | awk '$1 ~ /^[0-9]+$/ && $NF == "skynet" {print $1, $6, $9}' | tail -n 1
echo "---SS---"
ss -s
'@

$logPath = Join-Path $Root (Join-Path $OutDir "$Tag.log")
$errPath = Join-Path $Root (Join-Path $OutDir "$Tag.err.log")
$csvPath = Join-Path $Root (Join-Path $OutDir "$Tag.samples.csv")
$exePath = if ([IO.Path]::IsPathRooted($LoadtestExe)) { $LoadtestExe } else { Join-Path $Root $LoadtestExe }
$csvHeader = "time,elapsed_s,pid,cpu_pct,res_kb,tcp_estab,udp_total,sockets_total"
Set-Content -Path $csvPath -Value $csvHeader -Encoding ASCII

$ltArgs = @(
    "--host", $HostAddr, "--udp-host", $UdpHost, "--tcp-port", "$TcpPort",
    "--rooms", "$Rooms", "--bots-per-room", "$BotsPerRoom", "--seconds", "$Seconds",
    "--progress", "$ProgressSec"
)
$argLine = ($ltArgs | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }) -join ' '
Write-Host ("RUN_LOADTEST_START rooms={0} bots_per_room={1} seconds={2} host={3} udp_host={4} skynet_pid={5}" -f `
    $Rooms, $BotsPerRoom, $Seconds, $HostAddr, $UdpHost, $skynetPid)
# 用 .NET Process（ReadToEndAsync 持续排空管道，退出码可靠；PS5.1 Start-Process -PassThru 的 ExitCode 常为空）
$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $exePath
$psi.Arguments = $argLine
$psi.WorkingDirectory = $Root
$psi.UseShellExecute = $false
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.CreateNoWindow = $true
$proc = [System.Diagnostics.Process]::Start($psi)
$outTask = $proc.StandardOutput.ReadToEndAsync()
$errTask = $proc.StandardError.ReadToEndAsync()

$t0 = Get-Date
$nextSample = 0.0
$samples = 0
$cpuSum = 0.0
$cpuMax = 0.0
$resMax = 0
$tcpMax = 0
$udpMax = 0
$sockMax = 0

while ($true) {
    $proc.Refresh()
    if ($proc.HasExited) { break }
    $el = ((Get-Date) - $t0).TotalSeconds
    if ($el -ge $nextSample) {
        $out = @(Invoke-WslBash $sampleScript)
        $cpu = -1.0; $res = 0; $tcpEstab = 0; $udpTotal = 0; $sockTotal = 0
        $ssIdx = [Array]::IndexOf($out, "---SS---")
        $topLine = if ($ssIdx -ge 0) { $out[0..($ssIdx - 1)] } else { $out }
        foreach ($ln in $topLine) {
            $f = ($ln -as [string]).Trim() -split '\s+'
            if ($f.Count -ge 3 -and $f[0] -match '^\d+$' -and $f[2] -match '^[\d.]+$') {
                $res = [int]$f[1]
                $cpu = [double]$f[2]
            }
        }
        if ($ssIdx -ge 0 -and ($ssIdx + 1) -lt $out.Count) {
            $ssText = ($out[($ssIdx + 1)..($out.Count - 1)]) -join "`n"
            $m1 = [regex]::Match($ssText, "TCP:\s*\d+\s*\(estab\s+(\d+)")
            if ($m1.Success) { $tcpEstab = [int]$m1.Groups[1].Value }
            $m2 = [regex]::Match($ssText, "(?m)^UDP\s+(\d+)")
            if ($m2.Success) { $udpTotal = [int]$m2.Groups[1].Value }
            $m3 = [regex]::Match($ssText, "(?m)^Total:\s*(\d+)")
            if ($m3.Success) { $sockTotal = [int]$m3.Groups[1].Value }
        }
        $line = "{0},{1:F1},{2},{3:F1},{4},{5},{6},{7}" -f (Get-Date -Format "HH:mm:ss"), $el, $skynetPid, $cpu, $res, $tcpEstab, $udpTotal, $sockTotal
        Add-Content -Path $csvPath -Value $line -Encoding ASCII
        $samples++
        if ($cpu -ge 0) { $cpuSum += $cpu; if ($cpu -gt $cpuMax) { $cpuMax = $cpu } }
        if ($res -gt $resMax) { $resMax = $res }
        if ($tcpEstab -gt $tcpMax) { $tcpMax = $tcpEstab }
        if ($udpTotal -gt $udpMax) { $udpMax = $udpTotal }
        if ($sockTotal -gt $sockMax) { $sockMax = $sockTotal }
        Write-Host ("SAMPLE t={0:F1}s cpu={1:F1}% res={2}KB tcp_estab={3} udp={4} total={5}" -f $el, $cpu, $res, $tcpEstab, $udpTotal, $sockTotal)
        $nextSample = $el + $SampleSec
    }
    Start-Sleep -Milliseconds 500
}
$proc.WaitForExit()
$exitCode = $proc.ExitCode
$totalEl = ((Get-Date) - $t0).TotalSeconds
[IO.File]::WriteAllText($logPath, $outTask.Result, (New-Object System.Text.UTF8Encoding($false)))
[IO.File]::WriteAllText($errPath, $errTask.Result, (New-Object System.Text.UTF8Encoding($false)))

$doneLine = ""
$failLines = @()
if (Test-Path $logPath) {
    $doneLine = (Select-String -Path $logPath -Pattern "^LOADTEST_DONE " | Select-Object -Last 1).Line
    $failLines = @(Select-String -Path $logPath -Pattern "^LOADTEST_FAIL " | ForEach-Object { $_.Line })
}
$cpuAvg = if ($samples -gt 0) { $cpuSum / $samples } else { 0 }
Write-Host ("LOADTEST_SUMMARY samples={0} cpu_avg={1:F1}% cpu_max={2:F1}% res_max_kb={3} res_max_mb={4:F1} tcp_estab_max={5} udp_max={6} sockets_max={7}" -f `
    $samples, $cpuAvg, $cpuMax, $resMax, ($resMax / 1024.0), $tcpMax, $udpMax, $sockMax)
if ($doneLine) { Write-Host $doneLine } else { Write-Host "LOADTEST_DONE line missing (see $logPath)" }
foreach ($fl in $failLines) { Write-Host $fl }
Write-Host ("RUN_LOADTEST_EXIT exit={0} elapsed={1:F1}s log={2} csv={3}" -f $exitCode, $totalEl, $logPath, $csvPath)
if ($exitCode -ne 0 -and -not $doneLine) { exit 1 }
exit $exitCode
