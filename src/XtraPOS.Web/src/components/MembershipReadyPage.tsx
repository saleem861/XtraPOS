import { useEffect, useState } from "react";
import { pendingEnrollmentKey } from "../membership/newCustomerDraft";
import { MembershipPhoneShell } from "./MembershipPhoneShell";

/** الصفحة بعد الرجوع من Google أو Apple عند التسجيل. */
export function MembershipReadyPage() {
  const query = new URLSearchParams(window.location.search);
  const pending = query.get("pending");
  const conflict = query.get("conflict") === "1";
  const [, setStored] = useState(false);
  useEffect(() => {
    if (!pending) return;
    sessionStorage.setItem(pendingEnrollmentKey, pending);
    setStored(true);
  }, [pending]);
  if (conflict) {
    return (
      <MembershipPhoneShell tone="error" title="الحساب مستعمل">
        <p className="mp-text">هذا الحساب مربوط بزبون آخر لدى المحل. اختر حساباً آخر، أو اطلب من البائع المساعدة.</p>
      </MembershipPhoneShell>
    );
  }
  return (
    <MembershipPhoneShell tone="success" title="تم ربط حسابك بنجاح">
      <span className="mp-pill">عضوية مفعّلة ✓</span>
      <p className="mp-text">{pending ? "البائع يكمل حفظ بياناتك الآن." : "في زيارتك القادمة امسح الرمز عند البائع ليتعرّف عليك."}</p>
      <p className="mp-text">يمكنك إغلاق هذه الصفحة.</p>
    </MembershipPhoneShell>
  );
}
