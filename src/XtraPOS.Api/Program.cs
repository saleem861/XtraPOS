using XtraPOS.Api.Ai;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Data.SqlClient;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting.WindowsServices;
using XtraPOS.Api.Catalog;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Configuration;
using XtraPOS.Api.Credit;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Data;
using XtraPOS.Api.Data.Central;
using XtraPOS.Api.Data.Migrations;
using XtraPOS.Api.Diagnostics;
using XtraPOS.Api.Devices;
using XtraPOS.Api.Endpoints;
using XtraPOS.Api.Import;
using XtraPOS.Api.Membership;
using XtraPOS.Api.Platform;
using XtraPOS.Api.Subscriptions;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;
using XtraPOS.Api.Setup;
using XtraPOS.Api.Sync;

var isBranchAgent = BranchAgentHostCommand.IsRequested(args);
string? branchAgentServer = null;
string? branchAgentPairingCode = null;
if (isBranchAgent && !BranchAgentHostCommand.TryReadOptions(args, out branchAgentServer, out branchAgentPairingCode))
{
    Console.WriteLine("Branch agent requires --server.");
    Environment.ExitCode = 1;
    return;
}

var builder = isBranchAgent
    ? WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = args,
        ContentRootPath = AppContext.BaseDirectory,
    })
    : WebApplication.CreateBuilder(args);

if (isBranchAgent)
{
    builder.Services.AddWindowsService(options =>
    {
        options.ServiceName = BranchAgentHostCommand.ServiceName;
    });
    builder.WebHost.UseUrls(BranchAgentHostCommand.LocalAppUrl);
    // Branch devices offer deferred payment and debt collection unless their appsettings.json says otherwise.
    // Inserted first so every other source (appsettings, environment, command line) still wins.
    builder.Configuration.Sources.Insert(0, new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource
    {
        InitialData = BranchAgentFeatureDefaults.Values,
    });
}

// الملاحظة 21: خادم المركز للموبايل (pos.sharbelfashion.com). بلا قاعدة فرع؛ قاعدة المركز يُدخلها المستخدم في الإعداد الأول.
var isCentralHost = !isBranchAgent && CentralHostMode.IsRequested(args, builder.Configuration);
var centralHostMode = isCentralHost
    ? new CentralHostMode(CentralHostMode.ResolveDataDirectory(builder.Configuration, builder.Environment.ContentRootPath))
    : null;

builder.Logging.ClearProviders();
builder.Logging.AddConsole();

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

if (builder.Environment.IsStaging())
{
    var stagingSql = StagingSqlDefaults.MissingValues(builder.Configuration["SqlServer:Database"]);
    if (stagingSql.Count > 0)
    {
        builder.Configuration.AddInMemoryCollection(stagingSql);
    }
}

builder.Services.Configure<SqlServerOptions>(builder.Configuration.GetSection(SqlServerOptions.SectionName));
builder.Services.Configure<LoginProtectionOptions>(builder.Configuration.GetSection(LoginProtectionOptions.SectionName));
builder.Services.Configure<LegacyImportOptions>(builder.Configuration.GetSection(LegacyImportOptions.SectionName));
builder.Services.AddSingleton<OperationalBranchConnection>();
builder.Services.AddSingleton<XtraPOS.Api.Ai.JaafarTurns>();
builder.Services.AddSingleton<OperationalBranchConnectionStore>();
builder.Services.AddSingleton<SchemaPropagationService>();
builder.Services.AddHostedService<SchemaPropagationWorker>();
builder.Services.AddSingleton<SqlConnectionFactory>();
builder.Services.AddSingleton<DeviceDatabaseDirectory>();
builder.Services.AddSingleton<MigrationRunner>();
builder.Services.AddSingleton<SetupCoordinator>();
builder.Services.AddDbContext<BranchDbContext>((services, options) =>
{
    if (centralHostMode is not null)
    {
        // خادم المركز لا يفتح قاعدة فرع أبداً؛ السياق يُنشأ فقط لأن خدمات مشتركة تطلبه.
        options.UseSqlServer("Server=127.0.0.1;Database=master;Encrypt=True;TrustServerCertificate=True;Connect Timeout=1");
        return;
    }

    var sql = services.GetRequiredService<SqlConnectionFactory>();
    var branchConnection = sql.TryCreateBranchConnectionString();
    options.UseSqlServer(branchConnection ?? (isBranchAgent
        ? "Server=localhost;Database=master;Integrated Security=True;Encrypt=True;TrustServerCertificate=True"
        : sql.CreateMasterConnectionString()));
});
builder.Services.AddSingleton<PasswordService>();
builder.Services.AddScoped<SelectedDatabaseProvisioner>();
builder.Services.AddScoped<BranchDestinationRouter>();
builder.Services.AddScoped<SetupService>();
builder.Services.AddSingleton<DevicePairingService>();
builder.Services.AddSingleton<BranchAgentRegistry>();
builder.Services.AddSingleton<BranchAgentRelay>();
var branchAgentPhoneOrigin = isBranchAgent && XtraPOS.Api.Membership.MembershipLinks.IsPhoneReachable(branchAgentServer)
    ? branchAgentServer!.Trim().TrimEnd('/')
    : null;
builder.Services.AddSingleton(new LocalAppHostState(isBranchAgent ? BranchAgentHostCommand.LocalAppUrl : null, branchAgentPhoneOrigin));
builder.Services.AddSingleton<LocalPosSessionStore>();
builder.Services.AddSingleton<SiteLoopback>();
builder.Services.AddSingleton<BranchAgentWorker>();
if (isBranchAgent)
{
    builder.Services.AddHostedService(services => new BranchAgentHostCommand.BranchAgentHostedService(
        services.GetRequiredService<BranchAgentWorker>(),
        branchAgentServer!,
        branchAgentPairingCode));
}
builder.Services.AddScoped<BranchAgentExecutor>();
builder.Services.AddScoped<DeviceService>();
builder.Services.AddSingleton<DeviceAdminService>();
builder.Services.AddScoped<SecondaryDeviceRegistration>();
builder.Services.AddScoped<LocalDeviceRecovery>();
builder.Services.AddScoped<BranchDatabaseProvisioner>();
builder.Services.AddScoped<NewTestBranchService>();
builder.Services.AddScoped<PermissionService>();
builder.Services.AddScoped<XtraPOS.Api.Wifi.CustomerWifiStore>();
builder.Services.AddScoped<UserAdministrationService>();
builder.Services.Configure<MembershipOptions>(builder.Configuration.GetSection(MembershipOptions.SectionName));
if (builder.Environment.IsHostedSite() || isBranchAgent)
{
    builder.Services.PostConfigure<MembershipOptions>(options =>
    {
        options.Enabled = true;
        options.GoogleLoginEnabled = true;
        options.AppleLoginEnabled = false;
        options.RequireVerificationForSpecialPrices = false;
        if (isBranchAgent)
        {
            var phoneOrigin = XtraPOS.Api.Membership.MembershipLinks.PhoneOrigin(options.PublicOrigin, branchAgentServer);
            if (phoneOrigin is not null)
            {
                options.PublicOrigin = phoneOrigin;
            }
        }

        if (string.IsNullOrWhiteSpace(options.GoogleClientId))
        {
            options.GoogleClientId = BranchAgentMembershipFile.GoogleClientId;
        }
    });
}
builder.Services.AddSingleton<MembershipRelay>();
builder.Services.AddSingleton<MembershipPasskeyStore>();
builder.Services.AddSingleton<MembershipCodeSecrets>();
builder.Services.AddSingleton<MembershipCardIconStore>();
builder.Services.AddSingleton<MembershipUpgrades>();
builder.Services.AddSingleton<WhatsAppCodeStore>();
builder.Services.AddSingleton<WhatsAppAppLinks>();
builder.Services.AddSingleton<StaffPhoneEntries>();
builder.Services.AddSingleton<WhatsAppOtpGuard>();
builder.Services.AddScoped<MembershipService>();
builder.Services.AddScoped<MembershipCodeExchange>();
builder.Services.AddScoped<IMembershipIdTokenValidator, MembershipIdTokenValidator>();
builder.Services.AddScoped<MembershipAuthService>();
builder.Services.AddScoped<MembershipWalletService>();
builder.Services.AddScoped<BranchCardOutboxSync>();
builder.Services.AddScoped<CustomerMasterService>();
builder.Services.AddScoped<CustomerPasskeyService>();
builder.Services.AddScoped<PhoneVerificationService>();
builder.Services.AddScoped<WhatsAppCustomerVerification>();
builder.Services.AddScoped<CustomerItemSpecialPriceService>();
builder.Services.AddHttpClient("WhatsApp");
builder.Services.AddHttpClient("TwilioVerify");
builder.Services.AddHttpClient("MembershipOidc");
builder.Services.AddSingleton<IWhatsAppVerificationProvider>(services =>
    string.IsNullOrWhiteSpace(services.GetRequiredService<IConfiguration>()["WhatsApp:AccessToken"])
        ? new UnconfiguredWhatsAppProvider()
        : ActivatorUtilities.CreateInstance<MetaWhatsAppCloudProvider>(services));
builder.Services.AddScoped<IPhoneVerificationProvider>(services =>
{
    var selected = services.GetRequiredService<IConfiguration>()["PhoneVerification:Provider"];
    return string.Equals(selected, "MetaWhatsApp", StringComparison.OrdinalIgnoreCase)
        ? new MetaPhoneVerificationProvider(services.GetRequiredService<IWhatsAppVerificationProvider>())
        : ActivatorUtilities.CreateInstance<TwilioVerifyProvider>(services);
});
builder.Services.AddScoped<AuthService>();
builder.Services.AddSingleton<ILegacyEmployeeSource, SqlLegacyEmployeeSource>();
builder.Services.AddScoped<LegacyUserImporter>();
var configuredKeyPath = builder.Configuration["DataProtection:KeyPath"];
var dataProtectionKeys = new DirectoryInfo(!string.IsNullOrWhiteSpace(configuredKeyPath)
    ? configuredKeyPath!
    : builder.Environment.IsStaging()
        ? "/opt/xtrapos-staging/shared/data-protection-keys"
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "XtraPOS", "data-protection-keys"));
Directory.CreateDirectory(dataProtectionKeys.FullName);
var userKeyRing = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "ASP.NET",
    "DataProtection-Keys");
