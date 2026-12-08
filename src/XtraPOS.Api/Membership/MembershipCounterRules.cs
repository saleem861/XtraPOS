namespace XtraPOS.Api.Membership;

/// <summary>قواعد الحساب غير المسجّل الممسوح عند نقطة البيع (م3، 8 ديسمبر 2026).</summary>
public static class MembershipCounterRules
{
    /// <summary>مدة بقاء الحساب غير المسجّل بانتظار البائع.</summary>
    public static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(10);

    /// <summary>ما يُعرض للبائع: البريد، وإلا «حساب …» بآخر أربعة رموز من المعرّف.</summary>
    public static string? AccountDisplay(string? email, string? subject)
    {
        if (!string.IsNullOrWhiteSpace(email)) return email.Trim();
        if (string.IsNullOrWhiteSpace(subject)) return null;
        var value = subject.Trim();
        return "حساب …" + (value.Length <= 4 ? value : value[^4..]);
    }

    /// <summary>سبب منع الربط، أو null إن كان مسموحاً.</summary>
    public static string? LinkBlock(DateTime? pendingAtUtc, DateTime utcNow, Guid? currentOwner, Guid customerId)
    {
        if (pendingAtUtc is not DateTime at || at.Add(PendingLifetime) <= utcNow) return "MEMBERSHIP_QR_EXPIRED";
        if (currentOwner is Guid owner && owner != customerId) return "MEMBERSHIP_PROVIDER_CONFLICT";
        return null;
    }
}
