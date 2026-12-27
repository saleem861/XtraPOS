# Pull, test, and publish in one run. Stops at the first step that fails and says which one.
#
#   powershell -ExecutionPolicy Bypass -File .\scripts\pull-test-publish.ps1 -DotnetFilter "FullyQualifiedName~PosDeviceSettings" -WebTests src/components/DeviceInitialValuesScreen.test.tsx
#
# -DotnetFilter  dotnet test filter (omit to skip server tests)
# -WebTests      vitest files under src/XtraPOS.Web, space or comma separated (omit to skip web tests)
# -SkipPublish   stop after the tests
# -ForceWebTests run the web tests here even when GitHub already passed them for the same code
#
# Keep this file ASCII: Windows PowerShell 5.1 misreads UTF-8 without a BOM.
param(
  [string]$DotnetFilter = "",
  [string[]]$WebTests = @(),
  [switch]$SkipPublish,
  [switch]$ForceWebTests
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root

function Invoke-Step([string]$name, [scriptblock]$body) {
  Write-Host ""
  Write-Host "=== $name  ($(Get-Date -Format 'HH:mm:ss'))" -ForegroundColor Cyan
  $watch = [System.Diagnostics.Stopwatch]::StartNew()
  $global:LASTEXITCODE = 0
  try {
    & $body
  } catch {
    Write-Host "STOPPED at: $name" -ForegroundColor Red
    Write-Host $_.Exception.Message -ForegroundColor Red
    exit 1
  }
  if ($LASTEXITCODE -ne 0) {
    Write-Host "STOPPED at: $name (exit code $LASTEXITCODE)" -ForegroundColor Red
    exit $LASTEXITCODE
  }
  Write-Host "OK: $name ($([int]$watch.Elapsed.TotalSeconds) s)" -ForegroundColor Green
}

# True when GitHub CI already ran the whole web test suite on exactly this code: either on this commit,
# or on the merged pull request when its files are identical to this commit. Any doubt or error means false.
function Test-WebTestsPassedOnGitHub {
  $ErrorActionPreference = 'Continue'
  $repo = 'repos/saleem861/xtrapos'
  $job = 'check-runs?check_name=Frontend%20test%20and%20build'
  try {
    $head = ([string](git rev-parse HEAD)).Trim()
    $tree = ([string](git rev-parse 'HEAD^{tree}')).Trim()
    if ($head.Length -ne 40 -or $tree.Length -ne 40) { return $false }
    if (git status --porcelain --untracked-files=no) { return $false }
    $commits = @($head)
    $prHead = [string](gh api "$repo/commits/$head/pulls" --jq '.[0].head.sha' 2>$null)
    if ($LASTEXITCODE -eq 0 -and $prHead.Length -eq 40) {
      $prTree = [string](gh api "$repo/git/commits/$prHead" --jq '.tree.sha' 2>$null)
      if ($LASTEXITCODE -eq 0 -and $prTree -eq $tree) { $commits += $prHead }
    }
    foreach ($commit in $commits) {
      $result = [string](gh api "$repo/commits/$commit/$job" --jq '.check_runs[0].conclusion' 2>$null)
      if ($LASTEXITCODE -eq 0 -and $result -eq 'success') { return $true }
    }
  } catch { }
  return $false
}

# Google Drive drops desktop.ini files inside .git, which breaks git ("bad object refs/desktop.ini").
Invoke-Step "Clean desktop.ini inside .git" {
  $found = @(Get-ChildItem (Join-Path $root '.git') -Recurse -Force -Filter desktop.ini -ErrorAction SilentlyContinue)
  if ($found.Count -gt 0) {
    $to = 'D:\XtraPOS-duplicates\git-desktop-ini'
    New-Item -ItemType Directory -Force -Path $to | Out-Null
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $i = 0
    foreach ($file in $found) {
      $i++
      $name = "$stamp-$i-" + ($file.DirectoryName -replace '[\\:]', '_') + '.ini'
      Move-Item -LiteralPath $file.FullName -Destination (Join-Path $to $name) -Force
    }
    Write-Host "Moved $($found.Count) desktop.ini file(s) to $to"
  }
}

Invoke-Step "git pull" { git -c gc.auto=0 pull --ff-only }

if ($DotnetFilter) {
  Invoke-Step "Server build and tests" {
    dotnet test (Join-Path $root 'tests\XtraPOS.Api.Tests\XtraPOS.Api.Tests.csproj') --filter $DotnetFilter --nologo -v q
  }
}

# Accept one quoted string with several files ("a.test.tsx b.test.tsx" or "a,b").
$WebTests = @($WebTests | ForEach-Object { $_ -split '[\s,]+' } | Where-Object { $_ })

if ($WebTests.Count -gt 0 -or -not $SkipPublish) {
  # A new web package (zxing-wasm, PR 321) never reached the tests with git pull alone.
  # Run npm ci only when package-lock.json is newer than the last install, so normal deploys stay fast.
  $web = Join-Path $root 'src\XtraPOS.Web'
  $lock = Join-Path $web 'package-lock.json'
  $installed = Join-Path $web 'node_modules\.package-lock.json'
  if (-not (Test-Path $installed) -or (Get-Item $lock).LastWriteTimeUtc -gt (Get-Item $installed -Force).LastWriteTimeUtc) {
    Invoke-Step "npm ci (web packages changed)" {
      Push-Location $web
      try { npm ci --no-audit --no-fund } finally { Pop-Location }
    }
  }
}

if ($WebTests.Count -gt 0) {
  if (-not $ForceWebTests -and (Test-WebTestsPassedOnGitHub)) {
    Write-Host ""
    Write-Host "=== Web tests skipped: GitHub CI passed the full web test suite on this same code" -ForegroundColor Cyan
  } else {
    Invoke-Step "Web tests" {
      Push-Location (Join-Path $root 'src\XtraPOS.Web')
      try { npx vitest run @WebTests --silent } finally { Pop-Location }
    }
  }
}

if (-not $SkipPublish) {
  Invoke-Step "Publish" {
    powershell -ExecutionPolicy Bypass -File (Join-Path $root 'scripts\publish-branch-release.ps1')
  }
}

Write-Host ""
Write-Host "ALL STEPS PASSED" -ForegroundColor Green
