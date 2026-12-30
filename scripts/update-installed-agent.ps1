$ErrorActionPreference = "Stop"
$source = Join-Path (Split-Path -Parent $PSScriptRoot) "artifacts\branch-agent-publish"
$dest = "C:\Program Files\XtraPOS\BranchAgent"
if (-not (Test-Path (Join-Path $source "XtraPOS.Api.exe"))) {
    throw "Agent publish was not found."
}
if (-not (Test-Path (Join-Path $source "wwwroot\index.html"))) {
    throw "Local web files were not found."
}

# Disabled while copying: the updater starts a stopped service again, but never a disabled one.
& sc.exe config XtraPOSBranchAgent start= disabled
& sc.exe stop XtraPOSBranchAgent
Start-Sleep -Seconds 4
& robocopy $source $dest /E /XD App_Data /R:1 /W:1
$copyCode = $LASTEXITCODE
& sc.exe config XtraPOSBranchAgent start= auto
if ($copyCode -ge 8) {
    throw "Copy failed with robocopy code $copyCode."
}
& sc.exe start XtraPOSBranchAgent
Start-Sleep -Seconds 5
$exe = Join-Path $dest "XtraPOS.Api.exe"
Push-Location $dest
try {
    & $exe --apply-branch-migrations --confirm-database XtraPOS_Branch
    if ($LASTEXITCODE -ne 0) {
        Write-Host "Branch migrations were not applied. The service is running."
    }
}
finally {
    Pop-Location
}
& sc.exe query XtraPOSBranchAgent