if (!builder.Environment.IsStaging() && Directory.Exists(userKeyRing))
{
    foreach (var keyFile in Directory.GetFiles(userKeyRing, "key-*.xml"))
    {
        var destination = Path.Combine(dataProtectionKeys.FullName, Path.GetFileName(keyFile));
        if (!File.Exists(destination))
        {
            File.Copy(keyFile, destination);
        }
    }
}

var applicationName = builder.Configuration["DataProtection:ApplicationName"];
var dataProtection = builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(dataProtectionKeys)
    .SetApplicationName(string.IsNullOrWhiteSpace(applicationName)
        ? builder.Environment.IsStaging()
            ? "XtraPOS.Staging"
            : @"C:\Users\Saleem Jayousi\OneDrive\Projects\XtraPOS\src\XtraPOS.Api"
        : applicationName);
if (OperatingSystem.IsWindows() && !builder.Environment.IsHostedSite())
{
    // المفاتيح الجديدة مشفّرة بـ DPAPI لهذا الحاسوب: نسخ مجلد المفاتيح لحاسوب آخر لا يفكّها. المفاتيح القديمة تبقى مقروءة.
    dataProtection.ProtectKeysWithDpapi(protectToLocalMachine: true);
}
builder.Services.AddSingleton<CentralMigrationRunner>();
builder.Services.AddScoped<CentralDatabaseService>();
builder.Services.AddScoped<CentralSetupExecutor>();
if (centralHostMode is null && builder.Environment.IsHostedSite())
{
    // الموقع العام (app.vellpos.com وموقع التجربة): الحاسوب والموبايل «جهاز تابع» على المركز مباشرة.
    builder.Services.AddSingleton<CentralHostPairings>();
    builder.Services.AddSingleton<CentralHostThrottle>();
    builder.Services.AddScoped<CentralHostIdentity>();
    builder.Services.AddHttpContextAccessor();
    // الخطوة 3: مركز كل موبايل من شركته في المنصّة.
    builder.Services.AddScoped<CompanyCentralResolver>();
    // الدخول بالبصمة على الموبايل (المفاتيح على المنصّة).
    builder.Services.AddScoped<FollowerPasskeyService>();
}

// المنصّة (البائع): قاعدة XtraPOS_Platform وصفحة /vendor. الإعداد من Platform__* في متغيرات البيئة.
builder.Services.Configure<PlatformOptions>(builder.Configuration.GetSection(PlatformOptions.Section));
builder.Services.AddSingleton<PlatformDatabase>();
builder.Services.AddScoped<VendorService>();
builder.Services.AddScoped<WhatsAppInbox>();
builder.Services.AddScoped<WhatsAppReplySender>();
builder.Services.AddScoped<LicenseService>();
if (builder.Environment.IsHostedSite())
{
    // بوابة الاشتراك ‎/account والدفع. مغلقة ما لم يُضبط Subscriptions__Enabled=true على الخادم.
    builder.Services.AddSubscriptionPortal(builder.Configuration, builder.Environment);
}
// حاسوب الشركة: «ترخيص XtraPOS» يتصل دائماً بـ app.vellpos.com (لا بموقع تثبيت برنامج الفرع).
builder.Services.AddSingleton(LicenseSite.Resolve(builder.Configuration["Platform:SiteOrigin"]));
builder.Services.AddHttpClient(LocalLicenseService.HttpClientName);
builder.Services.AddScoped<LocalLicenseService>();
// بوابة الترخيص: على حاسوب الشركة فقط (برنامج الفرع أو نشر Production)، لا على الموقع ولا خادم المركز.
var licenseGateEnforced = !builder.Environment.IsHostedSite()
    && centralHostMode is null
    && (isBranchAgent || builder.Environment.IsProduction());
var licenseGateMode = licenseGateEnforced
    ? LicenseGateMarker.Ensure(
        LicenseGateMarker.DefaultPath(),
        LicenseGateRules.LooksConfigured(builder.Environment.ContentRootPath),
        File.Exists(Path.Combine(builder.Environment.ContentRootPath, "App_Data", "license.json")))
    : LicenseGateRules.ModeEnforced;
builder.Services.AddSingleton<LicenseSigner>();
builder.Services.AddSingleton<LocalLicenseFileStore>();
builder.Services.AddSingleton(services => new LicenseGateMonitor(
    services.GetRequiredService<LocalLicenseFileStore>(),
    services.GetRequiredService<IDataProtectionProvider>(),
    licenseGateEnforced,
    licenseGateMode));
builder.Services.AddHostedService<LicenseGateWorker>();
if (isBranchAgent)
{
    builder.Services.AddHostedService<SiteReleaseWatcher>();
}

if (centralHostMode is not null)
{
    builder.Services.AddSingleton(centralHostMode);
    builder.Services.AddSingleton(services => new CentralConnectionFileStore(
        services.GetRequiredService<IDataProtectionProvider>(),
        centralHostMode.DataDirectory));
    builder.Services.AddSingleton<CentralHostSettingsStore>();
    builder.Services.AddSingleton<CentralHostPairings>();
    builder.Services.AddSingleton<CentralHostThrottle>();
    builder.Services.AddScoped<CentralHostIdentity>();
    builder.Services.AddHttpContextAccessor();
}
else
{
    builder.Services.AddSingleton<CentralConnectionFileStore>();
}
builder.Services.AddSingleton<SyncStatusStore>();
builder.Services.AddSingleton<CentralPosRegistryService>();
builder.Services.AddSingleton<CentralPosReplicaSync>();
builder.Services.AddSingleton<BranchSqlSecretStore>();
builder.Services.AddHostedService<PosReplicaHostedService>();
builder.Services.AddScoped<LabtopBranchCleanup>();
builder.Services.AddHostedService<LabtopBranchCleanupService>();
builder.Services.AddScoped<SharedDataSync>();
builder.Services.AddScoped<SyncEndpointStore>();
builder.Services.AddScoped<StockPostingService>();
builder.Services.AddScoped<ItemCatalogService>();
builder.Services.AddScoped<PricingResolver>();
builder.Services.AddScoped<VariableValuePricingResolver>();
builder.Services.AddScoped<SalePostingService>();
builder.Services.AddScoped<CashSessionService>();
builder.Services.AddScoped<CashDrawerService>();
builder.Services.AddScoped<CashShiftReportService>();
builder.Services.AddScoped<CashTransferService>();
builder.Services.AddScoped<CashExpenseService>();
builder.Services.AddScoped<CashExpenseReviewService>();
builder.Services.AddScoped<CashBudgetService>();
builder.Services.AddScoped<CashBudgetReviewService>();
builder.Services.AddScoped<XtraPOS.Api.Audit.StaffAuditService>();
builder.Services.AddScoped<CashDrawerMovementsService>();
builder.Services.AddScoped<EmployeeCashErrorService>();
builder.Services.AddScoped<XtraPOS.Api.Customers.CustomerPurchasesService>();
builder.Services.AddScoped<XtraPOS.Api.Membership.MembershipRoutingService>();
builder.Services.AddScoped<XtraPOS.Api.Membership.MembershipRoutingEventLog>();
builder.Services.AddScoped<XtraPOS.Api.Catalog.QuickItemsService>();
builder.Services.AddSingleton<XtraPOS.Api.Inventory.InventoryFinalizeSignal>();
builder.Services.AddScoped<XtraPOS.Api.Inventory.InventoryCountService>();
builder.Services.AddScoped<XtraPOS.Api.Inventory.BranchLocationService>();
builder.Services.AddScoped<XtraPOS.Api.Attendance.AttendanceService>();
builder.Services.AddScoped<XtraPOS.Api.Attendance.SaleNoticeService>();
builder.Services.AddHttpClient(XtraPOS.Api.Attendance.WebPush.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddScoped<XtraPOS.Api.DailyTasks.DailyTaskService>();
builder.Services.AddScoped<XtraPOS.Api.Payroll.PayrollService>();
builder.Services.AddScoped<XtraPOS.Api.Inventory.SecretItemsService>();
builder.Services.AddScoped<XtraPOS.Api.Targets.SalesTargetsService>();
builder.Services.AddScoped<XtraPOS.Api.Offers.BundleOffersService>();
builder.Services.AddHostedService<XtraPOS.Api.Inventory.InventoryFinalizeWorker>();
builder.Services.AddScoped<XtraPOS.Api.Inventory.InventoryReviewService>();
builder.Services.AddScoped<XtraPOS.Api.Inventory.InventoryRelayService>();
builder.Services.AddScoped<XtraPOS.Api.Inventory.ShortageService>();
builder.Services.AddScoped<XtraPOS.Api.Inventory.ShortageAdminService>();
builder.Services.AddScoped<XtraPOS.Api.Purchases.PurchaseService>();
builder.Services.AddScoped<XtraPOS.Api.Transfers.TransferPostingApplier>();
builder.Services.AddScoped<XtraPOS.Api.Transfers.TransferService>();
builder.Services.AddScoped<XtraPOS.Api.Purchases.SupplierPaymentService>();
builder.Services.AddScoped<XtraPOS.Api.Purchases.PaymentRegisterService>();
builder.Services.AddScoped<SalePaymentService>();
builder.Services.AddScoped<CheckoutService>();
builder.Services.AddScoped<HeldSaleService>();
builder.Services.AddScoped<CentralItemApi>();
builder.Services.AddScoped<ItemEditService>();
builder.Services.AddScoped<WarehouseCostService>();
builder.Services.AddSingleton<LegacyItemImportService>();
builder.Services.AddSingleton<ILegacyItemSource, SqlLegacyItemSource>();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "XtraPOS.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.SlidingExpiration = true;
        options.ExpireTimeSpan = TimeSpan.FromHours(12);
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    })
    .AddCookie(VendorService.Scheme, options =>
    {
        // جلسة البائع منفصلة تماماً عن مستخدمي نقاط البيع.
        options.Cookie.Name = "XtraPOS.Vendor";
        options.Cookie.Path = "/";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.SlidingExpiration = true;
        options.ExpireTimeSpan = TimeSpan.FromHours(4);
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    });
builder.Services.AddAuthorization();
builder.Services.AddScoped<CreditPolicyService>();
builder.Services.AddScoped<CreditSaleDocumentWriter>();
builder.Services.AddScoped<CreditReservationService>();
builder.Services.AddScoped<CreditSaleCoordinator>();
builder.Services.AddScoped<CreditOutboxProcessor>();
builder.Services.AddScoped<CreditCollectionService>();
builder.Services.AddScoped<CreditReversalService>();
builder.Services.AddScoped<CreditDebtReversalService>();
builder.Services.AddScoped<CreditHistoryService>();
builder.Services.AddHostedService<CentralReachabilityMonitor>();
builder.Services.AddHostedService<CreditOutboxWorker>();
builder.Services.AddScoped<PosDeviceSettingsService>();
builder.Services.AddHostedService<PosDeviceSettingsSyncWorker>();
builder.Services.AddHostedService<XtraPOS.Api.Catalog.StockCentralRelayWorker>();
builder.Services.AddHostedService<XtraPOS.Api.Sales.CashTransferRelayWorker>();
builder.Services.AddHostedService<XtraPOS.Api.Purchases.PurchaseMirrorWorker>();
builder.Services.AddHostedService<FinancialInboxWorker>();
builder.Services.AddHostedService<CustomerReplicaSyncWorker>();
builder.Services.AddHostedService<BranchDatabaseHostedService>();
if (isCentralHost)
{
    // خادم المركز لا يملك قاعدة فرع: يبقى فقط عامل ترحيل الجرد (يكتب الفروق على المركز في الخلفية).
    var branchWorkers = builder.Services
        .Where(descriptor => descriptor.ServiceType == typeof(IHostedService)
            && descriptor.ImplementationType != typeof(XtraPOS.Api.Inventory.InventoryFinalizeWorker))
        .ToList();
    foreach (var worker in branchWorkers)
    {
        builder.Services.Remove(worker);
    }
}

