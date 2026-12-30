using System.Security.Cryptography;
using System.Text;
using XtraPOS.Api.Customers;
using XtraPOS.Api.Platform;

namespace XtraPOS.Api.Subscriptions;

/// <summary>رفض من البوابة برمز ثابت؛ النص بلغة العميل من PortalTexts.</summary>
public sealed class PortalException(string code, int status = StatusCodes.Status400BadRequest, object? data = null) : Exception(code)
{
    public string Code { get; } = code;
    public int Status { get; } = status;
    public object? Payload { get; } = data;
}

public static class PortalTexts
{
    private static readonly Dictionary<string, (string Ar, string En)> Texts = new(StringComparer.Ordinal)
    {
        ["PORTAL_CLOSED"] = ("الاشتراك الإلكتروني غير متاح بعد. تواصل معنا للاشتراك.", "Online subscription is not available yet. Please contact us."),
        ["SIGN_IN"] = ("سجّل الدخول للمتابعة.", "Please sign in to continue."),
        ["ACCOUNT_STOPPED"] = ("هذا الحساب موقوف. تواصل مع الدعم.", "This account is stopped. Please contact support."),
        ["VERIFY_AGAIN"] = ("لحمايتك، أكّد هويتك مرة أخرى للمتابعة.", "For your security, please confirm it's you."),
        ["BAD_ORIGIN"] = ("طلب غير مقبول. أعد فتح الصفحة.", "Request not accepted. Please reopen the page."),
        ["PHONE_INVALID"] = ("رقم الهاتف غير صحيح.", "The phone number is not valid."),
        ["PHONE_COUNTRY"] = ("لا نرسل الرموز إلى هذه الدولة حالياً. تواصل معنا.", "We can't send codes to this country yet. Please contact us."),
        ["TOO_MANY"] = ("محاولات كثيرة. انتظر قليلاً ثم حاول.", "Too many attempts. Please wait and try again."),
        ["WAIT_RESEND"] = ("انتظر قليلاً قبل طلب رمز جديد.", "Please wait before asking for a new code."),
        ["OTP_NOT_SENT"] = ("تعذر إرسال الرمز بهذه الطريقة. جرّب الطريقة الأخرى.", "The code could not be sent this way. Try the other way."),
        ["OTP_UNAVAILABLE"] = ("خدمة الرموز غير متاحة الآن. جرّب بعد قليل.", "The code service is not available now. Try again shortly."),
        ["CODE_WRONG"] = ("الرمز غير صحيح.", "The code is not correct."),
        ["CODE_EXPIRED"] = ("انتهت صلاحية الرمز. اطلب رمزاً جديداً.", "The code has expired. Ask for a new one."),
        ["PASSKEY_FAILED"] = ("تعذر الدخول بالبصمة. استعمل رقم الهاتف.", "Passkey sign-in failed. Use your phone number."),
        ["PROVIDER_OFF"] = ("طريقة الدخول هذه غير متاحة.", "This sign-in method is not available."),
        ["IDENTITY_TAKEN"] = ("هذه الوسيلة مربوطة بحساب آخر.", "This sign-in method belongs to another account."),
        ["IDENTITY_EXISTS"] = ("حسابك مربوط بوسيلة من هذا النوع.", "Your account already has a method of this kind."),
        ["PLAN_UNAVAILABLE"] = ("هذه الباقة غير متاحة. اختر باقة أخرى.", "This plan is not available. Choose another one."),
        ["PLAN_LIMITS"] = ("عدد الفروع أو الأجهزة خارج حدود الباقة.", "The number of branches or devices is outside this plan."),
        ["BELOW_USED"] = ("العدد المطلوب أقل من المستعمل حالياً. أوقف أجهزة أولاً أو زد العدد.", "This is fewer than you already use. Stop some devices first or choose more."),
        ["COMPANY_NAME"] = ("اكتب اسم الشركة أو المحل.", "Enter the company or shop name."),
        ["EMAIL_REQUIRED"] = ("بوابة الدفع تطلب بريداً إلكترونياً لإرسال الإيصال.", "The payment page needs an email for the receipt."),
        ["EMAIL_INVALID"] = ("البريد الإلكتروني غير صحيح.", "The email address is not valid."),
        ["OFFER_INVALID"] = ("رمز العرض غير صالح أو انتهى.", "The offer code is not valid or has ended."),
        ["PRICE_CHANGED"] = ("تغيّر السعر. راجع المبلغ الجديد ثم أكمل.", "The price has changed. Please review it and continue."),
        ["NOTHING_TO_PAY"] = ("لا فرق سعر لهذا الطلب. تواصل مع الدعم.", "There is nothing to pay for this change. Please contact support."),
        ["NO_EXPIRY"] = ("اشتراكك بلا تاريخ انتهاء، فلا يحتاج إلى تجديد.", "Your subscription has no end date and needs no renewal."),
        ["LICENSE_SUSPENDED"] = ("الترخيص موقوف. تواصل مع الدعم.", "The license is suspended. Please contact support."),
        ["LICENSE_EXPIRED"] = ("انتهى الاشتراك. جدّده أولاً.", "The subscription has ended. Renew it first."),
        ["PAYMENTS_OFF"] = ("الدفع الإلكتروني غير متاح الآن. تواصل معنا.", "Online payment is not available now. Please contact us."),
        ["PAYMENT_PROVIDER"] = ("تعذر الاتصال ببوابة الدفع. لم يُخصم شيء. حاول بعد قليل.", "The payment page could not be reached. Nothing was charged. Try again shortly."),
        ["ORDER_PAID"] = ("هذا الطلب مدفوع.", "This order is already paid."),
        ["ORDER_EXPIRED"] = ("انتهت مدة هذا الطلب. ابدأ طلباً جديداً بالسعر الحالي.", "This order has expired. Start a new one at the current price."),
        ["NOT_FOUND"] = ("غير موجود.", "Not found."),
        ["ALREADY_ACTIVATED"] = ("هذا الاشتراك مفعّل، فلا يحتاج إلى رمز.", "This subscription is already activated and needs no code."),
        ["DEVICE_LIMIT"] = ("اكتمل عدد الأجهزة في الاشتراك.", "The subscription's device limit is reached."),
        ["LINK_INVALID"] = ("الرابط غير صالح أو استُعمل أو انتهت مدته.", "The link is not valid, was used, or has expired."),
        ["SERVER"] = ("حدث خلل عندنا. حاول بعد قليل.", "Something went wrong on our side. Try again shortly."),
    };

