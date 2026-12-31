using System.Threading.Channels;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection.Extensions;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Platform;

namespace XtraPOS.Api.Cloud;

public sealed record CloudReply(string PhoneE164, string Text, params string[] Buttons);

/// <summary>الردود تُرسل بعد الجواب على ميتا، فلا يتأخر الجواب ولا تعيد ميتا إرسال الرسالة.</summary>
public sealed class CloudReplies
{
    private readonly Channel<CloudReply> _queue = Channel.CreateBounded<CloudReply>(new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropWrite });

    public void Add(CloudReply reply) => _queue.Writer.TryWrite(reply);

    public IAsyncEnumerable<CloudReply> ReadAllAsync(CancellationToken cancellationToken) => _queue.Reader.ReadAllAsync(cancellationToken);
}

/// <summary>
/// أوامر صاحب المحل على واتساب (التفعيل والإلغاء دوماً من الواتس): «اشتراك»، «إلغاء»، «حالة».
/// تُنفَّذ من رقم له محل سحابي فقط؛ ومن غيره تبقى رسالة عادية في الصندوق.
/// </summary>
public sealed class CloudWhatsApp(CloudService cloud, CloudEntries entries, CloudReplies replies, ILogger<CloudWhatsApp> logger)
{
    /// <summary>true: الرسالة لنا، فلا تُحفظ في صندوق الرسائل.</summary>
    public async Task<bool> ReceiveAsync(WhatsAppInboundMessage message, CancellationToken cancellationToken)
    {
        if (CloudEntries.CodeIn(message.Text) is not null)
        {
            if (entries.Receive(message, DateTime.UtcNow)) replies.Add(new CloudReply(message.From!, "تم التحقق من رقمك. ارجع إلى شاشة VellPOS لتكمل."));
            return true;
        }

        var (command, number) = CloudRules.CommandWithShop(message.Text);
        if (command == CloudCommand.None || message.From is null) return false;
        try
        {
            var phone = WhatsAppPhoneForms.For(message.From).Local;
            var shops = (await cloud.ShopsOfAsync(phone, cancellationToken)).Where(shop => shop.CompanyId is not null).ToList();
            // رقم لا يخص محلاً من محلاته: رسالة عادية.
            if (shops.Count == 0 || (number is int asked && (asked < 1 || asked > shops.Count))) return false;
            await cloud.TouchInboundAsync(phone, cancellationToken);
            if (command == CloudCommand.Keep) replies.Add(new CloudReply(message.From, "تمام، اشتراكك كما هو."));
            else if (shops.Count > 1 && number is null) replies.Add(new CloudReply(message.From, WhichShop(shops)));
            else replies.Add(await RunAsync(command, shops[(number ?? 1) - 1], shops.Count > 1 ? $" {number}" : "", cancellationToken) with { PhoneE164 = message.From });
            return true;
        }
        catch (PlatformException exception)
        {
            replies.Add(new CloudReply(message.From, exception.Message));
            return true;
        }
        catch (SqlException exception)
        {
            logger.LogWarning("Cloud WhatsApp command failed: SQL error {Number}.", exception.Number);
            return false;
        }
    }

    private static string WhichShop(IReadOnlyList<CloudAccount> shops) =>
        $"لك أكثر من محل:\n{string.Join("\n", shops.Select((shop, index) => $"{index + 1}. {shop.View.ShopName}"))}\nأرسل الأمر ومعه رقم المحل، مثل «{CloudRules.SubscribeText} 1».";

    /// <param name="suffix">رقم المحل يبقى مع الأزرار والأوامر التالية، فلا يُلغى محل آخر.</param>
    private async Task<CloudReply> RunAsync(CloudCommand command, CloudAccount account, string suffix, CancellationToken cancellationToken)
    {
        switch (command)
        {
            case CloudCommand.Subscribe:
                account = await cloud.OrderAsync(account, null, null, null, cancellationToken);
                return new CloudReply("", await OrderTextAsync(account, cancellationToken));
            case CloudCommand.AddDevice:
            case CloudCommand.AddPoint:
                var points = account.View.Points + (command == CloudCommand.AddPoint ? 1 : 0);
                // فرع جديد: يعمل على جهاز مدفوع فارغ إن وُجد، وإلا يُطلب له جهاز.
                var devices = command == CloudCommand.AddDevice ? account.View.Devices + 1 : Math.Max(points, account.View.UsedDevices < account.View.Devices ? account.View.Devices : account.View.Devices + 1);
                var before = account.View.Claim?.OrderId;
                account = await cloud.OrderAsync(account, points, devices, null, cancellationToken, add: true);
                return new CloudReply("", account.View.Order is null && account.View.Claim?.OrderId == before
                    ? $"تم فتح فرع جديد في {account.View.ShopName}. سمّه وافتحه على جهاز من app.vellpos.com/start."
                    : await OrderTextAsync(account, cancellationToken));
            case CloudCommand.AskCancel:
                return new CloudReply("",
                    $"إلغاء اشتراك {account.View.ShopName}؟ {Remaining(account)} وبياناتك تبقى محفوظة.",
                    CloudRules.ConfirmCancelText + suffix, CloudRules.KeepText);
            case CloudCommand.ConfirmCancel:
                account = await cloud.CancelAsync(account, cancellationToken);
                return new CloudReply("", $"تم إلغاء اشتراك {account.View.ShopName}. {Remaining(account)} للعودة أرسل «{CloudRules.SubscribeText}{suffix}».");
            default:
                return new CloudReply("", await StatusTextAsync(account, cancellationToken));
        }
    }

