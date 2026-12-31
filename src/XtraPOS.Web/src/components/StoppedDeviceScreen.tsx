import { Store } from "lucide-react";
import { cloudStartUrl } from "../api/cloud";
import { useCloudAvailable } from "./CloudNotice";
import { ScreenHeader } from "./ScreenHeader";

/**
 * جهاز أوقفه مدير شركته (المالك 31 ديسمبر 2026): بدل طريق مسدود، ينتقل إلى محل آخر برسالة واتساب.
 * ربطه القديم يبقى حتى يُفتح المحل الجديد عليه، فإن أعاد المدير تشغيله رجع كما كان.
 */
export function StoppedDeviceScreen({ message, onRetry }: { message: string; onRetry: () => void }) {
  const cloud = useCloudAvailable();
  return (
    <section className="card">
      <ScreenHeader title="هذا الجهاز موقوف" />
      <header className="card-header"><p>{message}</p></header>
      <div className="form">
        {cloud ? (
          <a className="primary-button setup-cloud-start" href={cloudStartUrl}>
            <Store aria-hidden="true" />
            استخدام هذا الجهاز في محل آخر
          </a>
        ) : null}
        <button className={cloud ? "ghost-button" : "primary-button"} type="button" onClick={onRetry}>إعادة المحاولة</button>
      </div>
    </section>
  );
}
