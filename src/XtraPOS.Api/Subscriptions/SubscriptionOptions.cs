namespace XtraPOS.Api.Subscriptions;

/// <summary>
/// إعداد البوابة من متغيرات البيئة على الخادم (Subscriptions__*). الأسرار لا تُكتب في المستودع.
/// Enabled=false (الافتراضي) = البوابة مغلقة: لا تسجيل ولا دفع ولا مهام خلفية.
/// </summary>
public sealed class SubscriptionOptions
{
    public const string Section = "Subscriptions";

    public bool Enabled { get; set; }
    /// <summary>عنوان الموقع لروابط العودة من الدفع وGoogle وApple. لا يؤخذ من ترويسة الطلب.</summary>
    public string PublicOrigin { get; set; } = XtraPOS.Api.Configuration.HostedSiteOrigins.RealOrigin;
    public string? SupportPhone { get; set; }
    public string? AdminEmail { get; set; }

    public OtpOptions Otp { get; set; } = new();
    public OidcOptions Google { get; set; } = new();
    public AppleOptions Apple { get; set; } = new();
    public LahzaOptions Lahza { get; set; } = new();
    public CentralHostingOptions CentralHosting { get; set; } = new();
    public MessagingOptions Messaging { get; set; } = new();

    public sealed class OtpOptions
    {
        /// <summary>Twilio (واتساب ثم SMS) أو MetaWhatsApp (واتساب فقط، بقالب المصادقة المعتمد).</summary>
        public string Provider { get; set; } = "Twilio";
        public string? AccountSid { get; set; }
        public string? ApiKeySid { get; set; }
        public string? ApiKeySecret { get; set; }
        /// <summary>خدمة Verify خاصة بالبوابة، طول رمزها 6 أرقام (غير خدمة تحقق الزبائن ذات 4 أرقام).</summary>
        public string? ServiceSid { get; set; }
        /// <summary>لا يُقبل إلا خارج الموقع الحقيقي (اختبار محلي).</summary>
        public string? BaseUrl { get; set; }
        /// <summary>مقدمات الدول المسموح الإرسال إليها: حماية من استنزاف الرسائل إلى أرقام دولية مكلفة.</summary>
        public string Countries { get; set; } = "970,972,962";
        public int MaxPerHourAll { get; set; } = 300;
    }

    public class OidcOptions
    {
        public string? ClientId { get; set; }
        public string? ClientSecret { get; set; }
    }

    public sealed class AppleOptions : OidcOptions
    {
        public string? TeamId { get; set; }
        public string? KeyId { get; set; }
        /// <summary>ملف ‎.p8 على الخادم خارج المستودع. منه يُوقَّع client_secret قصير العمر.</summary>
        public string? PrivateKeyPath { get; set; }
    }

    public sealed class LahzaOptions
    {
        public string? SecretKey { get; set; }
        public string? BaseUrl { get; set; }
        /// <summary>توثيق Lahza يذكر البريد مطلوباً في مرجع API واختيارياً في الدليل؛ يُطفأ إن قبلته Sandbox بلا بريد.</summary>
        public bool EmailRequired { get; set; } = true;
    }

    /// <summary>خادم SQL الذي تُنشأ عليه قواعد المركز للمشتركين. بلا إعداد لا تُباع الباقات المركزية.</summary>
    public sealed class CentralHostingOptions
    {
        public string? Server { get; set; }
        public int? Port { get; set; }
        public string? User { get; set; }
        public string? Password { get; set; }
        public bool IsConfigured => !string.IsNullOrWhiteSpace(Server) && !string.IsNullOrWhiteSpace(User) && !string.IsNullOrEmpty(Password);
    }

    public sealed class MessagingOptions
    {
        public string? WhatsAppFrom { get; set; }
        public string? SmsFrom { get; set; }
        /// <summary>قوالب واتساب المعتمدة لكل نوع إشعار: Subscribed, Renewed, Expiring, PaymentFailed (Content SID).</summary>
        public Dictionary<string, string> Templates { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string? SmtpHost { get; set; }
        public int SmtpPort { get; set; } = 587;
        public string? SmtpUser { get; set; }
        public string? SmtpPassword { get; set; }
        public string? EmailFrom { get; set; }
    }
}

/// <summary>ما يحكمه نوع البيئة: الموقع الحقيقي يقبل Lahza الحية وعناوينها الرسمية فقط، فلا يمكن محاكاة دفع ناجح عليه.</summary>
public sealed class SubscriptionEnvironment(bool isPublicSite)
{
    public bool IsPublicSite => isPublicSite;
    public string PaymentDomain => isPublicSite ? "live" : "test";

    /// <summary>مفتاح التجربة مرفوض على الموقع الحقيقي، والمفتاح الحي مرفوض خارجه. ونوع كل معاملة (domain) يُفحص أيضاً عند التحقق.</summary>
    public bool AcceptsPaymentKey(string? key) =>
        !string.IsNullOrWhiteSpace(key) && !key.StartsWith(isPublicSite ? "sk_test" : "sk_live", StringComparison.OrdinalIgnoreCase);

    public string BaseUrl(string? configured, string official) =>
        isPublicSite || string.IsNullOrWhiteSpace(configured) ? official : configured.TrimEnd('/');
}
