# XtraBridge: runs ONE request file (started hidden by xtrabridge.ps1). Keep this file ASCII.
# Writes queue\out\<id>.txt (result + log) and queue\out\<id>.status.json, and appends to logs\audit-<month>.log.
param([Parameter(Mandatory)][string]$RequestPath)

. (Join-Path $PSScriptRoot 'xb-common.ps1')
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch {}

$id = [IO.Path]::GetFileNameWithoutExtension($RequestPath)
$outTxt    = Join-Path $script:XbOut "$id.txt"
$outStatus = Join-Path $script:XbOut "$id.status.json"
$started   = Get-Date

function Set-Status([string]$state, [string]$summary) {
    $o = [ordered]@{ id = $id; state = $state; job = $script:job; started = $started.ToString('s'); updated = (Get-Date).ToString('s'); summary = $summary }
    Write-XbUtf8 $outStatus ($o | ConvertTo-Json)
}

# Live log for long jobs: appended as lines arrive, so a thread can read progress before the job ends.
function Out-Live([string]$line) {
    for ($i = 0; $i -lt 20; $i++) {
        try { [System.IO.File]::AppendAllText($outTxt, $line + "`r`n", (New-Object System.Text.UTF8Encoding($false))); return }
        catch { Start-Sleep -Milliseconds 100 }
    }
}

# Runs an external command, streaming every output line to the result file. Returns the exit code.
function Invoke-Streamed([string]$title, [scriptblock]$body) {
    Out-Live ''
    Out-Live "=== $title  ($(Get-Date -Format 'HH:mm:ss'))"
    $global:LASTEXITCODE = 0
    # Native tools (git, dotnet, npm) write progress to stderr; in PowerShell 5.1 that must not stop the job.
    $ErrorActionPreference = 'Continue'
    try {
        & $body 2>&1 | ForEach-Object { if ($_ -is [System.Management.Automation.ErrorRecord]) { Out-Live $_.Exception.Message } else { Out-Live ([string]$_) } }
    } catch {
        Out-Live ('EXCEPTION: ' + $_.Exception.Message)
        return 1
    }
    $code = $LASTEXITCODE
    Out-Live "=== $title finished, exit code $code"
    return $code
}

function Invoke-Ssh($cfg, [string]$command, [int]$timeoutSec) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = 'ssh.exe'
    $keyArg = if ($cfg.SshKey) { "-i `"$($cfg.SshKey)`" -o IdentitiesOnly=yes " } else { '' }
    $psi.Arguments = "-n -T -o BatchMode=yes -o ConnectTimeout=20 -o StrictHostKeyChecking=accept-new $keyArg$($cfg.SshHost) `"" + ($command -replace '"', '\"') + "`""
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.RedirectStandardInput = $true
    $psi.CreateNoWindow = $true
    $psi.StandardOutputEncoding = [Text.Encoding]::UTF8
    $p = [System.Diagnostics.Process]::Start($psi)
    $p.StandardInput.Close()
    $so = $p.StandardOutput.ReadToEndAsync(); $se = $p.StandardError.ReadToEndAsync()
    if (-not $p.WaitForExit($timeoutSec * 1000)) { try { $p.Kill() } catch {}; return @{ Code = -1; Out = $so.Result; Err = "TIMEOUT after $timeoutSec s" } }
    $p.WaitForExit()
    return @{ Code = $p.ExitCode; Out = $so.Result; Err = $se.Result }
}

function Invoke-BackupCentral {
    $sql = @"
DECLARE @dir nvarchar(4000) = CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(4000));
DECLARE @file nvarchar(4000) = @dir + N'\XtraPOS_Central_COPY_' + FORMAT(SYSDATETIME(), 'yyyyMMdd_HHmmss') + N'.bak';
BACKUP DATABASE [XtraPOS_Central] TO DISK = @file WITH COPY_ONLY, INIT, CHECKSUM;
SELECT @file AS BackupFile;
"@
    return Invoke-XbSql 'central' 'master' 'write' $sql 3600 -NoTransaction
}

