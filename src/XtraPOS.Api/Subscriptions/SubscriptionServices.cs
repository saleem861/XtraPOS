using Microsoft.Extensions.Options;
using XtraPOS.Api.Configuration;

namespace XtraPOS.Api.Subscriptions;

public static class SubscriptionServices
{
    public static void AddSubscriptionPortal(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        services.Configure<SubscriptionOptions>(configuration.GetSection(SubscriptionOptions.Section));
        services.AddSingleton(new SubscriptionEnvironment(environment.IsEnvironment(HostedSite.PublicEnvironment)));
        services.AddHttpClient(LahzaPaymentProvider.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(20));
        services.AddSingleton<IPaymentProvider, LahzaPaymentProvider>();
        services.AddSingleton<PasskeyChallenges>();
        services.AddSingleton<PlatformJobs>();
        services.AddScoped<IPortalOtpProvider>(provider =>
            string.Equals(provider.GetRequiredService<IOptions<SubscriptionOptions>>().Value.Otp.Provider, "MetaWhatsApp", StringComparison.OrdinalIgnoreCase)
                ? ActivatorUtilities.CreateInstance<MetaPortalOtpProvider>(provider)
                : ActivatorUtilities.CreateInstance<TwilioPortalOtpProvider>(provider));
        services.AddScoped<PortalOtpService>();
        services.AddScoped<PortalOidcService>();
        services.AddScoped<PortalAccountService>();
        services.AddScoped<PortalCatalog>();
        services.AddScoped<PortalOrderService>();
        services.AddScoped<PortalPaymentService>();
        services.AddScoped<CentralHosting>();
        services.AddScoped<PortalLicenseService>();
        services.AddScoped<PortalNotifier>();
        services.AddScoped<PortalJobRunner>();
        services.AddScoped<SalesService>();
        services.AddScoped<VendorAccess>();
        services.AddScoped<VendorAdminService>();
        services.AddHostedService<SubscriptionWorker>();
    }
}
