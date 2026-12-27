import { useId, useState } from "react";
import { JaafarError, type JaafarCommand, type JaafarProof, type jaafarApi } from "../api/jaafar";
import { confirmFingerprint } from "../attendance/punchFingerprint";
import { formatDateTime } from "../dateFormat";
import type { DeviceSession } from "../types/setup";

type Action = "confirm" | "cancel" | "undo";

const statusText: Record<JaafarCommand["status"], string> = {
  Pending: "بانتظار موافقتك",
  Running: "قيد التنفيذ",
  Undoing: "قيد التراجع",
  Done: "نُفّذ",
  Failed: "لم يُنفَّذ",
  Cancelled: "أُلغي",
  Undone: "تراجعت عنه",
  Expired: "انتهت البطاقة، مضى عليها يوم",
  Unknown: "انقطع التنفيذ، راجع الشاشة قبل أن تعيده",
};

/**
 * بطاقة أمر: قبل وبعد، ثم موافقة أو إلغاء، ثم تراجع. أوامر المال تطلب بصمة الهاتف،
 * وكلمة المرور على جهاز لم تُفعَّل عليه البصمة أو إذا لم تُقرأ.
 */
export function JaafarCard({ api, session, command, onChange, dated = false, staff = false }: {
  api: ReturnType<typeof jaafarApi>;
  session: DeviceSession;
  command: JaafarCommand;
  onChange: (command: JaafarCommand) => void;
  dated?: boolean;
  /** صاحب الشاشة موظف: بطاقته طلب يوافق عليه المدير، وله أن يلغيه فقط. */
  staff?: boolean;
}) {
  const [working, setWorking] = useState(false);
  const [asking, setAsking] = useState<Action | null>(null);
  const [password, setPassword] = useState("");
  const [problem, setProblem] = useState("");
  const passwordId = useId();

  async function send(action: Action, proof?: JaafarProof) {
    const decision = await api.decide(command.id, action, proof);
    setAsking(null);
    setPassword("");
    setProblem(decision.ok ? "" : decision.message);
    onChange(decision.command);
  }

  async function run(work: () => Promise<void>) {
    if (working) return;
    setWorking(true);
    setProblem("");
    try {
      await work();
    } catch (caught) {
      setProblem(caught instanceof JaafarError ? caught.message : "تعذر الاتصال بجعفر.");
    } finally {
      setWorking(false);
    }
  }

  const decide = (action: Action) => void run(async () => {
    if (!command.needsProof || action === "cancel") return send(action);
    const options = await api.proof();
    // بلا بصمة مفعّلة لا تُفعَّل من هنا: كلمة المرور هي الإثبات.
    const passkey = options.enabled ? await confirmFingerprint(session, options).catch(() => undefined) : undefined;
    if (passkey) return send(action, { passkey });
    setAsking(action);
    if (options.enabled) setProblem("لم تُقرأ البصمة. أكّد بكلمة مرورك.");
  });

  const result = command.result && command.status !== "Pending" && command.result !== problem ? command.result : "";

  return (
    <section className={`jaafar-card is-${command.status.toLowerCase()}`} aria-label={command.title}>
      <header>
        <strong>{command.title}</strong>
        <span className="jaafar-card-status">{staff && command.status === "Pending" ? "بانتظار موافقة المدير" : staff && command.status === "Undone" ? "تراجع عنه المدير" : statusText[command.status]}</span>
      </header>
      {!staff && command.requestedBy ? <p className="jaafar-card-from">طلب من {command.requestedBy}</p> : null}
      <dl>
        {command.rows.map((row, index) => (
          <div key={index}>
            <dt>{row.label}</dt>
            <dd>
              {row.before === null ? null : <><del>{row.before}</del><span aria-hidden="true">←</span></>}
              <ins>{row.after}</ins>
            </dd>
          </div>
        ))}
      </dl>
      {command.note && command.status === "Pending" ? <p className="jaafar-card-note">{command.note}</p> : null}
      {result ? <p className="jaafar-card-result">{result}</p> : null}
      {dated ? <time dateTime={command.createdAt}>{formatDateTime(command.createdAt)}</time> : null}
      {problem ? <p className="form-error" role="alert">{problem}</p> : null}

      {asking ? (
        <form className="jaafar-card-proof" onSubmit={(event) => { event.preventDefault(); void run(() => send(asking, { password })); }}>
          <label htmlFor={passwordId}>هذا أمر مال، أكّده بكلمة مرورك</label>
          <input id={passwordId} type="password" dir="ltr" autoComplete="current-password" autoFocus value={password} onChange={(event) => setPassword(event.target.value)} />
          <div className="jaafar-card-actions">
            <button type="submit" className="primary-button" disabled={working || password === ""}>{asking === "undo" ? "أكّد التراجع" : "أكّد التنفيذ"}</button>
            <button type="button" className="ghost-button" disabled={working} onClick={() => { setAsking(null); setPassword(""); setProblem(""); }}>رجوع</button>
          </div>
        </form>
      ) : staff ? (
        command.status === "Pending" ? (
          <div className="jaafar-card-actions">
            <button type="button" className="ghost-button" disabled={working} onClick={() => decide("cancel")}>إلغاء الطلب</button>
          </div>
        ) : null
      ) : command.status === "Pending" ? (
        <div className="jaafar-card-actions">
          <button type="button" className="primary-button" disabled={working} onClick={() => decide("confirm")}>{working ? "لحظة…" : "موافق"}</button>
          <button type="button" className="ghost-button" disabled={working} onClick={() => decide("cancel")}>{command.requestedBy ? "رفض" : "إلغاء"}</button>
        </div>
      ) : command.canUndo ? (
        <div className="jaafar-card-actions">
          <button type="button" className="ghost-button" disabled={working} onClick={() => decide("undo")}>{working ? "لحظة…" : "تراجع"}</button>
        </div>
      ) : null}
    </section>
  );
}
