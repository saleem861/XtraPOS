# XtraBridge shared helpers (Windows PowerShell 5.1). Keep this file ASCII.
# Logins come from the owner's DPAPI-encrypted store %USERPROFILE%\.xtrapos-creds\<key>.cred.xml
# (same files as xtrapos-terminals\cred-store.ps1). Only this Windows user can decrypt them.

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Data

$script:XbRoot    = 'C:\XtraBridge'
$script:XbQueue   = Join-Path $script:XbRoot 'queue'
$script:XbIn      = Join-Path $script:XbQueue 'in'
$script:XbWork    = Join-Path $script:XbQueue 'work'
$script:XbOut     = Join-Path $script:XbQueue 'out'
$script:XbDone    = Join-Path $script:XbQueue 'done'
$script:XbLogs    = Join-Path $script:XbRoot 'logs'
$script:XbCredDir = Join-Path $env:USERPROFILE '.xtrapos-creds'
$script:XbConfigPath = Join-Path $script:XbRoot 'config.json'

# SQL targets. Database can be overridden per request (central server also hosts saleemPOSDB, Shop1, Shop2, swstore).
$script:XbTargets = @{
    central = @{ Server = '69.30.235.148,10173'; Database = 'XtraPOS_Central'; CredKey = 'central' }
    shop1   = @{ Server = '46.43.78.119,1434';   Database = 'XtraPOS_Shop1P2'; CredKey = 'shop1' }
    shop2   = @{ Server = '46.43.87.15,1433';    Database = 'XtraPOS_Shop2';   CredKey = 'shop2' }
}

$script:XbReadBanned = @('INSERT','UPDATE','DELETE','MERGE','DROP','ALTER','CREATE','TRUNCATE','EXEC','EXECUTE','GRANT','REVOKE','DENY','INTO','BACKUP','RESTORE','DBCC','SHUTDOWN','KILL')

# Settings live in C:\XtraBridge\config.json (written by the installer; edit it on a PC that differs).
function Get-XbConfig {
    $cfg = @{ DeployRepo = 'C:\XtraPOS-deploy'; RepoUrl = 'https://github.com/saleem861/xtrapos.git'; SshHost = 'administrator@69.197.178.239'; SshKey = ''; MaxParallel = 3 }
    if (Test-Path -LiteralPath $script:XbConfigPath) {
        try {
            $j = Get-Content -LiteralPath $script:XbConfigPath -Raw | ConvertFrom-Json
            foreach ($p in $j.PSObject.Properties) {
                if ($p.Name -eq 'Targets') {
                    foreach ($t in $p.Value.PSObject.Properties) {
                        $script:XbTargets[$t.Name.ToLower()] = @{ Server = [string]$t.Value.Server; Database = [string]$t.Value.Database; CredKey = [string]$t.Value.CredKey }
                    }
                } else { $cfg[$p.Name] = $p.Value }
            }
        } catch {}
    }
    return $cfg
}

function Write-XbUtf8([string]$path, [string]$text) {
    $tmp = "$path.tmp"
    [System.IO.File]::WriteAllText($tmp, $text, (New-Object System.Text.UTF8Encoding($true)))
    Move-Item -LiteralPath $tmp -Destination $path -Force
}

function Add-XbAudit([string]$line) {
    if (-not (Test-Path -LiteralPath $script:XbLogs)) { New-Item -ItemType Directory -Path $script:XbLogs -Force | Out-Null }
    $file = Join-Path $script:XbLogs ('audit-' + (Get-Date -Format 'yyyy-MM') + '.log')
    $stamp = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
    for ($i = 0; $i -lt 20; $i++) {
        try { [System.IO.File]::AppendAllText($file, "[$stamp] $line`r`n", (New-Object System.Text.UTF8Encoding($false))); return }
        catch { Start-Sleep -Milliseconds 100 }
    }
}

function Get-XbSqlCredential([string]$key) {
    $file = Join-Path $script:XbCredDir "$key.cred.xml"
    if (-not (Test-Path -LiteralPath $file)) { throw "No saved login for '$key' ($file). Run Install-XtraBridge.cmd once to save it." }
    $pc = Import-Clixml -LiteralPath $file
    $pw = $pc.Password.Copy(); $pw.MakeReadOnly()
    return New-Object System.Data.SqlClient.SqlCredential($pc.UserName, $pw)
}

function New-XbConnString([string]$server, [string]$db, [string]$app) {
    $b = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
    $b['Data Source'] = $server
    $b['Initial Catalog'] = $db
    $b['Encrypt'] = $true
    $b['TrustServerCertificate'] = $true
    $b['Application Name'] = $app
    $b['Connect Timeout'] = 30
    return $b.ConnectionString
}

function Format-XbVal($v) {
    if ($v -eq $null -or $v -is [System.DBNull]) { return 'NULL' }
    if ($v -is [datetime]) { return $v.ToString('yyyy-MM-dd HH:mm:ss.fff') }
    if ($v -is [datetimeoffset]) { return $v.ToString('yyyy-MM-dd HH:mm:ss.fff zzz') }
    if ($v -is [byte[]]) { if ($v.Length -gt 64) { return "0x(binary $($v.Length) bytes)" }; return '0x' + (($v | ForEach-Object { $_.ToString('X2') }) -join '') }
    $s = [string]$v
    return ($s -replace "`r", '\r' -replace "`n", '\n' -replace "`t", '\t')
}

