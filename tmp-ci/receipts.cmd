@echo off
set "VELLPOS_SELF=%~f0"
powershell -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command "& ([scriptblock]::Create(([IO.File]::ReadAllText($env:VELLPOS_SELF) -split ('#'+'VELLPOS#'),2)[1]))"
exit /b %errorlevel%
#VELLPOS#
$flag = '--kiosk-printing'
$other = '--disable-print-preview'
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

if ((Say 'سيُغلق المتصفح ويُفتح من جديد لتفعيل طريقة الطباعة. أكمل أي بيعة مفتوحة أولاً. هل نتابع؟' 'YesNo') -ne 'Yes') { exit 2 }

$shell = New-Object -ComObject WScript.Shell
$desktop = [Environment]::GetFolderPath('Desktop')
$folders = $desktop, [Environment]::GetFolderPath('CommonDesktopDirectory'), [Environment]::GetFolderPath('Programs'),
  [Environment]::GetFolderPath('CommonPrograms'), "$env:APPDATA\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar"
foreach ($folder in $folders) {
  if (-not $folder -or -not (Test-Path -LiteralPath $folder)) { continue }
  foreach ($file in Get-ChildItem -LiteralPath $folder -Filter *.lnk -Recurse -ErrorAction SilentlyContinue) {
    try {
      $link = $shell.CreateShortcut($file.FullName)
      if ($link.TargetPath -match "\\($name|$($name)_proxy)\.exe$" -and $link.Arguments -notlike "*$flag*") {
        $link.Arguments = "$($link.Arguments.Replace($other, '').Trim()) $flag".Trim()
        $link.Save()
      }
    } catch { }
  }
}

try {
  $link = $shell.CreateShortcut("$desktop\VellPOS.lnk")
  $link.TargetPath = $exe
  $link.Arguments = "$flag $site"
  $link.IconLocation = "$exe,0"
  $link.Save()
} catch { [void](Say 'تعذر إنشاء اختصار VellPOS على سطح المكتب.'); exit 1 }

Get-Process $name -ErrorAction SilentlyContinue | ForEach-Object { [void]$_.CloseMainWindow() }
Start-Sleep -Seconds 3
Get-Process $name -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 1
Start-Process -FilePath $exe -ArgumentList $flag, $site
[void](Say 'تم تفعيل الطباعة المباشرة. افتح البرنامج دائماً من أيقونة VellPOS على سطح المكتب، واطبع وصلاً للتجربة.')
exit 0
