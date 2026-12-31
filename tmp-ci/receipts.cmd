@echo off
set "VELLPOS_SELF=%~f0"
powershell -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command "& ([scriptblock]::Create(([IO.File]::ReadAllText($env:VELLPOS_SELF) -split ('#'+'VELLPOS#'),2)[1]))"
exit /b %errorlevel%
#VELLPOS#
$flag = '--kiosk-printing'
$site = 'http://127.0.0.1:8123'
$quiet = $env:VELLPOS_QUIET -eq '1'
Add-Type -AssemblyName System.Windows.Forms
function Say($text, $buttons = 'OK') {
  if ($quiet) { return 'Yes' }
  $rtl = [Windows.Forms.MessageBoxOptions]'RtlReading, RightAlign'
  return [Windows.Forms.MessageBox]::Show($text, 'VellPOS', $buttons, 'Information', 'Button1', $rtl)
}

$name = 'chrome'
$exe = $null
foreach ($key in "HKCU:\Software\Microsoft\Windows\CurrentVersion\App Paths\$name.exe", "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\$name.exe") {
  if (-not $exe -and (Test-Path $key)) { $exe = "$((Get-Item $key).GetValue(''))".Trim('"') }
}
if (-not $exe -or -not (Test-Path -LiteralPath $exe)) { [void](Say 'لم أجد المتصفح على هذا الكمبيوتر.'); exit 1 }

if ((Say 'سيُغلق المتصفح ويُفتح من جديد لتفعيل الطباعة المباشرة. أكمل أي بيعة مفتوحة أولاً. هل نتابع؟' 'YesNo') -ne 'Yes') { exit 2 }

$shell = New-Object -ComObject WScript.Shell
$desktop = [Environment]::GetFolderPath('Desktop')
$copy = Join-Path $env:TEMP 'vellpos-link.lnk'
$appCopy = Join-Path $env:TEMP 'vellpos-app.lnk'
$open = $null
$onDesktop = $false
# رقم التطبيق المثبّت من المتصفح يُحسب من عنوان الموقع (id في manifest.webmanifest هو "/").
$hash = [Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes("$site/"))
$app = -join ($hash[0..15] | ForEach-Object { [char](97 + ($_ -shr 4)); [char](97 + ($_ -band 15)) })
$folders = $desktop, [Environment]::GetFolderPath('CommonDesktopDirectory'), [Environment]::GetFolderPath('Programs'),
  [Environment]::GetFolderPath('CommonPrograms'), "$env:APPDATA\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar"
foreach ($folder in $folders) {
  if (-not $folder -or -not (Test-Path -LiteralPath $folder)) { continue }
  foreach ($file in Get-ChildItem -LiteralPath $folder -Filter *.lnk -Recurse -ErrorAction SilentlyContinue) {
    try {
      # أداة الاختصارات في ويندوز لا تقرأ ملفاً اسمه عربي، فنعدّل نسخة باسم إنجليزي ثم نعيدها.
      Copy-Item -LiteralPath $file.FullName -Destination $copy -Force
      $link = $shell.CreateShortcut($copy)
      if ($link.TargetPath -notmatch "\\($name|$($name)_proxy)\.exe$") { continue }
      if ($link.Arguments -notlike "*$flag*") {
        $link.Arguments = "$($link.Arguments.Replace('--disable-print-preview', '')) $flag".Trim()
        $link.Save()
        Copy-Item -LiteralPath $copy -Destination $file.FullName -Force
      }
      if ($link.Arguments -like "*--app-id=$app*") {
        $open = $link.Arguments
        Copy-Item -LiteralPath $copy -Destination $appCopy -Force
        if ($folder -eq $desktop) { $onDesktop = $true }
      }
    } catch { }
  }
}

$icon = "$desktop\VellPOS.lnk"
try {
  if ($open) {
    # البرنامج مثبّت كتطبيق: يُفتح التطبيق نفسه، وتُزال أيقونة المتصفح التي وضعها هذا الملف سابقاً.
    if (Test-Path -LiteralPath $icon) {
      $old = $shell.CreateShortcut($icon)
      if ($old.Arguments -eq "$flag $site") { Remove-Item -LiteralPath $icon -Force }
    }
    if (-not $onDesktop) { Copy-Item -LiteralPath $appCopy -Destination $icon -Force }
  } else {
    $open = "$flag $site"
    $link = $shell.CreateShortcut($icon)
    $link.TargetPath = $exe
    $link.Arguments = $open
    $link.IconLocation = "$exe,0"
    $link.Save()
  }
} catch { [void](Say 'تعذر إنشاء اختصار VellPOS على سطح المكتب.'); exit 1 }

Get-Process $name -ErrorAction SilentlyContinue | ForEach-Object { [void]$_.CloseMainWindow() }
Start-Sleep -Seconds 3
Get-Process $name -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 1
Start-Process -FilePath $exe -ArgumentList $open
[void](Say 'تم تفعيل الطباعة المباشرة. افتح البرنامج دائماً من أيقونة VellPOS على سطح المكتب، واطبع وصلاً للتجربة.')
exit 0
