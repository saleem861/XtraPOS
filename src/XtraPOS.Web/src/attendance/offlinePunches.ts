import { AttendanceError, type AttendanceClient, type AttendancePeriod, type MyAttendance } from "../api/attendance";
import { isOn } from "./attendanceRules";

/** حركة سُحبت دون اتصال. time بساعة الهاتف، ويُرسل منها ما مضى فقط لأن ساعته غير موثوقة. */
interface OfflinePunch { action: "in" | "out"; key: string; time: number }
interface Saved { mine: MyAttendance; skew: number }

/** أكثر من هذا على الخادم = «تسجيل دون اتصال»: طلب ينتظر المسؤول. أقل منه تسجيل حي يحتاج البصمة. */
const OFFLINE_SECONDS = 121;
const OPEN_MS = 18 * 3600000;

function read<T>(key: string): T | null {
  try { return JSON.parse(localStorage.getItem(key) ?? "null") as T | null; } catch { return null; }
}
function write(key: string, value: unknown) {
  try {
    if (value === null) localStorage.removeItem(key);
    else localStorage.setItem(key, JSON.stringify(value));
  } catch { /* التخزين ممتلئ أو ممنوع */ }
}

/** ما يحتاجه «السماح بالتسجيل دون اتصال»: آخر حالة معروفة وطابور الحركات، لكل موظف على هذا الجهاز. */
export function offlinePunches(owner: string) {
  const [stateKey, queueKey] = [`xtrapos.attendance.state.${owner}`, `xtrapos.attendance.queue.${owner}`];
  const queue = () => read<OfflinePunch[]>(queueKey) ?? [];
  return {
    waiting: () => queue().length,
    remember(mine: MyAttendance, skew: number) {
      write(stateKey, isOn(mine.settings, "offline") ? { mine, skew } satisfies Saved : null);
    },
    /** آخر حالة معروفة لعرض البطاقة بلا اتصال. حضور قديم جداً لا يبقى جارياً. */
    recall(): Saved | null {
      const saved = read<Saved>(stateKey);
      if (!saved?.mine?.settings) return null;
      const now = Date.now() + saved.skew;
      const current = saved.mine.current && now - Date.parse(saved.mine.current.inAt) < OPEN_MS ? saved.mine.current : null;
      const sameDay = now - Date.parse(saved.mine.now) < OPEN_MS;
      return { ...saved, mine: { ...saved.mine, now: new Date(now).toISOString(), current, state: current ? "working" : saved.mine.state === "done" && sameDay ? "done" : "none" } };
    },
    /** يحفظ الحركة ويعيد حالة البطاقة كما ستكون بعد وصولها. */
    keep(mine: MyAttendance, punch: { action: "in" | "out"; key: string }, now: number): MyAttendance {
      write(queueKey, [...queue().filter((entry) => entry.key !== punch.key), { ...punch, time: Date.now() }]);
      const at = new Date(now).toISOString();
      if (punch.action === "in") {
        const current: AttendancePeriod = {
          id: punch.key, employeeId: "", employeeName: "", branchId: mine.branchId ?? "", branchName: "", workDate: mine.today, inAt: at, outAt: null, inSource: "Punch", outSource: null,
          originalIn: null, originalOut: null, needsReview: false, state: "Working", minutes: 0,
        };
        return { ...mine, now: at, state: "working", current, previous: null };
      }
      const ended = mine.current;
      return {
        ...mine, now: at, state: "done", current: null,
        finished: ended ? [...mine.finished, { ...ended, outAt: at, state: "Completed", minutes: Math.max(0, Math.round((now - Date.parse(ended.inAt)) / 60000)) }] : mine.finished,
      };
    },
    /** يرسل المحفوظ بالترتيب. حركة رفضها الخادم تُحذف ويُعاد سببها؛ وانقطاع جديد يبقي الباقي. */
    async send(client: AttendanceClient): Promise<string | null> {
      let refused: string | null = null;
      for (const punch of queue()) {
        try {
          await client.punch({ action: punch.action, key: punch.key, agoSeconds: Math.max(OFFLINE_SECONDS, Math.round((Date.now() - punch.time) / 1000)) });
        } catch (failure) {
          if (!(failure instanceof AttendanceError) || failure.status === 0 || failure.status === 401 || failure.status >= 500) throw failure;
          refused = failure.message;
        }
        write(queueKey, queue().filter((entry) => entry.key !== punch.key));
      }
      if (!queue().length) write(queueKey, null);
      return refused;
    },
  };
}
export type OfflinePunches = ReturnType<typeof offlinePunches>;