$script:job = ''
try {
    $raw = [System.IO.File]::ReadAllText($RequestPath, [Text.Encoding]::UTF8)
    $req = $raw | ConvertFrom-Json
    $script:job = [string]$req.job
    $by = [string]$req.requestedBy
    $timeout = if ($req.timeoutSec) { [int]$req.timeoutSec } else { 300 }
    if (Test-Path -LiteralPath $outTxt) { Remove-Item -LiteralPath $outTxt -Force }
    Set-Status 'running' ''
    Out-Live "-- XtraBridge request $id  job: $($script:job)  by: $by  started: $($started.ToString('yyyy-MM-dd HH:mm:ss'))"

    $cfg = Get-XbConfig
    $ok = $false; $summary = ''

    switch ($script:job) {
        'sql' {
            $mode = if ($req.mode) { ([string]$req.mode).ToLower() } else { 'read' }
            if ($mode -ne 'read' -and $mode -ne 'write') { throw "mode must be read or write" }
            $target = if ($req.target) { ([string]$req.target).ToLower() } else { 'central' }
            $sql = [string]$req.sql
            if ([string]::IsNullOrWhiteSpace($sql)) { throw 'sql is empty' }
            Add-XbAudit "$id SQL $mode target=$target db=$($req.database) by=$by`r`n$sql"
            if ($mode -eq 'read') {
                $bad = Find-XbBanned $sql
                if ($bad) { throw "read request contains write keyword '$bad'. Send it with mode write." }
            }
            $r = Invoke-XbSql $target ([string]$req.database) $mode $sql $timeout -NoTransaction:([bool]$req.noTransaction)
            Out-Live $r.Text
            $ok = $r.Ok
            $summary = if ($ok) { "$mode ok" } else { "$mode failed" }
        }
        'ssh' {
            $command = [string]$req.command
            if ([string]::IsNullOrWhiteSpace($command)) { throw 'command is empty' }
            Add-XbAudit "$id SSH $($cfg.SshHost) by=$by`r`n$command"
            $r = Invoke-Ssh $cfg $command $timeout
            Out-Live $r.Out
            if ($r.Err) { Out-Live ('STDERR: ' + $r.Err) }
            Out-Live "-- exit code $($r.Code)"
            $ok = ($r.Code -eq 0)
            $summary = "exit $($r.Code)"
        }
        'backup-central' {
            Add-XbAudit "$id BACKUP-CENTRAL by=$by"
            $r = Invoke-BackupCentral
            Out-Live $r.Text
            $ok = $r.Ok
            $summary = if ($ok) { 'backup ok' } else { 'backup failed' }
        }
        'ping' {
            Add-XbAudit "$id PING by=$by"
            $all = $true
            foreach ($k in ($script:XbTargets.Keys | Sort-Object)) {
                try { $r = Invoke-XbSql $k '' 'read' 'SELECT @@SERVERNAME AS ServerName, DB_NAME() AS Db, SUSER_SNAME() AS Login, SYSDATETIME() AS ServerTime' 30 }
                catch { $r = @{ Ok = $false; Text = "-- target: $k`r`nERROR: $($_.Exception.Message)" } }
                Out-Live $r.Text
                if (-not $r.Ok) { $all = $false }
            }
            $s = Invoke-Ssh $cfg 'hostname; uptime' 30
            Out-Live "-- ssh $($cfg.SshHost): exit $($s.Code)"; Out-Live $s.Out; if ($s.Err) { Out-Live ('STDERR: ' + $s.Err) }
            if ($s.Code -ne 0) { $all = $false }
            $ok = $all
            $summary = if ($all) { 'all connections ok' } else { 'some connections failed' }
        }
        'deploy' {
            # Full VellPOS deploy from the clean deploy clone: [backup] -> pull + tests + branch release -> app site update -> verify.
            $repo = if ($req.repo) { [string]$req.repo } else { [string]$cfg.DeployRepo }
            if (-not (Test-Path -LiteralPath (Join-Path $repo '.git'))) { throw "deploy repo not found: $repo" }
            Add-XbAudit "$id DEPLOY repo=$repo backupFirst=$($req.backupFirst) skipTests=$($req.skipTests) by=$by"
            Set-Location $repo
            $ok = $true
            if ($req.backupFirst) {
                Out-Live ''; Out-Live '=== Central backup (COPY_ONLY)'
                $b = Invoke-BackupCentral
                Out-Live $b.Text
                if (-not $b.Ok) { $ok = $false; $summary = 'stopped: central backup failed' }
            }
            if ($ok) {
                $ptp = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $repo 'scripts\pull-test-publish.ps1'))
                if (-not $req.skipTests) {
                    if ($req.dotnetFilter) { $ptp += @('-DotnetFilter', [string]$req.dotnetFilter) }
                    if ($req.webTests) { $ptp += @('-WebTests', [string]$req.webTests) }
                }
                $code = Invoke-Streamed 'pull + tests + branch release (pull-test-publish.ps1)' { & powershell.exe @ptp }
                if ($code -ne 0) { $ok = $false; $summary = "stopped at pull-test-publish (exit $code)" }
            }
            if ($ok) {
                $code = Invoke-Streamed 'app site update (Publish-AppSite.ps1 -Update)' { & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repo 'deploy\app-site\Publish-AppSite.ps1') -Update }
                if ($code -ne 0) { $ok = $false; $summary = "stopped at Publish-AppSite (exit $code)" }
            }
            if ($ok) {
                $head = (& git -C $repo rev-parse HEAD 2>$null | Out-String).Trim()
                Out-Live ''; Out-Live "=== Verify: repo HEAD $head"
                try {
                    $rel = Invoke-RestMethod -Uri 'https://app.vellpos.com/release.json' -TimeoutSec 30 -Headers @{ 'Cache-Control' = 'no-cache' }
                    Out-Live ('release.json: ' + ($rel | ConvertTo-Json -Compress))
                } catch { Out-Live ('release.json read failed: ' + $_.Exception.Message) }
                $summary = "deployed $head"
            }
        }
        default { throw "unknown job '$($script:job)'. Use sql, ssh, deploy, backup-central or ping." }
    }

    $state = if ($ok) { 'done' } else { 'failed' }
    Out-Live ''
    Out-Live "-- finished: $state  ($([int]((Get-Date) - $started).TotalSeconds) s)"
    Set-Status $state $summary
    Add-XbAudit "$id END $state $summary"
}
catch {
    Out-Live ('REQUEST ERROR: ' + $_.Exception.Message)
    Set-Status 'failed' $_.Exception.Message
    Add-XbAudit "$id END failed $($_.Exception.Message)"
}
finally {
    try {
        $dest = Join-Path $script:XbDone ([IO.Path]::GetFileName($RequestPath))
        Move-Item -LiteralPath $RequestPath -Destination $dest -Force
    } catch {}
}
