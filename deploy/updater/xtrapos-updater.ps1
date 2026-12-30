# XtraPOS branch updater.
# Runs as SYSTEM from the scheduled task XtraPOSUpdater, outside the branch service,
# so a broken service build can never block its own replacement.
# The service only drops request.json; this script does the whole update and writes status.json.
# Automatic updates (29 Dec 2026): the service keeps one open connection to the site and drops check.txt when a
# release may be out (30 minutes is only the fallback). This script then downloads the newer serial in the background, then installs it only when the branch service answers "ready" to /api/local-update/claim
# (every open window idle on a safe screen, nothing being saved).
# Service watch (30 Dec 2026): a branch service found stopped is started again. Windows gives up after one failed
# start (a busy boot misses its 30 second limit), and the page cannot help: the stopped service is what serves it.
# To keep the service off on purpose, disable it (sc.exe config XtraPOSBranchAgent start= disabled).
# Keep this file ASCII: Windows PowerShell 5.1 misreads UTF-8 without a BOM.
param(
  [int]$RunMinutes = 55
)

$ErrorActionPreference = 'Stop'
# Windows PowerShell 5.1 draws a progress bar for every downloaded block and every unzipped file;
# with the 70 MB self-contained package that made one update take many minutes. Never draw it.
$ProgressPreference = 'SilentlyContinue'
$ServiceName = 'XtraPOSBranchAgent'
$Repository = 'saleem861/XtraPOS'
# Devices update from the VellPOS site (step D, 11 Dec 2026), so the code repository can become private.
# GitHub is only a fallback for a site that has no serial in branch-agent.json yet (an older site build).
$Site = 'https://app.vellpos.com'
$AssetName = 'XtraPOS-BranchAgent.zip'
$HealthUrl = 'http://127.0.0.1:47335/health'
$Base = Join-Path $env:ProgramData 'XtraPOS\Updater'
$RequestFile = Join-Path $Base 'request.json'
$StatusFile = Join-Path $Base 'status.json'
$HeartbeatFile = Join-Path $Base 'heartbeat.txt'
$LogFile = Join-Path $Base 'updater.log'
$Work = Join-Path $Base 'work'
$PreparedFile = Join-Path $Work 'prepared.json'
$AutoFailedFile = Join-Path $Base 'auto-failed.json'
$ClaimUrl = 'http://127.0.0.1:47335/api/local-update/claim'
$CheckFile = Join-Path $Base 'check.txt'
$AutoCheckSeconds = 1800
$Self = $MyInvocation.MyCommand.Path

