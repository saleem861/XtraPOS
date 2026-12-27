# Build the XtraPOS real site (app.vellpos.com) and copy it to the fixed server.
# Same application and layout as test-pos (api + web), plus the branch-agent downloads that
# pull-test-publish.ps1 just built (artifacts\branch-agent-downloads). Run it after pull-test-publish.
# -Update also finishes the update on the server (sudo -n xtrapos-app-update, set up once by
# setup-auto-update.sh). Without that setup it prints the sudo commands for the administrator.
param(
    [string]$Domain = "vellpos.com",
    [string]$Server = "69.197.178.239",
    [switch]$Update
)

$ErrorActionPreference = "Stop"
# Stage names with the time, so a slow deploy shows which stage was slow.
function Write-Stage([string]$name) { Write-Host "--- $name  ($(Get-Date -Format 'HH:mm:ss'))" -ForegroundColor Cyan }
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
# Deploy key: $env:XTRAPOS_DEPLOY_KEY, else the repo .ssh folder, else %USERPROFILE%\.ssh
# (a PC whose repo sits in a cloud-synced folder keeps its own key out of the repo).
$key = if ($env:XTRAPOS_DEPLOY_KEY) { $env:XTRAPOS_DEPLOY_KEY } else { Join-Path $root ".ssh\xtrapos_staging_deploy" }
if (-not $env:XTRAPOS_DEPLOY_KEY -and -not (Test-Path $key)) { $key = Join-Path $env:USERPROFILE ".ssh\xtrapos_staging_deploy" }
$target = "xtrapos-deploy@$Server"
if (-not (Test-Path $key)) { throw "The deploy SSH key was not found at $key." }

$agentDownloads = Join-Path $root "artifacts\branch-agent-downloads"
foreach ($name in @("branch-agent.zip", "branch-agent.sha256", "branch-agent.json", "XtraPOS-BranchAgent-Setup.exe")) {
    if (-not (Test-Path (Join-Path $agentDownloads $name))) {
        throw "artifacts\branch-agent-downloads\$name is missing. Run pull-test-publish.ps1 first, then this script."
    }
}

$sha = (& git -C $root rev-parse HEAD).Trim()
if ($sha.Length -ne 40) { throw "The local git commit SHA is required." }

# Devices update from the GitHub release that pull-test-publish.ps1 creates, not from this site.
# A package built before the last git pull means the devices would not get this code.
$commitFile = Join-Path $root "artifacts\branch-agent-commit.txt"
$built = if (Test-Path $commitFile) { (Get-Content $commitFile -Raw).Trim() } else { "" }
$builtSha = ($built -split ' ')[0]
if ($builtSha -ne $sha) {
    $builtText = if ($built) { $built } else { "unknown" }
    throw "The device package was built from $builtText, but the code is now at $($sha.Substring(0, 7)). Run pull-test-publish.ps1 again until it prints ALL STEPS PASSED, then run this script."
}
Write-Host "Device package: $built" -ForegroundColor Green
# Every run leaves a full build and its archive here. Keep the newest 3 of each, so the disk does not fill up.
$stagingRoot = Join-Path $root "artifacts\staging"
if (Test-Path $stagingRoot) {
    foreach ($old in @(
        Get-ChildItem $stagingRoot -Directory -Filter "app-*" | Sort-Object Name -Descending | Select-Object -Skip 3
        Get-ChildItem $stagingRoot -File -Filter "app-*.tar.gz" | Sort-Object Name -Descending | Select-Object -Skip 3
    )) {
        Remove-Item -LiteralPath $old.FullName -Recurse -Force -ErrorAction SilentlyContinue
    }
}
$version = "app-$(Get-Date -Format 'yyyyMMdd-HHmmss')-$($sha.Substring(0, 7))"
$release = Join-Path $root "artifacts\staging\$version"
$apiOut = Join-Path $release "api"
$webOut = Join-Path $release "web"
New-Item -ItemType Directory -Force -Path $apiOut, $webOut | Out-Null

$env:VITE_RELEASE_SERIAL = $version
Push-Location (Join-Path $root "src\XtraPOS.Web")
try {
    # npm ci deletes and rewrites node_modules (2 to 6 minutes on the deploy PC), so run it only when
    # package-lock.json is newer than the last install. pull-test-publish.ps1 uses the same rule.
    $installed = "node_modules\.package-lock.json"
    if (-not (Test-Path $installed) -or (Get-Item "package-lock.json").LastWriteTimeUtc -gt (Get-Item $installed -Force).LastWriteTimeUtc) {
        Write-Stage "npm ci (web packages changed)"
        npm ci --no-audit --no-fund
        if ($LASTEXITCODE -ne 0) { throw "npm ci failed." }
    }
    Write-Stage "Web build"
    npm run build
    if ($LASTEXITCODE -ne 0) { throw "Frontend build failed." }
}
finally { Pop-Location }

Write-Stage "API publish"
Copy-Item (Join-Path $root "src\XtraPOS.Web\dist\*") $webOut -Recurse -Force
dotnet publish (Join-Path $root "src\XtraPOS.Api\XtraPOS.Api.csproj") -c Release -o $apiOut --no-self-contained
if ($LASTEXITCODE -ne 0) { throw "API publish failed." }
. (Join-Path $root "deploy\Remove-StagingRuntimeFiles.ps1")
Remove-StagingRuntimeFiles -ReleaseRoot $release

$downloads = Join-Path $webOut "downloads"
New-Item -ItemType Directory -Force -Path $downloads | Out-Null
Copy-Item (Join-Path $agentDownloads "*") $downloads -Force