builder.Services.AddCors(options =>
{
    options.AddPolicy("LocalWeb", policy =>
    {
        var webOrigins = new List<string> { "http://localhost:5173", "http://127.0.0.1:5173" };
        if (builder.Environment.IsDevelopment())
        {
            webOrigins.Add("http://192.168.0.77:5173");
            webOrigins.Add("http://192.168.0.114:5173");
        }

        policy.WithOrigins(webOrigins.ToArray())
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials();
    });
});

if (DevelopmentDatabaseStatus.IsRequested(args))
{
    using var statusHost = builder.Build();
    var statusConnections = statusHost.Services.GetRequiredService<SqlConnectionFactory>();
    Environment.ExitCode = await DevelopmentDatabaseStatus.WriteAsync(statusConnections, Console.Out, CancellationToken.None);
    return;
}

if (DevelopmentDatabaseReset.IsRequested(args))
{
    var confirmed = DevelopmentDatabaseReset.ReadConfirmedDatabase(args);
    var configured = builder.Configuration[$"{SqlServerOptions.SectionName}:Database"];
    if (!DevelopmentDatabaseReset.TryAuthorize(builder.Environment.IsDevelopment(), configured, confirmed, out var denial))
    {
        Console.WriteLine(denial);
        Environment.ExitCode = 1;
        return;
    }

    using var resetHost = builder.Build();
    var connections = resetHost.Services.GetRequiredService<SqlConnectionFactory>();
    Console.WriteLine($"Reset target database '{confirmed}' on server '{connections.ConfiguredServer}'. The database will not be recreated.");
    await connections.DropBranchDatabaseAsync(
        new DevelopmentResetAuthorization(confirmed!),
        resetHost.Services.GetRequiredService<IHostEnvironment>().IsDevelopment(),
        CancellationToken.None);
    Console.WriteLine("Development database was dropped. Startup will not recreate it until setup runs.");
    return;
}

if (args.Any(arg => string.Equals(arg, "--create-vendor-user", StringComparison.Ordinal)))
{
    // حساب البائع: أمر على السيرفر لمرة واحدة (يعيد ضبط كلمة المرور إن وُجد). كلمة المرور من stdin ولا تُطبع.
    var vendorIndex = Array.IndexOf(args, "--username");
    var vendorName = vendorIndex >= 0 && vendorIndex < args.Length - 1 ? args[vendorIndex + 1].Trim() : null;
    if (string.IsNullOrWhiteSpace(vendorName))
    {
        Console.WriteLine("Required: --username. The password is read from stdin.");
        Environment.ExitCode = 1;
        return;
    }

    var vendorPassword = Console.IsInputRedirected ? Console.In.ReadLine() : null;
    if (string.IsNullOrEmpty(vendorPassword))
    {
        Console.WriteLine("A password was not provided on stdin.");
        Environment.ExitCode = 1;
        return;
    }

    using var vendorHost = builder.Build();
    if (!vendorHost.Services.GetRequiredService<PlatformDatabase>().IsConfigured)
    {
        Console.WriteLine("The platform database is not configured (Platform__Server, Platform__User, Platform__Password).");
        Environment.ExitCode = 1;
        return;
    }

    try
    {
        using var vendorScope = vendorHost.Services.CreateScope();
        var created = await vendorScope.ServiceProvider.GetRequiredService<VendorService>()
            .SetVendorUserAsync(vendorName, vendorPassword.TrimEnd('\r', '\n'), CancellationToken.None);
        Console.WriteLine(created ? $"Created vendor user '{vendorName}'." : $"Updated the password of vendor user '{vendorName}'.");
    }
    catch (PlatformException exception)
    {
        Console.WriteLine(exception.Message);
        Environment.ExitCode = 1;
    }

    return;
}

var resetVendorPasskeys = args.FirstOrDefault(arg => arg.StartsWith("--reset-vendor-passkeys=", StringComparison.Ordinal))?["--reset-vendor-passkeys=".Length..];
if (resetVendorPasskeys is not null)
{
    using var resetHost = builder.Build();
    using var resetScope = resetHost.Services.CreateScope();
    var reset = resetScope.ServiceProvider.GetService<VendorAccess>() is { } vendorAccess
        && await vendorAccess.ResetAsync(resetVendorPasskeys, CancellationToken.None);
    Console.WriteLine(reset ? $"Removed the security keys of vendor user '{resetVendorPasskeys}'." : "The vendor user was not found.");
    Environment.ExitCode = reset ? 0 : 1;
    return;
}

if (args.Any(arg => string.Equals(arg, "--write-public-central-connection", StringComparison.Ordinal)))
{
    // الموقع الحقيقي app.vellpos.com: عنوان قاعدة المركز واسمها متغيران يدخلهما المالك عند التفعيل.
    // كلمة المرور من stdin ولا تُطبع. لا يعمل إلا في بيئة Public، ويرفض قواعد التجربة وقواعد الفروع.
    if (!builder.Environment.IsPublicSite())
    {
        Console.WriteLine("The public central connection can be written only when ASPNETCORE_ENVIRONMENT is Public.");
        Environment.ExitCode = 1;
        return;
    }

    static string? PublicOption(string[] source, string name)
    {
        for (var index = 0; index < source.Length - 1; index++)
        {
            if (string.Equals(source[index], name, StringComparison.Ordinal))
            {
                return source[index + 1];
            }
        }

        return null;
    }

    var publicServer = PublicOption(args, "--server")?.Trim();
    var publicUser = PublicOption(args, "--username")?.Trim();
    var publicDatabase = PublicOption(args, "--database")?.Trim();
    var publicPortText = PublicOption(args, "--port")?.Trim();
    int? publicPort = int.TryParse(publicPortText, out var parsedPublicPort) ? parsedPublicPort : null;
    if (string.IsNullOrWhiteSpace(publicServer)
        || string.IsNullOrWhiteSpace(publicUser)
        || (!string.IsNullOrWhiteSpace(publicPortText) && publicPort is null or < 1 or > 65535)
        || !XtraPOS.Api.CentralHost.CentralHostRules.IsAcceptableDatabaseName(publicDatabase)
        || StagingSqlDefaults.IsExperimentalCatalog(publicDatabase)
        || CentralDatabase.IsTestName(publicDatabase))
    {
        Console.WriteLine("Required: --server, --database (a real central database), --username, optional --port. The password is read from stdin.");
        Environment.ExitCode = 1;
        return;
    }

    var publicPassword = Console.IsInputRedirected ? Console.In.ReadLine() : null;
    if (string.IsNullOrWhiteSpace(publicPassword))
    {
        Console.WriteLine("A password was not provided on stdin.");
        Environment.ExitCode = 1;
        return;
    }

    using var publicCentralHost = builder.Build();
    var publicCentral = new SqlEndpointSettings(
        DatabaseRole.Central,
        SqlEndpointSettings.Remote,
        publicServer,
        null,
        publicPort,
        publicDatabase!,
        SqlEndpointSettings.SqlLogin,
        publicUser,
        publicPassword.Trim(),
        true,
        true);
    try
    {
        await using var probe = new SqlConnection(publicCentral.BuildConnectionString(publicDatabase!));
        await probe.OpenAsync(CancellationToken.None);
        await using var check = new SqlCommand(
            // المركز موسوم في SystemSettings بـ DatabaseRole = Central (ترحيل 001). مخطط المركز الموحّد (029)
            // يضم جداول الفروع أيضاً (Sales، Devices)، فلا يُستدل بها.
            "SELECT CASE WHEN OBJECT_ID(N'dbo.SystemSettings', N'U') IS NULL THEN 0 WHEN EXISTS (SELECT 1 FROM dbo.SystemSettings WHERE SettingKey = N'DatabaseRole' AND SettingValue = N'Central') AND OBJECT_ID(N'dbo.Branches', N'U') IS NOT NULL AND OBJECT_ID(N'dbo.BranchStockSnapshots', N'U') IS NOT NULL THEN 1 ELSE 0 END;",
            probe);
        if (Convert.ToInt32(await check.ExecuteScalarAsync(CancellationToken.None)) != 1)
        {
            Console.WriteLine($"'{publicDatabase}' is not an XtraPOS central database. Nothing was saved.");
            Environment.ExitCode = 1;
            return;
        }
    }
    catch (SqlException exception)
    {
        Console.WriteLine("Could not open the central database: " + SqlEndpointSettings.DescribeConnectionFailure(exception));
        Environment.ExitCode = 1;
        return;
    }

    await publicCentralHost.Services.GetRequiredService<CentralConnectionFileStore>().SaveAsync(publicCentral, CancellationToken.None);
    Console.WriteLine($"Saved the central connection for database '{publicDatabase}'.");
    return;
}

