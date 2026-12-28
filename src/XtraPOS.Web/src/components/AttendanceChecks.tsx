import QRCode from "qrcode";
import { TriangleAlert } from "lucide-react";
import { useEffect, useState } from "react";
import type { AttendanceAlerts, AttendanceCheck, AttendanceClient, SettingValues } from "../api/attendance";
import { formatDistance } from "../api/branchLocations";
import { CHECK_TEXT, checkText, clock, isOn } from "../attendance/attendanceRules";
import { AttendanceImage, Dialog } from "./AttendanceDialogs";
import type { AttendanceColumn } from "./AttendanceTable";
import "./attendance.css";
import { inBackground } from "./waitingActivity";

/** عمود «التحقق»: لا يظهر إلا إن جُمع شيء. النقر يعرض تفاصيل الحضور والانصراف. */
export function checkColumn<T>(checksOf: (row: T) => AttendanceCheck[], onOpen: (checks: AttendanceCheck[]) => void): AttendanceColumn<T> {
  const text = (row: T) => checkText(checksOf(row));
  return {
    title: "التحقق",
    text,
    render: (row) => {
      const checks = checksOf(row);
      if (!checks.length) return "—";
      return (
        <button type="button" className={`cash-errors-link${checks.some((check) => check.outside) ? " attendance-outside" : ""}`} onClick={(event) => { event.stopPropagation(); onOpen(checks); }}>{text(row)}</button>
      );
    },
  };
}

export function AttendanceCheckDialog({ checks, zone, client, onClose }: { checks: AttendanceCheck[]; zone: string; client: AttendanceClient; onClose: () => void }) {
  return (
    <Dialog title="تفاصيل التحقق" onCancel={onClose}>
      {[...checks].sort((a, b) => a.at.localeCompare(b.at)).map((check) => (
        <section key={check.id} className="attendance-check">
          <h3>{check.side === "In" ? "الحضور" : "الانصراف"} {clock(check.at, zone)}</h3>
          <dl className="attendance-review">
            <div className="is-wide"><dt>تم التحقق بـ</dt><dd>{check.methods ? check.methods.split(",").map((method) => CHECK_TEXT[method] ?? method).join("، ") : "لا شيء"}</dd></div>
            {check.distance !== null ? <div className="is-wide"><dt>المكان</dt><dd className={check.outside ? "attendance-outside" : undefined}>{check.outside ? "خارج الفرع" : "داخل نطاق الفرع"} ({formatDistance(check.distance)})</dd></div> : null}
            {check.deviceInfo ? <div><dt>الجهاز</dt><dd>{check.deviceInfo}</dd></div> : null}
            {check.address ? <div><dt>عنوان الشبكة</dt><dd dir="ltr">{check.address}</dd></div> : null}
          </dl>
          {check.hasPhoto ? <AttendanceImage load={() => client.photo(check.id)} alt="صورة التسجيل" /> : null}
        </section>
      ))}
      <div className="attendance-dialog-actions"><button type="button" className="ghost-button" onClick={onClose}>إغلاق</button></div>
    </Dialog>
  );
}

