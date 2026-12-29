import { X } from "lucide-react";
import { useEffect, useSyncExternalStore } from "react";
import { createPortal } from "react-dom";
import { clearPunchNotification, closePunch, punchRequested, subscribePunch } from "../attendance/punchNow";
import type { DeviceSession } from "../types/setup";
import { ATTENDANCE_CHANGED, AttendanceCard, useMyAttendance } from "./AttendanceCard";

const DONE_MS = 4000;

/** فوق أي شاشة مفتوحة: تأكيد الحضور بالبصمة بعد الضغط على إشعار الجوال، ثم العودة إلى ما كان مفتوحاً. */
export function PunchNowSheet({ session, userId }: { session: DeviceSession; userId: string }) {
  return useSyncExternalStore(subscribePunch, punchRequested) ? <Sheet session={session} userId={userId} /> : null;
}

function Sheet({ session, userId }: { session: DeviceSession; userId: string }) {
  const attendance = useMyAttendance(session, userId);
  const { mine } = attendance;
  const present = mine?.state === "working";
  const nothing = mine !== null && (!mine.enabled || mine.state === "done");
  useEffect(() => {
    if (!present) return;
    clearPunchNotification();
    window.dispatchEvent(new Event(ATTENDANCE_CHANGED));
    const timer = window.setTimeout(closePunch, DONE_MS);
    return () => window.clearTimeout(timer);
  }, [present]);
  useEffect(() => { if (nothing) closePunch(); }, [nothing]);
  return createPortal(
    <div className="modal-backdrop attendance-backdrop punch-now" role="presentation">
      <section className="punch-now-sheet" role="dialog" aria-modal="true" aria-label="تسجيل الحضور" dir="rtl">
        <button type="button" className="punch-now-close" aria-label="إغلاق" onClick={closePunch}><X aria-hidden="true" /></button>
        {mine || attendance.error ? <AttendanceCard attendance={attendance} direct onLog={closePunch} /> : <p role="status">جاري التحميل…</p>}
      </section>
    </div>,
    document.body,
  );
}