if (args.Any(arg => string.Equals(arg, "--write-staging-central-connection", StringComparison.Ordinal)))
{
    if (!builder.Environment.IsStaging())
    {
        Console.WriteLine("Staging central connection can be written only when ASPNETCORE_ENVIRONMENT is Staging.");
        Environment.ExitCode = 1;
        return;
    }

    var confirmedStagingCentral = DevelopmentDatabaseReset.ReadConfirmedDatabase(args);
    if (!string.Equals(confirmedStagingCentral, StagingSqlDefaults.CentralDatabaseName, StringComparison.Ordinal))
    {
        Console.WriteLine($"This command requires --confirm-database {StagingSqlDefaults.CentralDatabaseName}.");
        Environment.ExitCode = 1;
        return;
    }

    static string? Option(string[] source, string name)
    {
        for (var index = 0; index < source.Length - 1; index++)
        {
            if (string.Equals(source[index], name, StringComparison.Ordinal))
            {
                return source[index + 1];
            }
        }

        return null;
    }

    var centralServer = Option(args, "--server")?.Trim();
    var centralUser = Option(args, "--username")?.Trim();
    var centralPortText = Option(args, "--port")?.Trim();
    if (string.IsNullOrWhiteSpace(centralServer)
        || string.IsNullOrWhiteSpace(centralUser)
        || !int.TryParse(centralPortText, out var centralPort)
        || centralPort is < 1 or > 65535
        || centralServer.Contains("XtraPOS_Central", StringComparison.OrdinalIgnoreCase)
        || centralUser.Contains("XtraPOS_Central", StringComparison.OrdinalIgnoreCase))
    {
        Console.WriteLine("Required arguments: --server, --port, and --username. The password is read from stdin and is not printed.");
        Environment.ExitCode = 1;
        return;
    }

    var centralPassword = Console.IsInputRedirected ? Console.In.ReadLine() : null;
    if (string.IsNullOrWhiteSpace(centralPassword))
    {
        Console.WriteLine("A password was not provided on stdin.");
        Environment.ExitCode = 1;
        return;
    }

    using var stagingCentralHost = builder.Build();
    var stagingContentRoot = stagingCentralHost.Services.GetRequiredService<IHostEnvironment>().ContentRootPath;
    var stagingAppData = Path.GetFullPath(Path.Combine(stagingContentRoot, "App_Data"));
    if (!stagingAppData.StartsWith("/opt/xtrapos-staging/", StringComparison.Ordinal))
    {
        Console.WriteLine("Refusing to write a central connection outside /opt/xtrapos-staging.");
        Environment.ExitCode = 1;
        return;
    }

    await stagingCentralHost.Services.GetRequiredService<CentralConnectionFileStore>().SaveAsync(
        new SqlEndpointSettings(
            DatabaseRole.Central,
            SqlEndpointSettings.Remote,
            centralServer,
            null,
            centralPort,
            StagingSqlDefaults.CentralDatabaseName,
            SqlEndpointSettings.SqlLogin,
            centralUser,
            centralPassword.Trim(),
            true,
            true),
        CancellationToken.None);
    Console.WriteLine($"Saved staging central connection for database '{confirmedStagingCentral}'.");
    return;
}

if (args.Any(arg => string.Equals(arg, "--apply-central-migrations", StringComparison.Ordinal)))
{
    var confirmedCentral = DevelopmentDatabaseReset.ReadConfirmedDatabase(args);
    if (StagingSqlDefaults.IsExperimentalCatalog(confirmedCentral))
    {
        Console.WriteLine($"Publish does not open the experimental database '{confirmedCentral}'. Real databases are migrated on their own servers.");
        return;
    }
    var configuredBranch = builder.Configuration[$"{SqlServerOptions.SectionName}:Database"];
    using var centralHost = builder.Build();
    var centralStore = centralHost.Services.GetRequiredService<CentralConnectionFileStore>();
    var savedCentral = await centralStore.ReadAsync(CancellationToken.None);
    if (savedCentral is null && string.Equals(configuredBranch, "XtraPOS_Branch_01", StringComparison.Ordinal))
    {
        using var endpointScope = centralHost.Services.CreateScope();
        savedCentral = await endpointScope.ServiceProvider.GetRequiredService<SyncEndpointStore>()
            .ReadSettingsAsync(DatabaseRole.Central, CancellationToken.None);
    }

    var stagingCentralRejected = builder.Environment.IsStaging()
        && !string.Equals(confirmedCentral, StagingSqlDefaults.CentralDatabaseName, StringComparison.Ordinal);
    if (savedCentral is null
        || string.IsNullOrWhiteSpace(confirmedCentral)
        || !string.Equals(confirmedCentral, savedCentral.DatabaseName, StringComparison.Ordinal)
        || !CentralDatabase.IsAllowedName(confirmedCentral)
        || stagingCentralRejected)
    {
        Console.WriteLine(savedCentral is null
            ? "Central migration could not read the saved central connection."
            : stagingCentralRejected
                ? $"Staging central migration requires --confirm-database {StagingSqlDefaults.CentralDatabaseName}."
                : $"Central migration requires --confirm-database with the exact saved central database name '{savedCentral.DatabaseName}'.");
        Environment.ExitCode = 1;
        return;
    }

    Console.WriteLine($"Applying central migrations for database '{confirmedCentral}'. No database will be dropped.");
    try
    {
        var centralConnection = savedCentral.BuildConnectionString(savedCentral.DatabaseName);
        await UserAdministrationLiveCommand.PrintCountsAsync(centralConnection, "CentralBefore", false, Console.Out, CancellationToken.None);
        await centralHost.Services.GetRequiredService<CentralMigrationRunner>()
            .ApplyAsync(centralConnection, CancellationToken.None);
        await UserAdministrationLiveCommand.PrintCountsAsync(centralConnection, "CentralAfter", false, Console.Out, CancellationToken.None);
        Console.WriteLine($"Central migrations completed for database '{confirmedCentral}'.");
    }
    catch (Exception exception) when (BranchMigrationCommand.IsCatalogUnavailable(exception))
    {
        Console.WriteLine($"Central database '{confirmedCentral}' is not available to the saved login. No database was created and no migration was applied.");
    }
    catch (Exception exception)
    {
        Console.WriteLine(exception.Message);
        Environment.ExitCode = 1;
    }

    return;
}

if (args.Any(arg => string.Equals(arg, "--copy-customer-to-branch", StringComparison.Ordinal)))
{
    var customerArg = args.SkipWhile(arg => !string.Equals(arg, "--customer-id", StringComparison.Ordinal)).Skip(1).FirstOrDefault();
    if (!Guid.TryParse(customerArg, out var copyCustomerId))
    {
        Console.WriteLine("Branch copy requires --customer-id with the existing central customer id.");
        Environment.ExitCode = 1;
        return;
    }

    using var copyHost = builder.Build();
    await using var copyScope = copyHost.Services.CreateAsyncScope();
    await copyScope.ServiceProvider.GetRequiredService<CustomerMasterService>()
        .ReapplyBranchCopyAsync(copyCustomerId, CancellationToken.None);
    Console.WriteLine("Existing central customer was copied to the branch.");
    return;
}

if (BranchMigrationCommand.IsRequested(args))
{
    var confirmed = DevelopmentDatabaseReset.ReadConfirmedDatabase(args);
    if (StagingSqlDefaults.IsExperimentalCatalog(confirmed))
    {
        Console.WriteLine($"Publish does not open the experimental database '{confirmed}'. Real databases are migrated on their own servers.");
        return;
    }
    var configured = builder.Configuration[$"{SqlServerOptions.SectionName}:Database"];
    if (!BranchMigrationCommand.TryAuthorize(configured, confirmed, out var migrationDenial))
    {
        Console.WriteLine(migrationDenial);
        Environment.ExitCode = 1;
        return;
    }

    using var migrationHost = builder.Build();
    var savedOperational = await migrationHost.Services.GetRequiredService<OperationalBranchConnectionStore>().ReadAsync(CancellationToken.None);
    if (savedOperational is not null && OperationalDatabaseGuard.IsProductionCatalog(savedOperational.DatabaseName))
    {
        migrationHost.Services.GetRequiredService<OperationalBranchConnection>().Replace(savedOperational);
        if (!string.Equals(confirmed, savedOperational.DatabaseName, StringComparison.Ordinal))
        {
            Console.WriteLine($"Branch migration requires --confirm-database {savedOperational.DatabaseName}.");
            Environment.ExitCode = 1;
            return;
        }
    }

    var migrationConnections = migrationHost.Services.GetRequiredService<SqlConnectionFactory>();
    var migrationRunner = migrationHost.Services.GetRequiredService<MigrationRunner>();
    try
    {
        await UserAdministrationLiveCommand.PrintCountsAsync(
            migrationConnections.CreateBranchConnectionString(),
            "BranchBefore",
            true,
            Console.Out,
            CancellationToken.None);
        await BranchMigrationCommand.ExecuteAsync(
            migrationConnections,
            migrationRunner,
            confirmed!,
            Console.Out,
            CancellationToken.None);
        await UserAdministrationLiveCommand.PrintCountsAsync(
            migrationConnections.CreateBranchConnectionString(),
            "BranchAfter",
            true,
            Console.Out,
            CancellationToken.None);
    }
    catch (Exception exception) when (BranchMigrationCommand.IsCatalogUnavailable(exception))
    {
        Console.WriteLine($"Branch database '{confirmed}' is not available to the staging login. No database was created and no migration was applied.");
    }
    catch (Exception exception)
    {
        Console.WriteLine(exception.Message);
        Environment.ExitCode = 1;
    }

    return;
}

