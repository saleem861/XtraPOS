using System.Security;

namespace XtraPOS.Api.Setup;

/// <summary>
/// إزالة برنامج الفرع بعد إعادة التهيئة: سكربت PowerShell تشغّله مهمة ويندوز باسم SYSTEM.
/// المهمة تُسجَّل من XML حتى تعمل والجهاز على البطارية (schtasks /Create العادي يمنع ذلك افتراضياً،
/// فيُرجع /Run نجاحاً ولا يبدأ شيء).
/// </summary>
public static class BranchServiceRemoval
{
    public const string TaskName = "XtraPOSResetBranch";
    public const string ServiceName = "XtraPOSBranchAgent";

    public static string BuildScript(string install, string log)
    {
        var body = """
            $ErrorActionPreference = 'Continue'
            $install = '__INSTALL__'
            $log = '__LOG__'
            function Note($text) { Add-Content -LiteralPath $log -Value ((Get-Date).ToString('s') + ' ' + $text) }
            Note 'reset started'
            Start-Sleep -Seconds 2
            & sc.exe stop XtraPOSBranchAgent | Out-Null
            for ($i = 0; $i -lt 60; $i++) {
              $state = & sc.exe query XtraPOSBranchAgent 2>&1 | Out-String
              if ($state -match '1060' -or $state -match 'STOPPED') { break }
              Start-Sleep -Seconds 1
            }
            & sc.exe delete XtraPOSBranchAgent | Out-Null
            Note ('service deleted: ' + $LASTEXITCODE)
            & cmd.exe /c "schtasks.exe /End /TN XtraPOSUpdater >nul 2>&1"
            & cmd.exe /c "schtasks.exe /Delete /TN XtraPOSUpdater /F >nul 2>&1"
            $updater = Join-Path $env:ProgramData 'XtraPOS\Updater'
            for ($i = 0; $i -lt 10; $i++) {
              if (Test-Path -LiteralPath $install) { Remove-Item -LiteralPath $install -Recurse -Force -ErrorAction SilentlyContinue }
              if (Test-Path -LiteralPath $updater) { Remove-Item -LiteralPath $updater -Recurse -Force -ErrorAction SilentlyContinue }
              if (-not (Test-Path -LiteralPath $install) -and -not (Test-Path -LiteralPath $updater)) { break }
              Start-Sleep -Seconds 2
            }
            Note ('folder removed: ' + (-not (Test-Path -LiteralPath $install)))
            & cmd.exe /c "schtasks.exe /Delete /TN XtraPOSResetBranch /F >nul 2>&1"
            Note 'reset finished'
            """;
        return body
            .Replace("__INSTALL__", install.Replace("'", "''"), StringComparison.Ordinal)
            .Replace("__LOG__", log.Replace("'", "''"), StringComparison.Ordinal);
    }

    /// <summary>
    /// مهمة تُشغَّل عند الطلب فقط، باسم SYSTEM، وتعمل على البطارية أيضاً.
    /// </summary>
    public static string BuildTaskXml(string script)
    {
        var arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + script + "\"";
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>XtraPOS: removes the branch agent service after a device reset.</Description>
              </RegistrationInfo>
              <Principals>
                <Principal id="Author">
                  <UserId>S-1-5-18</UserId>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Hidden>true</Hidden>
                <ExecutionTimeLimit>PT30M</ExecutionTimeLimit>
                <Enabled>true</Enabled>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>powershell.exe</Command>
                  <Arguments>{SecurityElement.Escape(arguments)}</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;
    }
}
