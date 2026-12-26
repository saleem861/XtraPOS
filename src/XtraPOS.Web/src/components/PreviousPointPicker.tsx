import type { PreviousPoint } from "../api/centralHost";
import { formatDateTime } from "../dateFormat";

/** نقاط الجهاز السابقة من نفس نوعه: الموبايل يعود إلى موبايل، والحاسوب إلى حاسوب. */
export function previousPoints(points: PreviousPoint[] | undefined, computer: boolean): PreviousPoint[] {
  return (points ?? []).filter((point) => point.computer === computer);
}

/**
 * «ما يعطي رقم جديد في حال إنه دخل على نقطة تابعة» (المالك 26 ديسمبر 2026): قبل إعطاء رقم جديد، يعود الجهاز
 * إلى نقطته السابقة برقمها واسمها وحركاتها. نقطة المستخدم نفسه أولاً.
 */
export function PreviousPointPicker({ points, pending, onPick, onNew }: {
  points: PreviousPoint[];
  pending: boolean;
  onPick: (point: PreviousPoint) => void;
  onNew: () => void;
}) {
  return (
    <div className="form">
      <p className="form-notice">إن كان هذا الجهاز مربوطاً من قبل، اختر نقطته ليرجع بنفس الرقم والاسم والحركات. الجهاز الذي يعمل عليها الآن يخرج منها.</p>
      <div className="branch-card-grid" role="group" aria-label="النقاط السابقة">
        {points.map((point) => (
          <button key={point.deviceId} className={point.mine ? "branch-card is-selected" : "branch-card"} type="button" disabled={pending} onClick={() => onPick(point)}>
            <strong>{point.deviceName}</strong>
            <small>رقم {point.posNumber} · {point.branchName}</small>
            <small>{point.lastUserName ? `آخر دخول: ${point.lastUserName}` : "لم يدخل عليها أحد"}{point.lastSeenAt ? ` · ${formatDateTime(point.lastSeenAt)}` : ""}</small>
          </button>
        ))}
      </div>
      <div className="wizard-actions">
        <button className="ghost-button" type="button" disabled={pending} onClick={onNew}>جهاز جديد برقم جديد</button>
      </div>
    </div>
  );
}
