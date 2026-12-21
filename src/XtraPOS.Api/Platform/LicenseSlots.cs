namespace XtraPOS.Api.Platform;

/// <summary>الجهاز كما هو على مركز شركته: حالته في سجل النقاط، وسطره في الموبايلات، وهل دخل عليه موظف.</summary>
public sealed record CentralSlotFacts(string? RegistryStatus, bool? MobileActive, bool LoggedIn, bool KnownDevice);

/// <summary>
/// متى يُحسب الجهاز من حد أجهزة الترخيص (المالك 21 ديسمبر 2026): بعد أول دخول موظف عليه (اكتمل إعداده)،
/// وما دام غير مفصول من «أجهزة الشركة» وغير ملغى الربط.
/// </summary>
public static class LicenseSlots
{
    public const string Used = "Used";
    public const string Pending = "Pending";
    public const string Stopped = "Stopped";
    public const string Removed = "Removed";

    /// <summary>شرط SQL الوحيد لعدّ الأجهزة المستعملة، على سطر CompanyDevices.</summary>
    public const string CountedSql = "IsActive = 1 AND SlotState = N'Used'";

    public static string Next(string state, CentralSlotFacts central)
    {
        if (central.MobileActive == false) return Removed;
        if (central.RegistryStatus == "Stopped") return Stopped;
        if (central.RegistryStatus is null && central.MobileActive is null && !central.KnownDevice) return Removed;
        return state switch
        {
            // عاد للعمل: يُحسب من جديد، إلا جهازاً تابعاً لم يدخل عليه أحد أصلاً.
            Stopped or Removed => central.MobileActive is true && !central.LoggedIn ? Pending : Used,
            _ => state,
        };
    }
}