    public static IReadOnlyCollection<string> Codes => Texts.Keys;

    public static string Of(string code, string? language) =>
        Texts.TryGetValue(code, out var text) || Texts.TryGetValue("SERVER", out text)
            ? language == "en" ? text.En : text.Ar
            : code;
}

public static class PortalTokens
{
    public static string New() => PlatformRules.NewCompanyKey();
    public static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}

public static class PortalPhone
{
    /// <summary>
    /// رقم واحد ← معرّف واحد. خطوط جوال وأوريدو (056/059) تصل بالمقدمتين 970 و972، فتُوحَّد على 970
    /// حتى لا يصير للشخص حسابان. وخطوط 050/052/053/054/055/058 بلا مقدمة تُعامل 972.
    /// </summary>
    public static string Normalize(string? input, string? country, string allowedCountries)
    {
        WhatsAppPhone phone;
        try
        {
            var digits = PhoneNormalizer.Normalize(input) ?? "";
            var selected = string.IsNullOrWhiteSpace(country) && LocalIsraeli(digits) ? WhatsAppPhoneFormatter.Israel : country;
            phone = WhatsAppPhoneFormatter.Format(digits, selected);
        }
        catch (CustomerMasterException)
        {
            throw new PortalException("PHONE_INVALID");
        }

        var national = phone.E164[(1 + phone.CountryCode.Length)..];
        if (!national.All(char.IsAsciiDigit)) throw new PortalException("PHONE_INVALID");
        var code = phone.CountryCode;
        if (code is "970" or "972")
        {
            if (national.Length != 9 || national[0] != '5') throw new PortalException("PHONE_INVALID");
            if (national[1] is '6' or '9') code = WhatsAppPhoneFormatter.Palestine;
        }

        if (!allowedCountries.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Contains(code))
        {
            throw new PortalException("PHONE_COUNTRY");
        }

        return $"+{code}{national}";
    }

    /// <summary>الشكل المألوف محلياً: 0599 123 456.</summary>
    public static string Local(string e164)
    {
        foreach (var code in new[] { "970", "972" })
        {
            if (e164.StartsWith("+" + code, StringComparison.Ordinal) && e164.Length == 13)
            {
                var national = "0" + e164[4..];
                return $"{national[..4]} {national[4..7]} {national[7..]}";
            }
        }

        return e164;
    }