    private static string Remaining(CloudAccount account) =>
        account.View is { State: "Expired" } or { Until: null } ? "" : $"يبقى المحل يعمل حتى {CloudRules.Day(account.View.Until.Value)}.";

    private async Task<string> StatusTextAsync(CloudAccount account, CancellationToken cancellationToken)
    {
        var view = account.View;
        var state = view.State switch
        {
            "Trial" => $"تجربة حتى {CloudRules.Day(view.Until!.Value)}",
            "Expired" => $"انتهى يوم {CloudRules.Day(view.Until!.Value)}",
            "Suspended" => "موقوف",
            _ => view.Until is DateOnly until ? $"يعمل حتى {CloudRules.Day(until)}" : "يعمل",
        };
        var text = $"{view.ShopName}: {state}{(view.Cancelled ? " (أُلغي التجديد)" : "")}.\nالفروع {view.Points}، الأجهزة {view.UsedDevices} من {view.Devices}.";
        return view.Order is null && view.Claim is null ? text : $"{text}\n\n{await OrderTextAsync(account, cancellationToken)}";
    }

    private async Task<string> OrderTextAsync(CloudAccount account, CancellationToken cancellationToken)
    {
        var transfer = await cloud.TransferTextAsync(cancellationToken);
        if (account.View.Order is not { } order)
        {
            return $"تم تفعيل الخدمة المدفوعة لمحل {account.View.ShopName} حتى التحقق من وصول الحوالة.\n"
                + $"معك 24 ساعة لتحويل {CloudRules.Money(account.View.Claim!.Amount)} شيكل{(transfer is null ? ". سنرسل لك طريقة الدفع هنا." : $" {transfer}")}";
        }

        return $"طلب اشتراك رقم {order.Number}: {CloudRules.Money(order.Amount)} شيكل {(order.Kind == "Add" ? $"عن الأيام الباقية حتى {CloudRules.Day(account.View.Until!.Value)}، ليصبح المحل على" : "عن شهر:")} {order.Devices} أجهزة و{order.Points} فروع.\n"
            + (transfer is null ? "سنرسل لك طريقة الدفع هنا." : $"{transfer}\nأرسل صورة إشعار التحويل هنا، ويُفعَّل الاشتراك عند وصول المبلغ.");
    }
}

/// <summary>على الموقع العام: إرسال الردود، وتحديث قواعد المحلات بعد كل نشر، والتذكير قبل الانتهاء.</summary>
public sealed class CloudWorker(IServiceScopeFactory scopes, CloudReplies replies, ILogger<CloudWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(ReplyAsync(stoppingToken), MaintainAsync(stoppingToken));

    private async Task ReplyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var reply in replies.ReadAllAsync(cancellationToken))
            {
                await GuardAsync("reply", services => services.GetRequiredService<CloudSender>().SendAsync(reply.PhoneE164, reply.Text, cancellationToken, reply.Buttons), cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task MaintainAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Yield();
            await UpgradeAsync(cancellationToken);
            using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
            do
            {
                // بين العاشرة صباحاً والثامنة مساءً بتوقيت فلسطين تقريباً.
                if (DateTime.UtcNow.Hour is >= 8 and < 18)
                {
                    await GuardAsync("reminder", services => services.GetRequiredService<CloudService>().RemindAsync(cancellationToken), cancellationToken);
                }
            }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task UpgradeAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<string> databases = [];
        await GuardAsync("list", async services =>
        {
            if (services.GetRequiredService<PlatformDatabase>().IsConfigured) databases = await services.GetRequiredService<CloudService>().DatabasesAsync(cancellationToken);
        }, cancellationToken);
        foreach (var database in databases)
        {
            await GuardAsync("schema " + database, services => services.GetRequiredService<CloudHosting>().UpgradeAsync(database, cancellationToken), cancellationToken);
        }

        if (databases.Count > 0) logger.LogInformation("Cloud shops: {Count} databases checked for schema updates.", databases.Count);
    }

    private async Task GuardAsync(string work, Func<IServiceProvider, Task> action, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await action(scope.ServiceProvider);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Cloud {Work} failed.", work);
        }
    }
}

public static class CloudServices
{
    public static void Add(IServiceCollection services)
    {
        services.AddSingleton<CloudEntries>();
        services.AddSingleton<CloudReplies>();
        services.AddSingleton<CloudWhatsAppLinks>();
        services.AddScoped<CloudHosting>();
        services.AddScoped<CloudSender>();
        // CloudService يحتاجه على كل مضيف (ويب هوك واتساب مثلاً)؛ بلا منصّة مهيأة يبقى Enabled=false.
        services.TryAddScoped<CompanyCentralResolver>();
        services.AddScoped<CloudService>();
        services.AddScoped<CloudWhatsApp>();
    }
}

/// <summary>روابط تفتح واتساب بنص جاهز إلى رقم VellPOS.</summary>
public sealed class CloudWhatsAppLinks(IConfiguration configuration)
{
    public string? For(string text) => WhatsAppInboundOptions.Read(configuration).BusinessNumber is { } number
        ? $"https://wa.me/{number}{(text.Length == 0 ? "" : "?text=" + Uri.EscapeDataString(text))}"
        : null;
}
