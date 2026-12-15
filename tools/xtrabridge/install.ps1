# XtraBridge installer for any Windows PC of the owner (Windows PowerShell 5.1).
# Run it by double-clicking Install-XtraBridge.cmd. Safe to run again (updates the scripts, keeps settings and logins).
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch {}
$Host.UI.RawUI.WindowTitle = 'XtraBridge setup'
$src = $PSScriptRoot

function Say([string]$t, [string]$c = 'Gray') { Write-Host $t -ForegroundColor $c }
function Ok([string]$t) { Write-Host ("  OK  " + $t) -ForegroundColor Green }
function Bad([string]$t) { Write-Host ("  !!  " + $t) -ForegroundColor Red }

Say '==== XtraBridge setup ====' Yellow
Say "PC: $env:COMPUTERNAME   Windows user: $env:USERNAME"
Say ''

# 1) Files
. (Join-Path $src 'xb-common.ps1')
$ErrorActionPreference = 'Stop'
$bin = Join-Path $script:XbRoot 'bin'
foreach ($d in @($script:XbRoot, $bin, $script:XbQueue, $script:XbIn, $script:XbWork, $script:XbOut, $script:XbDone, $script:XbLogs)) {
    if (-not (Test-Path -LiteralPath $d)) { New-Item -ItemType Directory -Path $d -Force | Out-Null }
}
# Only this Windows user (plus SYSTEM and Administrators) can read the queue, results and logs.
# Set on the root only; everything inside inherits it (setup 1.0 used /T, which left files with no access at all).
$me = "$env:USERDOMAIN\$env:USERNAME"
& icacls.exe $script:XbRoot /inheritance:r /grant:r "${me}:(OI)(CI)F" "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" /Q | Out-Null
& icacls.exe (Join-Path $script:XbRoot '*') /reset /T /C /Q | Out-Null
Ok "folder $($script:XbRoot) restricted to $me"
# Stop a running copy before replacing its scripts.
Get-ScheduledTask -TaskName 'XtraBridge' -ErrorAction SilentlyContinue | Stop-ScheduledTask -ErrorAction SilentlyContinue
Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -like '*XtraBridge\bin\xtrabridge.ps1*' } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
foreach ($f in @('xb-common.ps1', 'xb-job.ps1', 'xtrabridge.ps1', 'uninstall.ps1', 'Uninstall-XtraBridge.cmd', 'README.md')) {
    Copy-Item -LiteralPath (Join-Path $src $f) -Destination (Join-Path $bin $f) -Force
}
Ok "scripts copied to $bin"


# 2) Settings
$cfg = Get-XbConfig
$sshCfg = Join-Path $env:USERPROFILE '.ssh\config'
if (-not (Test-Path -LiteralPath $script:XbConfigPath)) {
    if ((Test-Path -LiteralPath $sshCfg) -and (Select-String -LiteralPath $sshCfg -Pattern '^\s*Host\s+.*\bxtrapos\b' -Quiet)) { $cfg.SshHost = 'xtrapos' }
    $targets = [ordered]@{}
    foreach ($k in ($script:XbTargets.Keys | Sort-Object)) { $targets[$k] = $script:XbTargets[$k] }
    $cfg.Targets = $targets
    Write-XbUtf8 $script:XbConfigPath ($cfg | ConvertTo-Json -Depth 5)
    Ok "settings created: $($script:XbConfigPath)"
} else { Ok "settings kept: $($script:XbConfigPath)" }
$cfg = Get-XbConfig

