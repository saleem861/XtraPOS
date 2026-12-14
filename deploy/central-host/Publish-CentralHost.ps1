# Build the XtraPOS central host release (owner note 21) and copy it to the Linux server.
# It builds from the current local checkout (run it after "git pull" on main), removes local secrets
# from the package, and copies it to /tmp/xtrapos-central on the server with the deploy key.
# It does not restart anything on the server. The owner then runs the printed sudo command himself.
param(
    [string]$Domain = "vellpos.com",
    [string]$Server = "69.197.178.239",
    [switch]$Update
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
# Deploy key: $env:XTRAPOS_DEPLOY_KEY, else the repo .ssh folder, else %USERPROFILE%\.ssh
# (a PC whose repo sits in a cloud-synced folder keeps its own key out of the repo).
$key = if ($env:XTRAPOS_DEPLOY_KEY) { $env:XTRAPOS_DEPLOY_KEY } else { Join-Path $root ".ssh\xtrapos_staging_deploy" }
if (-not $env:XTRAPOS_DEPLOY_KEY -and -not (Test-Path $key)) { $key = Join-Path $env:USERPROFILE ".ssh\xtrapos_staging_deploy" }
$target = "xtrapos-deploy@$Server"
if (-not (Test-Path $key)) { throw "The deploy SSH key was not found at $key." }

$sha = (& git -C $root rev-parse HEAD).Trim()
if ($sha.Length -ne 40) { throw "The local git commit SHA is required." }
$version = "central-$(Get-Date -Format 'yyyyMMdd-HHmmss')-$($sha.Substring(0, 7))"
$release = Join-Path $root "artifacts\staging\$version"
$apiOut = Join-Path $release "api"
New-Item -ItemType Directory -Force -Path $apiOut | Out-Null

$env:VITE_RELEASE_SERIAL = $version
Push-Location (Join-Path $root "src\XtraPOS.Web")
try {
    npm ci
    if ($LASTEXITCODE -ne 0) { throw "npm ci failed." }
    npm run build
    if ($LASTEXITCODE -ne 0) { throw "Frontend build failed." }
}
finally { Pop-Location }

dotnet publish (Join-Path $root "src\XtraPOS.Api\XtraPOS.Api.csproj") -c Release -o $apiOut --no-self-contained
if ($LASTEXITCODE -ne 0) { throw "API publish failed." }
$webRoot = Join-Path $apiOut "wwwroot"
if (Test-Path $webRoot) { Remove-Item $webRoot -Recurse -Force }
New-Item -ItemType Directory -Force -Path $webRoot | Out-Null
Copy-Item (Join-Path $root "src\XtraPOS.Web\dist\*") $webRoot -Recurse -Force

. (Join-Path $root "deploy\Remove-StagingRuntimeFiles.ps1")
Remove-StagingRuntimeFiles -ReleaseRoot $release

$archive = Join-Path $release "release.tar.gz"
tar -czf $archive -C $apiOut .
if ($LASTEXITCODE -ne 0) { throw "Packing the release failed." }

$scp = (Get-Command scp -ErrorAction SilentlyContinue)
if (-not $scp) { throw "scp (OpenSSH client) is required." }
& ssh -i $key -o BatchMode=yes -o IdentitiesOnly=yes -o ConnectTimeout=20 $target "mkdir -p /tmp/xtrapos-central && chmod 755 /tmp/xtrapos-central"
if ($LASTEXITCODE -ne 0) { throw "Could not reach the server as xtrapos-deploy." }
& scp -i $key -o BatchMode=yes -o IdentitiesOnly=yes $archive (Join-Path $root "deploy\central-host\central-host.sh") "${target}:/tmp/xtrapos-central/"
if ($LASTEXITCODE -ne 0) { throw "Copying the release failed." }

Write-Host ""
Write-Host "Copied $version to /tmp/xtrapos-central on $Server." -ForegroundColor Green
Write-Host "Now sign in to the server as the administrator and run:" -ForegroundColor Yellow
if ($Update) {
    Write-Host "  sudo bash /tmp/xtrapos-central/central-host.sh update /tmp/xtrapos-central/release.tar.gz"
} else {
    Write-Host "  sudo bash /tmp/xtrapos-central/central-host.sh install /tmp/xtrapos-central/release.tar.gz $Domain"
}
