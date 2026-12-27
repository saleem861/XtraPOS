using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using XtraPOS.Api.Diagnostics;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Membership;

namespace XtraPOS.Api.Setup;

public sealed class BranchAgentWorker(
    IServiceScopeFactory scopes,
    IHostEnvironment environment,
    IDataProtectionProvider protection,
    LocalPosSessionStore localSessions,
    ILogger<BranchAgentWorker>? logger = null,
    LocalAppHostState? localAppHost = null,
    SiteLoopback? loopback = null)
{
    private LocalSqlExpressInstaller? _sqlInstallerInstance;

    private LocalSqlExpressInstaller _sqlInstaller
    {
        get
        {
            if (_sqlInstallerInstance is null)
            {
                // يفحص التثبيت كل بضع ثوانٍ هل صار SQL Server يعمل، فينتهي فوراً ولا يبقى «جاري التثبيت».
                Interlocked.CompareExchange(ref _sqlInstallerInstance, new LocalSqlExpressInstaller(logger, isReady: () => SqlAvailable(LocalInstances())), null);
            }

            return _sqlInstallerInstance!;
        }
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly ConcurrentDictionary<string, long> _counterPublishedAt = new();
    private volatile LocalBranchConfiguration? _configuredBranch;
    private volatile bool _configuredBranchDetailsLoaded;
    private HttpClient _client = null!;
    private volatile string? _bearer;
    private int _channelGeneration;

    public async Task RunAsync(string server, string? pairingCode, CancellationToken cancellationToken)
    {
        var configuredServer = server.TrimEnd('/');
        var session = new AgentSession(configuredServer);
        LoadSavedSession(session);
        _client = string.IsNullOrWhiteSpace(session.Token)
            ? BranchAgentChannel.Open(configuredServer)
            : BranchAgentChannel.Retarget(session.Server, session.Token);
        await RefreshConfiguredBranchAsync(cancellationToken);
        await using var local = new BranchAgentLocalEndpoint(
            () => CurrentStatus(session),
            (request, token) => AcceptPairAsync(session, request, token),
            BranchAgentLocalEndpoint.DefaultPort,
            () =>
            {
                _sqlInstaller.Start();
                return CurrentStatus(session);
            });
        local.Start();

        var lastHeartbeat = DateTimeOffset.MinValue;
        var seenGeneration = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            var token = await WaitForTokenAsync(session, pairingCode, cancellationToken);
            _bearer = token;
            if (seenGeneration != _channelGeneration)
            {
                seenGeneration = _channelGeneration;
                lastHeartbeat = DateTimeOffset.MinValue;
            }

            var http = _client;
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            try
            {
                var now = DateTimeOffset.UtcNow;
                if (now - lastHeartbeat >= TimeSpan.FromSeconds(15))
                {
                    using var heartbeatResponse = await SendWithResponseAsync(
                        http,
                        HttpMethod.Post,
                        "api/branch-agent/heartbeat",
                        new { instances = LocalInstances() },
                        cancellationToken);
                    if (heartbeatResponse.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                    {
                        ResetSession(session);
                        continue;
                    }

                    heartbeatResponse.EnsureSuccessStatusCode();
                    if (!_configuredBranchDetailsLoaded && InstallationState.IsConfigured(environment.ContentRootPath))
                    {
                        await RefreshConfiguredBranchAsync(cancellationToken);
                    }

                    lastHeartbeat = now;
                }

                using var response = await http.GetAsync("api/branch-agent/jobs", cancellationToken);
                if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    ResetSession(session);
                    continue;
                }

                if (response.StatusCode == System.Net.HttpStatusCode.NoContent)
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
                    continue;
                }

                response.EnsureSuccessStatusCode();
                var job = await response.Content.ReadFromJsonAsync<ClaimedBranchJob>(Json, cancellationToken);
                if (job is null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
                    continue;
                }

                try
                {
                    await ExecuteAsync(http, job, cancellationToken);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    var message = exception is BranchAgentRejectedException rejected
                        ? rejected.Message
                        : XtraPOS.Api.Sync.SqlEndpointSettings.DescribeConnectionFailure(exception);
                    try
                    {
                        await PostAsync(http, job, new BranchAgentProgress("failed", null, null, message, false), cancellationToken);
                    }
                    catch (BranchAgentRejectedException)
                    {
                        // The job was already closed by a completed or failed report.
                    }
                }
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                // انتهاء مهلة HttpClient يظهر كـ TaskCanceledException دون طلب إيقاف: خطأ عابر، نعيد المحاولة ولا نوقف الخدمة.
                logger?.LogWarning(exception, "Branch agent poll cycle failed.");
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            }
        }
    }

    private async Task<string> WaitForTokenAsync(AgentSession session, string? pairingCode, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(session.Token))
        {
            return session.Token;
        }

        if (!string.IsNullOrWhiteSpace(pairingCode))
        {
            await AcceptPairAsync(session, new LocalPairRequest(pairingCode, session.Server, false), cancellationToken);
            return session.Token!;
        }

        while (string.IsNullOrWhiteSpace(session.Token) && !cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }

        return session.Token ?? throw new OperationCanceledException(cancellationToken);
    }

    private async Task<LocalAgentStatus> AcceptPairAsync(AgentSession session, LocalPairRequest request, CancellationToken cancellationToken)
    {
        var target = BranchAgentLocalDecision.NormalizeServer(string.IsNullOrWhiteSpace(request.Server) ? session.Server : request.Server);
        if (string.IsNullOrWhiteSpace(target))
        {
            throw new BranchAgentRejectedException("موقع الربط غير محدد.");
        }

        if (!string.IsNullOrWhiteSpace(session.Token)
            && !string.Equals(BranchAgentLocalDecision.NormalizeServer(session.Server), target, StringComparison.OrdinalIgnoreCase))
        {
            if (!request.ConfirmTransfer)
            {
                throw new BranchAgentTransferRequiredException("هذه الخدمة مربوطة بموقع آخر. النقل يحتاج تأكيداً صريحاً.");
            }
        }
        else if (!string.IsNullOrWhiteSpace(session.Token))
        {
            return CurrentStatus(session);
        }

        if (string.IsNullOrWhiteSpace(request.Code))
        {
            throw new BranchAgentRejectedException("رمز الربط مطلوب لتسجيل جهاز الفرع.");
        }

        using var pairHttp = new HttpClient { BaseAddress = new Uri(target + "/"), Timeout = TimeSpan.FromSeconds(30) };
        var response = await SendAsync(pairHttp, HttpMethod.Post, "api/branch-agent/pair", new
        {
            code = request.Code.Trim(),
            machineName = Environment.MachineName,
            instances = LocalInstances(),
        }, cancellationToken);
        var paired = await response.Content.ReadFromJsonAsync<PairedResponse>(Json, cancellationToken);
        if (paired is null || string.IsNullOrWhiteSpace(paired.Token) || paired.AgentId == Guid.Empty)
        {
            throw new BranchAgentRejectedException("تعذر تسجيل جهاز الفرع.");
        }

        SaveSession(paired.Token, target, paired.AgentId);
        session.Token = paired.Token;
        session.Server = target;
        session.AgentId = paired.AgentId;
        var next = BranchAgentChannel.Retarget(target, paired.Token);
        var previous = Interlocked.Exchange(ref _client, next);
        Interlocked.Increment(ref _channelGeneration);
        previous?.Dispose();
        return CurrentStatus(session);
    }

    private LocalAgentStatus CurrentStatus(AgentSession session)
    {
        var instances = LocalInstances();
        var sqlAvailable = SqlAvailable(instances);
        if (sqlAvailable && _sqlInstaller.State.Running)
        {
            // SQL Server يعمل والتثبيت ما زال «جارياً» (برنامج Microsoft لم يُغلق بعد): انتهى بالنسبة للمعالج.
            _sqlInstaller.MarkReady();
        }

        var localAppUrl = _configuredBranch is not null
            && !string.IsNullOrWhiteSpace(localAppHost?.BaseUrl)
            && File.Exists(Path.Combine(environment.ContentRootPath, "wwwroot", "index.html"))
            ? localAppHost.BaseUrl
            : null;
        return new LocalAgentStatus(
            BranchAgentLocalDecision.Product,
            "0.3.0",
            Environment.MachineName,
            !string.IsNullOrWhiteSpace(session.Token) && session.AgentId != Guid.Empty,
            session.Server,
            session.AgentId == Guid.Empty ? null : session.AgentId.ToString("D"),
            instances,
            sqlAvailable,
            _configuredBranch,
            localAppUrl,
            _sqlInstaller.State);
    }

    public void ForgetConfiguredBranch()
    {
        _configuredBranch = null;
        _configuredBranchDetailsLoaded = false;
    }

    private async Task RefreshConfiguredBranchAsync(CancellationToken cancellationToken)
    {
        if (!InstallationState.IsConfigured(environment.ContentRootPath))
        {
            _configuredBranch = null;
            _configuredBranchDetailsLoaded = false;
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<OperationalBranchConnectionStore>();
            var settings = await store.ReadAsync(cancellationToken);
            if (settings is null)
            {
                return;
            }

            var serverLabel = string.IsNullOrWhiteSpace(settings.InstanceName)
                ? settings.Server
                : $"{settings.Server}\\{settings.InstanceName}";
            _configuredBranch ??= new LocalBranchConfiguration(
                "",
                null,
                settings.DatabaseName,
                null,
                settings.DatabaseName,
                serverLabel,
                null,
                null,
                null);

            await using var connection = new Microsoft.Data.SqlClient.SqlConnection(settings.BuildConnectionString(settings.DatabaseName));
            await connection.OpenAsync(cancellationToken);
            await using var command = new Microsoft.Data.SqlClient.SqlCommand(
                """
                SELECT TOP (1)
                    b.BusinessName,
                    b.BusinessDisplayName,
                    br.BranchName,
                    br.BranchCode,
                    d.DeviceName,
                    s.StationNumber,
                    s.StationName
                FROM dbo.Devices AS d
                INNER JOIN dbo.Branches AS br ON br.BranchID = d.BranchID
                INNER JOIN dbo.Businesses AS b ON b.BusinessID = br.BusinessID
                LEFT JOIN dbo.POSStations AS s ON s.StationID = d.StationID
                WHERE EXISTS (SELECT 1 FROM dbo.SystemSettings WHERE SettingKey = N'SetupCompletedAt')
                ORDER BY d.RegisteredAt DESC;
                """,
                connection)
            {
                CommandTimeout = 5,
            };
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                _configuredBranch = new LocalBranchConfiguration(
                    reader.GetString(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    settings.DatabaseName,
                    serverLabel,
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetInt32(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6));
                _configuredBranchDetailsLoaded = true;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogDebug(exception, "Could not refresh configured local branch details.");
        }
    }

    private void LoadSavedSession(AgentSession session)
    {
        var protector = protection.CreateProtector("XtraPOS.BranchAgent");
        var tokenPath = TokenPath();
        var identityPath = IdentityPath();
        if (!File.Exists(tokenPath) || !File.Exists(identityPath))
        {
            return;
        }

        try
        {
            var identity = JsonSerializer.Deserialize<SavedIdentity>(File.ReadAllText(identityPath), Json);
            if (identity is null || identity.AgentId == Guid.Empty || string.IsNullOrWhiteSpace(identity.Server))
            {
                return;
            }

            session.Token = protector.Unprotect(File.ReadAllText(tokenPath));
            session.Server = BranchAgentLocalDecision.NormalizeServer(identity.Server);
            session.AgentId = identity.AgentId;
        }
        catch (Exception)
        {
            session.Token = null;
            session.AgentId = Guid.Empty;
        }
    }

    private void SaveSession(string token, string server, Guid agentId)
    {
        var protector = protection.CreateProtector("XtraPOS.BranchAgent");
        Directory.CreateDirectory(Path.GetDirectoryName(TokenPath())!);
        WriteAtomic(TokenPath(), protector.Protect(token));
        WriteAtomic(IdentityPath(), JsonSerializer.Serialize(new SavedIdentity { Server = server, AgentId = agentId }, Json));
    }

    private string TokenPath() => Path.Combine(environment.ContentRootPath, "App_Data", "branch-agent.token");

    private string IdentityPath() => Path.Combine(environment.ContentRootPath, "App_Data", "branch-agent.identity.json");

    private static void WriteAtomic(string path, string contents)
    {
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, contents);
        File.Move(temporary, path, overwrite: true);
    }

    private static bool SqlAvailable(IReadOnlyList<string> instances)
    {
        if (!OperatingSystem.IsWindows() || instances.Count == 0)
        {
            return false;
        }

        // Pooling=False: محاولة فاشلة قبل اكتمال التثبيت لا تُحفظ في المجمّع فتؤخّر رؤية الخادم بعد أن يعمل.
        // يكفي أن يُفتح أحدها (قد لا يكون على الحاسوب خادم افتراضي، فقط SQLEXPRESS أو XTRAPOS).
        foreach (var instance in instances)
        {
            try
            {
                using var connection = new Microsoft.Data.SqlClient.SqlConnection(
                    "Server=" + instance + ";Database=master;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;Connect Timeout=3;Pooling=False");
                connection.Open();
                return true;
            }
            catch (Exception)
            {
                // نجرّب التالي.
            }
        }

        return false;
    }

    private static async Task PostAsync(HttpClient http, ClaimedBranchJob job, BranchAgentProgress progress, CancellationToken cancellationToken)
    {
        await SendAsync(http, HttpMethod.Post, $"api/branch-agent/jobs/{job.Id}/events", new
        {
            nonce = job.Nonce,
            progress.Type,
            progress.Step,
            progress.State,
            progress.Message,
            progress.RemoteAgent,
            progress.License,
        }, cancellationToken);
    }

    private void ResetSession(AgentSession session)
    {
        session.Token = null;
        session.AgentId = Guid.Empty;
        try
        {
            var tokenPath = TokenPath();
            if (File.Exists(tokenPath))
            {
                File.Delete(tokenPath);
            }

            var identityPath = IdentityPath();
            if (File.Exists(identityPath))
            {
                File.Delete(identityPath);
            }
        }
        catch (Exception)
        {
            // Ignore cleanup failure; the next successful pair overwrites both files.
        }
    }

    public async Task<bool> PublishEnrollmentAsync(SharedEnrollmentPublish publish, CancellationToken cancellationToken)
    {
        using var response = await SendMembershipAsync(HttpMethod.Post, "api/branch-agent/membership/enrollment", publish, cancellationToken);
        if (response is null)
        {
            DiagnosticLog.Write(environment, "enrollment-qr", "public-publish-no-response");
            return false;
        }

        if (response.IsSuccessStatusCode)
        {
            return true;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        DiagnosticLog.Write(environment, "enrollment-qr", "public-publish-" + (int)response.StatusCode + " " + body);
        return false;
    }

    public async Task<SharedEnrollmentView?> ReadEnrollmentAsync(string token, CancellationToken cancellationToken)
    {
        using var response = await SendMembershipAsync(HttpMethod.Get, "api/branch-agent/membership/enrollment/" + Uri.EscapeDataString(token), null, cancellationToken);
        if (response is null || response.StatusCode == HttpStatusCode.NotFound || !response.IsSuccessStatusCode) return null;
        return await response.Content.ReadFromJsonAsync<SharedEnrollmentView>(Json, cancellationToken);
    }

    /// <summary>بطاقة محفظة أُنشئت على الموقع العام ولم تُربط بعد: اسم صاحبها وجواله ليراهما البائع عند مسح باركودها.</summary>
    public async Task<MembershipWalletCardInfo?> ReadWalletCardAsync(string number, CancellationToken cancellationToken)
    {
        using var response = await SendMembershipAsync(HttpMethod.Get, "api/branch-agent/membership/card/" + Uri.EscapeDataString(number), null, cancellationToken);
        if (response is null || !response.IsSuccessStatusCode) return null;
        return await response.Content.ReadFromJsonAsync<MembershipWalletCardInfo>(Json, cancellationToken);
    }

    public async Task<MembershipWalletCardInfo?> RedeemWalletCodeAsync(string code, Guid businessId, CancellationToken cancellationToken)
    {
        using var response = await SendMembershipAsync(HttpMethod.Post, "api/branch-agent/membership/card-code/" + Uri.EscapeDataString(code) + "?business=" + businessId.ToString("D"), null, cancellationToken);
        if (response is null || !response.IsSuccessStatusCode) return null;
        return await response.Content.ReadFromJsonAsync<MembershipWalletCardInfo>(Json, cancellationToken);
    }

    /// <summary>
    /// الرمز الموقّع تحقق منه هذا الجهاز بنفسه؛ يسأل الموقع فقط ليُلغى الرمز عند كل الأجهزة. Reached=false: الموقع
    /// لا يُطال الآن (الإنترنت مقطوع)، فيُقبل الرمز محلياً. Reached=true و Info=null: الموقع رفضه (مستعمل أو منتهٍ).
    /// </summary>
    public async Task<(bool Reached, MembershipWalletCardInfo? Info)> BurnWalletCodeAsync(string code, Guid businessId, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendMembershipAsync(HttpMethod.Post, "api/branch-agent/membership/card-code/" + Uri.EscapeDataString(code) + "?business=" + businessId.ToString("D"), null, cancellationToken);
            if (response is null || (int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.Unauthorized) return (false, null);
            if (!response.IsSuccessStatusCode) return (true, null);
            return (true, await response.Content.ReadFromJsonAsync<MembershipWalletCardInfo>(Json, cancellationToken));
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or JsonException)
        {
            return (false, null);
        }
    }

    /// <summary>عضو تحقق منه هذا الجهاز بحسابه القديم: يُنشر اسمه وتصنيفه ليعرض عليه الموقع تفعيل البصمة.</summary>
    public async Task PublishMemberAsync(MembershipMemberFace face, CancellationToken cancellationToken)
    {
        using var response = await SendMembershipAsync(HttpMethod.Post, "api/branch-agent/membership/member", face, cancellationToken);
    }

    /// <summary>هل ضُبط استقبال رسائل واتساب على الموقع العام. false أيضاً إن لم يُطَل الموقع.</summary>
    public async Task<bool> WhatsAppAvailableAsync(CancellationToken cancellationToken)
    {
        using var response = await SendMembershipAsync(HttpMethod.Get, "api/branch-agent/membership/whatsapp", null, cancellationToken);
        return response is { IsSuccessStatusCode: true };
    }

    /// <summary>رسائل واتساب الواردة لرقم VellPOS من الموقع العام. null إن لم يُطَل الموقع أو لم يُضبط الصندوق.</summary>
    public async Task<XtraPOS.Api.Platform.WhatsAppInboxPage?> WhatsAppInboxAsync(int take, CancellationToken cancellationToken)
    {
        using var response = await SendMembershipAsync(HttpMethod.Get, $"api/branch-agent/membership/whatsapp/inbox?take={take}", null, cancellationToken);
        if (response is null || !response.IsSuccessStatusCode) return null;
        return await response.Content.ReadFromJsonAsync<XtraPOS.Api.Platform.WhatsAppInboxPage>(Json, cancellationToken);
    }

    /// <summary>null: الموقع لا يُطال الآن (أو موقع أقدم بلا رد).</summary>
    public async Task<XtraPOS.Api.Platform.WhatsAppInboxReplyResult?> ReplyWhatsAppInboxAsync(long inboxId, string text, string? sentBy, CancellationToken cancellationToken)
    {
        using var response = await SendMembershipAsync(
            HttpMethod.Post,
            "api/branch-agent/membership/whatsapp/inbox/reply",
            new XtraPOS.Api.Platform.WhatsAppInboxReplyRequest(inboxId, text, sentBy),
            cancellationToken,
            TimeSpan.FromSeconds(15));
        if (response is null || !response.IsSuccessStatusCode) return null;
        return await response.Content.ReadFromJsonAsync<XtraPOS.Api.Platform.WhatsAppInboxReplyResult>(Json, cancellationToken);
    }

    public async Task<bool> MarkWhatsAppInboxReadAsync(long upTo, CancellationToken cancellationToken)
    {
        using var response = await SendMembershipAsync(HttpMethod.Post, "api/branch-agent/membership/whatsapp/inbox/read", new XtraPOS.Api.Platform.WhatsAppInboxReadRequest(upTo), cancellationToken);
        return response is { IsSuccessStatusCode: true };
    }

    public async Task<WhatsAppCodeStarted?> StartWhatsAppCodeAsync(Guid businessId, CancellationToken cancellationToken)
    {
        using var response = await SendMembershipAsync(HttpMethod.Post, "api/branch-agent/membership/whatsapp", new SharedWhatsAppStart { BusinessId = businessId }, cancellationToken);
        if (response is null || !response.IsSuccessStatusCode) return null;
        return await response.Content.ReadFromJsonAsync<WhatsAppCodeStarted>(Json, cancellationToken);
    }

    /// <summary>Reached=false: الموقع لا يُطال الآن فيُعاد السؤال. Reached=true و View=null: الكود انتهى.</summary>
    /// <param name="waitSeconds">الموقع ينتظر وصول الرسالة هذه المدة قبل أن يجيب «لم تصل»؛ موقع أقدم يتجاهلها ويجيب فوراً.</param>
    public async Task<(bool Reached, WhatsAppCodeView? View)> ReadWhatsAppCodeAsync(Guid id, Guid businessId, CancellationToken cancellationToken, int waitSeconds = 0)
    {
        waitSeconds = Math.Clamp(waitSeconds, 0, WhatsAppCodeStore.MaxWaitSeconds);
        using var response = await SendMembershipAsync(
            HttpMethod.Get,
            $"api/branch-agent/membership/whatsapp/{id:D}?business={businessId:D}" + (waitSeconds > 0 ? $"&wait={waitSeconds}" : ""),
            null,
            cancellationToken,
            MembershipCallTimeout + TimeSpan.FromSeconds(waitSeconds));
        if (response is null) return (false, null);
        if (response.StatusCode == HttpStatusCode.NotFound) return (true, null);
        if (!response.IsSuccessStatusCode) return (false, null);
        return (true, await response.Content.ReadFromJsonAsync<WhatsAppCodeView>(Json, cancellationToken));
    }

    public async Task<bool> PublishCardIconAsync(Guid businessId, MembershipCardIcon icon, CancellationToken cancellationToken)
    {
        using var response = await SendMembershipAsync(
            HttpMethod.Post,
            "api/branch-agent/membership/card-icon",
            new SharedCardIconPublish { BusinessId = businessId, Png192 = Convert.ToBase64String(icon.Png192), Png512 = Convert.ToBase64String(icon.Png512) },
            cancellationToken);
        return response is not null && response.IsSuccessStatusCode;
    }

    /// <param name="card">تصميم بطاقة المحفظة: يُنشر مع الرمز عند فتح شاشة البيع (بلا انتظار مهلة النشر).</param>
    /// <param name="customer">الزبون المُدخل في البيع تغيّر: يُنشر فوراً ليظهر اسمه على بطاقته.</param>
    /// <param name="iconVersion">نسخة أيقونة الشركة ("" = لا أيقونة). الرد يحمل مفتاح الرموز وهل تنقص الموقع الأيقونة.</param>
    public async Task<bool> PublishCounterAsync(string token, MembershipShop? shop, CancellationToken cancellationToken, MembershipCardDesign? card = null, MembershipCounterCustomer? customer = null, Guid? businessId = null, string? iconVersion = null, Func<SharedCounterPublished, Task>? published = null)
    {
        var now = DateTime.UtcNow.Ticks;
        if (card is null && customer is null && _counterPublishedAt.TryGetValue(token, out var last) && now - last < TimeSpan.FromSeconds(10).Ticks)
        {
            return true;
        }

        using var response = await SendMembershipAsync(HttpMethod.Post, "api/branch-agent/membership/counter", new { token, shopName = shop?.ShopName, branchName = shop?.BranchName, card, customer, businessId, iconVersion, stamps = true }, cancellationToken);
        if (response is null || !response.IsSuccessStatusCode)
        {
            DiagnosticLog.Write(environment, "membership-counter", "public-publish-failed");
            return false;
        }

        _counterPublishedAt[token] = now;
        if (published is not null && response.StatusCode == HttpStatusCode.OK)
        {
            try
            {
                if (await response.Content.ReadFromJsonAsync<SharedCounterPublished>(Json, cancellationToken) is { } answer) await published(answer);
            }
            catch (Exception exception) when (exception is JsonException or HttpRequestException or OperationCanceledException)
            {
            }
        }
        return true;
    }

    /// <summary>
    /// شاشة البيع تسأل كل ثانية؛ قراءة بطيئة من الخادم لا تُنتظر أكثر من ثانيتين (تُعاد في الثانية التالية)،
    /// فلا تتراكم الطلبات ولا يبقى مؤشر الانتظار ظاهراً.
    /// </summary>
    public async Task<SharedCounterView?> ReadCounterAsync(string token, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(CounterReadTimeout);
        try
        {
            using var response = await SendMembershipAsync(HttpMethod.Get, "api/branch-agent/membership/counter/" + Uri.EscapeDataString(token), null, limit.Token);
            if (response is null || response.StatusCode == HttpStatusCode.NotFound || !response.IsSuccessStatusCode) return null;
            return await response.Content.ReadFromJsonAsync<SharedCounterView>(Json, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static readonly TimeSpan CounterReadTimeout = TimeSpan.FromSeconds(2);

    public async Task ClearCounterAsync(string token, CancellationToken cancellationToken)
    {
        using var response = await SendMembershipAsync(HttpMethod.Post, "api/branch-agent/membership/counter/" + Uri.EscapeDataString(token) + "/consume", new { }, cancellationToken);
        if (response is null || !response.IsSuccessStatusCode) return;
        _counterPublishedAt.TryRemove(token, out _);
    }

    /// <summary>
    /// خلل 13 ديسمبر 2026: توقف السيرفر فبقيت شاشة البيع على «جاري التحميل» لأن كل استطلاع (كل ثانية)
    /// انتظر السيرفر حتى 30 ثانية، فامتلأت اتصالات المتصفح ببرنامج الفرع. الآن: كل طلب للسيرفر لا يتجاوز
    /// MembershipCallTimeout، وبعد فشل واحد لا يُسأل السيرفر لمدة MembershipBackoff، فيعمل البيع محلياً دونه.
    /// </summary>
    public static readonly TimeSpan MembershipCallTimeout = TimeSpan.FromSeconds(3);

    public static readonly TimeSpan MembershipBackoff = TimeSpan.FromSeconds(30);

    private long _membershipDownUntil;

    /// <summary>السيرفر لم يرد مؤخراً: طلبات العضوية لا تُرسل حتى انتهاء المهلة.</summary>
    public bool MembershipServerResting(DateTime utcNow) => utcNow.Ticks < Interlocked.Read(ref _membershipDownUntil);

    private void MarkMembershipServerDown(DateTime utcNow) =>
        Interlocked.Exchange(ref _membershipDownUntil, utcNow.Add(MembershipBackoff).Ticks);

    private async Task<HttpResponseMessage?> SendMembershipAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var http = _client;
        var bearer = _bearer;
        if (http?.BaseAddress is null || string.IsNullOrWhiteSpace(bearer))
        {
            // الموقع العام يخدم نقطة تابعة (لا برنامج فرع): يؤدي دور برنامج الفرع لنفسه على عنوانه المحلي.
            if (XtraPOS.Api.CentralHost.CentralFollowerRoute.Current is null || loopback?.Client() is not { } own) return null;
            http = own;
            bearer = loopback.Secret;
        }

        if (MembershipServerResting(DateTime.UtcNow)) return null;
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout ?? MembershipCallTimeout);
        try
        {
            return await http.SendAsync(request, limit.Token);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            if (!cancellationToken.IsCancellationRequested) MarkMembershipServerDown(DateTime.UtcNow);
            return null;
        }
    }

    private static async Task<HttpResponseMessage> SendWithResponseAsync(HttpClient http, HttpMethod method, string path, object body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body, options: Json) };
        return await http.SendAsync(request, cancellationToken);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpMethod method, string path, object body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body, options: Json) };
        var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return response;
    }

    private async Task ExecuteAsync(HttpClient http, ClaimedBranchJob job, CancellationToken cancellationToken)
    {
        if (!string.Equals(job.Operation, BranchAgentRules.ProvisionOperation, StringComparison.Ordinal))
        {
            throw new BranchAgentRejectedException("العملية غير مسموحة.");
        }

        await using var scope = scopes.CreateAsyncScope();
        var request = JsonSerializer.Deserialize<CreateBranchRequest>(string.IsNullOrWhiteSpace(job.SetupJson) ? "{}" : job.SetupJson, Json);
        if (request is not null && BranchSetupValidator.TryValidate(request, out var model, out _))
        {
            var setup = scope.ServiceProvider.GetRequiredService<SetupService>();
            var selected = BranchAgentExecutor.LocalSettings(job.Instance, job.DatabaseName);
            var topology = SetupTopologyBuilder.Build(request, selected);
            await setup.RunAsync(model, async (setupEvent, token) =>
            {
                BranchAgentLicenseOutcome? license = null;
                if (setupEvent.Type == "completed")
                {
                    if (setupEvent.Device is not null)
                    {
                        localSessions.Save(setupEvent.Device);
                        if (!string.IsNullOrWhiteSpace(request.LicenseCode))
                        {
                            license = await ActivateLicenseAsync(scope.ServiceProvider, request.LicenseCode, setupEvent.Device, token);
                        }
                    }

                    await RefreshConfiguredBranchAsync(token);
                }

                await PostAsync(http, job, ToProgress(setupEvent, license), token);
            }, cancellationToken, topology);
            return;
        }

        var executor = scope.ServiceProvider.GetRequiredService<BranchAgentExecutor>();
        await executor.ProvisionAsync(job, (progress, token) => PostAsync(http, job, progress, token), cancellationToken);
        await RefreshConfiguredBranchAsync(cancellationToken);
    }

    /// <summary>
    /// شركة جديدة: يُفعَّل الترخيص الذي بدأ به الإعداد، فتُسجَّل الشركة وهذا الحاسوب على الموقع.
    /// الإعداد قد اكتمل؛ فشل التفعيل لا يُلغيه، ويُكمَّل من «الإعدادات ← ترخيص VellPOS».
    /// </summary>
    private async Task<BranchAgentLicenseOutcome> ActivateLicenseAsync(IServiceProvider services, string code, DeviceRegistrationResponse device, CancellationToken cancellationToken)
    {
        try
        {
            var view = await services.GetRequiredService<XtraPOS.Api.Platform.LocalLicenseService>().ActivateAfterSetupAsync(code, device, cancellationToken);
            return new BranchAgentLicenseOutcome(
                BranchAgentLicenseOutcome.Activated,
                view.Company?.CompanyName ?? device.BusinessName,
                view.Company?.JoinCode,
                null);
        }
        catch (Exception exception) when (exception is XtraPOS.Api.Platform.PlatformException or HttpRequestException or TaskCanceledException)
        {
            logger?.LogWarning(exception, "License activation after setup failed.");
            var reason = exception is XtraPOS.Api.Platform.PlatformException platform ? platform.Message : "تعذر الاتصال بالموقع.";
            return new BranchAgentLicenseOutcome(BranchAgentLicenseOutcome.Failed, device.BusinessName, null, reason);
        }
    }

    private static BranchAgentProgress ToProgress(SetupEvent setupEvent, BranchAgentLicenseOutcome? license = null)
    {
        if (setupEvent.Type == "completed")
        {
            return new BranchAgentProgress("completed", null, null, "تم إنشاء قاعدة الفرع على جهاز الفرع." + LicenseNote(license), true, license);
        }

        if (setupEvent.Type == "failed")
        {
            return new BranchAgentProgress("failed", setupEvent.Step, setupEvent.State, setupEvent.Message, false);
        }

        return new BranchAgentProgress("progress", setupEvent.Step, setupEvent.State, setupEvent.Message, false);
    }

    /// <summary>نص الترخيص داخل رسالة الإكمال: لموقع بنسخة أقدم لا يعرف حقل License.</summary>
    public static string LicenseNote(BranchAgentLicenseOutcome? license) => license switch
    {
        null => "",
        { State: BranchAgentLicenseOutcome.Activated, JoinCode: { Length: > 0 } joinCode } =>
            $" تم تفعيل الترخيص. رمز الشركة: {joinCode} (تجده مع رمز QR في الإعدادات ← ترخيص VellPOS).",
        { State: BranchAgentLicenseOutcome.Activated } => " تم تفعيل الترخيص.",
        _ => $" لم يُفعَّل الترخيص بعد: {license.Message} فعّله من الإعدادات ← ترخيص VellPOS بالرمز نفسه.",
    };

    private static string[] LocalInstances()
    {
        if (!OperatingSystem.IsWindows())
        {
            return ["localhost"];
        }

        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL");
            if (key is null)
            {
                // لا يوجد SQL Server مسجَّل على هذا الحاسوب.
                return [];
            }

            return BranchAgentRules.OrderLocalInstances(key.GetValueNames(), LocalSqlExpressInstaller.InstanceName);
        }
        catch (Exception)
        {
            return ["localhost"];
        }
    }

    private sealed class PairedResponse
    {
        public Guid AgentId { get; set; }
        public string Token { get; set; } = "";
    }

    private sealed class SavedIdentity
    {
        public string Server { get; set; } = "";
        public Guid AgentId { get; set; }
    }

    private sealed class AgentSession(string server)
    {
        public string Server { get; set; } = server;
        public string? Token { get; set; }
        public Guid AgentId { get; set; }
    }
}
