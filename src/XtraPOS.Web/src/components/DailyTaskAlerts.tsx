import { BellRing } from "lucide-react";
import { useEffect, useState } from "react";
import type { DailyTasksClient, LeadAlerts, MyTasks } from "../api/dailyTasks";
import { clock12 } from "../attendance/attendanceRules";
import { remindersOf, tasksWord } from "../dailyTasks/taskRules";
import { inBackground } from "./waitingActivity";

const ALERTS_MS = 5 * 60_000;

/** ساعة الخادم تمشي بين تحديث وآخر: ساعة الجهاز قد تكون خاطئة، وفرقها عن لحظة الوصول صحيح. */
function useServerNow(now: string): number {
  const [passed, setPassed] = useState({ of: now, ms: 0 });
  useEffect(() => {
    const start = Date.now();
    const timer = window.setInterval(() => setPassed({ of: now, ms: Date.now() - start }), 30_000);
    return () => window.clearInterval(timer);
  }, [now]);
  return Date.parse(now) + (passed.of === now ? passed.ms : 0);
}

/**
 * تنبيه داخل البرنامج، أعلى الواجهة. «حسناً» يخفيه حتى يتغير سببه، أو تمضي مدة التكرار والسبب قائم.
 * لا صوت ولا إشعار خارج البرنامج.
 */
function AlertBar({ id, signature, again, now, lines, action, onOpen }: { id: string; signature: string; again: number; now: number; lines: string[]; action: string; onOpen: () => void }) {
  const key = `xtrapos.tasks.alert.${id}`;
  const [closed, setClosed] = useState<{ signature: string; at: number } | null>(() => {
    try { return JSON.parse(localStorage.getItem(key) ?? "null"); } catch { return null; }
  });
  if (!lines.length || (closed?.signature === signature && (again <= 0 || now - closed.at < again * 60_000))) return null;
  const close = () => {
    const next = { signature, at: now };
    setClosed(next);
    try { localStorage.setItem(key, JSON.stringify(next)); } catch { /* التخزين ممنوع: يبقى مخفياً حتى إعادة الفتح */ }
  };
  return (
    <div className="daily-alert" role="status">
      <BellRing aria-hidden="true" />
      <div className="daily-alert-text">{lines.map((line) => <span key={line}>{line}</span>)}</div>
      <div className="daily-alert-actions">
        <button type="button" className="primary-button" onClick={onOpen}>{action}</button>
        <button type="button" className="ghost-button" onClick={close}>حسناً</button>
      </div>
    </div>
  );
}

/** تذكير الموظف: ما اقترب موعده، وما فات، وما أُعيد للتصحيح. سطر لكل نوع مهما كثرت المهام. */
export function TaskReminderBar({ mine, owner, onOpen }: { mine: MyTasks; owner: string; onOpen: () => void }) {
  const now = useServerNow(mine.now);
  const { soon, late, returned } = remindersOf(mine, now);
  const line = (label: string, tasks: typeof soon, time = false) => (tasks.length
    ? [`${label} ${tasksWord(tasks.length)}: «${tasks[0].title}»${time && tasks[0].dueAt ? ` ${clock12(tasks[0].dueAt, mine.timeZone)}` : ""}${tasks.length > 1 ? " وغيرها" : ""}`] : []);
  const lines = [...line("أُعيدت للتصحيح", returned), ...line("فات موعد", late), ...line("اقترب موعد", soon, true)];
  if (mine.shift) lines.unshift(`${mine.shift.by} طلب تصحيح ورديتك: ${mine.shift.note ?? ""}`);
  return (
    <AlertBar id={`mine.${owner}`} now={now} again={mine.again ?? 0} lines={lines} action="فتح مهامي" onOpen={onOpen}
      signature={[mine.shift?.day ?? "", ...[...returned, ...late, ...soon].map((task) => task.id)].join("|")} />
  );
}

/** ما يحتاج المسؤول الآن. خادم قديم أو وحدة مطفأة: لا شيء. */
export function useLeadAlerts(client: DailyTasksClient, enabled: boolean): LeadAlerts | null {
  const [alerts, setAlerts] = useState<LeadAlerts | null>(null);
  useEffect(() => {
    if (!enabled) return;
    let active = true;
    const load = () => {
      if (document.visibilityState !== "visible") return;
      inBackground(() => client.alerts()).then((next) => { if (active) setAlerts(next?.enabled ? next : null); }, () => undefined);
    };
    load();
    const timer = window.setInterval(load, ALERTS_MS);
    document.addEventListener("visibilitychange", load);
    return () => { active = false; window.clearInterval(timer); document.removeEventListener("visibilitychange", load); };
  }, [client, enabled]);
  return enabled ? alerts : null;
}

export function LeadAlertBar({ alerts, owner, onOpen }: { alerts: LeadAlerts; owner: string; onOpen: () => void }) {
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    const timer = window.setInterval(() => setNow(Date.now()), 60_000);
    return () => window.clearInterval(timer);
  }, []);
  const lines = [
    ...(alerts.waiting ? [`بانتظار اعتمادك: ${tasksWord(alerts.waiting)}`] : []),
    ...(alerts.late.length ? [`متأخرة ${tasksWord(alerts.late.length)}: «${alerts.late[0].title}» عند ${alerts.late[0].name}${alerts.late.length > 1 ? " وغيرها" : ""}`] : []),
    ...(alerts.absent.length ? [`لم يحضروا ولهم مهام اليوم: ${alerts.absent.join("، ")}`] : []),
  ];
  return (
    <AlertBar id={`lead.${owner}`} now={now} again={alerts.again} lines={lines} action="فتح المتابعة" onOpen={onOpen}
      signature={[alerts.waiting, ...alerts.late.map((task) => task.id), ...alerts.absent].join("|")} />
  );
}