if (UserAdministrationLiveCommand.IsRequested(args))
{
    var confirmedUsers = DevelopmentDatabaseReset.ReadConfirmedDatabase(args);
    var configuredUsers = builder.Configuration[$"{SqlServerOptions.SectionName}:Database"];
    using var userHost = builder.Build();
    try
    {
        using var userScope = userHost.Services.CreateScope();
        Environment.ExitCode = await UserAdministrationLiveCommand.ExecuteAsync(
            userScope.ServiceProvider.GetRequiredService<UserAdministrationService>(),
            userScope.ServiceProvider.GetRequiredService<SqlConnectionFactory>(),
            configuredUsers,
            confirmedUsers,
            Console.Out,
            CancellationToken.None);
    }
    catch (Exception exception)
    {
        Console.WriteLine(exception.Message);
        Environment.ExitCode = 1;
    }

    return;
}

if (UserPasswordResetCommand.IsRequested(args))
{
    var userKey = UserPasswordResetCommand.ReadUserKey(args);
    var confirmed = DevelopmentDatabaseReset.ReadConfirmedDatabase(args);
    var configured = builder.Configuration[$"{SqlServerOptions.SectionName}:Database"];
    if (!UserPasswordResetCommand.TryAuthorize(configured, confirmed, userKey, out var passwordDenial))
    {
        Console.WriteLine(passwordDenial);
        Environment.ExitCode = 1;
        return;
    }

    using var passwordHost = builder.Build();
    var passwordConnections = passwordHost.Services.GetRequiredService<SqlConnectionFactory>();
    Console.WriteLine(
        $"Password reset target server '{passwordConnections.ConfiguredServer}' database '{confirmed}'. No migrations will be applied.");
    await using var passwordScope = passwordHost.Services.CreateAsyncScope();
    var reset = await UserPasswordResetCommand.ExecuteAsync(
        passwordScope.ServiceProvider.GetRequiredService<BranchDbContext>(),
        passwordScope.ServiceProvider.GetRequiredService<PasswordService>(),
        userKey!,
        Console.Out,
        CancellationToken.None);
    if (!reset.Updated || reset.TemporaryPassword is null)
    {
        Environment.ExitCode = 1;
        return;
    }

    Console.WriteLine("TEMPORARY PASSWORD: " + reset.TemporaryPassword);
    return;
}

if (CentralMasterImportCommand.IsRequested(args))
{
    using var importHost = builder.Build();
    var store = importHost.Services.GetRequiredService<CentralConnectionFileStore>();
    var central = await store.ReadAsync(CancellationToken.None);
    if (central is null)
    {
        Console.WriteLine("Central import requires the saved Central SQL connection.");
        Environment.ExitCode = 1;
        return;
    }

    Environment.ExitCode = await CentralMasterImportCommand.ExecuteAsync(
        args,
        central,
        importHost.Services.GetRequiredService<PasswordService>(),
        importHost.Services.GetRequiredService<CentralMigrationRunner>(),
        Console.Out,
        CancellationToken.None);
    return;
}

if (LinkedBranchSetupCommand.IsRequested(args))
{
    var confirmedBranch = DevelopmentDatabaseReset.ReadConfirmedDatabase(args);
    if (!string.Equals(confirmedBranch, LinkedBranchSetupCommand.DatabaseName, StringComparison.Ordinal))
    {
        Console.WriteLine("Linked branch setup requires --confirm-database XtraPOS_Branch_01.");
        Environment.ExitCode = 1;
        return;
    }

    using var branchHost = builder.Build();
    var branchStore = branchHost.Services.GetRequiredService<CentralConnectionFileStore>();
    var linkedCentral = await branchStore.ReadAsync(CancellationToken.None);
    if (linkedCentral is null)
    {
        Console.WriteLine("Linked branch setup requires the saved Central SQL connection.");
        Environment.ExitCode = 1;
        return;
    }

    Environment.ExitCode = await LinkedBranchSetupCommand.ExecuteAsync(
        args,
        branchHost.Services,
        linkedCentral,
        Console.Out,
        CancellationToken.None);
    return;
}

if (args.Any(arg => string.Equals(arg, "create-central-database", StringComparison.Ordinal)
    || string.Equals(arg, "promote-shared-data-to-central", StringComparison.Ordinal)
    || string.Equals(arg, "bootstrap-central-shared-data", StringComparison.Ordinal)))
{
    var confirmed = DevelopmentDatabaseReset.ReadConfirmedDatabase(args);
    if (!CentralDatabase.IsAllowedName(confirmed))
    {
        Console.WriteLine("Central command requires --confirm-database with the exact central database name.");
        Environment.ExitCode = 1;
        return;
    }

    using var centralHost = builder.Build();
    await using var centralScope = centralHost.Services.CreateAsyncScope();
    var settings = new SqlEndpointSettings(
        DatabaseRole.Central,
        SqlEndpointSettings.Local,
        centralHost.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<SqlServerOptions>>().Value.Server,
        null,
        null,
        confirmed!,
        SqlEndpointSettings.Integrated,
        null,
        null,
        true,
        true);
    var databases = centralScope.ServiceProvider.GetRequiredService<CentralDatabaseService>();
    var sync = centralScope.ServiceProvider.GetRequiredService<SharedDataSync>();
    var store = centralScope.ServiceProvider.GetRequiredService<SyncEndpointStore>();
    if (args.Any(arg => string.Equals(arg, "create-central-database", StringComparison.Ordinal)))
    {
        await databases.CreateIfMissingAsync(settings, CancellationToken.None);
        await store.SaveAsync(settings, SqlEndpointSettings.Linked, CancellationToken.None);
        Console.WriteLine("CENTRAL_DATABASE_READY");
    }

    if (args.Any(arg => string.Equals(arg, "promote-shared-data-to-central", StringComparison.Ordinal)))
    {
        var items = await sync.PromoteAsync(settings, CancellationToken.None);
        Console.WriteLine($"PROMOTED_ITEMS={items}");
    }

    if (args.Any(arg => string.Equals(arg, "bootstrap-central-shared-data", StringComparison.Ordinal)))
    {
        var items = await sync.BootstrapAsync(settings, CancellationToken.None);
        var endpoint = await store.GetAsync(DatabaseRole.Central, CancellationToken.None);
        if (endpoint is not null)
        {
            await sync.PullAsync(endpoint.EndpointId, settings, CancellationToken.None);
        }

        Console.WriteLine($"BOOTSTRAPPED_ITEMS={items}");
    }

    return;
}

if (args.Any(arg => string.Equals(arg, "import-legacy-users", StringComparison.Ordinal)))
{
    using var importHost = builder.Build();
    await using var scope = importHost.Services.CreateAsyncScope();
    var importer = scope.ServiceProvider.GetRequiredService<LegacyUserImporter>();
    var importAllRemaining = args.Any(arg => string.Equals(arg, "--all-remaining", StringComparison.Ordinal));
    if (importAllRemaining)
    {
        var bulkReport = await importer.ImportRemainingAsync(CancellationToken.None);
        Environment.ExitCode = WriteBulkImportReport(bulkReport);
    }
    else
    {
        var report = await importer.ImportAsync(CancellationToken.None);
        Environment.ExitCode = WriteImportReport(report);
    }

    return;
}

if (LegacyCustomerImportCommand.IsRequested(args))
{
    var customerImportRefusal = LegacyCustomerImportCommand.RefuseBeforeConnection(args);
    if (customerImportRefusal is not null)
    {
        Console.WriteLine(customerImportRefusal);
        Environment.ExitCode = 1;
        return;
    }

    using var customerImportHost = builder.Build();
    Environment.ExitCode = await LegacyCustomerImportCommand.ExecuteAsync(
        args,
        customerImportHost.Services,
        Console.Out,
        CancellationToken.None);
    return;
}

if (args.Any(arg => string.Equals(arg, "import-shop1-inventory", StringComparison.Ordinal)))
{
    if (args.Any(arg => string.Equals(arg, "--commit", StringComparison.Ordinal)))
    {
        Console.WriteLine("Shop1 branch commit is not enabled. No branch, inventory, opening balance, or price override was written.");
        Environment.ExitCode = 1;
        return;
    }

    using var shop1Host = builder.Build();
    Environment.ExitCode = await Shop1InventoryDryRunCommand.RunAsync(shop1Host.Services, CancellationToken.None);
    return;
}

if (SalesFoundationAuditCommand.IsRequested(args))
{
    var confirmedSales = DevelopmentDatabaseReset.ReadConfirmedDatabase(args);
    var configuredSales = builder.Configuration[$"{SqlServerOptions.SectionName}:Database"];
    if (!string.Equals(confirmedSales, LinkedBranchSetupCommand.DatabaseName, StringComparison.Ordinal)
        || !string.Equals(configuredSales, LinkedBranchSetupCommand.DatabaseName, StringComparison.Ordinal))
    {
        Console.WriteLine("Sales foundation audit requires --confirm-database XtraPOS_Branch_01.");
        Environment.ExitCode = 1;
        return;
    }

    using var salesHost = builder.Build();
    var salesStore = salesHost.Services.GetRequiredService<CentralConnectionFileStore>();
    var salesCentral = await salesStore.ReadAsync(CancellationToken.None);
    if (salesCentral is null)
    {
        using var salesScope = salesHost.Services.CreateScope();
        salesCentral = await salesScope.ServiceProvider.GetRequiredService<SyncEndpointStore>()
            .ReadSettingsAsync(DatabaseRole.Central, CancellationToken.None);
    }

    if (salesCentral is null || !string.Equals(salesCentral.DatabaseName, CentralDatabase.Name, StringComparison.Ordinal))
    {
        Console.WriteLine("Sales foundation audit requires the saved Central SQL connection.");
        Environment.ExitCode = 1;
        return;
    }

    var salesConnections = salesHost.Services.GetRequiredService<SqlConnectionFactory>();
    Environment.ExitCode = args.Any(arg => string.Equals(arg, "--sales-gaps-only", StringComparison.Ordinal))
        ? await SalesFoundationAuditCommand.ExecuteGapsAsync(salesCentral, salesConnections, Console.Out, CancellationToken.None)
        : await SalesFoundationAuditCommand.ExecuteAsync(salesCentral, salesConnections, Console.Out, CancellationToken.None);
    return;
}

