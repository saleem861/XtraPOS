# Build the local XtraPOS release and copy it to staging over SSH.
# This script does not use GitHub. It stops when the staging account still
# cannot write /opt/xtrapos-staging or the isolated central database is not selected.
param(
    [switch]$WriteCentral,
    [string]$CentralServer,
    [int]$CentralPort = 0,
    [string]$CentralUsername = "xtrapos_staging_central"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$bash = "C:\Program Files\Git\bin\bash.exe"
# Deploy key: $env:XTRAPOS_DEPLOY_KEY, else the repo .ssh folder, else %USERPROFILE%\.ssh
# (a PC whose repo sits in a cloud-synced folder keeps its own key out of the repo).
$key = if ($env:XTRAPOS_DEPLOY_KEY) { $env:XTRAPOS_DEPLOY_KEY } else { Join-Path $root ".ssh\xtrapos_staging_deploy" }
if (-not $env:XTRAPOS_DEPLOY_KEY -and -not (Test-Path $key)) { $key = Join-Path $env:USERPROFILE ".ssh\xtrapos_staging_deploy" }
$target = "xtrapos-deploy@69.197.178.239"
function To-GitBashPath([string]$path) {
    $full = [IO.Path]::GetFullPath($path)
    return "/" + $full.Substring(0, 1).ToLower() + ($full.Substring(2) -replace '\\', '/')
}
$keyBash = To-GitBashPath $key
$rootBash = To-GitBashPath $root
if (-not (Test-Path $key)) { throw "Staging SSH key was not found." }
if (-not (Test-Path $bash)) { throw "Git Bash is required for the release scan and SSH copy." }

$sshBase = @("-i", $key, "-o", "BatchMode=yes", "-o", "IdentitiesOnly=yes", "-o", "ConnectTimeout=20", $target)
$writable = & $bash -lc "ssh -i '$keyBash' -o BatchMode=yes -o IdentitiesOnly=yes -o ConnectTimeout=20 $target 'test -w /opt/xtrapos-staging/releases && echo WRITABLE || echo DENIED'"
if ($writable -ne "WRITABLE") {
    throw "xtrapos-deploy cannot write /opt/xtrapos-staging/releases. An administrator must run deploy/staging-admin-setup.sh first. No files were copied."
}

$sha = (& git -C $root rev-parse HEAD).Trim()
if ($sha.Length -ne 40) { throw "The local git commit SHA is required for the release manifest." }
$version = "$(Get-Date -Format 'yyyyMMdd-HHmmss')-$($sha.Substring(0, 7))"
$release = Join-Path $root "artifacts\staging\$version"
$apiOut = Join-Path $release "api"
$webOut = Join-Path $release "web"

$env:VITE_RELEASE_SERIAL = $version
Push-Location (Join-Path $root "src\XtraPOS.Web")
try {
    npm ci
    if ($LASTEXITCODE -ne 0) { throw "npm ci failed." }
    npm test
    if ($LASTEXITCODE -ne 0) { throw "Frontend tests failed." }
    npm run build
    if ($LASTEXITCODE -ne 0) { throw "Frontend build failed." }
}
finally { Pop-Location }

New-Item -ItemType Directory -Force -Path $apiOut, $webOut | Out-Null
Copy-Item (Join-Path $root "src\XtraPOS.Web\dist\*") $webOut -Recurse -Force
dotnet publish (Join-Path $root "src\XtraPOS.Api\XtraPOS.Api.csproj") -c Release -o $apiOut --no-self-contained
if ($LASTEXITCODE -ne 0) { throw "API publish failed." }
. (Join-Path $PSScriptRoot "Remove-StagingRuntimeFiles.ps1")
Remove-StagingRuntimeFiles -ReleaseRoot $release

$downloads = Join-Path $webOut "downloads"
New-Item -ItemType Directory -Force -Path $downloads | Out-Null
$agentPublish = Join-Path $root "artifacts\branch-agent-publish"
$setupPublish = Join-Path $root "artifacts\branch-agent-setup"
if (Test-Path $agentPublish) { Remove-Item $agentPublish -Recurse -Force }
if (Test-Path $setupPublish) { Remove-Item $setupPublish -Recurse -Force }
dotnet publish (Join-Path $root "src\XtraPOS.Api\XtraPOS.Api.csproj") -c Release -r win-x64 --self-contained true -o $agentPublish
if ($LASTEXITCODE -ne 0) { throw "Branch agent publish failed." }
foreach ($runtimeFile in @("hostfxr.dll", "coreclr.dll", "Microsoft.AspNetCore.dll")) {
    if (-not (Test-Path (Join-Path $agentPublish $runtimeFile))) { throw "The branch agent package is missing $runtimeFile; it must be published self-contained." }
}
Get-ChildItem $agentPublish -Filter "appsettings.*.json" | Remove-Item -Force
$agentSettings = Join-Path $agentPublish "appsettings.json"
$prepared = Get-Content $agentSettings -Raw | ConvertFrom-Json
$prepared.Membership.Enabled = $true
$prepared.Membership.GoogleLoginEnabled = $true
$prepared.Membership.AppleLoginEnabled = $false
$prepared.Membership.RequireVerificationForSpecialPrices = $false
if ([string]::IsNullOrWhiteSpace([string]$prepared.Membership.GoogleClientId)) {
    $prepared.Membership | Add-Member -MemberType NoteProperty -Name GoogleClientId -Value "998725042091-t1p0fv71s7ajkbs104s62if1c1oviqmd.apps.googleusercontent.com"
}
if ([string]::IsNullOrWhiteSpace([string]$prepared.Membership.PublicOrigin)) {
    $prepared.Membership | Add-Member -MemberType NoteProperty -Name PublicOrigin -Value "https://test-pos.sharbelfashion.com"
}
$prepared | ConvertTo-Json -Depth 8 | Set-Content $agentSettings -Encoding utf8
$agentWeb = Join-Path $agentPublish "wwwroot"
New-Item -ItemType Directory -Force -Path $agentWeb | Out-Null
Copy-Item (Join-Path $root "src\XtraPOS.Web\dist\*") $agentWeb -Recurse -Force
$agentUpdater = Join-Path $agentPublish "Updater"
New-Item -ItemType Directory -Force -Path $agentUpdater | Out-Null
Copy-Item (Join-Path $root "deploy\updater\*.ps1") $agentUpdater -Force
dotnet publish (Join-Path $root "src\XtraPOS.BranchAgent.Setup\XtraPOS.BranchAgent.Setup.csproj") -c Release -r win-x64 --self-contained true /p:PublishSingleFile=true /p:EnableCompressionInSingleFile=true /p:IncludeNativeLibrariesForSelfExtract=true -o $setupPublish
if ($LASTEXITCODE -ne 0) { throw "Branch agent installer publish failed." }
$zip = Join-Path $downloads "branch-agent.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
$files = @(Get-ChildItem $agentPublish -Force | ForEach-Object { $_.FullName })
Compress-Archive -Path $files -DestinationPath $zip
Copy-Item (Join-Path $setupPublish "XtraPOS-BranchAgent-Setup.exe") (Join-Path $downloads "XtraPOS-BranchAgent-Setup.exe") -Force
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -Path (Join-Path $downloads "branch-agent.sha256") -Value $hash -Encoding ascii
Set-Content -Path (Join-Path $downloads "branch-agent.json") -Value (@{ version = "0.3.0"; sha256 = $hash } | ConvertTo-Json) -Encoding ascii

$manifest = @{
    version = $version
    sha = $sha
    createdAt = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
    migrations = "not-applied"
} | ConvertTo-Json
Set-Content -Path (Join-Path $release "release.json") -Value $manifest -Encoding ascii
Set-Content -Path (Join-Path $webOut "release.json") -Value $manifest -Encoding ascii
& $bash -lc "bash '$rootBash/deploy/scan-release.sh' '$rootBash/artifacts/staging/$version'"
if ($LASTEXITCODE -ne 0) { throw "Release scan failed." }

& $bash -lc "ssh -i '$keyBash' -o BatchMode=yes -o IdentitiesOnly=yes $target 'mkdir -p /opt/xtrapos-staging/releases/$version && test -d /opt/xtrapos-staging/releases/$version'"
if ($LASTEXITCODE -ne 0) { throw "Could not create the remote release directory." }
& $bash -lc "scp -i '$keyBash' -o BatchMode=yes -o IdentitiesOnly=yes -r '$rootBash/artifacts/staging/$version/.' '${target}:/opt/xtrapos-staging/releases/$version/'"
if ($LASTEXITCODE -ne 0) { throw "SCP failed. The current release was not changed." }

if ($WriteCentral) {
    if (-not $CentralServer -or $CentralPort -lt 1) { throw "WriteCentral requires -CentralServer and -CentralPort." }
    $secure = Read-Host "Password for $CentralUsername" -AsSecureString
    $password = [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure))
    if ([string]::IsNullOrWhiteSpace($password)) { throw "Password was empty." }
    $password | & $bash -lc "ssh -i '$keyBash' -o BatchMode=yes -o IdentitiesOnly=yes $target 'sudo -n /usr/local/sbin/xtrapos-staging-activate write-central $version $CentralServer $CentralPort $CentralUsername'"
    $password = $null
    if ($LASTEXITCODE -ne 0) { throw "Central connection was not saved. The release pointer was not changed." }
}

& $bash -lc "ssh -i '$keyBash' -o BatchMode=yes -o IdentitiesOnly=yes $target 'sudo -n /usr/local/sbin/xtrapos-staging-activate activate $version'"
if ($LASTEXITCODE -ne 0) { throw "Activation failed. The helper restores the previous staging pointer when the new service does not become healthy." }
& $bash -lc "ssh -i '$keyBash' -o BatchMode=yes -o IdentitiesOnly=yes $target 'sed -i s/not-applied/applied-on-activate/ /opt/xtrapos-staging/current/release.json /opt/xtrapos-staging/current/web/release.json'"
$installedAgent = "C:\Program Files\XtraPOS\BranchAgent\XtraPOS.Api.exe"
if (Test-Path $installedAgent) {
    & powershell -NoProfile -File (Join-Path $root "scripts\update-installed-agent.ps1")
    if ($LASTEXITCODE -ne 0) { throw "The public site was updated, but the local branch database XtraPOS_Branch was not migrated." }
}
if ($LASTEXITCODE -ne 0) { throw "The release is active, but release.json still says migrations were not applied." }
Write-Host "Staging release $version is active. SHA $sha"