$manifest = @{
    version = $version
    sha = $sha
    createdAt = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
} | ConvertTo-Json
Set-Content -Path (Join-Path $webOut "release.json") -Value $manifest -Encoding ascii

# ssh/scp with a wall-clock timeout and one retry, so a stalled upload fails instead of blocking the deploy queue.
# stdin is closed (a hidden caller such as XtraBridge pipes it; ssh can wait on it forever) and keep-alives drop a dead link.
$remoteOpts = "-i `"$key`" -o BatchMode=yes -o IdentitiesOnly=yes -o ConnectTimeout=20 -o ServerAliveInterval=15 -o ServerAliveCountMax=4"
function Invoke-Remote([string]$exe, [string]$arguments, [int]$timeoutSec, [string]$what, [int]$tries = 2) {
    for ($i = 1; $i -le $tries; $i++) {
        $psi = New-Object System.Diagnostics.ProcessStartInfo
        $psi.FileName = $exe
        $psi.Arguments = "$remoteOpts $arguments"
        $psi.UseShellExecute = $false
        $psi.RedirectStandardInput = $true
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.CreateNoWindow = $true
        $p = [System.Diagnostics.Process]::Start($psi)
        $p.StandardInput.Close()
        $so = $p.StandardOutput.ReadToEndAsync(); $se = $p.StandardError.ReadToEndAsync()
        if ($p.WaitForExit($timeoutSec * 1000)) {
            $p.WaitForExit()
            if ($so.Result) { Write-Host $so.Result.TrimEnd() }
            if ($p.ExitCode -eq 0) { return 0 }
            if ($se.Result) { Write-Host $se.Result.TrimEnd() -ForegroundColor Yellow }
            Write-Host "$what failed (exit $($p.ExitCode)), attempt $i of $tries." -ForegroundColor Yellow
        } else {
            try { $p.Kill() } catch {}
            Write-Host "$what timed out after $timeoutSec s, attempt $i of $tries." -ForegroundColor Yellow
        }
    }
    return 1
}

Write-Stage "Pack and copy to the server"
$archive = Join-Path (Split-Path $release -Parent) "$version.tar.gz"
tar -czf $archive -C $release api web
if ($LASTEXITCODE -ne 0) { throw "Packing the release failed." }

if ((Invoke-Remote "ssh" "-n -T $target `"mkdir -p /tmp/xtrapos-app && chmod 755 /tmp/xtrapos-app`"" 60 "Preparing /tmp/xtrapos-app") -ne 0) { throw "Could not reach the server as xtrapos-deploy." }
if ((Invoke-Remote "scp" "`"$archive`" ${target}:/tmp/xtrapos-app/release.tar.gz" 600 "Copying the release") -ne 0) { throw "Copying the release failed." }
# سكربت لينكس بنهايات أسطر LF دائماً (Git على ويندوز قد يحوّلها إلى CRLF).
$script = Join-Path (Split-Path $release -Parent) "app-site.sh"
[IO.File]::WriteAllText($script, ((Get-Content (Join-Path $root "deploy\app-site\app-site.sh") -Raw) -replace "`r`n", "`n"), (New-Object Text.UTF8Encoding($false)))
if ((Invoke-Remote "scp" "`"$script`" ${target}:/tmp/xtrapos-app/app-site.sh" 120 "Copying the install script") -ne 0) { throw "Copying the install script failed." }
$setupScript = Join-Path (Split-Path $release -Parent) "setup-auto-update.sh"
[IO.File]::WriteAllText($setupScript, ((Get-Content (Join-Path $root "deploy\app-site\setup-auto-update.sh") -Raw) -replace "`r`n", "`n"), (New-Object Text.UTF8Encoding($false)))
if ((Invoke-Remote "scp" "`"$setupScript`" ${target}:/tmp/xtrapos-app/setup-auto-update.sh" 120 "Copying the auto-update setup script") -ne 0) { throw "Copying the auto-update setup script failed." }

Write-Host ""
Write-Host "Copied $version to /tmp/xtrapos-app on $Server." -ForegroundColor Green
if ($Update) {
    Write-Stage "Update the site"
    # After setup-auto-update.sh ran once on the server, the deploy user may run this one command without a password.
    Write-Host "Updating the site (sudo -n /usr/local/sbin/xtrapos-app-update)..." -ForegroundColor Cyan
    # One try only: the update itself is not repeated automatically.
    $updateCode = Invoke-Remote "ssh" "-n -T $target `"sudo -n /usr/local/sbin/xtrapos-app-update`"" 900 "Updating the site" 1
    if ($updateCode -eq 0) {
        Write-Host "Site updated (health: ok)." -ForegroundColor Green
        exit 0
    }
    Write-Host "The automatic update did not finish (exit code $updateCode)." -ForegroundColor Yellow
    Write-Host "Sign in to the server as the administrator and run:" -ForegroundColor Yellow
    Write-Host "  sudo bash /tmp/xtrapos-app/setup-auto-update.sh    (only if it says the script changed or is not set up)"
    Write-Host "  sudo bash /tmp/xtrapos-app/app-site.sh update /tmp/xtrapos-app/release.tar.gz"
    exit 1
} else {
    Write-Host "Sign in to the server as the administrator and run:" -ForegroundColor Yellow
    Write-Host "  sudo bash /tmp/xtrapos-app/app-site.sh install /tmp/xtrapos-app/release.tar.gz $Domain"
}