if (Shop1OperationalAuditCommand.IsRequested(args))
{
    var confirmedShop = DevelopmentDatabaseReset.ReadConfirmedDatabase(args);
    if (!string.Equals(confirmedShop, LinkedBranchSetupCommand.DatabaseName, StringComparison.Ordinal))
    {
        Console.WriteLine("Shop1 audit requires --confirm-database XtraPOS_Branch_01.");
        Environment.ExitCode = 1;
        return;
    }

    using var auditHost = builder.Build();
    var auditStore = auditHost.Services.GetRequiredService<CentralConnectionFileStore>();
    var auditCentral = await auditStore.ReadAsync(CancellationToken.None);
    if (auditCentral is null)
    {
        Console.WriteLine("Shop1 audit requires the saved Central SQL connection.");
        Environment.ExitCode = 1;
        return;
    }

    Environment.ExitCode = await Shop1OperationalAuditCommand.ExecuteAsync(
        args,
        auditHost.Services,
        auditCentral,
        Console.Out,
        CancellationToken.None);
    return;
}

if (Shop1OperationalImportCommand.IsRequested(args))
{
    var confirmedImport = DevelopmentDatabaseReset.ReadConfirmedDatabase(args);
    if (!string.Equals(confirmedImport, LinkedBranchSetupCommand.DatabaseName, StringComparison.Ordinal)
        && !string.Equals(confirmedImport, Shop1OperationalImportCommand.TestDatabaseName, StringComparison.Ordinal))
    {
        Console.WriteLine("Shop1 operational import requires --confirm-database XtraPOS_Branch_01 or XtraPOS_Branch_Test_Shop1Import.");
        Environment.ExitCode = 1;
        return;
    }

    using var importHost = builder.Build();
    var importStore = importHost.Services.GetRequiredService<CentralConnectionFileStore>();
    var importCentral = await importStore.ReadAsync(CancellationToken.None);
    if (importCentral is null && !args.Any(arg => string.Equals(arg, Shop1OperationalImportCommand.DropCommand, StringComparison.Ordinal)))
    {
        Console.WriteLine("Shop1 operational import requires the saved Central SQL connection.");
        Environment.ExitCode = 1;
        return;
    }

    var importSettings = importCentral ?? new SqlEndpointSettings(
        DatabaseRole.Central,
        SqlEndpointSettings.Remote,
        "localhost",
        null,
        null,
        CentralDatabase.Name,
        SqlEndpointSettings.Integrated,
        null,
        null,
        true,
        true);
    Environment.ExitCode = await Shop1OperationalImportCommand.ExecuteAsync(
        args,
        importHost.Services,
        importSettings,
        Console.Out,
        CancellationToken.None);
    return;
}

if (args.Any(arg => string.Equals(arg, "import-legacy-items", StringComparison.Ordinal)))
{
    var dryRun = args.Any(arg => string.Equals(arg, "--dry-run", StringComparison.Ordinal));
    var commit = args.Any(arg => string.Equals(arg, "--commit", StringComparison.Ordinal));
    if (commit && dryRun)
    {
        Console.WriteLine("Choose either --dry-run or --commit.");
        Environment.ExitCode = 1;
        return;
    }

    if (!commit && !dryRun)
    {
        Console.WriteLine("Legacy item import requires --dry-run or --commit. Nothing was written.");
        Environment.ExitCode = 1;
        return;
    }

    using var dryRunHost = builder.Build();
    Environment.ExitCode = commit
        ? await LegacyMasterDryRunCommand.RunCommitAsync(dryRunHost.Services, CancellationToken.None)
        : await LegacyMasterDryRunCommand.RunAsync(dryRunHost.Services, CancellationToken.None);
    return;
}

var app = builder.Build();

var savedBranch = await app.Services.GetRequiredService<OperationalBranchConnectionStore>().ReadAsync(CancellationToken.None);
if (savedBranch is not null && OperationalDatabaseGuard.IsProductionCatalog(savedBranch.DatabaseName))
{
    app.Services.GetRequiredService<OperationalBranchConnection>().Replace(savedBranch);
    try
    {
        await app.Services.GetRequiredService<MigrationRunner>().ApplyPendingAsync(CancellationToken.None);
    }
    catch (Exception exception)
    {
        app.Logger.LogWarning(exception, "Branch schema update will retry.");
    }

    try
    {
        // كاونتر بقاعدة خاصة أُعد قبل كتلة الأرقام: قبل أول بيعة بعد التحديث.
        await using var counterNumbers = new SqlConnection(app.Services.GetRequiredService<SqlConnectionFactory>().CreateBranchConnectionString());
        await counterNumbers.OpenAsync(CancellationToken.None);
        await XtraPOS.Api.Sales.CounterSaleNumbers.PrepareIfCounterAsync(counterNumbers, CancellationToken.None);
    }
    catch (Exception exception)
    {
        app.Logger.LogWarning(exception, "Counter sale numbers will be prepared by the relay worker.");
    }
}

if (centralHostMode is not null)
{
    try
    {
        var hostCentral = await app.Services.GetRequiredService<CentralConnectionFileStore>().ReadAsync(CancellationToken.None);
        if (hostCentral is not null)
        {
            await app.Services.GetRequiredService<CentralMigrationRunner>().ApplyAsync(
                hostCentral.BuildConnectionString(hostCentral.DatabaseName),
                CancellationToken.None);
        }
    }
    catch (Exception exception)
    {
        app.Logger.LogWarning(exception, "Central host: central schema update will retry on the next start.");
    }
}
else
{
    // بلا إنترنت لا ينتظر البرنامج المركز عند التشغيل (قرار المالك 13 ديسمبر 2026: العمل لا يعتمد على الشبكة).
    // كان فتح اتصال المركز هنا يؤخر تشغيل خدمة الفرع، فتظهر «إعادة المحاولة» عند فتح التطبيق والإنترنت مقطوع.
    // تحديث جداول المركز وإصلاح صلاحياته يجريان في الخلفية بعد التشغيل.
    _ = Task.Run(async () =>
    {
        try
        {
            await using var startupScope = app.Services.CreateAsyncScope();
            var central = await startupScope.ServiceProvider.GetRequiredService<SyncEndpointStore>()
                .ReadSettingsAsync(DatabaseRole.Central, CancellationToken.None);
            if (central is not null && CentralDatabase.IsAllowedName(central.DatabaseName))
            {
                await app.Services.GetRequiredService<CentralMigrationRunner>().ApplyAsync(
                    central.BuildConnectionString(central.DatabaseName),
                    CancellationToken.None);
            }
        }
        catch (Exception exception)
        {
            app.Logger.LogWarning(exception, "Central schema update will retry.");
        }

        try
        {
            await using var repairScope = app.Services.CreateAsyncScope();
            var repairCentral = await repairScope.ServiceProvider.GetRequiredService<CentralConnectionFileStore>().ReadAsync(CancellationToken.None);
            if (repairCentral is not null && CentralDatabase.IsAllowedName(repairCentral.DatabaseName))
            {
                await using var centralRepair = new Microsoft.Data.SqlClient.SqlConnection(repairCentral.BuildConnectionString(repairCentral.DatabaseName));
                await centralRepair.OpenAsync(CancellationToken.None);
                await AccountAccessRepair.ApplyAsync(centralRepair, null, CancellationToken.None);
            }
        }
        catch (Exception exception)
        {
            app.Logger.LogWarning(exception, "Central account access repair will retry.");
        }
    });
}

if (centralHostMode is null) try
{
    // إصلاح صلاحيات قاعدة الفرع محلي فقط، ولا يتوقف إن كان المركز غير متاح.
    await using var repairScope = app.Services.CreateAsyncScope();
    var repairConnections = repairScope.ServiceProvider.GetRequiredService<SqlConnectionFactory>();
    if (await repairConnections.DatabaseExistsAsync(CancellationToken.None))
    {
        await using var branchRepair = new Microsoft.Data.SqlClient.SqlConnection(repairConnections.CreateBranchConnectionString());
        await branchRepair.OpenAsync(CancellationToken.None);
        await AccountAccessRepair.ApplyAsync(branchRepair, null, CancellationToken.None);
    }
}
catch (Exception exception)
{
    app.Logger.LogWarning(exception, "Account access repair will retry.");
}

if (!app.Environment.IsHostedSite() && centralHostMode is null)
{
    // جهاز الفرع بلا إنترنت (قرار المالك 18 ديسمبر 2026): أمر يحتاج المركز ولم يعالج الانقطاع بنفسه
    // كان يعيد 500 بلا نص. الآن يصل للواجهة سبب واضح (503)، والبيع وباقي العمل المحلي مستمر.
    app.Use(async (context, next) =>
    {
        try
        {
            await next();
        }
        catch (Exception exception) when (!context.Response.HasStarted && CentralOfflineAnswer.Matches(exception))
        {
            app.Logger.LogInformation(exception, "Central was not reachable for {Path}.", context.Request.Path);
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsJsonAsync(new { code = CentralOfflineAnswer.Code, message = CentralOfflineAnswer.Message, centralReachable = false });
        }
    });
}