    private static bool LocalIsraeli(string digits) =>
        digits.Length == 10 && digits[0] == '0' && digits[1] == '5' && digits[2] is not ('6' or '9');
}

public sealed record Plan(
    Guid PlanId, string NameAr, string NameEn, string Kind, int Months, string Currency, long PriceMinor,
    int IncludedBranches, int IncludedDevices, int MaxBranches, int MaxDevices,
    long ExtraBranchMinor, long ExtraDeviceMinor, long SetupMinor, string? FeaturesAr, string? FeaturesEn, bool IsActive, int SortOrder);

public sealed record Offer(Guid OfferId, string Name, string? Code, Guid? PlanId, string AppliesTo, int DiscountBasisPoints, DateTime StartsAt, DateTime EndsAt, bool IsActive);

public sealed record Quote(
    string OrderType, string Currency, int Months, int Branches, int Devices,
    long PlanMinor, long ExtraBranchesMinor, long ExtraDevicesMinor, long SetupMinor, long DiscountMinor, string? OfferName, long TotalMinor);

/// <summary>السعر يُحسب هنا فقط، على الخادم، بأعداد صحيحة. لا يدخل فيه أي مبلغ من المتصفح.</summary>
public static class PricingRules
{
    public const string New = "New";
    public const string Renewal = "Renewal";
    public const string Upgrade = "Upgrade";
    private const int DaysPerMonth = 30;

    public static Quote Full(Plan plan, string orderType, int branches, int devices, bool withSetup, Offer? offer)
    {
        CheckLimits(plan, branches, devices);
        checked
        {
            var extraBranches = Math.Max(0, branches - plan.IncludedBranches) * plan.ExtraBranchMinor;
            var extraDevices = Math.Max(0, devices - plan.IncludedDevices) * plan.ExtraDeviceMinor;
            var setup = orderType == New && withSetup ? plan.SetupMinor : 0;
            var subscription = plan.PriceMinor + extraBranches + extraDevices;
            // الخصم على الاشتراك لا على التركيب، ويُقرَّب لصالح البائع بأقل من وحدة صغرى واحدة.
            var discount = offer is null ? 0 : subscription * offer.DiscountBasisPoints / 10000;
            return new Quote(orderType, plan.Currency, plan.Months, branches, devices, plan.PriceMinor, extraBranches, extraDevices, setup, discount,
                offer?.Name, subscription - discount + setup);
        }
    }

    /// <summary>زيادة فروع أو أجهزة في منتصف المدة: ثمن الزيادة للأيام الباقية فقط.</summary>
    public static Quote ForUpgrade(Plan plan, int currentBranches, int currentDevices, int branches, int devices, int daysLeft)
    {
        CheckLimits(plan, branches, devices);
        if (branches < currentBranches || devices < currentDevices) throw new PortalException("PLAN_LIMITS");
        checked
        {
            long Prorated(int added, long unit)
            {
                var days = (long)plan.Months * DaysPerMonth;
                return (added * unit * daysLeft + days - 1) / days;
            }

            var extraBranches = Prorated(branches - currentBranches, plan.ExtraBranchMinor);
            var extraDevices = Prorated(devices - currentDevices, plan.ExtraDeviceMinor);
            return new Quote(Upgrade, plan.Currency, 0, branches, devices, 0, extraBranches, extraDevices, 0, 0, null, extraBranches + extraDevices);
        }
    }

    public static Offer? BestOffer(IEnumerable<Offer> offers, string? code, Guid planId, string orderType, DateTime now)
    {
        var wanted = string.IsNullOrWhiteSpace(code) ? null : code.Trim();
        var valid = offers.Where(offer => offer.IsActive && offer.StartsAt <= now && offer.EndsAt > now
            && (offer.PlanId is null || offer.PlanId == planId)
            && (offer.AppliesTo == "Any" || offer.AppliesTo == orderType)).ToList();
        if (wanted is not null && !valid.Any(offer => string.Equals(offer.Code, wanted, StringComparison.OrdinalIgnoreCase)))
        {
            throw new PortalException("OFFER_INVALID");
        }

        return valid
            .Where(offer => offer.Code is null || (wanted is not null && string.Equals(offer.Code, wanted, StringComparison.OrdinalIgnoreCase)))
            .MaxBy(offer => offer.DiscountBasisPoints);
    }

