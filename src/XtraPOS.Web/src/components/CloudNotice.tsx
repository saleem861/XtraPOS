import { useEffect, useState } from "react";
import { cloudDay, cloudNotice, cloudStartUrl, cloudStatus } from "../api/cloud";
import type { CurrentUser, DeviceSession } from "../types/setup";
import "./cloudStart.css";

type Notice = Awaited<ReturnType<typeof cloudNotice>>;

/** يفتح «اشتراكي» من أي مكان في البرنامج (CloudAccountButton). */
export const cloudAccountEvent = "xtrapos-cloud-account";

export const isAdmin = (user: CurrentUser) => user.roles.some((role) => role.roleCode === "Admin");

/** محل سحابي أم لا، وما بقي له. null لأي شركة أخرى. */
export function useCloudNotice(session: DeviceSession, version = 0): Notice {
  const [notice, setNotice] = useState<Notice>(null);
  useEffect(() => {
    let alive = true;
    void cloudNotice(session).then((next) => { if (alive) setNotice(next); });
    return () => { alive = false; };
  }, [session.deviceId, version]);
  return notice;
}

/** شريط لمدير المحل قبل نهاية التجربة أو الاشتراك بثلاثة أيام. */
export function CloudNoticeBar({ session }: { session: DeviceSession }) {
  const notice = useCloudNotice(session);
  if (!notice || (notice.state !== "Trial" && notice.state !== "Active") || notice.daysLeft == null || notice.daysLeft > 3) return null;
  return (
    <div className="cloud-notice" role="status">
      <span>{notice.state === "Trial" ? "تنتهي التجربة" : "ينتهي الاشتراك"} {notice.daysLeft === 0 ? "اليوم" : notice.daysLeft === 1 ? "غداً" : `يوم ${cloudDay(notice.until)}`}.</span>
      <button type="button" onClick={() => window.dispatchEvent(new Event(cloudAccountEvent))}>{notice.waiting ? "عرض طلب الاشتراك" : notice.state === "Trial" ? "تفعيل الاشتراك" : "جدّد الآن"}</button>
    </div>
  );
}

/** التسجيل السحابي متاح: على الموقع العام فقط، وبرنامج الفرع لا يعرف هذا العنوان. */
export function useCloudAvailable(): boolean {
  const [available, setAvailable] = useState(false);
  useEffect(() => {
    let alive = true;
    void cloudStatus().then((status) => { if (alive) setAvailable(Boolean(status.available)); }).catch(() => undefined);
    return () => { alive = false; };
  }, []);
  return available;
}

/**
 * صاحب المحل السحابي سجّل برقمه بلا كلمة مرور، وموظفوه مسجلون بأرقامهم: كلهم يدخلون برسالة واتساب من أي جهاز.
 * ومن أي جهاز ينتقل إلى حساب آخر أو شركة أخرى: بعد الرسالة تظهر أسماء شركات الرقم (المالك 2 يناير 2027).
 */
export function CloudLoginLink({ session, otherOnly = false }: { session: DeviceSession; /** في الشاشة زر واتساب لمحل الجهاز نفسه. */ otherOnly?: boolean }) {
  const cloudShop = useCloudNotice(session);
  const available = useCloudAvailable();
  if (!cloudShop && !available) return null;
  return <a className="ghost-button cloud-login-link" href={cloudStartUrl}>{cloudShop && !otherOnly ? "الدخول برسالة واتساب" : "الدخول إلى حساب آخر أو شركة أخرى برسالة واتساب"}</a>;
}