if (app.Environment.IsHostedSite() && centralHostMode is null)
{
    // الجهاز التابع: رفض المركز أو الترخيص (منتهٍ، موقوف، جهاز أوقفه البائع) يصل للواجهة كرسالة، لا كخطأ 500.
    app.Use(async (context, next) =>
    {
        try
        {
            await next();
        }
        catch (CentralHostException exception) when (!context.Response.HasStarted)
        {
            context.Response.Clear();
            context.Response.StatusCode = exception.Status;
            await context.Response.WriteAsJsonAsync(new { message = exception.Message });
        }
    });
}

if (app.Environment.IsHostedSite() && centralHostMode is null)
{
    // «الفرع التابع» (قرار المالك 12 ديسمبر 2026): البيع من الحاسوب التابع على قاعدة المركز مباشرة.
    // الطلب يُوجَّه للمركز فقط بعد التحقق من الجهاز ورمزه على مركز شركته؛ وإلا يبقى كما هو.
    app.Use(async (context, next) =>
    {
        var identity = context.RequestServices.GetService<CentralHostIdentity>();
        if (identity is null || !identity.Handles(context))
        {
            await next();
            return;
        }

        if (CentralFollowerRoute.IsLocalPrinterPath(context.Request.Path))
        {
            // لا برنامج فرع خلف الموقع: الشاشة تطبع الوصل من المتصفح، والدرج بالمنفذ التسلسلي أو مع الطباعة.
            await context.Response.WriteAsJsonAsync(CentralFollowerRoute.BrowserPrintAnswer);
            return;
        }

        if (CentralFollowerRoute.IsUnavailablePath(context.Request.Path, context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { code = "FOLLOWER_UNAVAILABLE", message = CentralFollowerRoute.Unavailable });
            return;
        }

        if (!CentralFollowerRoute.RoutesToCentral(context.Request.Path, context.Request.Method))
        {
            await next();
            return;
        }

        var central = await identity.ReadSettingsAsync(context.RequestAborted);
        if (central is null)
        {
            throw new CentralHostException("لم يُربط الموقع بالإدارة المركزية بعد.", StatusCodes.Status503ServiceUnavailable);
        }

        HostDevice device;
        await using (var connection = await identity.OpenAsync(context.RequestAborted))
        {
            device = await CentralHostIdentity.ReadDeviceAsync(connection, context.Request, context.RequestAborted)
                ?? throw new CentralHostException("هذا الجهاز غير مربوط بالمركز. أعد ربطه.", StatusCodes.Status401Unauthorized);
            await CentralFollowerRoute.EnsureStationAsync(connection, device, context.RequestAborted);
        }

        CentralFollowerRoute.Set(new CentralFollowerRoute(central, device.DeviceId, device.BusinessId, device.BranchId, device.PosNumber));
        try
        {
            await next();
        }
        finally
        {
            CentralFollowerRoute.Set(null);
        }
    });
}

if (app.Environment.IsHostedSite() || isCentralHost)
{
    var forwarded = new ForwardedHeadersOptions
    {
        ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
    };
    forwarded.KnownNetworks.Clear();
    forwarded.KnownProxies.Clear();
    app.UseForwardedHeaders(forwarded);
}

app.Use(async (context, next) =>
{
    var directory = context.RequestServices.GetRequiredService<DeviceDatabaseDirectory>();
    if (Guid.TryParse(context.Request.Headers["X-Device-Id"], out var deviceId))
    {
        var database = directory.Find(deviceId);
        if (BranchDatabase.IsTestName(database))
        {
            BranchDatabaseOverride.Set(database);
        }
    }

    var requested = context.Request.Headers["X-Setup-Branch-Database"].ToString();
    if (BranchDatabase.IsTestName(requested))
    {
        BranchDatabaseOverride.Set(requested);
    }

    try
    {
        await next();
    }
    finally
    {
        BranchDatabaseOverride.Set(null);
    }
});

if (isBranchAgent)
{
    var webRoot = Path.Combine(app.Environment.ContentRootPath, "wwwroot");
    if (Directory.Exists(webRoot))
    {
        var fileProvider = new PhysicalFileProvider(webRoot);
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileProvider });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = fileProvider,
            OnPrepareResponse = context =>
            {
                var name = context.File.Name;
                if (name.Equals("index.html", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".js", StringComparison.OrdinalIgnoreCase))
                {
                    context.Context.Response.Headers.CacheControl = "no-cache";
                }
            },
        });
    }
}

if (isCentralHost)
{
    // الواجهة تُخدم من نفس الخادم (nginx يمرر كل شيء)، فيكفي عنوان واحد https للموبايل.
    var hostWebRoot = Path.Combine(app.Environment.ContentRootPath, "wwwroot");
    if (Directory.Exists(hostWebRoot))
    {
        var hostFiles = new PhysicalFileProvider(hostWebRoot);
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = hostFiles });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = hostFiles,
            OnPrepareResponse = context =>
            {
                var name = context.File.Name;
                if (name.Equals("index.html", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    context.Context.Response.Headers.CacheControl = "no-cache";
                }
            },
        });
    }
}

app.UseCors("LocalWeb");
app.UseAuthentication();
// رفع ما حُفظ دون اتصال من الجهاز التابع في الخلفية، بإذن رفع بدل الكوكي (OfflineUploadGrant).
app.Use((http, next) =>
{
    OfflineUploadGrant.Apply(http, http.RequestServices.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(), DateTimeOffset.UtcNow);
    return next(http);
});
app.UseAuthorization();

var updateGate = new LocalUpdateGate();
if (isBranchAgent)
{
    // التحديث التلقائي لا يوقف الخدمة أثناء حفظ جارٍ (LocalUpdateGate).
    app.Use(async (http, next) =>
    {
        if (!http.Request.Path.StartsWithSegments("/api") || http.Request.Path.StartsWithSegments("/api/local-update"))
        {
            await next();
            return;
        }

        var write = !HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method);
        updateGate.BeginRequest(write, DateTime.UtcNow);
        try
        {
            await next();
        }
        finally
        {
            updateGate.EndRequest(write);
        }
    });
}

