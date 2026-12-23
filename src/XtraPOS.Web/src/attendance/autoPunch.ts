import { createAttendanceClient, type MyAttendance } from "../api/attendance";
import type { DeviceSession } from "../types/setup";
import { isOn } from "./attendanceRules";
import { proofSteps } from "./punchProof";

/** بعد انصراف قريب لا يُسجَّل حضور تلقائي لمجرد فتح التطبيق. */
const REST_MS = 6 * 3600000;
const LOGOUT_MS = 3000;

/** «تسجيل الحضور تلقائياً عند دخول التطبيق». */
export function shouldEnter(mine: MyAttendance): boolean {
  const now = Date.parse(mine.now);
  return mine.enabled && isOn(mine.settings, "autoIn") && mine.state === "none" && !mine.previous && !proofSteps(mine, "in").length
    && !mine.periods.some((period) => period.outAt && now - Date.parse(period.outAt) < REST_MS);
}

let leaving: string | null = null;

/** تُحفظ الحالة هنا حتى لا يُسأل الخادم عند كل خروج. */
export function rememberLeaving(session: DeviceSession, mine: MyAttendance) {
  leaving = mine.enabled && isOn(mine.settings, "autoOut") && mine.current ? session.deviceId : null;
}

/** «تسجيل الانصراف تلقائياً عند الخروج الصريح». لا يؤخر الخروج ولا يمنعه. */
export async function leaveOnLogout(session: DeviceSession): Promise<void> {
  if (leaving !== session.deviceId) return;
  leaving = null;
  const punch = createAttendanceClient(session).punch({ action: "out", key: crypto.randomUUID(), auto: true }).then(() => undefined, () => undefined);
  await Promise.race([punch, new Promise<void>((resolve) => { setTimeout(resolve, LOGOUT_MS); })]);
}