    /// <summary>التجديد يبدأ من نهاية المدة الحالية، أو من اليوم إن كانت قد انتهت.</summary>
    public static DateOnly Extend(DateOnly? currentExpiry, int months, DateOnly today) =>
        (currentExpiry is DateOnly expires && expires > today ? expires : today).AddMonths(months);

    private static void CheckLimits(Plan plan, int branches, int devices)
    {
        if (branches < 1 || devices < 1 || branches > plan.MaxBranches || devices > plan.MaxDevices) throw new PortalException("PLAN_LIMITS");
    }

    /// <summary>أصغر موعد تذكير بلغه الاشتراك، أو null. مواعيد أطول من نصف مدة الباقة تُهمل (باقة شهرية لا تُذكَّر يوم شرائها).</summary>
    public static int? NoticeDay(int daysLeft, IEnumerable<int> days, int? planMonths)
    {
        if (daysLeft < 0) return null;
        var due = days.Where(day => day >= daysLeft && (planMonths is null || day <= planMonths * DaysPerMonth / 2)).ToList();
        return due.Count == 0 ? null : due.Min();
    }
}

public sealed record ExpectedPayment(string Reference, long AmountMinor, string Currency, Guid OrderId);

public enum PaymentVerdict { Paid, Pending, Failed, Review }

public static class PaymentRules
{
    /// <summary>
    /// قرار الدفع من جواب المزود المباشر وحده. النجاح يحتاج تطابق المرجع والمبلغ والعملة والطلب والبيئة (حي/تجربة)
    /// ووجود رقم معاملة؛ وأي اختلاف مع حالة ناجحة ← مراجعة بشرية، لا ترخيص ولا رفض صامت.
    /// </summary>
    public static (PaymentVerdict Verdict, string? Reason) Decide(ExpectedPayment expected, ProviderTransaction actual, string expectedDomain)
    {
        var status = (actual.Status ?? "").Trim().ToLowerInvariant();
        if (status != "success")
        {
            // لحظة تعيد abandoned من لحظة إنشاء الصفحة حتى يدفع العميل: معناها «لم يُدفع بعد» لا «فشل».
            return status is "failed" or "reversed" or "cancelled" or "canceled" or "expired"
                ? (PaymentVerdict.Failed, null)
                : (PaymentVerdict.Pending, null);
        }

        if (!string.Equals(expected.Reference, actual.Reference, StringComparison.Ordinal)) return (PaymentVerdict.Review, "REFERENCE");
        // جواب لحظة الفعلي بلا domain؛ نوع المفتاح نفسه يفصل التجربة عن الحقيقي (AcceptsPaymentKey). إن وُجد فيجب أن يطابق.
        if (actual.Domain is not null && !string.Equals(expectedDomain, actual.Domain, StringComparison.OrdinalIgnoreCase)) return (PaymentVerdict.Review, "DOMAIN");
        if (string.IsNullOrWhiteSpace(actual.TransactionId)) return (PaymentVerdict.Review, "NO_TRANSACTION");
        if (actual.AmountMinor != expected.AmountMinor) return (PaymentVerdict.Review, $"AMOUNT {actual.AmountMinor}");
        if (!string.Equals(expected.Currency, actual.Currency, StringComparison.OrdinalIgnoreCase)) return (PaymentVerdict.Review, $"CURRENCY {actual.Currency}");
        if (actual.OrderId is not null && !string.Equals(actual.OrderId, expected.OrderId.ToString(), StringComparison.OrdinalIgnoreCase)) return (PaymentVerdict.Review, "ORDER");
        return (PaymentVerdict.Paid, null);
    }

    /// <summary>متى نسأل المزود مرة أخرى عن دفعة لم تُحسم. بعد ثلاثة أيام تكفي المطابقة اليومية.</summary>
    public static DateTime? NextCheck(DateTime createdAt, DateTime now)
    {
        var age = now - createdAt;
        return age > TimeSpan.FromHours(72) ? null
            : now + (age < TimeSpan.FromMinutes(30) ? TimeSpan.FromMinutes(3) : age < TimeSpan.FromHours(6) ? TimeSpan.FromMinutes(30) : TimeSpan.FromHours(3));
    }
}