/** «رمز الفرع»: يُعرض على شاشة في الفرع ويتغير وحده، فلا تنفع صورة قديمة له. */
export function BranchCodeDialog({ client, branches, initialBranch, onClose }: { client: AttendanceClient; branches: { id: string; name: string }[]; initialBranch: string; onClose: () => void }) {
  const [branchId, setBranchId] = useState(branches.some((branch) => branch.id === initialBranch) ? initialBranch : branches[0]?.id ?? "");
  const [image, setImage] = useState("");
  const [error, setError] = useState("");

  useEffect(() => {
    let timer = 0;
    let active = true;
    setImage("");
    async function next() {
      let seconds = 5;
      try {
        const { code, expiresIn } = await client.branchCode(branchId);
        const url = await QRCode.toDataURL(code, { width: 640, margin: 2 });
        if (!active) return;
        setImage(url);
        setError("");
        seconds = expiresIn;
      } catch (failure) {
        if (!active) return;
        setImage("");
        setError(failure instanceof Error ? failure.message : "تعذر تحميل الرمز.");
      }
      timer = window.setTimeout(() => void next(), Math.max(1, seconds) * 1000);
    }
    if (branchId) void next();
    // تبقى الشاشة مضاءة ما دام الرمز معروضاً.
    const wake = (navigator as Navigator & { wakeLock?: { request: (type: "screen") => Promise<{ release: () => Promise<void> }> } }).wakeLock?.request("screen").catch(() => null);
    return () => { active = false; window.clearTimeout(timer); void wake?.then((lock) => lock?.release()); };
  }, [client, branchId]);

  return (
    <Dialog title="رمز الدوام في الفرع" onCancel={onClose}>
      {branches.length > 1 ? (
        <div className="attendance-fields"><label className="is-wide">الفرع
          <select value={branchId} onChange={(event) => setBranchId(event.target.value)}>{branches.map((branch) => <option key={branch.id} value={branch.id}>{branch.name}</option>)}</select>
        </label></div>
      ) : null}
      <div className="attendance-code">{image ? <img src={image} alt="رمز QR للدوام" /> : <p className="attendance-hint">{error || "جاري تحميل الرمز…"}</p>}</div>
      <p className="attendance-hint">اترك هذه النافذة مفتوحة على شاشة في الفرع. الرمز يتغير كل 20 ثانية، ويمسحه الموظف من بطاقة «دوامي».</p>
      <div className="attendance-dialog-actions"><button type="button" className="ghost-button" onClick={onClose}>إغلاق</button></div>
    </Dialog>
  );
}

const ALERT_KEYS = ["requestAlert", "outsideAlert", "longAlert", "lateAlert", "earlyAlert", "absentAlert", "forgetAlert", "dailySummary"];
export const alertsOn = (settings: SettingValues | undefined) => !!settings && ALERT_KEYS.some((key) => isOn(settings, key));

const REFRESH_MS = 5 * 60000;

/** تنبيهات «إدارة الدوام». لا شيء عند إطفائها أو على خادم أقدم. */
export function useAttendanceAlerts(client: AttendanceClient, enabled: boolean, stamp: unknown = 0): AttendanceAlerts | null {
  const [alerts, setAlerts] = useState<AttendanceAlerts | null>(null);
  useEffect(() => {
    if (!enabled) { setAlerts(null); return; }
    let active = true;
    const load = () => {
      if (document.visibilityState !== "visible") return;
      inBackground(() => client.alerts()).then((next) => { if (active && Array.isArray(next?.alerts)) setAlerts(next); }, () => undefined);
    };
    load();
    const timer = window.setInterval(load, REFRESH_MS);
    document.addEventListener("visibilitychange", load);
    return () => { active = false; window.clearInterval(timer); document.removeEventListener("visibilitychange", load); };
  }, [client, enabled, stamp]);
  return alerts;
}

const NAMES = 6;

export function AttendanceAlertList({ alerts }: { alerts: AttendanceAlerts | null }) {
  if (!alerts || (!alerts.alerts.length && !alerts.summary)) return null;
  const { summary } = alerts;
  return (
    <section className="attendance-alerts" aria-label="تنبيهات الدوام">
      {summary ? <p><strong>ملخص اليوم:</strong> حضر {summary.present}، على رأس العمل {summary.working}، أنهوا {summary.finished}{summary.pending ? `، طلبات تنتظر ${summary.pending}` : ""}.</p> : null}
      {alerts.alerts.length ? (
        <ul>{alerts.alerts.map((alert) => (
          <li key={alert.key}><TriangleAlert aria-hidden="true" /><span><strong>{alert.label} ({alert.count})</strong> {alert.names.slice(0, NAMES).join("، ")}{alert.names.length > NAMES ? ` و${alert.names.length - NAMES} غيرهم` : ""}</span></li>
        ))}</ul>
      ) : null}
    </section>
  );
}
