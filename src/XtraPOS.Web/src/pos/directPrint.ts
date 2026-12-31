/**
 * «تفعيل الطباعة المباشرة»: ملف يفتحه المستخدم مرة واحدة على ويندوز، فيضيف --kiosk-printing إلى خانة الهدف في
 * اختصارات Chrome وEdge، ويضع اختصار VellPOS على سطح المكتب، ثم يعيد فتح المتصفح. لا خدمة ولا برنامج يبقى يعمل.
 * الموقع لا يستطيع تعديل ويندوز بنفسه، ولذلك يفتح المستخدم الملف بيده.
 */
const MODES = {
  /** الوصل: يخرج مباشرة بلا نافذة. */
  receipts: { file: "VellPOS-Direct-Print.cmd", flag: "--kiosk-printing", done: "تم تفعيل الطباعة المباشرة. افتح البرنامج دائماً من أيقونة VellPOS على سطح المكتب، واطبع وصلاً للتجربة." },
  /**
   * الباركود: نافذة ويندوز بدل نافذة Chrome. معاينة Chrome تقلب كل ورق عرضه أكبر من طوله (صف الرول 105×25 يصبح 25×105)،
   * فيطلع الباركود بالطول أو تمشي ملصقات فارغة (المالك 31 ديسمبر 2026، TSC TTP-244 Pro). نافذة ويندوز تأخذ ورق الطابعة كما هو.
   */
  labels: { file: "VellPOS-Label-Print.cmd", flag: "--disable-print-preview", done: "تم. افتح البرنامج دائماً من أيقونة VellPOS على سطح المكتب، واطبع ملصقين للتجربة." },
};
export type DirectPrintMode = keyof typeof MODES;

const SCRIPT = String.raw`$flag = '__FLAG__'
$other = '__OTHER__'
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
[void](Say '__DONE__')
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

export function directPrintFile(mode: DirectPrintMode = "receipts", site = window.location.origin, agent = navigator.userAgent): string {
  const { flag, done } = MODES[mode];
  const text = `${LAUNCHER}\n${SCRIPT.replace("__FLAG__", flag).replace("__OTHER__", MODES[mode === "labels" ? "receipts" : "labels"].flag).replace("__DONE__", done).replace("__SITE__", new URL(site).origin).replace("__BROWSER__", /\bEdg\//.test(agent) ? "msedge" : "chrome")}`;
  return text.replace(/\r?\n/g, "\r\n");
}

export function downloadDirectPrintFile(mode: DirectPrintMode = "receipts") {
  const url = URL.createObjectURL(new Blob([directPrintFile(mode)], { type: "application/octet-stream" }));
  const link = document.createElement("a");
  link.href = url;
  link.download = MODES[mode].file;
  link.click();
  window.setTimeout(() => URL.revokeObjectURL(url), 10_000);
}
