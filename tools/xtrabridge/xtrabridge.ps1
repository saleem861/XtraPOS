# XtraBridge dispatcher (Windows PowerShell 5.1). Keep this file ASCII.
# Started hidden by the scheduled task "XtraBridge" at logon (and re-checked every 5 minutes).
# Watches C:\XtraBridge\queue\in for <id>.json requests and runs each one in its own hidden xb-job.ps1 process.
# No network port is opened. Only files in the queue folders are used.

. (Join-Path $PSScriptRoot 'xb-common.ps1')
$ErrorActionPreference = 'Continue'

# One dispatcher per Windows user.
$created = $false
try { $mutex = [System.Threading.Mutex]::new($true, 'Local\XtraBridgeDispatcher', [ref]$created) }
catch { Add-XbAudit ('DISPATCHER START FAILED ' + $_.Exception.Message); exit 1 }
if (-not $created) { exit 0 }

foreach ($d in @($script:XbIn, $script:XbWork, $script:XbOut, $script:XbDone, $script:XbLogs)) {
    if (-not (Test-Path -LiteralPath $d)) { New-Item -ItemType Directory -Path $d -Force | Out-Null }
}

$jobScript = Join-Path $PSScriptRoot 'xb-job.ps1'
$running = @{}   # id -> @{ Proc; Job }
$version = '1.1'

# Requests left in work\ by a crash or restart are reported as interrupted.
Get-ChildItem -LiteralPath $script:XbWork -Filter '*.json' -File -ErrorAction SilentlyContinue | ForEach-Object {
    $id = $_.BaseName
    $o = [ordered]@{ id = $id; state = 'interrupted'; updated = (Get-Date).ToString('s'); summary = 'XtraBridge restarted while this request was running. Check the result file and send it again if needed.' }
    Write-XbUtf8 (Join-Path $script:XbOut "$id.status.json") ($o | ConvertTo-Json)
    Move-Item -LiteralPath $_.FullName -Destination (Join-Path $script:XbDone $_.Name) -Force
    Add-XbAudit "$id INTERRUPTED (dispatcher restart)"
}
Add-XbAudit "DISPATCHER START v$version pid=$PID user=$env:USERNAME pc=$env:COMPUTERNAME"

function Reject([System.IO.FileInfo]$f, [string]$id, [string]$why) {
    $o = [ordered]@{ id = $id; state = 'rejected'; updated = (Get-Date).ToString('s'); summary = $why }
    Write-XbUtf8 (Join-Path $script:XbOut "$id.status.json") ($o | ConvertTo-Json)
    Write-XbUtf8 (Join-Path $script:XbOut "$id.txt") "REJECTED: $why"
    try { Move-Item -LiteralPath $f.FullName -Destination (Join-Path $script:XbDone $f.Name) -Force } catch {}
    Add-XbAudit "$id REJECTED $why"
}

$lastHeartbeat = [datetime]::MinValue
while ($true) {
    try {
        $cfg = Get-XbConfig
        $max = [int]$cfg.MaxParallel; if ($max -lt 1) { $max = 1 }

        foreach ($k in @($running.Keys)) { if ($running[$k].Proc.HasExited) { $running.Remove($k) } }

        $files = Get-ChildItem -LiteralPath $script:XbIn -Filter '*.json' -File -ErrorAction SilentlyContinue | Sort-Object LastWriteTime
        foreach ($f in $files) {
            if ($running.Count -ge $max) { break }
            $id = $f.BaseName
            if ($id -notmatch '^[A-Za-z0-9_-]{1,80}$') { Reject $f ($id -replace '[^A-Za-z0-9_-]', '_') 'id (file name) must be letters, digits, - or _ only'; continue }
            # Wait until the file is complete (written at least 1 s ago and parses).
            if (((Get-Date) - $f.LastWriteTime).TotalSeconds -lt 1) { continue }
            try { $req = [System.IO.File]::ReadAllText($f.FullName, [Text.Encoding]::UTF8) | ConvertFrom-Json }
            catch {
                if (((Get-Date) - $f.LastWriteTime).TotalSeconds -gt 15) { Reject $f $id ('not valid JSON: ' + $_.Exception.Message) }
                continue
            }
            $job = [string]$req.job
            if ($job -eq 'deploy' -and @($running.Values | Where-Object { $_.Job -eq 'deploy' }).Count -gt 0) { continue }
            if (Test-Path -LiteralPath (Join-Path $script:XbWork $f.Name)) { Reject $f $id 'a request with this id is already running'; continue }
            $workPath = Join-Path $script:XbWork $f.Name
            Move-Item -LiteralPath $f.FullName -Destination $workPath -Force

            $psi = New-Object System.Diagnostics.ProcessStartInfo
            $psi.FileName = 'powershell.exe'
            $psi.Arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$jobScript`" -RequestPath `"$workPath`""
            $psi.UseShellExecute = $false
            $psi.CreateNoWindow = $true
            $p = [System.Diagnostics.Process]::Start($psi)
            $running[$id] = @{ Proc = $p; Job = $job }
            Add-XbAudit "$id START job=$job pid=$($p.Id)"
        }

        if (((Get-Date) - $lastHeartbeat).TotalSeconds -ge 10) {
            $hb = [ordered]@{
                alive = $true; version = $version; pid = $PID; pc = $env:COMPUTERNAME; user = $env:USERNAME
                time = (Get-Date).ToString('s'); running = @($running.Keys); waiting = @($files | ForEach-Object { $_.BaseName })
                targets = @($script:XbTargets.Keys | Sort-Object); deployRepo = [string]$cfg.DeployRepo
            }
            Write-XbUtf8 (Join-Path $script:XbOut '_heartbeat.json') ($hb | ConvertTo-Json)
            $lastHeartbeat = Get-Date
        }

        # Keep out\ and done\ small: results older than 14 days are removed (the audit log keeps the history).
        if ((Get-Date).Minute -eq 0 -and (Get-Date).Second -lt 3) {
            $cut = (Get-Date).AddDays(-14)
            Get-ChildItem -LiteralPath $script:XbOut, $script:XbDone -File -ErrorAction SilentlyContinue |
                Where-Object { $_.Name -ne '_heartbeat.json' -and $_.LastWriteTime -lt $cut } |
                Remove-Item -Force -ErrorAction SilentlyContinue
        }
    }
    catch { Add-XbAudit ('DISPATCHER ERROR ' + $_.Exception.Message) }
    Start-Sleep -Seconds 2
}
