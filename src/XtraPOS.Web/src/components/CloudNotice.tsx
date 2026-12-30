import { useEffect, useState } from "react";
import { cloudDay, cloudNotice, cloudStartUrl } from "../api/cloud";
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

/** صاحب المحل السحابي سجّل برقمه بلا كلمة مرور، وموظفوه مسجلون بأرقامهم: كلهم يدخلون برسالة واتساب من أي جهاز. */
export function CloudLoginLink({ session }: { session: DeviceSession }) {
  return useCloudNotice(session)
    ? <a className="ghost-button cloud-login-link" href={cloudStartUrl}>الدخول برسالة واتساب</a>
    : null;
}
