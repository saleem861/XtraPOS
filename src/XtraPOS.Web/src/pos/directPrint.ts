import { installHelper } from "../labels/helperScript";

/**
 * «تفعيل الطباعة المباشرة»: ملف يفتحه المستخدم مرة واحدة على ويندوز، فيضيف --kiosk-printing إلى خانة الهدف في
 * اختصارات Chrome وEdge، ثم يعيد فتح التطبيق المثبّت إن وُجد، وإلا يضع اختصار VellPOS على سطح المكتب ويفتح المتصفح. لا خدمة ولا برنامج يبقى يعمل.
 * الموقع لا يستطيع تعديل ويندوز بنفسه، ولذلك يفتح المستخدم الملف بيده.
 */
export const DIRECT_PRINT_FILE = "VellPOS-Direct-Print.cmd";

const SCRIPT = String.raw`$flag = '--kiosk-printing --use-system-default-printer'
$site = '__SITE__'
$quiet = $env:VELLPOS_QUIET -eq '1'
Add-Type -AssemblyName System.Windows.Forms
function Say($text, $buttons = 'OK') {
  if ($quiet) { return 'Yes' }
  $rtl = [Windows.Forms.MessageBoxOptions]'RtlReading, RightAlign'
  return [Windows.Forms.MessageBox]::Show($text, 'VellPOS', $buttons, 'Information', 'Button1', $rtl)
}

$name = '__BROWSER__'
$exe = $null
foreach ($key in "HKCU:\Software\Microsoft\Windows\CurrentVersion\App Paths\$name.exe", "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\$name.exe") {
  if (-not $exe -and (Test-Path $key)) { $exe = "$((Get-Item $key).GetValue(''))".Trim('"') }
}
if (-not $exe -or -not (Test-Path -LiteralPath $exe)) { [void](Say 'لم أجد المتصفح على هذا الكمبيوتر.'); exit 1 }

if ((Say 'سيُغلق المتصفح ويُفتح من جديد لتفعيل الطباعة المباشرة. أكمل أي بيعة مفتوحة أولاً. هل نتابع؟' 'YesNo') -ne 'Yes') { exit 2 }

$shell = New-Object -ComObject WScript.Shell
$desktop = [Environment]::GetFolderPath('Desktop')
# طابعة الوصولات: تصبح الافتراضية في ويندوز، ومنها يأخذ المتصفح طابعته دائماً. تُغيَّر لاحقاً من القيم الأولية.
Add-Type -AssemblyName System.Drawing
$printers = @([Drawing.Printing.PrinterSettings]::InstalledPrinters | ForEach-Object { "$_" })
if ($printers.Count -and -not $quiet) {
  $form = New-Object Windows.Forms.Form -Property @{ Text = 'VellPOS'; RightToLeft = 'Yes'; RightToLeftLayout = $true; ClientSize = '420,150'; StartPosition = 'CenterScreen'; FormBorderStyle = 'FixedDialog'; MaximizeBox = $false; MinimizeBox = $false; TopMost = $true; Font = (New-Object Drawing.Font 'Segoe UI', 11) }
  $text = New-Object Windows.Forms.Label -Property @{ Text = 'اختر طابعة الوصولات:'; Location = '16,14'; AutoSize = $true }
  $list = New-Object Windows.Forms.ComboBox -Property @{ DropDownStyle = 'DropDownList'; Location = '16,46'; Width = 388 }
  $list.Items.AddRange($printers)
  $list.SelectedItem = (New-Object Drawing.Printing.PrinterSettings).PrinterName
  if ($list.SelectedIndex -lt 0) { $list.SelectedIndex = 0 }
  $ok = New-Object Windows.Forms.Button -Property @{ Text = 'متابعة'; Location = '16,96'; Size = '120,38'; DialogResult = 'OK' }
  $form.AcceptButton = $ok
  $form.Controls.AddRange(@($text, $list, $ok))
  if ($form.ShowDialog() -ne 'OK') { exit 2 }
  try {
    Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows NT\CurrentVersion\Windows' -Name LegacyDefaultPrinterMode -Type DWord -Value 1
    (New-Object -ComObject WScript.Network).SetDefaultPrinter([string]$list.SelectedItem)
  } catch { [void](Say "تعذر اختيار الطابعة: $($_.Exception.Message)"); exit 1 }
}

# أداة الباركود واختيار الطابعات من داخل البرنامج (labels/helperScript.ts). تعذرها لا يوقف الوصل المباشر.
try {
__HELPER__
  if ('__TICKET__') { & ([scriptblock]::Create($script)) 'vellpos-labels:__TICKET__' }
} catch { }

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
        $link.Arguments = "$($link.Arguments.Replace('--disable-print-preview', '').Replace('--kiosk-printing', '').Trim()) $flag".Trim()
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
      if ($old.Arguments -like "--kiosk-printing*$site") { Remove-Item -LiteralPath $icon -Force }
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
`;

/** سطر التشغيل يقرأ النص الذي بعد العلامة بترميز UTF-8، فتظهر العربية صحيحة مهما كانت لغة ويندوز. */
const LAUNCHER = [
  "@echo off",
  'set "VELLPOS_SELF=%~f0"',
  `powershell -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command "& ([scriptblock]::Create(([IO.File]::ReadAllText($env:VELLPOS_SELF) -split ('#'+'VELLPOS#'),2)[1]))"`,
  "exit /b %errorlevel%",
  "#VELLPOS#",
].join("\n");

export const isWindows = () => /windows nt/i.test(navigator.userAgent);

export function directPrintFile(ticket = "", site = window.location.origin, agent = navigator.userAgent): string {
  return cmdFile(SCRIPT.replace("__HELPER__", () => installHelper(site)).replaceAll("__TICKET__", ticket.replace(/[^A-Za-z0-9]/g, "")).replace("__SITE__", new URL(site).origin).replace("__BROWSER__", /\bEdg\//.test(agent) ? "msedge" : "chrome"));
}

/** ملف cmd يشغّل نص PowerShell الذي بعده، بسطور ويندوز. */
export const cmdFile = (script: string) => `${LAUNCHER}\n${script}`.replace(/\r?\n/g, "\r\n");

export function saveCmdFile(name: string, text: string) {
  const url = URL.createObjectURL(new Blob([text], { type: "application/octet-stream" }));
  const link = document.createElement("a");
  link.href = url;
  link.download = name;
  link.click();
  window.setTimeout(() => URL.revokeObjectURL(url), 10_000);
}