app.MapGet("/api/device/local-registration", async (HttpContext http, LocalPosSessionStore sessions, LocalAppHostState host, IServiceScopeFactory scopes, CancellationToken cancellationToken) =>
{
    var remote = http.Connection.RemoteIpAddress;
    if (host.BaseUrl is null || remote is null || !System.Net.IPAddress.IsLoopback(remote))
    {
        return Results.NotFound();
    }

    var device = sessions.Read();
    if (device is null)
    {
        await using var scope = scopes.CreateAsyncScope();
        var recovery = scope.ServiceProvider.GetRequiredService<LocalDeviceRecovery>();
        device = await recovery.TryIssueLocalBrowserSessionAsync(cancellationToken);
        if (device is not null)
        {
            sessions.Save(device);
        }
    }

    return device is null ? Results.NotFound() : Results.Ok(device);
});
app.MapGet("/health", () => Results.Ok(new
{
    status = "Healthy",
    version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0",
}));
app.MapPost("/api/local-update", (HttpContext http) =>
{
    var remote = http.Connection.RemoteIpAddress;
    if (remote is null || !System.Net.IPAddress.IsLoopback(remote))
    {
        return Results.NotFound();
    }

    // The separate updater task stops, replaces, and restarts this service. The service only asks.
    // No fallback to the old in-service updater: it can no longer replace a running service.
    // If the updater has not beaten recently (just booted or woke from sleep), the request is
    // still written; the task runs every minute and picks it up. The screen waits up to two minutes.
    var folder = UpdaterChannel.DefaultFolder;
    var alive = UpdaterChannel.IsAlive(UpdaterChannel.ReadHeartbeat(folder), DateTime.UtcNow);
    try
    {
        var requestId = UpdaterChannel.Request(folder, DateTime.UtcNow);
        return Results.Ok(new
        {
            mode = "updater",
            requestId,
            updaterAlive = alive,
            message = alive ? "تم طلب التحديث." : "تم طلب التحديث، بانتظار برنامج التحديث.",
        });
    }
    catch (Exception exception)
    {
        app.Logger.LogWarning(exception, "The update request could not be written for the updater task.");
        return Results.Json(
            new { message = "تعذر إرسال طلب التحديث إلى برنامج التحديث. أعد تثبيت برنامج الإعداد من موقع الإعداد." },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});
// الاتصال المفتوح: على حاسوب الفرع لنوافذه، وعلى الموقع للأجهزة التابعة والجوالات وخدمات الفروع.
app.MapGet("/api/local-update/live", (HttpContext http, IHostApplicationLifetime lifetime) =>
    LocalUpdateLive.WriteAsync(http, updateGate, lifetime.ApplicationStopping));
app.MapPost("/api/local-update/answer", (LocalUpdateAnswer answer, HttpContext http) =>
{
    var remote = http.Connection.RemoteIpAddress;
    return isBranchAgent && remote is not null && System.Net.IPAddress.IsLoopback(remote)
        ? Results.Ok(new { state = updateGate.Answer(answer.Idle, DateTime.UtcNow) })
        : Results.NotFound();
});
app.MapPost("/api/local-update/claim", (HttpContext http) =>
{
    var remote = http.Connection.RemoteIpAddress;
    if (!isBranchAgent || remote is null || !System.Net.IPAddress.IsLoopback(remote))
    {
        return Results.NotFound();
    }

    return Results.Ok(new { state = updateGate.Claim(DateTime.UtcNow) });
});
app.MapGet("/api/local-update/status", (HttpContext http, IHostEnvironment environment) =>
{
    var remote = http.Connection.RemoteIpAddress;
    if (remote is null || !System.Net.IPAddress.IsLoopback(remote))
    {
        return Results.NotFound();
    }

    var folder = UpdaterChannel.DefaultFolder;
    return Results.Ok(new
    {
        installed = UpdaterChannel.InstalledSerial(environment.ContentRootPath),
        updaterAlive = UpdaterChannel.IsAlive(UpdaterChannel.ReadHeartbeat(folder), DateTime.UtcNow),
        status = UpdaterChannel.ReadStatus(folder),
    });
});
if (app.Environment.IsStaging())
{
    app.Use(async (context, next) =>
    {
        if (!context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/api/diagnostics"))
        {
            await next();
            return;
        }
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await next();
            DiagnosticLog.Write(app.Environment, "api", $"{context.Request.Method} {context.Request.Path} {context.Response.StatusCode} {watch.ElapsedMilliseconds}ms");
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write(app.Environment, "api-error", $"{context.Request.Method} {context.Request.Path} {exception.GetType().Name} {exception.Message}");
            throw;
        }
    });
    app.MapGet("/api/diagnostics/log", (IHostEnvironment environment) => Results.Text(DiagnosticLog.Read(environment), "text/plain; charset=utf-8"));
    app.MapPost("/api/diagnostics/events", async (HttpContext http, IHostEnvironment environment) =>
    {
        var entry = await http.Request.ReadFromJsonAsync<DiagnosticEvent>(http.RequestAborted);
        DiagnosticLog.Write(environment, "ui", $"{entry?.Area} {entry?.Action} {entry?.Detail}");
        return Results.NoContent();
    });
}

if (isCentralHost)
{
    // خادم المركز: الإعداد وربط الموبايل ودخوله، ثم الجرد والنواقص على المركز بنفس النقاط.
    app.MapCentralHostEndpoints(centralHostOnly: true);
    app.MapInventoryEndpoints();
    app.MapInventoryReviewEndpoints();
    app.MapShortageEndpoints();
    app.MapSalesTargetEndpoints();
    app.MapBundleOfferEndpoints();
    var hostIndex = Path.Combine(app.Environment.ContentRootPath, "wwwroot", "index.html");
    if (File.Exists(hostIndex))
    {
        app.MapFallback(async context =>
        {
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers.CacheControl = "no-cache";
            await context.Response.SendFileAsync(hostIndex, context.RequestAborted);
        });
    }

    app.Run();
    return;
}

app.MapSetupEndpoints();
if (app.Environment.IsHostedSite())
{
    app.MapCentralHostEndpoints(centralHostOnly: false);
    app.MapVendorEndpoints();
    app.MapPortalEndpoints();
    app.MapLicenseEndpoints();
    app.MapFollowerLicenseEndpoints();
}
else
{
    app.MapLocalLicenseEndpoints();
    app.UseLicenseGate();
}

app.MapDeviceEndpoints();
app.MapAuthEndpoints();
app.MapUserEndpoints();
app.MapCustomerEndpoints();
app.MapMembershipEndpoints();
app.MapMembershipWalletEndpoints();
app.MapWhatsAppWebhookEndpoints();
app.MapCustomerPasskeyEndpoints();
app.MapItemEndpoints();
app.MapPricingEndpoints();
app.MapCashSessionEndpoints();
app.MapCashDrawerEndpoints();
app.MapEmployeeCashErrorEndpoints();
app.MapCashExpenseReviewEndpoints();
app.MapCashBudgetReviewEndpoints();
app.MapStaffAuditEndpoints();
app.MapAttendanceEndpoints();
app.MapDailyTaskEndpoints();
app.MapPayrollEndpoints();
app.MapCashDrawerMovementsEndpoints();
app.MapCustomerPurchasesEndpoints();
app.MapMembershipRoutingEndpoints();
app.MapQuickItemsEndpoints();
app.MapSalesTargetEndpoints();
app.MapBundleOfferEndpoints();
app.MapInventoryEndpoints();
app.MapInventoryReviewEndpoints();
app.MapShortageEndpoints();
app.MapPurchaseEndpoints();
app.MapSupplierPaymentEndpoints();
app.MapPaymentRegisterEndpoints();
app.MapCheckoutEndpoints();
app.MapHeldSaleEndpoints();
app.MapSalesInquiryEndpoints();
app.MapProfitLossEndpoints();
app.MapSalesGrowthEndpoints();
app.MapAiAssistantEndpoints();
app.MapJaafarEndpoints();
app.MapCreditEndpoints();
app.MapCreditCollectionEndpoints();
app.MapCreditReversalEndpoints();
app.MapCreditHistoryEndpoints();
app.MapOperationLogEndpoints();
app.MapCentralEndpoints();
app.MapDeviceSettingsEndpoints();
app.MapDeviceAdminEndpoints();
app.MapLocalPrinterEndpoints();
app.MapCustomerWifiEndpoints();
app.MapTransferEndpoints();

if (isBranchAgent)
{
    var indexPath = Path.Combine(app.Environment.ContentRootPath, "wwwroot", "index.html");
    if (File.Exists(indexPath))
    {
        app.MapFallback(async context =>
        {
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.SendFileAsync(indexPath, context.RequestAborted);
        });
    }
}

if (args.Any(arg => string.Equals(arg, "--ensure-customer-replica", StringComparison.Ordinal)))
{
    var confirmed = DevelopmentDatabaseReset.ReadConfirmedDatabase(args);
    var connections = app.Services.GetRequiredService<SqlConnectionFactory>();
    if (!string.Equals(confirmed, "XtraPOS_Branch_01", StringComparison.Ordinal)
        || !string.Equals(connections.ConfiguredDatabase, confirmed, StringComparison.Ordinal))
    {
        Console.WriteLine("Customer replica bootstrap requires --confirm-database XtraPOS_Branch_01 and that exact configured database.");
        Environment.ExitCode = 1;
        return;
    }

    using var scope = app.Services.CreateScope();
    var store = scope.ServiceProvider.GetRequiredService<SyncEndpointStore>();
    var sync = scope.ServiceProvider.GetRequiredService<SharedDataSync>();
    var endpoint = await store.GetAsync(DatabaseRole.Central, CancellationToken.None);
    var settings = await store.ReadSettingsAsync(DatabaseRole.Central, CancellationToken.None);
    if (endpoint is null || settings is null || !string.Equals(endpoint.Status, SqlEndpointSettings.Linked, StringComparison.Ordinal))
    {
        Console.WriteLine("Customer replica bootstrap requires the saved linked central endpoint.");
        Environment.ExitCode = 1;
        return;
    }

    var state = await sync.EnsureCustomerReplicaAsync(endpoint.EndpointId, settings, CancellationToken.None);
    await using var connection = new SqlConnection(connections.CreateBranchConnectionString());
    await connection.OpenAsync();
    await using var count = new SqlCommand("SELECT COUNT(*) FROM dbo.Customers;", connection);
    var customers = (int)(await count.ExecuteScalarAsync() ?? 0);
    Console.WriteLine($"CustomerReplicaState={state} LocalCustomers={customers}");
    return;
}

if (app.Environment.IsStaging())
{
    try
    {
        var added = await XtraPOS.Api.Catalog.StagingCatalogSeed.EnsureAsync(
            app.Services.GetRequiredService<SqlConnectionFactory>(),
            CancellationToken.None);
        Console.WriteLine($"StagingCatalogSeed={added}");
    }
    catch (Exception exception)
    {
        Console.WriteLine($"StagingCatalogSeedFailed={exception.GetType().Name}");
    }
}

if (app.Environment.IsHostedSite() && app.Services.GetRequiredService<PlatformDatabase>().IsConfigured)
{
    // قاعدة المنصّة تُنشأ وتُرحَّل عند التشغيل؛ وإن تعذّر ذلك يُعاد عند أول طلب لصفحة البائع.
    try
    {
        await app.Services.GetRequiredService<PlatformDatabase>().MigrateAsync(CancellationToken.None);
    }
    catch (Exception exception)
    {
        app.Logger.LogWarning(exception, "Platform database migration will retry on first use.");
    }
}

app.Run();

static int WriteImportReport(LegacyUserImportReport report)
{
    foreach (var item in report.Items)
    {
        Console.WriteLine(
            $"{item.RequestedName}\t{item.Outcome}\t{item.EmployeeNumber}\t{item.Username}\t{item.RoleCode}\t{item.Message}");
        if (item.TemporaryPassword is not null)
        {
            Console.WriteLine($"TemporaryPassword\t{item.RequestedName}\t{item.TemporaryPassword}");
        }
    }

    Console.WriteLine($"DevelopmentAdminReused\t{report.DevelopmentAdminReused}");
    Console.WriteLine($"DevelopmentAdminRemainedSeparate\t{report.DevelopmentAdminRemainedSeparate}");
    return report.Items.All(item => item.Outcome is LegacyImportOutcome.Created or LegacyImportOutcome.Updated)
        ? 0
        : 1;
}

static int WriteBulkImportReport(LegacyBulkImportReport report)
{
    Console.WriteLine($"Examined\t{report.Examined}");
    Console.WriteLine($"Matched\t{report.Matched}");
    Console.WriteLine($"Created\t{report.Created}");
    Console.WriteLine($"Updated\t{report.Updated}");
    Console.WriteLine($"ActiveCreated\t{report.ActiveCreated}");
    Console.WriteLine($"InactiveCreated\t{report.InactiveCreated}");
    Console.WriteLine($"Skipped\t{report.Skipped}");
    Console.WriteLine($"Failed\t{report.Failed}");

    foreach (var item in report.Items.Where(item => item.Outcome is "Created" or "Matched"))
    {
        Console.WriteLine(
            $"{item.Outcome}\t{item.EmployeeNumber}\t{item.Username}\t{item.DisplayName}\t{item.FullName}\t{item.IsActive}\t{item.RoleCode}\t{item.BranchAccessActive}\t{item.MustChangePassword}");
    }

    foreach (var item in report.Items.Where(item => item.Outcome is "Skipped" or "Failed"))
    {
        Console.WriteLine($"{item.Outcome}\t{item.EmployeeNumber}\t{item.UserShortName}\t{item.UserFullName}\t{item.Reason}");
    }

    Console.WriteLine("TemporaryPasswords");
    foreach (var item in report.Items.Where(item => item.TemporaryPassword is not null))
    {
        Console.WriteLine($"{item.EmployeeNumber}\t{item.Username}\t{item.TemporaryPassword}");
    }

    return report.Failed == 0 ? 0 : 1;
}

public partial class Program;
