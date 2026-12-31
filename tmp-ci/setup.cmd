@echo off
set "VELLPOS_SELF=%~f0"
powershell -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command "& ([scriptblock]::Create(([IO.File]::ReadAllText($env:VELLPOS_SELF) -split ('#'+'VELLPOS#'),2)[1]))"
exit /b %errorlevel%
#VELLPOS#
$quiet = $env:VELLPOS_QUIET -eq '1'
Add-Type -AssemblyName System.Windows.Forms
function Say($text, $buttons = 'OK') {
  if ($quiet) { return 'Yes' }
  $rtl = [Windows.Forms.MessageBoxOptions]'RtlReading, RightAlign'
  return [Windows.Forms.MessageBox]::Show($text, 'VellPOS', $buttons, 'Information', 'Button1', $rtl)
}
if ((Say 'تفعيل طباعة الباركود على هذا الكمبيوتر. لا يُغلق المتصفح، ولا تتغير طباعة الوصل. هل نتابع؟' 'YesNo') -ne 'Yes') { exit 2 }
try {
$script = @'
param([string]$link)
$ErrorActionPreference = 'Stop'
if ($link -notmatch '^vellpos-labels:/*([A-Za-z0-9]{32,64})/?$') { return }
$url = 'http://127.0.0.1:8123/api/labels/tickets/' + $Matches[1]
Add-Type -AssemblyName System.Drawing
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
$web = New-Object Net.WebClient
$web.Encoding = [Text.Encoding]::UTF8
if ($web.Proxy) { $web.Proxy.Credentials = [Net.CredentialCache]::DefaultCredentials }
$inch = 25.4

function ModuleDots($width, $modules, $dpi) {
  $dot = $inch / $dpi
  $dots = [Math]::Min([Math]::Floor($width / $dot / ($modules + 20) + 0.0001), [Math]::Max(1, [Math]::Floor(0.5 / $dot + 0.0001)))
  if ($dots * $dot -lt 0.16) { return 0 }
  return [int]$dots
}
function Modules([string]$bars) { $sum = 0; foreach ($c in $bars.ToCharArray()) { $sum += [int]$c - 48 }; return $sum }

function DrawBars($g, [string]$bars, $x, $y, $box) {
  if (-not $bars) { return }
  $modules = Modules $bars
  $dots = ModuleDots $box.w $modules $g.DpiX
  if ($dots -eq 0) { return }
  $g.PageUnit = 'Pixel'
  $left = [int][Math]::Round(($x + $box.x + $box.w / 2) / $inch * $g.DpiX - $modules * $dots / 2)
  $top = [int][Math]::Round(($y + $box.y) / $inch * $g.DpiY)
  $height = [Math]::Max(1, [int][Math]::Round($box.h / $inch * $g.DpiY))
  $black = $true
  foreach ($c in $bars.ToCharArray()) {
    $wide = ([int]$c - 48) * $dots
    if ($black) { $g.FillRectangle([Drawing.Brushes]::Black, $left, $top, $wide, $height) }
    $left += $wide
    $black = -not $black
  }
  $g.PageUnit = 'Millimeter'
}

function DrawText($g, [string]$text, $x, $y, $box, $bold, $rtl) {
  if (-not $text -or -not $text.Trim()) { return }
  $area = New-Object Drawing.RectangleF ([single]($x + $box.x)), ([single]($y + $box.y)), ([single]$box.w), ([single]$box.h)
  $format = New-Object Drawing.StringFormat
  $format.Alignment = 'Center'
  $format.LineAlignment = 'Center'
  $format.Trimming = 'EllipsisCharacter'
  $flags = 0
  if ($rtl) { $flags = $flags -bor [int][Drawing.StringFormatFlags]::DirectionRightToLeft }
  if ($box.lines -le 1) { $flags = $flags -bor [int][Drawing.StringFormatFlags]::NoWrap }
  $format.FormatFlags = [Drawing.StringFormatFlags]$flags
  $style = 'Regular'
  if ($bold) { $style = 'Bold' }
  $room = 10000
  if ($box.lines -gt 1) { $room = $box.w }
  $size = [double]$box.size
  $smallest = [Math]::Min($size, 1.7)
  while ($true) {
    $font = New-Object Drawing.Font 'Arial', ([single]$size), ([Drawing.FontStyle]$style), ([Drawing.GraphicsUnit]::Millimeter)
    $needed = $g.MeasureString($text, $font, (New-Object Drawing.SizeF ([single]$room), ([single]10000)), $format)
    if ($size -le $smallest -or ($needed.Width -le $box.w + 0.05 -and $needed.Height -le $box.h * 1.08)) {
      $g.DrawString($text, $font, [Drawing.Brushes]::Black, $area, $format)
      $font.Dispose()
      return
    }
    $font.Dispose()
    $size = [Math]::Max($smallest, $size * 0.94)
  }
}

function DrawPage($g, $job, $page, $left, $top) {
  $g.SmoothingMode = 'None'
  $g.TextRenderingHint = 'SingleBitPerPixelGridFit'
  $g.PageUnit = 'Millimeter'
  for ($i = 0; $i -lt $page.Count; $i++) {
    if ($page[$i] -lt 0) { continue }
    $label = $job.labels[$page[$i]]
    $x = $job.cells[$i].x - $left
    $y = $job.cells[$i].y - $top
    if ($job.outline) {
      $pen = New-Object Drawing.Pen ([Drawing.Color]::Black), ([single]0.2)
      if ($job.round) { $g.DrawEllipse($pen, [single]$x, [single]$y, [single]$job.labelWidth, [single]$job.labelHeight) }
      else { $g.DrawRectangle($pen, [single]$x, [single]$y, [single]$job.labelWidth, [single]$job.labelHeight) }
      $pen.Dispose()
    }
    foreach ($box in $job.boxes) {
      switch ($box.kind) {
        'bars' { DrawBars $g $label.bars $x $y $box }
        'name' { DrawText $g $label.name $x $y $box $true $true }
        'details' { DrawText $g $label.details $x $y $box $false $true }
        'number' { DrawText $g $label.number $x $y $box $false $false }
        'price' { DrawText $g $label.price $x $y $box $true $false }
      }
    }
  }
}

function UsePrinter($name) {
  # ويندوز لا يبدّلها وحده بعدها إلى آخر طابعة استُعملت.
  Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows NT\CurrentVersion\Windows' -Name LegacyDefaultPrinterMode -Type DWord -Value 1
  (New-Object -ComObject WScript.Network).SetDefaultPrinter($name)
  if ((New-Object Drawing.Printing.PrinterSettings).PrinterName -ne $name) { throw 'لم يقبل ويندوز تغيير الطابعة الافتراضية.' }
}

function PrintJob($job) {
  $doc = New-Object Drawing.Printing.PrintDocument
  $doc.DocumentName = 'VellPOS labels'
  $doc.PrintController = New-Object Drawing.Printing.StandardPrintController
  $doc.PrinterSettings.PrinterName = $job.printerName
  if (-not $doc.PrinterSettings.IsValid) { throw "الطابعة «$($job.printerName)» غير متاحة على هذا الجهاز." }
  if ($env:VELLPOS_PRINT_FILE) { $doc.PrinterSettings.PrintToFile = $true; $doc.PrinterSettings.PrintFileName = $env:VELLPOS_PRINT_FILE }
  $wide = $job.pageWidth
  $high = $job.pageHeight
  if ($job.turn) { $wide = $job.pageHeight; $high = $job.pageWidth }
  $w = [int][Math]::Round($wide / $inch * 100)
  $h = [int][Math]::Round($high / $inch * 100)
  $paper = $null
  foreach ($size in $doc.PrinterSettings.PaperSizes) {
    if ([Math]::Abs($size.Width - $w) -le 3 -and [Math]::Abs($size.Height - $h) -le 3) { $paper = $size; break }
  }
  $doc.DefaultPageSettings.Landscape = [bool]$job.turn
  $doc.DefaultPageSettings.Margins = New-Object Drawing.Printing.Margins 0, 0, 0, 0
  # تعريفات الطابعات تختلف في رقم الورق المخصّص، فنأخذ أول ما يقبله التعريف بالمقاس الصحيح.
  $tries = @($paper)
  if (-not $paper) { $tries = @(0, 256 | ForEach-Object { $custom = New-Object Drawing.Printing.PaperSize 'VellPOS label', $w, $h; $custom.RawKind = $_; $custom }) }
  $fits = $false
  foreach ($try in $tries) {
    $doc.DefaultPageSettings.PaperSize = $try
    $probe = $doc.PrinterSettings.CreateMeasurementGraphics($doc.DefaultPageSettings)
    $probe.PageUnit = 'Millimeter'
    $seen = $probe.VisibleClipBounds
    $dpi = $probe.DpiX
    $probe.Dispose()
    if ($seen.Height -le $job.pageHeight + 12 -and $seen.Width -ge $job.pageWidth - 20) { $fits = $true; break }
  }
  # تعريف تجاهل المقاس يمشي ملصقات فارغة بعد كل صف: نتوقف قبل أن يضيع الورق.
  if (-not $fits) {
    throw ('الطابعة لم تقبل مقاس الورق {0}×{1} ملم، ومقاسها الآن {2:0}×{3:0} ملم. عرّف هذا المقاس في تفضيلات الطابعة ثم اطبع.' -f $job.pageWidth, $job.pageHeight, $seen.Width, $seen.Height)
  }
  foreach ($box in $job.boxes) {
    if ($box.kind -ne 'bars') { continue }
    foreach ($label in $job.labels) {
      if ($label.bars -and (ModuleDots $box.w (Modules $label.bars) $dpi) -eq 0) { throw "الرقم $($label.number) طويل على هذا الملصق مع هذه الطابعة. اختر ملصقاً أعرض." }
    }
  }

  $state = @{ next = 0; problem = $null }
  $doc.add_PrintPage({
    param($sender, $e)
    try {
      # الرسم يبدأ من أول نقطة تصلها الطابعة لا من حافة الورقة، فيُطرح هامشها ليقع الملصق في مكانه.
      $left = $e.PageSettings.HardMarginX * $inch / 100 - $job.offsetX
      $top = $e.PageSettings.HardMarginY * $inch / 100 - $job.offsetY
      DrawPage $e.Graphics $job $job.pages[$state.next] $left $top
      $state.next++
      $e.HasMorePages = $state.next -lt $job.pages.Count
    } catch { $state.problem = $_.Exception.Message; $e.Cancel = $true }
  })
  $doc.Print()
  if ($state.problem) { throw $state.problem }
}

try { $body = $web.DownloadString($url) } catch { return }
$answer = @{ ok = $true; message = 'أُرسلت إلى الطابعة.'; printer = $null; printers = $null }
try {
  $ticket = $body | ConvertFrom-Json
  if ($ticket.kind -eq 'default') { $answer.printer = $ticket.printer; UsePrinter $ticket.printer }
  $default = (New-Object Drawing.Printing.PrinterSettings).PrinterName
  $answer.printers = @([Drawing.Printing.PrinterSettings]::InstalledPrinters | ForEach-Object { @{ name = "$_"; isDefault = "$_" -eq $default } })
  if ($ticket.kind -eq 'print') { $answer.printer = $ticket.job.printerName; PrintJob $ticket.job }
} catch {
  $answer.ok = $false
  $answer.message = "$($_.Exception.Message)"
}
$web.Headers['Content-Type'] = 'application/json; charset=utf-8'
try { [void]$web.UploadString("$url/result", ($answer | ConvertTo-Json -Depth 5 -Compress)) } catch { }
'@
$folder = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'VellPOS'
[void](New-Item -ItemType Directory -Force -Path $folder)
$file = Join-Path $folder 'barcode-print.ps1'
[IO.File]::WriteAllText($file, $script, (New-Object Text.UTF8Encoding $true))
$root = 'HKCU:\Software\Classes\vellpos-labels'
[void](New-Item -Force -Path "$root\shell\open\command")
[void](New-Item -Force -Path "$root\Application")
Set-Item -Path $root -Value 'URL:VellPOS'
Set-ItemProperty -Path $root -Name 'URL Protocol' -Value ''
Set-ItemProperty -Path "$root\Application" -Name 'ApplicationName' -Value 'VellPOS'
$system = [Environment]::GetFolderPath('System')
Set-Item -Path "$root\shell\open\command" -Value ('"{0}\conhost.exe" --headless "{0}\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "{1}" "%1"' -f $system, $file)
} catch { [void](Say "تعذر التفعيل: $($_.Exception.Message)"); exit 1 }
& ([scriptblock]::Create($script)) 'vellpos-labels:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA'
[void](Say 'تم التفعيل. ارجع إلى شاشة الباركود واختر طابعة الباركود.')
exit 0
