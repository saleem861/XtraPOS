using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using System.Text.Json.Serialization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using XtraPOS.Api.Configuration;
using XtraPOS.Api.Data;
using XtraPOS.Api.Devices;
using XtraPOS.Api.Setup;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;

namespace XtraPOS.Api.Endpoints;

public static class ApiEndpoints
{
    /// <summary>
    /// إزالة برنامج الفرع بعد إعادة التهيئة (9 ديسمبر): مهمة ويندوز مستقلة تعمل باسم SYSTEM، فتكمل الحذف
    /// حتى بعد توقف الخدمة نفسها. تزيل الخدمة ومجلدها ومهمة التحديث، وتكتب سجلاً في ProgramData.
    /// </summary>
    private static void ScheduleBranchServiceRemoval()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var install = AppContext.BaseDirectory.TrimEnd('\\');
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "XtraPOS");
        Directory.CreateDirectory(folder);
        var script = Path.Combine(folder, "reset-branch.ps1");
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
        body = body
            .Replace("__INSTALL__", install.Replace("'", "''"), StringComparison.Ordinal)
            .Replace("__LOG__", Path.Combine(folder, "reset-branch.log").Replace("'", "''"), StringComparison.Ordinal);
        File.WriteAllText(script, body);

        // The task is registered from XML so it also starts on battery power.
        // schtasks /Create /SC defaults to "do not start on batteries", and /Run then reports success while Windows skips the task.
        var log = Path.Combine(folder, "reset-branch.log");
        try { File.Delete(log); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        var taskXml = Path.Combine(folder, "reset-branch-task.xml");
        File.WriteAllText(taskXml, ResetTaskXml(script), System.Text.Encoding.Unicode);
        var registered = RunQuiet("schtasks.exe", $"/Create /F /TN XtraPOSResetBranch /XML \"{taskXml}\"") == 0;
        try { File.Delete(taskXml); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        if (registered && RunQuiet("schtasks.exe", "/Run /TN XtraPOSResetBranch") == 0)
        {
            for (var attempt = 0; attempt < 20; attempt++)
            {
                if (File.Exists(log))
                {
                    return;
                }

                Thread.Sleep(500);
            }
        }

        // بلا مجدول المهام: كما كان، عملية فرعية مباشرة.
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -ExecutionPolicy Bypass -File \"" + script + "\"",
            CreateNoWindow = true,
            UseShellExecute = false,
        });
    }

    public static string ResetTaskXml(string script)
    {
        var arguments = System.Security.SecurityElement.Escape($"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\"");
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>XtraPOS branch reset. Removes the branch service and its folder.</Description>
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
                <StartWhenAvailable>true</StartWhenAvailable>
                <Hidden>true</Hidden>
                <ExecutionTimeLimit>PT30M</ExecutionTimeLimit>
                <Enabled>true</Enabled>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>powershell.exe</Command>
                  <Arguments>{arguments}</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    private static int RunQuiet(string file, string arguments)
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file, arguments)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            });
            if (process is null) return 1;
            return process.WaitForExit(15000) ? process.ExitCode : 1;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return 1;
        }
    }

    private static readonly SemaphoreSlim CentralProbeGate = new(1, 1);
    private static DateTime CentralProbeAt = DateTime.MinValue;
    private static string CentralProbeState = "Disconnected";
    private static string ServerProbeState = "Disconnected";

    private static async Task<string> ProbeCentralAsync(SyncEndpointStore endpoints, CancellationToken cancellationToken)
    {
        var settings = await endpoints.ReadSettingsAsync(DatabaseRole.Central, cancellationToken);
        if (settings is null)
        {
            return "Disconnected";
        }

        if (CentralReachability.IsOffline)
        {
            // فحص الخلفية وجده منقطعاً قبل لحظات: لا انتظار 8 ثوانٍ.
            return "Disconnected";
        }

        try
        {
            var builder = new SqlConnectionStringBuilder(settings.BuildConnectionString(settings.DatabaseName))
            {
                ConnectTimeout = 8,
            };
            await using var connection = new SqlConnection(builder.ConnectionString);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await connection.OpenAsync(timeout.Token);
            await using var ping = new SqlCommand("SELECT 1;", connection) { CommandTimeout = 3 };
            await ping.ExecuteScalarAsync(timeout.Token);
            return "Connected";
        }
        catch (Exception)
        {
            return "Disconnected";
        }
    }

    /// <summary>السيرفر (الموقع): /health يرد خلال 6 ثوانٍ، وإلا فهو منقطع.</summary>
    private static async Task<string> ProbeServerAsync(string origin, IHttpClientFactory httpClients, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(origin?.TrimEnd('/') + "/health", UriKind.Absolute, out var health))
        {
            return "Disconnected";
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            var client = httpClients.CreateClient(XtraPOS.Api.Platform.LocalLicenseService.HttpClientName);
            using var response = await client.GetAsync(health, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return response.IsSuccessStatusCode ? "Connected" : "Disconnected";
        }
        catch (Exception)
        {
            return "Disconnected";
        }
    }
    private static readonly JsonSerializerOptions StreamJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static async Task<Guid?> ReadConfiguredBranchIdAsync(SqlConnectionFactory connections, CancellationToken cancellationToken)
    {
        if (XtraPOS.Api.CentralHost.CentralFollowerRoute.Setting("BranchID") is Guid follower) return follower;
        try
        {
            await using var connection = new SqlConnection(connections.CreateBranchConnectionString());
            await connection.OpenAsync(cancellationToken);
            await using var command = new SqlCommand(
                "SELECT TOP (1) CONVERT(uniqueidentifier, SettingValue) FROM dbo.SystemSettings WHERE SettingKey = N'BranchID';",
                connection);
            var value = await command.ExecuteScalarAsync(cancellationToken);
            return value is Guid id ? id : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static void MapSetupEndpoints(this WebApplication app)
    {
        app.MapGet("/api/setup/status", async (SetupService setup, CancellationToken cancellationToken) =>
        {
            var status = await setup.GetStatusAsync(cancellationToken);
            return Results.Ok(status);
        });
        app.MapGet("/api/bootstrap/status", async (SetupService setup, CancellationToken cancellationToken) =>
        {
            var status = await setup.GetStatusAsync(cancellationToken);
            return Results.Ok(status);
        });

        app.MapPost("/api/setup/create-branch", CreateBranchAsync);
        app.MapBranchAgentEndpoints();
        app.MapPost("/api/setup/create-admin", CreateAdminAsync);
        app.MapGet("/api/setup/local-device-recovery", async (LocalDeviceRecovery recovery, CancellationToken cancellationToken) =>
        {
            try
            {
                return Results.Ok(await recovery.GetContextAsync(cancellationToken));
            }
            catch (SetupRejectedException exception)
            {
                return Results.BadRequest(new { message = exception.Message });
            }
        });
        app.MapPost("/api/setup/recover-main-device", async (HttpContext http, LocalDeviceRecovery recovery, CancellationToken cancellationToken) =>
        {
            LocalDeviceRecoveryRequest? request;
            try
            {
                request = await http.Request.ReadFromJsonAsync<LocalDeviceRecoveryRequest>(cancellationToken);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { message = "بيانات الربط غير صالحة." });
            }

            try
            {
                var device = await recovery.RecoverAsync(request, cancellationToken);
                return Results.Ok(device);
            }
            catch (SetupRejectedException exception)
            {
                return Results.BadRequest(new { message = exception.Message });
            }
            catch (Exception exception)
            {
                app.Logger.LogError(exception, "Main device recovery failed.");
                return Results.Json(
                    new { message = LocalDeviceRecovery.ServerFailureMessage },
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        });
        app.MapPost("/api/setup/new-test-branch", async (HttpContext http, NewTestBranchService branches, CancellationToken cancellationToken) =>
        {
            NewTestBranchRequest? request;
            try
            {
                request = await http.Request.ReadFromJsonAsync<NewTestBranchRequest>(cancellationToken);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { message = "بيانات الفرع غير صالحة." });
            }

            try
            {
                return Results.Ok(await branches.CreateAsync(
                    request,
                    http.Request.Headers[IndependentOnboarding.HeaderName].FirstOrDefault(),
                    http.Connection.RemoteIpAddress?.ToString(),
                    cancellationToken));
            }
            catch (SetupRejectedException exception)
            {
                return Results.BadRequest(new { message = exception.Message });
            }
            catch (Exception exception)
            {
                app.Logger.LogError(exception, "New test branch setup failed.");
                return Results.Json(new { message = "تعذر إنشاء فرع التجربة." }, statusCode: StatusCodes.Status500InternalServerError);
            }
        });
        app.MapPost("/api/setup/test-connection", TestConnectionAsync);
        app.MapGet("/api/setup/central-databases", ListCentralDatabasesAsync);
        app.MapGet("/api/setup/branch-databases", ListBranchDatabasesAsync);
        app.MapPost("/api/setup/branch-stations", ListBranchStationsAsync);
        app.MapPost("/api/setup/central-admins", ListCentralAdminsAsync);
        app.MapPost("/api/setup/verify-central-admin", VerifyCentralAdminAsync);
        app.MapPost("/api/setup/branch-code", SuggestBranchCodeAsync);
        app.MapGet("/api/setup/branches", ListBranchesAsync);
    }

    public static void MapAuthEndpoints(this WebApplication app)
    {
        app.MapPost("/api/auth/login", async (HttpContext http, AuthService auth, CancellationToken cancellationToken) =>
        {
            LoginRequest? request;
            try
            {
                request = await http.Request.ReadFromJsonAsync<LoginRequest>(cancellationToken);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { message = "بيانات الدخول غير صالحة." });
            }

            var result = await auth.LoginAsync(http, request, cancellationToken);
            return result.Succeeded
                ? Results.Ok(result.User)
                : Results.Json(new { message = result.Message }, statusCode: StatusCodes.Status401Unauthorized);
        });

        app.MapGet("/api/auth/login-employees", async (HttpContext http, AuthService auth, CancellationToken cancellationToken) =>
        {
            var employees = await auth.ListLoginEmployeesAsync(http, cancellationToken);
            return Results.Ok(employees ?? []);
        });

        // الجهاز التابع: إذن رفع ما يُحفظ دون اتصال في الخلفية، لهذا الجهاز والموظف الداخل، 7 أيام (OfflineUploadGrant).
        app.MapPost("/api/auth/offline-upload-grant", async (HttpContext http, AuthService auth, Microsoft.AspNetCore.DataProtection.IDataProtectionProvider protection, CancellationToken cancellationToken) =>
        {
            if (!string.Equals(http.Request.Headers[XtraPOS.Api.CentralHost.CentralHostIdentity.FollowerHeader], XtraPOS.Api.CentralHost.CentralHostIdentity.FollowerValue, StringComparison.Ordinal))
            {
                return Results.NotFound();
            }

            var current = await auth.GetCurrentAsync(http, cancellationToken);
            if (current is null
                || !Guid.TryParse(http.User.FindFirst(AuthClaimTypes.DeviceId)?.Value, out var deviceId)
                || !Guid.TryParse(http.Request.Headers["X-Device-Id"], out var headerDevice)
                || headerDevice != deviceId)
            {
                return Results.Unauthorized();
            }

            var grant = OfflineUploadGrant.Issue(protection, current.UserId, deviceId, DateTimeOffset.UtcNow);
            return Results.Ok(new { grant = grant.Token, expiresAt = grant.ExpiresAt, userId = current.UserId });
        });

        app.MapPost("/api/auth/logout", async (HttpContext http, AuthService auth) =>
        {
            await auth.LogoutAsync(http);
            return Results.NoContent();
        });

        app.MapPost("/api/auth/change-password", async (HttpContext http, AuthService auth, CancellationToken cancellationToken) =>
        {
            ChangePasswordRequest? request;
            try
            {
                request = await http.Request.ReadFromJsonAsync<ChangePasswordRequest>(cancellationToken);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { message = "بيانات كلمة المرور غير صالحة." });
            }

            var result = await auth.ChangePasswordAsync(http, request, cancellationToken);
            if (result is null)
            {
                return Results.Unauthorized();
            }

            return result.Succeeded
                ? Results.Ok(result.User)
                : Results.BadRequest(new { message = result.Message });
        });

        app.MapGet("/api/auth/me", async (HttpContext http, AuthService auth, CancellationToken cancellationToken) =>
        {
            var user = await auth.GetCurrentAsync(http, cancellationToken);
            return user is null ? Results.Unauthorized() : Results.Ok(user);
        });
    }

    public static void MapDeviceEndpoints(this WebApplication app)
    {
        app.MapGet("/api/device/current", async (HttpRequest request, DeviceService devices, CancellationToken cancellationToken) =>
        {
            try
            {
                var access = await devices.EvaluateAccessAsync(request, cancellationToken);
                if (access.Problem == DeviceAccessProblem.Revoked)
                {
                    return Results.Json(new { code = "Revoked" }, statusCode: StatusCodes.Status403Forbidden);
                }

                var profile = access.Problem == DeviceAccessProblem.None ? DeviceService.ToProfile(access.Device!) : null;
                return profile is null ? Results.Unauthorized() : Results.Ok(profile);
            }
            catch (Exception exception)
            {
                app.Logger.LogWarning(exception, "Current device lookup failed.");
                return Results.Json(new { message = "تعذر قراءة بيانات الجهاز." }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });
        app.MapPost("/api/device/reset", async (HttpContext http, AuthService auth, DeviceService devices, CancellationToken cancellationToken) =>
        {
            var current = await auth.GetCurrentAsync(http, cancellationToken);
            if (current is null)
            {
                return Results.Unauthorized();
            }

            if (!current.Permissions.Contains(PermissionCodes.SystemAdminister, StringComparer.Ordinal))
            {
                return Results.Json(new { message = "إعادة التهيئة متاحة لمدير النظام فقط." }, statusCode: StatusCodes.Status403Forbidden);
            }

            DeviceResetRequest? body = null;
            if (http.Request.ContentLength is > 0)
            {
                body = await http.Request.ReadFromJsonAsync<DeviceResetRequest>(cancellationToken);
            }

            var environment = http.RequestServices.GetRequiredService<IHostEnvironment>();
            var connections = http.RequestServices.GetRequiredService<SqlConnectionFactory>();
            var deleteDatabase = body?.DeleteExclusiveDatabase == true;
            var localBranch = string.Equals(connections.ConfiguredDatabase, Data.BranchDatabase.Name, StringComparison.OrdinalIgnoreCase)
                && Setup.BranchAgentRules.TryNormalizeLocalInstance(connections.ConfiguredServer, out _);
            if (deleteDatabase
                && !localBranch
                && !connections.HasDroppableExclusiveInstallation
                && !ProtectedDatabasePolicy.AllowsInstallationReset(connections.ConfiguredDatabase))
            {
                var refusal = "حذف هذه القاعدة مرفوض. القواعد المركزية والمشتركة وقواعد النظام محمية.";
                SetupLog.Write(environment.ContentRootPath, environment.EnvironmentName, "device-reset-drop", "refused", detail: refusal);
                return Results.Json(new { message = refusal }, statusCode: StatusCodes.Status409Conflict);
            }

            var stationNumber = await devices.CurrentStationNumberAsync(http.Request, cancellationToken);
            if (body?.PosNumber is int requestedPos && requestedPos > 0)
            {
                stationNumber = requestedPos;
            }

            var registry = http.RequestServices.GetRequiredService<CentralPosRegistryService>();
            if (stationNumber > 0)
            {
                await registry.DeleteAsync(stationNumber, cancellationToken);
            }

            var branchId = await ReadConfiguredBranchIdAsync(connections, cancellationToken);
            if (stationNumber > 0 && branchId is Guid id)
            {
                try
                {
                    await registry.ReleasePointAsync(stationNumber, id, cancellationToken);
                }
                catch (Exception exception)
                {
                    app.Logger.LogError(exception, "Central point release failed during device reset.");
                }
            }

            if (deleteDatabase)
            {
                var db = http.RequestServices.GetRequiredService<BranchDbContext>();
                await db.Database.CloseConnectionAsync();
                try
                {
                    await connections.DropRequestedLocalBranchAsync(cancellationToken);
                }
                catch (Exception exception)
                {
                    app.Logger.LogError(exception, "Installation database reset failed.");
                    return Results.Json(new { message = "تعذر حذف قاعدة هذا التثبيت." }, statusCode: StatusCodes.Status500InternalServerError);
                }

                http.RequestServices.GetRequiredService<OperationalBranchConnectionStore>().Clear();
                http.RequestServices.GetRequiredService<OperationalBranchConnection>().Replace(null);
                http.RequestServices.GetRequiredService<BranchAgentWorker>().ForgetConfiguredBranch();
            }
            else
            {
                var revoked = await devices.RevokeCurrentAsync(http.Request, cancellationToken);
                if (!revoked)
                {
                    return Results.Unauthorized();
                }
            }

            http.RequestServices.GetRequiredService<LocalPosSessionStore>().Clear();
            InstallationState.Clear(environment.ContentRootPath);
            SetupAuthorization.Invalidate(environment.ContentRootPath);
            ScheduleBranchServiceRemoval();
            return Results.Ok(new { status = "Reset", databaseDeleted = deleteDatabase });
        });
        app.MapGet("/api/sync/status", async (SyncStatusStore sync, SyncEndpointStore endpoints, SqlConnectionFactory connections, CancellationToken cancellationToken) =>
        {
            SyncEndpointView? endpoint = null;
            var replica = "";
            var branchReady = false;
            try
            {
                branchReady = await connections.DatabaseExistsAsync(cancellationToken);
                if (branchReady)
                {
                    endpoint = await endpoints.GetAsync(DatabaseRole.Central, cancellationToken);
                    await using var connection = new SqlConnection(connections.CreateBranchConnectionString());
                    await connection.OpenAsync(cancellationToken);
                    await using var command = new SqlCommand(
                        "SELECT SettingValue FROM dbo.SystemSettings WHERE SettingKey = N'CustomerReplicaState';",
                        connection);
                    replica = await command.ExecuteScalarAsync(cancellationToken) as string ?? "";
                }
            }
            catch (Exception)
            {
                endpoint = null;
                branchReady = false;
            }

            var current = sync.Current;
            if (!branchReady || endpoint is null || !string.Equals(endpoint.Status, SqlEndpointSettings.Linked, StringComparison.Ordinal))
            {
                return Results.Ok(new SyncSnapshot("Unlinked", current.Operation, "غير مرتبط بالمركز", null, DateTime.UtcNow));
            }

            if (current.State == "InProgress" && current.UpdatedAtUtc > DateTime.UtcNow.AddMinutes(-3))
            {
                return Results.Ok(current with { Detail = string.IsNullOrWhiteSpace(current.Detail) ? "جاري المزامنة" : current.Detail });
            }

            var confirmedAt = endpoint.LastSuccessfulSyncAt ?? DateTime.MinValue;
            if (current.State == "Error" && current.UpdatedAtUtc >= confirmedAt)
            {
                return Results.Ok(current);
            }

            if (endpoint.LastSuccessfulSyncAt is not null && replica == SharedDataSync.ReplicaReady && string.IsNullOrWhiteSpace(endpoint.LastError))
            {
                return Results.Ok(new SyncSnapshot("Success", "customer-replica", null, null, endpoint.LastSuccessfulSyncAt.Value));
            }

            if (!string.IsNullOrWhiteSpace(endpoint.LastError))
            {
                return Results.Ok(new SyncSnapshot("Error", "customer-replica", endpoint.LastError, current.DiagnosticId, current.UpdatedAtUtc));
            }

            return Results.Ok(new SyncSnapshot("Connected", "customer-replica", "متصل بالمركز", null, DateTime.UtcNow));
        });
        // إشارة الهيدر (ملاحظة المالك 13 ديسمبر 2026): قاعدة المركز (state) والسيرفر/الموقع (server) كلٌّ على حدة.
        // الفحص في الخلفية بمهلة قصيرة ونتيجته محفوظة 20 ثانية، فلا ينتظر البيع أيهما.
        app.MapGet("/api/central/connection", async (
            SyncEndpointStore endpoints,
            XtraPOS.Api.Platform.LicenseSite site,
            IHttpClientFactory httpClients,
            IWebHostEnvironment environment,
            CancellationToken cancellationToken) =>
        {
            if (DateTime.UtcNow - CentralProbeAt < TimeSpan.FromSeconds(20))
            {
                return Results.Ok(new { state = CentralProbeState, server = ServerProbeState });
            }

            await CentralProbeGate.WaitAsync(cancellationToken);
            try
            {
                if (DateTime.UtcNow - CentralProbeAt < TimeSpan.FromSeconds(20))
                {
                    return Results.Ok(new { state = CentralProbeState, server = ServerProbeState });
                }

                var central = ProbeCentralAsync(endpoints, cancellationToken);
                var server = environment.IsHostedSite()
                    ? Task.FromResult("Connected")
                    : ProbeServerAsync(site.Origin, httpClients, cancellationToken);
                await Task.WhenAll(central, server);

                CentralProbeState = central.Result;
                ServerProbeState = server.Result;
                CentralProbeAt = DateTime.UtcNow;
                return Results.Ok(new { state = CentralProbeState, server = ServerProbeState });
            }
            finally
            {
                CentralProbeGate.Release();
            }
        });
        app.MapPost("/api/sync/pos-replica", async (CentralPosReplicaSync replica, CancellationToken cancellationToken) =>
        {
            var count = await replica.PullAsync(cancellationToken);
            return Results.Ok(new { copied = count });
        });
        app.MapPost("/api/branches/sql-access", async (BranchSqlAccessRequest request, BranchSqlSecretStore secrets, CancellationToken cancellationToken) =>
        {
            if (request.BranchId == Guid.Empty || string.IsNullOrWhiteSpace(request.Password))
            {
                return Results.BadRequest(new { message = "بيانات اتصال الفرع غير مكتملة." });
            }

            await secrets.SaveAsync(request.BranchId, request.Password, cancellationToken);
            return Results.Ok(new { stored = true });
        });
        app.MapGet("/api/setup/existing-configuration", async (SqlConnectionFactory connections, CancellationToken cancellationToken) =>
        {
            var connectionString = connections.TryCreateBranchConnectionString();
            if (connectionString is null)
            {
                return Results.Json(new { message = "اتصال الفرع غير مهيأ." }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = new SqlCommand(
                """
                SELECT TOP (1) b.BusinessID, b.BusinessName, b.Phone, b.Address, br.BranchID, br.BranchCode, br.BranchName
                FROM dbo.Businesses AS b
                INNER JOIN dbo.Branches AS br ON br.BusinessID = b.BusinessID
                ORDER BY br.CreatedAt;
                """,
                connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return Results.NotFound(new { message = "لا توجد منشأة محفوظة في هذه القاعدة." });
            }

            return Results.Ok(new
            {
                organizationId = reader.GetGuid(0),
                organizationName = reader.GetString(1),
                phone = reader.IsDBNull(2) ? null : reader.GetString(2),
                address = reader.IsDBNull(3) ? null : reader.GetString(3),
                branchId = reader.GetGuid(4),
                branchCode = reader.IsDBNull(5) ? null : reader.GetString(5),
                branchName = reader.GetString(6),
            });
        });
        app.MapGet("/api/pos/numbers/suggest", async (CentralPosRegistryService registry, SyncStatusStore sync, CancellationToken cancellationToken) =>
        {
            try
            {
                var number = await registry.SuggestAsync(cancellationToken);
                sync.Report("Success", "pos-suggest", null, null);
                return Results.Ok(new { posNumber = number });
            }
            catch (Exception exception)
            {
                var id = SetupLog.Fail(app.Environment.ContentRootPath, app.Environment.EnvironmentName, "pos-suggest", exception);
                sync.Report("Offline", "pos-suggest", "المركزية غير متاحة", id);
                return Results.Json(new { message = "المركزية غير متاحة. لا يُقترح رقم جديد.", diagnosticId = id }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });
        app.MapPost("/api/pos/numbers/reserve", async (PosReserveRequest request, CentralPosRegistryService registry, SyncStatusStore sync, CancellationToken cancellationToken) =>
        {
            sync.Report("InProgress", "pos-reserve", null, null);
            var result = await registry.ReserveAsync(request.PosNumber, request.BranchId, request.PosName, cancellationToken);
            if (!result.Ok)
            {
                sync.Report("Error", "pos-reserve", result.Message, null);
                return Results.Json(new { message = result.Message }, statusCode: StatusCodes.Status409Conflict);
            }

            sync.Report("Success", "pos-reserve", null, null);
            return Results.Ok(new { posNumber = result.Number });
        });

        app.MapPost("/api/device/heartbeat", async (HttpRequest request, DeviceService devices, CancellationToken cancellationToken) =>
        {
            try
            {
                var updated = await devices.HeartbeatAsync(request, cancellationToken);
                return updated ? Results.NoContent() : Results.Unauthorized();
            }
            catch (Exception exception)
            {
                app.Logger.LogWarning(exception, "Device heartbeat failed.");
                return Results.Json(new { message = "تعذر تحديث حالة الجهاز." }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        app.MapSecondaryDeviceEndpoints();
    }

    private static async Task CreateBranchAsync(
        HttpContext http,
        SetupService setup,
        CancellationToken cancellationToken)
    {
        CreateBranchRequest? request;
        try
        {
            request = await http.Request.ReadFromJsonAsync<CreateBranchRequest>(cancellationToken);
        }
        catch (JsonException)
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            await http.Response.WriteAsJsonAsync(new { message = "بيانات الإعداد غير صالحة." }, cancellationToken);
            return;
        }

        if (!SetupAuthorization.TryAuthorize(
                http.Request,
                http.RequestServices.GetRequiredService<IConfiguration>(),
                http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath,
                InstallationState.IsConfigured(http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath),
                out var authStatus,
                out var authMessage,
                replaceExisting: request?.ReplaceExisting == true))
        {
            http.Response.StatusCode = authStatus;
            await http.Response.WriteAsJsonAsync(new { message = authMessage }, cancellationToken);
            return;
        }

        if (http.RequestServices.GetRequiredService<IHostEnvironment>().IsPublicSite()
            && XtraPOS.Api.Platform.PlatformRules.UnlicensedSetupProblem(request?.LicenseCode, request?.OperatingMode, request?.CentralAction) is { } unlicensed)
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            await http.Response.WriteAsJsonAsync(new { message = unlicensed }, cancellationToken);
            return;
        }

        if (!string.IsNullOrWhiteSpace(request?.LicenseCode))
        {
            // شركة جديدة على الموقع: الترخيص يحدد الشركة ومركزها، والإعداد يتم على حاسوب الشركة عبر برنامج الفرع.
            if (!Guid.TryParse(request!.BranchAgentId, out _))
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await http.Response.WriteAsJsonAsync(new { message = "تسجيل شركة جديدة بالترخيص يتم على حاسوب الشركة عبر برنامج الفرع." }, cancellationToken);
                return;
            }

            if (!string.Equals(request.EulaVersion, XtraPOS.Api.Platform.PlatformRules.EulaVersion, StringComparison.Ordinal))
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await http.Response.WriteAsJsonAsync(new { message = "وافق على اتفاقية ترخيص VellPOS أولاً (خطوة رمز الترخيص)." }, cancellationToken);
                return;
            }

            try
            {
                var license = await XtraPOS.Api.Platform.LicenseEndpoints.GuardedSetupAsync(
                    http.RequestServices.GetRequiredService<XtraPOS.Api.Platform.LicenseService>(),
                    request.LicenseCode,
                    http.Connection.RemoteIpAddress?.ToString(),
                    cancellationToken,
                    request.EulaVersion);
                XtraPOS.Api.Platform.PlatformRules.ApplyToSetup(request, license);
            }
            catch (XtraPOS.Api.Platform.PlatformException exception)
            {
                http.Response.StatusCode = exception.Status;
                await http.Response.WriteAsJsonAsync(new { message = exception.Message }, cancellationToken);
                return;
            }
        }

        if (!BranchSetupValidator.TryValidate(request, out var model, out var message))
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            await http.Response.WriteAsJsonAsync(new { message }, cancellationToken);
            return;
        }

        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.ContentType = "application/x-ndjson; charset=utf-8";
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["X-Accel-Buffering"] = "no";

        if (Guid.TryParse(request?.BranchAgentId, out var branchAgentId))
        {
            var relay = http.RequestServices.GetRequiredService<BranchAgentRelay>();
            await relay.StreamAsync(http, request!, branchAgentId, cancellationToken);
            return;
        }

        TopologyPlan? topology = null;
        if (!string.IsNullOrWhiteSpace(request?.OperatingMode))
        {
            try
            {
                topology = SetupTopologyBuilder.Build(request!);
            }
            catch (SetupRejectedException exception)
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await http.Response.WriteAsJsonAsync(new { message = exception.Message }, cancellationToken);
                return;
            }
        }

        await setup.RunAsync(model, async (setupEvent, token) =>
        {
            await http.Response.WriteAsync(JsonSerializer.Serialize(setupEvent, StreamJson) + "\n", token);
            await http.Response.Body.FlushAsync(token);
        }, cancellationToken, topology, request?.ReplaceExisting == true);
    }

    private static async Task<IResult> ListBranchDatabasesAsync(
        IOptions<SqlServerOptions> options,
        string? businessName,
        CancellationToken cancellationToken)
    {
        try
        {
            var databases = await new BranchDatabaseCatalog(options).ListCompatibleAsync(businessName, cancellationToken);
            return Results.Ok(new { databases });
        }
        catch (Exception exception)
        {
            return Results.BadRequest(new { message = SqlEndpointSettings.DescribeConnectionFailure(exception) });
        }
    }

    private static async Task<IResult> ListCentralAdminsAsync(HttpContext http, SqlProbeRequest? request, CancellationToken cancellationToken)
    {
        var result = await new CentralAdminLookup().ListAsync(
            request,
            cancellationToken,
            http.RequestServices.GetRequiredService<IHostEnvironment>(),
            http.RequestServices.GetRequiredService<IConfiguration>());
        return result.Ok
            ? Results.Ok(new { admins = result.Admins })
            : Results.BadRequest(new { message = result.Message });
    }

    private static async Task<IResult> VerifyCentralAdminAsync(HttpContext http, VerifyCentralAdminBody? body, CancellationToken cancellationToken)
    {
        if (body is null)
        {
            return Results.BadRequest(new { message = "بيانات التحقق غير مكتملة." });
        }

        var passwords = http.RequestServices.GetRequiredService<PasswordService>();
        var probe = new SqlProbeRequest
        {
            Server = body.Server,
            InstanceName = body.InstanceName,
            Port = body.Port,
            DatabaseName = body.DatabaseName,
            AuthenticationType = body.AuthenticationType,
            Username = body.Username,
            Password = body.Password,
            Encrypt = body.Encrypt,
            TrustServerCertificate = body.TrustServerCertificate,
            ExpectedRole = "Central",
        };
        var result = await new CentralAdminLookup().VerifyAsync(
            probe,
            body.AdminUsername,
            body.AdminPassword,
            (hash, password) => passwords.Verify(new AppUser(), hash, password) != PasswordVerificationResult.Failed,
            cancellationToken,
            http.RequestServices.GetRequiredService<IHostEnvironment>(),
            http.RequestServices.GetRequiredService<IConfiguration>());
        return result.Ok && result.Admin is not null
            ? Results.Ok(new { admin = result.Admin })
            : Results.BadRequest(new { message = result.Message });
    }

    private static async Task<IResult> ListBranchStationsAsync(HttpContext http, SqlProbeRequest? request, CancellationToken cancellationToken)
    {
        var result = await new BranchStationLookup().ListAsync(
            request,
            cancellationToken,
            http.RequestServices.GetRequiredService<IHostEnvironment>(),
            http.RequestServices.GetRequiredService<IConfiguration>());
        return result.Ok
            ? Results.Ok(new { stations = result.Stations })
            : Results.BadRequest(new { message = result.Message });
    }

    private static async Task<IResult> ListCentralDatabasesAsync(IOptions<SqlServerOptions> options, CancellationToken cancellationToken)
    {
        try
        {
            var databases = await new CentralDatabaseCatalog(options).ListCompatibleAsync(cancellationToken);
            return Results.Ok(new { databases });
        }
        catch (Exception exception)
        {
            return Results.BadRequest(new { message = SqlEndpointSettings.DescribeConnectionFailure(exception) });
        }
    }

    private static async Task<IResult> TestConnectionAsync(
        HttpContext http,
        SqlProbeRequest? request,
        CancellationToken cancellationToken)
    {
        var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
        var probe = new SetupConnectionProbe(
            http.RequestServices.GetRequiredService<IHostEnvironment>(),
            configuration: configuration);
        var result = await probe.ProbeAsync(request, cancellationToken);
        if (!result.Ok)
        {
            var message = result.Message ?? "failed";
            if (!message.Contains("رمز التشخيص:", StringComparison.Ordinal))
            {
                var environment = http.RequestServices.GetRequiredService<IHostEnvironment>();
                var id = SetupLog.Write(environment.ContentRootPath, environment.EnvironmentName, "connection-test", message);
                message = $"{message} رمز التشخيص: {id}";
            }

            return Results.BadRequest(new { message });
        }

        return Results.Ok(result);
    }

    private static async Task<IResult> SuggestBranchCodeAsync(
        HttpContext http,
        BranchCodeRequest? request,
        SqlConnectionFactory connections,
        CancellationToken cancellationToken)
    {
        string? configured = null;
        try
        {
            configured = connections.TryCreateBranchConnectionString();
        }
        catch (Exception)
        {
            configured = null;
        }

        var advice = await new BranchCodeAdvisor().AdviseAsync(
            request,
            configured,
            cancellationToken,
            http.RequestServices.GetRequiredService<IHostEnvironment>(),
            http.RequestServices.GetRequiredService<IConfiguration>());
        return advice.Ok ? Results.Ok(advice) : Results.BadRequest(advice);
    }

    private static async Task<IResult> ListBranchesAsync(SqlConnectionFactory connections, CancellationToken cancellationToken)
    {
        var branches = new List<object>();
        await using var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            DECLARE @configured uniqueidentifier = TRY_CONVERT(uniqueidentifier, (
                SELECT SettingValue FROM dbo.SystemSettings WHERE SettingKey = N'BranchID'));

            SELECT BranchID, BranchName, BranchCode
            FROM dbo.Branches
            WHERE IsActive = 1
              AND (
                    @configured IS NULL
                    OR NOT EXISTS (SELECT 1 FROM dbo.Branches AS bound WHERE bound.BranchID = @configured)
                    OR BranchID = @configured)
            ORDER BY BranchName;
            """,
            connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            branches.Add(new
            {
                branchId = reader.GetGuid(0),
                branchName = reader.GetString(1),
                branchCode = reader.IsDBNull(2) ? null : reader.GetString(2),
                databaseName = connections.ConfiguredDatabase,
            });
        }

        return Results.Ok(new { databaseName = connections.ConfiguredDatabase, branches });
    }

    private static async Task<IResult> CreateAdminAsync(
        HttpContext http,
        SetupService setup,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        CreateAdminRequest? request;
        try
        {
            request = await http.Request.ReadFromJsonAsync<CreateAdminRequest>(cancellationToken);
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { message = "بيانات الإعداد غير صالحة." });
        }

        if (request is null)
        {
            return Results.BadRequest(new { message = "بيانات الإعداد غير صالحة." });
        }

        if (!SetupAuthorization.TryAuthorize(
                http.Request,
                http.RequestServices.GetRequiredService<IConfiguration>(),
                http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath,
                InstallationState.IsConfigured(http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath),
                out var authStatus,
                out var authMessage))
        {
            return Results.Json(new { message = authMessage }, statusCode: authStatus);
        }

        if (!BranchSetupValidator.TryValidateAdmin(
                request.Username,
                request.DisplayName,
                request.FullName,
                request.EmployeeNumber,
                request.Password,
                request.ConfirmPassword,
                out var admin,
                out var message))
        {
            return Results.BadRequest(new { message });
        }

        try
        {
            await setup.CreateMissingAdminAsync(http.Request, admin, cancellationToken);
            return Results.Ok(new { message = "تم إنشاء حساب مدير النظام." });
        }
        catch (SetupRejectedException exception)
        {
            return Results.BadRequest(new { message = exception.Message });
        }
        catch (Exception exception)
        {
            loggerFactory.CreateLogger("XtraPOS.Setup").LogError(exception, "First admin creation failed.");
            return Results.Json(
                new { message = "تعذر إنشاء حساب مدير النظام." },
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }
}

public sealed class VerifyCentralAdminBody
{
    public string? Server { get; set; }
    public string? InstanceName { get; set; }
    public int? Port { get; set; }
    public string? DatabaseName { get; set; }
    public string? AuthenticationType { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    public bool? Encrypt { get; set; }
    public bool? TrustServerCertificate { get; set; }
    public string? AdminUsername { get; set; }
    public string? AdminPassword { get; set; }
}

public sealed class DeviceResetRequest
{
    public bool DeregisterCentral { get; set; }
    public bool DeleteExclusiveDatabase { get; set; }
    public bool ExclusiveLocal { get; set; }
    public bool BackupVerified { get; set; }
    public bool UnsyncedFinancial { get; set; }
    public string? DatabaseName { get; set; }
    public int? PosNumber { get; set; }
}

public sealed class BranchSqlAccessRequest
{
    public Guid BranchId { get; set; }
    public string Password { get; set; } = "";
}

public sealed class PosReserveRequest
{
    public int PosNumber { get; set; }
    public Guid BranchId { get; set; }
    public string PosName { get; set; } = "";
}

public sealed class CreateAdminRequest
{
    public string? Username { get; set; }
    public string? DisplayName { get; set; }
    public string? FullName { get; set; }
    public string? EmployeeNumber { get; set; }
    public string? Password { get; set; }
    public string? ConfirmPassword { get; set; }
}