# 3) SQL logins (asked only if not saved yet; saved DPAPI-encrypted for this Windows user)
Say ''
Say '--- SQL logins ---' Cyan
foreach ($k in ($script:XbTargets.Keys | Sort-Object)) {
    $t = $script:XbTargets[$k]
    $file = Join-Path $script:XbCredDir "$($t.CredKey).cred.xml"
    while ($true) {
        if (Test-Path -LiteralPath $file) {
            try { $r = Invoke-XbSql $k '' 'read' 'SELECT SUSER_SNAME()' 30 } catch { $r = @{ Ok = $false; Text = 'ERROR: ' + $_.Exception.Message } }
            if ($r.Ok) { Ok "$k ($($t.Server) / $($t.Database)) connects with the saved login"; break }
            Bad "$k saved login failed: $(($r.Text -split "`n" | Where-Object { $_ -like 'ERROR*' }) -join ' ')"
            $ans = Read-Host "  Type a new login for $k? (y = yes, Enter = skip)"
            if ($ans -ne 'y') { break }
        }
        Say "  $k  $($t.Server)  database $($t.Database)"
        $user = Read-Host '  SQL login (Enter = skip this server)'
        if ([string]::IsNullOrWhiteSpace($user)) { Bad "$k skipped: requests for $k will fail until you run setup again"; break }
        $pw = Read-Host '  Password' -AsSecureString
        if (-not (Test-Path -LiteralPath $script:XbCredDir)) { New-Item -ItemType Directory -Path $script:XbCredDir -Force | Out-Null }
        (New-Object System.Management.Automation.PSCredential($user, $pw)) | Export-Clixml -LiteralPath $file
    }
}

# 4) SSH to the app server
Say ''
Say '--- SSH to the app server ---' Cyan
function Test-Ssh {
    $a = @('-o', 'BatchMode=yes', '-o', 'ConnectTimeout=15', '-o', 'StrictHostKeyChecking=accept-new')
    if ($cfg.SshKey) { $a += @('-i', [string]$cfg.SshKey, '-o', 'IdentitiesOnly=yes') }
    $out = & ssh.exe @a $cfg.SshHost 'echo XB_OK' 2>&1 | Out-String
    return ($out -match 'XB_OK')
}
if (Test-Ssh) { Ok "ssh $($cfg.SshHost) works without a password" }
else {
    Bad "ssh $($cfg.SshHost) needs a key on this PC."
    $ans = Read-Host '  Create a key for this PC and add it to the server now? You type the server password once. (y/n)'
    if ($ans -eq 'y') {
        $key = Join-Path $env:USERPROFILE '.ssh\xtrabridge_ed25519'
        if (-not (Test-Path -LiteralPath (Join-Path $env:USERPROFILE '.ssh'))) { New-Item -ItemType Directory -Path (Join-Path $env:USERPROFILE '.ssh') | Out-Null }
        if (-not (Test-Path -LiteralPath $key)) { & ssh-keygen.exe -q -t ed25519 -N '""' -C "xtrabridge-$env:COMPUTERNAME" -f $key }
        $hostOnly = [string]$cfg.SshHost
        if ($hostOnly -notmatch '@') { $hostOnly = 'administrator@69.197.178.239'; $cfg.SshHost = $hostOnly }
        Get-Content -LiteralPath "$key.pub" | & ssh.exe -o StrictHostKeyChecking=accept-new $hostOnly 'umask 077; mkdir -p ~/.ssh; cat >> ~/.ssh/authorized_keys'
        $cfg.SshKey = $key
        $j = Get-Content -LiteralPath $script:XbConfigPath -Raw | ConvertFrom-Json
        $j | Add-Member -NotePropertyName SshKey -NotePropertyValue $key -Force
        $j | Add-Member -NotePropertyName SshHost -NotePropertyValue $hostOnly -Force
        Write-XbUtf8 $script:XbConfigPath ($j | ConvertTo-Json -Depth 5)
        if (Test-Ssh) { Ok 'ssh works now' } else { Bad 'ssh still fails; ssh requests will fail on this PC' }
    }
}

# 5) Deploy clone + deploy key
Say ''
Say '--- Deploy ---' Cyan
$repo = [string]$cfg.DeployRepo
if (Test-Path -LiteralPath (Join-Path $repo '.git')) { Ok "deploy clone found: $repo" }
else {
    $ans = Read-Host "  No deploy clone at $repo. Clone it now from GitHub? (y/n)"
    if ($ans -eq 'y') {
        & git.exe clone $cfg.RepoUrl $repo
        if (Test-Path -LiteralPath (Join-Path $repo '.git')) { Ok "cloned to $repo" } else { Bad 'clone failed (is git installed and signed in to GitHub?)' }
    }
}
$deployKey = if ($env:XTRAPOS_DEPLOY_KEY) { $env:XTRAPOS_DEPLOY_KEY } else { Join-Path $env:USERPROFILE '.ssh\xtrapos_staging_deploy' }
if (Test-Path -LiteralPath $deployKey) { Ok "deploy key found: $deployKey" } else { Bad "no deploy key at $deployKey : deploy requests will stop at the publish step on this PC" }
if (Test-Path -LiteralPath 'C:\Program Files\Git\bin\bash.exe') { Ok 'Git bash found' } else { Bad 'C:\Program Files\Git\bin\bash.exe not found (publish-branch-release.ps1 needs it)' }
foreach ($tool in @('git', 'dotnet', 'npx')) {
    if (Get-Command $tool -ErrorAction SilentlyContinue) { Ok "$tool found" } else { Bad "$tool not found (needed by deploy)" }
}

# 6) Scheduled task: runs hidden at logon, re-checked every 5 minutes, restarted on failure.
Say ''
Say '--- Background task ---' Cyan
$ps = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
$action = New-ScheduledTaskAction -Execute $ps -Argument "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$bin\xtrabridge.ps1`""
$t1 = New-ScheduledTaskTrigger -AtLogOn -User $me
$t2 = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 5) -RepetitionDuration (New-TimeSpan -Days 3650)
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -MultipleInstances IgnoreNew `
    -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1)
$principal = New-ScheduledTaskPrincipal -UserId $me -LogonType Interactive -RunLevel Limited
$desc = 'XtraBridge: runs Claude requests (SQL, SSH, deploy) from C:\XtraBridge\queue using the saved encrypted logins.'
try { Register-ScheduledTask -TaskName 'XtraBridge' -Action $action -Trigger @($t1, $t2) -Settings $settings -Principal $principal -Description $desc -Force | Out-Null }
catch {
    Bad ('5-minute re-check trigger refused (' + $_.Exception.Message + '); using the logon trigger only')
    Register-ScheduledTask -TaskName 'XtraBridge' -Action $action -Trigger $t1 -Settings $settings -Principal $principal -Description $desc -Force | Out-Null
}
Start-ScheduledTask -TaskName 'XtraBridge'
Ok 'task XtraBridge registered and started'

# 7) Self-test through the queue
Say ''
Say '--- Test (ping all servers through the queue) ---' Cyan
$id = 'setup-ping-' + (Get-Date -Format 'yyyyMMddHHmmss')
$req = [ordered]@{ job = 'ping'; requestedBy = 'setup' } | ConvertTo-Json
[System.IO.File]::WriteAllText((Join-Path $script:XbIn "$id.json"), $req, (New-Object System.Text.UTF8Encoding($false)))
$statusFile = Join-Path $script:XbOut "$id.status.json"
$deadline = (Get-Date).AddSeconds(120)
$st = $null
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 2
    if (Test-Path -LiteralPath $statusFile) {
        $st = Get-Content -LiteralPath $statusFile -Raw | ConvertFrom-Json
        if ($st.state -ne 'running') { break }
    }
}
if ($st -and $st.state -eq 'done') { Ok $st.summary }
elseif ($st) { Bad "$($st.state): $($st.summary)" }
else { Bad 'no answer in 2 minutes (is the task running? see C:\XtraBridge\logs)' }
$resultFile = Join-Path $script:XbOut "$id.txt"
if (Test-Path -LiteralPath $resultFile) { Get-Content -LiteralPath $resultFile | ForEach-Object { Say "    $_" } }

Say ''
Say "Done. Tell Claude in the project: XtraBridge installed on $env:COMPUTERNAME" Yellow
Read-Host 'Press Enter to close'
