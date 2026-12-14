# Removes the XtraBridge task and stops it. Keeps C:\XtraBridge (logs, results) and the saved logins.
$ErrorActionPreference = 'Continue'
Get-ScheduledTask -TaskName 'XtraBridge' -ErrorAction SilentlyContinue | Stop-ScheduledTask
Unregister-ScheduledTask -TaskName 'XtraBridge' -Confirm:$false -ErrorAction SilentlyContinue
Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" |
    Where-Object { $_.CommandLine -like '*XtraBridge\bin\x*' } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
Write-Host 'XtraBridge stopped and removed. C:\XtraBridge (logs) and %USERPROFILE%\.xtrapos-creds were kept; delete them by hand if you want.'
Read-Host 'Press Enter to close'