function Write-Log([string]$message) {
  try {
    if ((Test-Path $LogFile) -and ((Get-Item $LogFile).Length -gt 1MB)) {
      Move-Item $LogFile ($LogFile + '.old') -Force
    }
    Add-Content -Path $LogFile -Value ('{0} {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $message)
  } catch { }
}

function Write-JsonFile([string]$path, $value) {
  $json = $value | ConvertTo-Json -Depth 4
  $temp = $path + '.tmp'
  [System.IO.File]::WriteAllText($temp, $json, (New-Object System.Text.UTF8Encoding($false)))
  [System.IO.File]::Copy($temp, $path, $true)
  Remove-Item -LiteralPath $temp -Force -ErrorAction SilentlyContinue
}

$script:Status = @{}
function Set-Status([string]$state, [string]$stage, [string]$detail) {
  $script:Status.state = $state
  $script:Status.stage = $stage
  $script:Status.detail = $detail
  $script:Status.at = (Get-Date).ToUniversalTime().ToString('o')
  Write-JsonFile $StatusFile $script:Status
  Write-Log ("{0} {1} {2}" -f $state, $stage, $detail)
}

function Get-InstallDirectory {
  $key = "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName"
  $image = (Get-ItemProperty -Path $key -ErrorAction Stop).ImagePath
  $match = [regex]::Match($image, '^\s*"([^"]+)"|^\s*(\S+)')
  $exe = if ($match.Groups[1].Success) { $match.Groups[1].Value } else { $match.Groups[2].Value }
  return (Split-Path $exe -Parent)
}

function Get-InstalledSerial([string]$folder) {
  $file = Join-Path $folder 'release.json'
  if (-not (Test-Path $file)) { return '' }
  try { return [string]((Get-Content $file -Raw | ConvertFrom-Json).serial) } catch { return '' }
}

function Stop-Branch([string]$folder) {
  & sc.exe stop $ServiceName | Out-Null
  $deadline = (Get-Date).AddSeconds(40)
  do {
    Start-Sleep -Seconds 1
    $query = & sc.exe query $ServiceName | Out-String
  } while (($query -notmatch 'STOPPED') -and ((Get-Date) -lt $deadline))
  $exe = Join-Path $folder 'XtraPOS.Api.exe'
  $deadline = (Get-Date).AddSeconds(20)
  do {
    Get-Process -Name 'XtraPOS.Api' -ErrorAction SilentlyContinue |
      Where-Object { (-not $_.Path) -or ($_.Path -ieq $exe) } |
      Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1
    $left = Get-Process -Name 'XtraPOS.Api' -ErrorAction SilentlyContinue | Where-Object { (-not $_.Path) -or ($_.Path -ieq $exe) }
  } while ($left -and ((Get-Date) -lt $deadline))
  if ($left) { throw 'branch program did not stop' }
}

function Start-Branch {
  & sc.exe start $ServiceName | Out-Null
}

function Wait-Healthy([int]$seconds) {
  $deadline = (Get-Date).AddSeconds($seconds)
  do {
    Start-Sleep -Seconds 2
    try {
      $response = Invoke-WebRequest -Uri $HealthUrl -UseBasicParsing -TimeoutSec 5
      if ($response.StatusCode -eq 200) { return $true }
    } catch { }
  } while ((Get-Date) -lt $deadline)
  return $false
}

function Copy-Tree([string]$from, [string]$to, [switch]$KeepLocal) {
  $root = (Get-Item -LiteralPath $from).FullName.TrimEnd('\')
  $count = 0
  Get-ChildItem -LiteralPath $root -Recurse -File | ForEach-Object {
    $relative = $_.FullName.Substring($root.Length + 1)
    if ($KeepLocal -and (Test-KeepLocal $relative)) { return }
    $target = Join-Path $to $relative
    $parent = Split-Path $target -Parent
    if (-not (Test-Path $parent)) { New-Item -ItemType Directory -Force -Path $parent | Out-Null }
    Copy-Item -LiteralPath $_.FullName -Destination $target -Force
    $count++
  }
  return $count
}

function Test-KeepLocal([string]$relative) {
  return (($relative -like 'App_Data\*') -or ((Split-Path $relative -Leaf) -like 'appsettings*.json') -or ($relative -like 'Updater\*'))
}

# Only the files that differ from the installed ones (new, other size or other SHA-256).
# The .NET runtime inside the package rarely changes, so most updates copy a few files instead of hundreds.
function Get-ChangedFiles([string]$from, [string]$to) {
  $root = (Get-Item -LiteralPath $from).FullName.TrimEnd('\')
  $changed = New-Object System.Collections.Generic.List[string]
  Get-ChildItem -LiteralPath $root -Recurse -File | ForEach-Object {
    $relative = $_.FullName.Substring($root.Length + 1)
    if (Test-KeepLocal $relative) { return }
    $target = Join-Path $to $relative
    if (-not (Test-Path -LiteralPath $target)) { $changed.Add($relative); return }
    $existing = Get-Item -LiteralPath $target
    if ($existing.Length -ne $_.Length) { $changed.Add($relative); return }
    if ((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash) { $changed.Add($relative) }
  }
  return ,$changed
}

function Copy-Files([string]$from, [string]$to, $files) {
  $count = 0
  foreach ($relative in $files) {
    $source = Join-Path $from $relative
    if (-not (Test-Path -LiteralPath $source)) { continue }
    $target = Join-Path $to $relative
    $parent = Split-Path $target -Parent
    if (-not (Test-Path $parent)) { New-Item -ItemType Directory -Force -Path $parent | Out-Null }
    Copy-Item -LiteralPath $source -Destination $target -Force
    $count++
  }
  return $count
}

# Delta download (13 Dec 2026): a full package is ~52 MB, but an update usually changes a few files.
# The site serves branch-agent.zip as a static file, so HTTP Range reads its central directory
# (names, sizes, CRC-32) and then only the entries that differ from the installed files.
# Any problem (no Range support, zip64, CRC mismatch) falls back to the full download.
# C# 5 only: Windows PowerShell 5.1 compiles this with the old csc.
$DeltaSource = @'
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;

public static class XtraPosDelta
{
    static uint[] table;

    static uint[] Table()
    {
        if (table != null) return table;
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        table = t;
        return t;
    }

    public static uint Crc32File(string path)
    {
        var t = Table();
        uint crc = 0xFFFFFFFFu;
        var buffer = new byte[81920];
        using (var stream = File.OpenRead(path))
        {
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                for (int i = 0; i < read; i++) crc = t[(crc ^ buffer[i]) & 0xFF] ^ (crc >> 8);
        }
        return crc ^ 0xFFFFFFFFu;
    }

    static uint Crc32(byte[] data)
    {
        var t = Table();
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++) crc = t[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    static byte[] Range(string url, long from, long to)
    {
        var request = (HttpWebRequest)WebRequest.Create(url);
        request.UserAgent = "XtraPOS-Updater";
        request.Timeout = 120000;
        request.ReadWriteTimeout = 120000;
        request.AddRange(from, to);
        using (var response = (HttpWebResponse)request.GetResponse())
        {
            if (response.StatusCode != HttpStatusCode.PartialContent) throw new InvalidOperationException("server ignored Range");
            using (var body = response.GetResponseStream())
            using (var memory = new MemoryStream())
            {
                body.CopyTo(memory);
                var bytes = memory.ToArray();
                if (bytes.Length != to - from + 1) throw new InvalidOperationException("short range read");
                return bytes;
            }
        }
    }

    static ushort U16(byte[] b, int i) { return (ushort)(b[i] | (b[i + 1] << 8)); }
    static uint U32(byte[] b, int i) { return (uint)(b[i] | (b[i + 1] << 8) | (b[i + 2] << 16) | (b[i + 3] << 24)); }

    public class Entry
    {
        public string Name;
        public ushort Method;
        public uint Crc;
        public long CompressedSize;
        public long Size;
        public long Offset;
    }

    public static List<Entry> ReadDirectory(string url, long size)
    {
        int tailLength = (int)Math.Min(size, 66000);
        var tail = Range(url, size - tailLength, size - 1);
        int eocd = -1;
        for (int i = tail.Length - 22; i >= 0; i--)
            if (U32(tail, i) == 0x06054b50u) { eocd = i; break; }
        if (eocd < 0) throw new InvalidOperationException("no end of central directory");
        long cdSize = U32(tail, eocd + 12);
        long cdOffset = U32(tail, eocd + 16);
        if (cdOffset == 0xFFFFFFFFu || cdSize == 0xFFFFFFFFu) throw new InvalidOperationException("zip64 not supported");
        var cd = Range(url, cdOffset, cdOffset + cdSize - 1);
        var entries = new List<Entry>();
        int p = 0;
        while (p + 46 <= cd.Length && U32(cd, p) == 0x02014b50u)
        {
            int nameLength = U16(cd, p + 28), extraLength = U16(cd, p + 30), commentLength = U16(cd, p + 32);
            var entry = new Entry();
            entry.Method = U16(cd, p + 10);
            entry.Crc = U32(cd, p + 16);
            entry.CompressedSize = U32(cd, p + 20);
            entry.Size = U32(cd, p + 24);
            entry.Offset = U32(cd, p + 42);
            entry.Name = System.Text.Encoding.UTF8.GetString(cd, p + 46, nameLength).Replace('/', '\\');
            if (entry.Offset == 0xFFFFFFFFu || entry.CompressedSize == 0xFFFFFFFFu) throw new InvalidOperationException("zip64 not supported");
            entries.Add(entry);
            p += 46 + nameLength + extraLength + commentLength;
        }
        if (entries.Count == 0) throw new InvalidOperationException("empty central directory");
        return entries;
    }

    public static void Extract(string url, Entry entry, string target)
    {
        var header = Range(url, entry.Offset, entry.Offset + 29);
        if (U32(header, 0) != 0x04034b50u) throw new InvalidOperationException("bad local header: " + entry.Name);
        long start = entry.Offset + 30 + U16(header, 26) + U16(header, 28);
        byte[] data = entry.CompressedSize == 0 ? new byte[0] : Range(url, start, start + entry.CompressedSize - 1);
        byte[] content;
        if (entry.Method == 0) content = data;
        else if (entry.Method == 8)
        {
            using (var input = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                input.CopyTo(output);
                content = output.ToArray();
            }
        }
        else throw new InvalidOperationException("unsupported compression: " + entry.Name);
        if (content.Length != entry.Size || Crc32(content) != entry.Crc) throw new InvalidOperationException("CRC mismatch: " + entry.Name);
        var parent = Path.GetDirectoryName(target);
        if (!Directory.Exists(parent)) Directory.CreateDirectory(parent);
        File.WriteAllBytes(target, content);
    }
}
'@

# Fills $stage with only the package entries that differ from the installed folder. Returns the count, or -1 if not possible.
function Get-DeltaPackage($release, [string]$dest, [string]$stage) {
  if (-not $release.size -or $release.url -notlike "$Site/*") { return -1 }
  try {
    if (-not ('XtraPosDelta' -as [type])) { Add-Type -TypeDefinition $DeltaSource }
    $started = Get-Date
    $entries = [XtraPosDelta]::ReadDirectory($release.url, [long]$release.size)
    $fetched = 0
    $bytes = 0
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    foreach ($entry in $entries) {
      $relative = $entry.Name
      if ($relative.EndsWith('\')) { continue }
      $updaterFile = $relative -like 'Updater\*'
      if ((Test-KeepLocal $relative) -and -not $updaterFile) { continue }
      $local = Join-Path $dest $relative
      if ($updaterFile -and $Self -and ((Split-Path $relative -Leaf) -eq 'xtrapos-updater.ps1')) { $local = $Self }
      if ((Test-Path -LiteralPath $local) -and ((Get-Item -LiteralPath $local).Length -eq $entry.Size) -and ([XtraPosDelta]::Crc32File($local) -eq $entry.Crc)) { continue }
      [XtraPosDelta]::Extract($release.url, $entry, (Join-Path $stage $relative))
      $fetched++
      $bytes += $entry.CompressedSize
    }
    Write-Log ('delta: {0} of {1} files, {2} bytes in {3:n0} s' -f $fetched, $entries.Count, $bytes, ((Get-Date) - $started).TotalSeconds)
    return $fetched
  } catch {
    Write-Log ('delta download failed; using the full package: ' + $_.Exception.Message)
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue }
    return -1
  }
}

# The package on the site: serial, tag, url, size and sha256. Nothing when the site manifest has no serial.
function Get-SiteRelease {
  $manifest = Invoke-RestMethod -Uri "$Site/downloads/branch-agent.json" -Headers @{ 'User-Agent' = 'XtraPOS-Updater' } -TimeoutSec 30
  if (-not $manifest.serial -or -not $manifest.sha256) { return $null }
  return @{
    serial = [string]$manifest.serial
    tag = 'branch-agent-' + [string]$manifest.serial
    url = "$Site/downloads/branch-agent.zip"
    size = [long]$manifest.size
    sha256 = [string]$manifest.sha256
  }
}

# The latest package. The site first; GitHub only if the site has no serial.
function Get-LatestRelease {
  try {
    $release = Get-SiteRelease
    if ($release) { return $release }
    Write-Log 'site manifest has no serial; using GitHub'
  } catch {
    Write-Log ('site manifest failed; using GitHub: ' + $_.Exception.Message)
  }

  $headers = @{ 'User-Agent' = 'XtraPOS-Updater' }
  $headers['Accept'] = 'application/vnd.github+json'
  $latest = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repository/releases/latest" -Headers $headers -TimeoutSec 30
  $asset = $latest.assets | Where-Object { $_.name -eq $AssetName } | Select-Object -First 1
  if (-not $asset) { throw "release $($latest.tag_name) has no $AssetName" }
  return @{
    serial = ([string]$latest.tag_name) -replace '^branch-agent-', ''
    tag = [string]$latest.tag_name
    url = [string]$asset.browser_download_url
    size = [long]$asset.size
    sha256 = ''
  }
}

# The release whose files are complete in work\stage for the installed version, or nothing.
function Get-Prepared([string]$installed) {
  if (-not (Test-Path $PreparedFile)) { return $null }
  try {
    $saved = Get-Content $PreparedFile -Raw | ConvertFrom-Json
    if (([string]$saved.from -ne $installed) -or -not (Test-Path (Join-Path $Work 'stage'))) { return $null }
    return @{ serial = [string]$saved.serial; tag = [string]$saved.tag; url = [string]$saved.url; size = [long]$saved.size; sha256 = [string]$saved.sha256 }
  } catch { return $null }
}

# Downloads the release into work\stage. The branch keeps working; nothing installed is touched.
function Save-Package($release, [string]$dest, [string]$installed) {
  New-Item -ItemType Directory -Force -Path $Work | Out-Null
  $zip = Join-Path $Work 'package.zip'
  $stage = Join-Path $Work 'stage'
  Remove-Item $PreparedFile -Force -ErrorAction SilentlyContinue
  if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
  $delta = Get-DeltaPackage $release $dest $stage
  if ($delta -lt 0) {
    # A package already downloaded for this release (an earlier try that stopped later) is reused.
    $cached = $false
    if ($release.sha256 -and (Test-Path $zip)) {
      $cached = ((Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant() -eq ([string]$release.sha256).ToLowerInvariant())
    }
    if ($cached) {
      Write-Log 'package already downloaded; reusing it'
    } else {
      if (Test-Path $zip) { Remove-Item $zip -Force }
      $started = Get-Date
      Invoke-WebRequest -Uri $release.url -OutFile $zip -UseBasicParsing -TimeoutSec 600
      Write-Log ('downloaded {0} bytes in {1:n0} s' -f (Get-Item $zip).Length, ((Get-Date) - $started).TotalSeconds)
      if ($release.size -gt 0 -and (Get-Item $zip).Length -ne [long]$release.size) { throw 'downloaded package size does not match the release' }
      if ($release.sha256) {
        $actual = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne ([string]$release.sha256).ToLowerInvariant()) { throw 'downloaded package SHA-256 does not match the release' }
      }
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::ExtractToDirectory($zip, $stage)
  }
  # A delta stage holds only the changed files; the rest are already installed.
  foreach ($required in @('XtraPOS.Api.dll', 'XtraPOS.Api.exe', 'wwwroot\index.html')) {
    if (-not (Test-Path (Join-Path $stage $required)) -and -not (Test-Path (Join-Path $dest $required))) { throw "package is missing $required" }
  }
  Write-JsonFile $PreparedFile @{ serial = $release.serial; tag = $release.tag; url = $release.url; size = $release.size; sha256 = $release.sha256; from = $installed }
}

# $release: the prepared release of an automatic update; a manual request looks for the latest one itself.
function Invoke-Update([string]$requestId, $release = $null) {
  $script:Status = @{ requestId = $requestId; from = ''; to = '' }
  Set-Status 'Running' 'Checking' ''
  $dest = Get-InstallDirectory
  $installed = Get-InstalledSerial $dest
  $script:Status.from = $installed

  if (-not $release) { $release = Get-LatestRelease }
  $serial = $release.serial
  $script:Status.to = $serial
  if ($installed -and ($installed -eq $serial)) {
    Set-Status 'UpToDate' 'Done' ''
    return
  }

  New-Item -ItemType Directory -Force -Path $Work | Out-Null
  $stage = Join-Path $Work 'stage'
  $backup = Join-Path $Work 'backup'
  if (Test-Path $backup) { Remove-Item $backup -Recurse -Force }
  New-Item -ItemType Directory -Force -Path $backup | Out-Null

  Set-Status 'Running' 'Downloading' ''
  $prepared = Get-Prepared $installed
  if ($prepared -and ($prepared.serial -eq $serial)) { Write-Log 'package already prepared' }
  else { Save-Package $release $dest $installed }

  Set-Status 'Running' 'Backup' ''
  $changed = Get-ChangedFiles $stage $dest
  $added = @($changed | Where-Object { -not (Test-Path -LiteralPath (Join-Path $dest $_)) })
  Write-Log ('{0} files changed ({1} new)' -f $changed.Count, $added.Count)
  $null = Copy-Files $dest $backup $changed

  Set-Status 'Running' 'Stopping' ''
  $markerFile = Join-Path $dest 'release.json'
  $oldMarker = if (Test-Path $markerFile) { [System.IO.File]::ReadAllBytes($markerFile) } else { $null }
  $stopped = $false
  try {
    Stop-Branch $dest
    $stopped = $true
    Set-Status 'Running' 'Copying' ''
    $null = Copy-Files $stage $dest $changed
    $marker = @{ serial = $serial; tag = [string]$release.tag; installedAt = (Get-Date).ToUniversalTime().ToString('o') }
    Write-JsonFile $markerFile $marker
    Set-Status 'Running' 'Starting' ''
    Start-Branch
    if (-not (Wait-Healthy 120)) { throw 'branch service did not answer /health after the update' }
  } catch {
    $reason = $_.Exception.Message
    Write-Log ("update failed, restoring: " + $reason)
    Remove-Item $PreparedFile -Force -ErrorAction SilentlyContinue
    Set-Status 'Running' 'RollingBack' $reason
    try {
      if ($stopped) { Stop-Branch $dest }
      $null = Copy-Tree $backup $dest -KeepLocal
      # The serial goes back too; otherwise the old files count as the new release and are never updated.
      if ($oldMarker) { [System.IO.File]::WriteAllBytes($markerFile, $oldMarker) } else { Remove-Item $markerFile -Force -ErrorAction SilentlyContinue }
      foreach ($relative in $added) { Remove-Item -LiteralPath (Join-Path $dest $relative) -Force -ErrorAction SilentlyContinue }
    } catch { Write-Log ("restore error: " + $_.Exception.Message) }
    Start-Branch
    $null = Wait-Healthy 90
    throw ("rolled back: " + $reason)
  }

  $newUpdater = Join-Path $stage 'Updater\xtrapos-updater.ps1'
  if ((Test-Path $newUpdater) -and $Self) {
    $current = (Get-FileHash $Self -Algorithm SHA256).Hash
    $incoming = (Get-FileHash $newUpdater -Algorithm SHA256).Hash
    if ($current -ne $incoming) {
      Copy-Item -LiteralPath $newUpdater -Destination $Self -Force
      $script:RestartSelf = $true
      Write-Log 'updater script replaced; it restarts on the next task run'
    }
  }

  Remove-Item $PreparedFile -Force -ErrorAction SilentlyContinue
  Set-Status 'Succeeded' 'Done' ''
}

# "ready": the service may stop now. Anything else, an older service (404) or no answer: not now.
function Get-QuietAnswer {
  try {
    return [string](Invoke-RestMethod -Uri $ClaimUrl -Method Post -TimeoutSec 5).state
  } catch { return '' }
}

# One step of the automatic update, called from the loop. Never throws and never stops a branch that is in use.
function Invoke-AutoUpdate {
  $now = Get-Date
  try {
    if (Test-Path $CheckFile) {
      Remove-Item $CheckFile -Force -ErrorAction SilentlyContinue
      $script:NextAutoCheck = $now
    }
    if ($now -ge $script:NextAutoCheck) {
      $script:NextAutoCheck = $now.AddSeconds($AutoCheckSeconds)
      $script:AutoRelease = $null
      $dest = Get-InstallDirectory
      $installed = Get-InstalledSerial $dest
      $release = Get-SiteRelease
      $script:AutoError = ''
      # Serials are build times (yyyyMMdd-HHmmss): only a newer one is installed without a person asking.
      if (-not $release -or ([string]::CompareOrdinal($release.serial, $installed) -le 0)) { return }
      # A version that failed here once waits for the button or for the next release, so the branch is not stopped again and again.
      $failed = ''
      if (Test-Path $AutoFailedFile) { try { $failed = [string]((Get-Content $AutoFailedFile -Raw | ConvertFrom-Json).serial) } catch { } }
      if ($failed -eq $release.serial) { return }
      $prepared = Get-Prepared $installed
      if (-not $prepared -or ($prepared.serial -ne $release.serial)) {
        $script:Status = @{ requestId = 'auto-' + [guid]::NewGuid().ToString('N'); from = $installed; to = $release.serial }
        Set-Status 'Running' 'Downloading' ''
        try { Save-Package $release $dest $installed } catch { Set-Status 'Failed' 'Done' $_.Exception.Message; return }
        Set-Status 'Prepared' 'Waiting' ''
      }
      $script:AutoRelease = $release
      $script:NextClaim = Get-Date
    }
    if (-not $script:AutoRelease -or ((Get-Date) -lt $script:NextClaim)) { return }
    $answer = Get-QuietAnswer
    # Windows confirm within seconds once they are asked; a busy branch is asked again in 30 seconds.
    if ($answer -eq 'waiting') { $script:NextClaim = Get-Date; return }
    if ($answer -ne 'ready') { $script:NextClaim = (Get-Date).AddSeconds(30); return }
  } catch {
    # Without internet this repeats: log each reason once.
    if ($script:AutoError -ne $_.Exception.Message) {
      $script:AutoError = $_.Exception.Message
      Write-Log ('automatic check failed: ' + $script:AutoError)
    }
    return
  }

  $release = $script:AutoRelease
  $script:AutoRelease = $null
  $id = 'auto-' + [guid]::NewGuid().ToString('N')
  try {
    Invoke-Update $id $release
  } catch {
    $reason = $_.Exception.Message
    try { Write-JsonFile $AutoFailedFile @{ serial = $release.serial; reason = $reason } } catch { }
    $script:Status.requestId = $id
    Set-Status 'Failed' 'Done' $reason
  }
}

# The installer stops the service while it copies the files; its window name keeps this prefix even as "... (1).exe".
function Test-InstallerRunning {
  return [bool](Get-Process -Name 'XtraPOS-BranchAgent-Setup*' -ErrorAction SilentlyContinue)
}

# One step of the service watch, called from the loop only, so it never runs in the middle of an update.
# Two looks in a row must find it stopped; a start that fails is tried again after 10 seconds, then every 30.
function Invoke-ServiceWatch {
  try {
    $service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if (-not $service -or ([string]$service.Status -ne 'Stopped') -or ([string]$service.StartType -eq 'Disabled') -or (Test-InstallerRunning)) {
      $script:StoppedLooks = 0
      if ($service -and ([string]$service.Status -eq 'Running') -and ($script:StartTries -gt 0)) {
        Write-Log ('branch service is running again after {0} start(s)' -f $script:StartTries)
        $script:StartTries = 0
      }
      return
    }
    $script:StoppedLooks++
    if (($script:StoppedLooks -lt 2) -or ((Get-Date) -lt $script:NextStart)) { return }
    $script:StartTries++
    $wait = if ($script:StartTries -eq 1) { 10 } else { 30 }
    Start-Branch
    $code = $LASTEXITCODE
    $script:NextStart = (Get-Date).AddSeconds($wait)
    # A service that can never start would fill the log: the first tries, then one line in 20 (about 10 minutes).
    if (($script:StartTries -le 3) -or ($script:StartTries % 20 -eq 0)) {
      Write-Log ('branch service was stopped; start try {0}, sc.exe exit {1}' -f $script:StartTries, $code)
    }
  } catch {
    $script:NextStart = (Get-Date).AddSeconds(30)
    Write-Log ('service watch failed: ' + $_.Exception.Message)
  }
}

New-Item -ItemType Directory -Force -Path $Base | Out-Null
Write-Log 'updater started'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$script:RestartSelf = $false
$script:AutoRelease = $null
$script:AutoError = ''
$script:NextAutoCheck = (Get-Date).AddSeconds(30)
$script:NextClaim = Get-Date
$script:StoppedLooks = 0
$script:StartTries = 0
$script:NextStart = Get-Date
$until = (Get-Date).AddMinutes($RunMinutes)
while ((Get-Date) -lt $until -and -not $script:RestartSelf) {
  try { [System.IO.File]::WriteAllText($HeartbeatFile, (Get-Date).ToUniversalTime().ToString('o')) } catch { }
  if (Test-Path $RequestFile) {
    $requestId = ''
    try { $requestId = [string]((Get-Content $RequestFile -Raw | ConvertFrom-Json).id) } catch { }
    Remove-Item $RequestFile -Force -ErrorAction SilentlyContinue
    try {
      Invoke-Update $requestId
    } catch {
      $script:Status.requestId = $requestId
      Set-Status 'Failed' 'Done' $_.Exception.Message
    }
    # The installed version may have changed: look again before any automatic step.
    $script:AutoRelease = $null
    $script:NextAutoCheck = (Get-Date).AddSeconds($AutoCheckSeconds)
  } else {
    Invoke-ServiceWatch
    Invoke-AutoUpdate
  }
  Start-Sleep -Seconds 2
}
Write-Log 'updater loop ended'
