import { useEffect, useState } from "react";
import { MembershipPhoneShell, MembershipProviderButtons } from "./MembershipPhoneShell";

/** صفحة الموبايل بعد مسح رمز «تسجيل عضوية» من شاشة إضافة الزبون أو تعديله: نأخذ الحساب فقط. */
export function MembershipEnrollPage({ pathname }: { pathname: string }) {
  const token = pathname.split("/").filter(Boolean).at(-1) ?? "";
  const [apple, setApple] = useState(false);
  useEffect(() => {
    let stop = false;
    void fetch("/api/membership/config")
      .then(async (response) => {
        if (!response.ok) return;
        const body = await response.json() as { appleLoginEnabled?: boolean };
        if (!stop) setApple(Boolean(body.appleLoginEnabled));
      })
      .catch(() => undefined);
    return () => { stop = true; };
  }, []);
  const google = `/api/membership/auth/google/start?enrollment=${encodeURIComponent(token)}`;
  const appleStart = apple ? `/api/membership/auth/apple/start?enrollment=${encodeURIComponent(token)}` : null;
  return (
    <MembershipPhoneShell tone="welcome" title="انضم إلى عضوية المحل">
      <p className="mp-text">اختر حسابك لربطه بعضويتك. في زيارتك القادمة يكفي أن تمسح الرمز عند البائع.</p>
      <MembershipProviderButtons googleHref={google} appleHref={appleStart} />
      {/* «بطاقة المحفظة» (18 ديسمبر 2026): بديل بلا حساب، بطاقة بباركود في Google Wallet أو Apple Wallet. */}
      <div className="mp-actions">
        <a className="mp-button" href={`/membership/card/${encodeURIComponent(token)}`}>أو أضف بطاقة العضوية إلى محفظة هاتفك</a>
      </div>
    </MembershipPhoneShell>
  );
}