function Find-XbBanned([string]$text) {
    # Ignore comments and string literals so '-- delete later' or N'Update' do not block a read.
    $t = [regex]::Replace($text, "(?s)/\*.*?\*/", ' ')
    $t = [regex]::Replace($t, "--[^\r\n]*", ' ')
    $t = [regex]::Replace($t, "N?'(?:[^']|'')*'", "''")
    foreach ($w in $script:XbReadBanned) {
        if ([regex]::IsMatch($t, "\b$w\b", 'IgnoreCase')) { return $w }
    }
    $m = [regex]::Match($t, '\b(sp_|xp_)', 'IgnoreCase')
    if ($m.Success) { return $m.Value }
    return $null
}

function Split-XbBatches([string]$sql) {
    $parts = [regex]::Split($sql, '(?im)^\s*GO\s*;?\s*$')
    return @($parts | Where-Object { $_.Trim() -ne '' })
}

# Runs SQL. Mode read: always rolled back. Mode write: one transaction, committed only if every batch succeeds
# (unless $NoTransaction, needed for BACKUP and similar). Returns @{ Text; Ok }.
function Invoke-XbSql([string]$target, [string]$database, [string]$mode, [string]$sql, [int]$timeoutSec, [switch]$NoTransaction) {
    $t = $script:XbTargets[$target]
    if (-not $t) { throw "Unknown target '$target'. Known: $(($script:XbTargets.Keys | Sort-Object) -join ', ')" }
    if (-not $database) { $database = $t.Database }
    $cred = Get-XbSqlCredential $t.CredKey
    $cs = New-XbConnString $t.Server $database "XtraBridge-$mode"
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.AppendLine("-- target: $target  server: $($t.Server)  database: $database  mode: $mode")
    $conn = New-Object System.Data.SqlClient.SqlConnection($cs, $cred)
    $msgs = New-Object System.Collections.Generic.List[string]
    $conn.add_InfoMessage({ param($s, $e) $msgs.Add($e.Message) }.GetNewClosure())
    $conn.FireInfoMessageEventOnUserErrors = $false
    $tx = $null; $ok = $false; $n = 0
    try {
        $conn.Open()
        if ($mode -eq 'read') {
            $pre = $conn.CreateCommand(); $pre.CommandText = 'SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;'; [void]$pre.ExecuteNonQuery()
        }
        if ($mode -eq 'read' -or -not $NoTransaction) { $tx = $conn.BeginTransaction() }
        $batches = Split-XbBatches $sql
        $bi = 0
        foreach ($batch in $batches) {
            $bi++
            $cmd = $conn.CreateCommand()
            if ($tx -ne $null) { $cmd.Transaction = $tx }
            $cmd.CommandTimeout = $timeoutSec
            $cmd.CommandText = $batch
            $affected = New-Object System.Collections.Generic.List[int]
            $cmd.add_StatementCompleted({ param($s, $e) $affected.Add($e.RecordCount) }.GetNewClosure())
            $rdr = $cmd.ExecuteReader()
            do {
                if ($rdr.FieldCount -gt 0) {
                    $n++
                    $rows = New-Object System.Collections.Generic.List[string]
                    $cols = @(); for ($i = 0; $i -lt $rdr.FieldCount; $i++) { $cols += $rdr.GetName($i) }
                    while ($rdr.Read()) {
                        $vals = @(); for ($i = 0; $i -lt $rdr.FieldCount; $i++) { $vals += (Format-XbVal $rdr.GetValue($i)) }
                        $rows.Add(($vals -join "`t"))
                    }
                    [void]$sb.AppendLine("### RESULT $n ($($rows.Count) rows)")
                    [void]$sb.AppendLine(($cols -join "`t"))
                    foreach ($r in $rows) { [void]$sb.AppendLine($r) }
                    [void]$sb.AppendLine()
                }
            } while ($rdr.NextResult())
            $rdr.Close()
            if ($affected.Count -gt 0) { [void]$sb.AppendLine("-- batch $bi rows affected: " + ($affected -join ', ')) }
        }
        if ($n -eq 0) { [void]$sb.AppendLine('(no result sets)') }
        $ok = $true
    }
    catch {
        [void]$sb.AppendLine('ERROR: ' + $_.Exception.Message)
        if ($_.Exception.InnerException) { [void]$sb.AppendLine('INNER: ' + $_.Exception.InnerException.Message) }
    }
    finally {
        if ($tx -ne $null) {
            if ($mode -eq 'write' -and $ok) {
                try { $tx.Commit(); [void]$sb.AppendLine('== COMMITTED ==') }
                catch { $ok = $false; [void]$sb.AppendLine('COMMIT FAILED: ' + $_.Exception.Message); try { $tx.Rollback() } catch {} }
            } else {
                try { $tx.Rollback() } catch {}
                if ($mode -eq 'write') { [void]$sb.AppendLine('== ROLLED BACK (nothing saved) ==') } else { [void]$sb.AppendLine('== read: rolled back ==') }
            }
        } elseif ($mode -eq 'write') {
            [void]$sb.AppendLine($(if ($ok) { '== DONE (no transaction) ==' } else { '== FAILED (no transaction: statements before the error were kept) ==' }))
        }
        $conn.Dispose()
    }
    foreach ($m in $msgs) { [void]$sb.AppendLine("MESSAGE: $m") }
    return @{ Text = $sb.ToString(); Ok = $ok }
}
