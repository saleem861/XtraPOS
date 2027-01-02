import { ArrowUp, Brain, ClipboardList, History, List, Plus, Settings, Trash2 } from "lucide-react";
import { Fragment, useCallback, useEffect, useMemo, useRef, useState } from "react";
import { jaafarApi, JaafarError, type JaafarCommand, type JaafarConversation, type JaafarMemory, type JaafarMessage, type JaafarSpending, type JaafarStatus } from "../api/jaafar";
import { isPhoneUi } from "../centralHost/mobile";
import { displayIsoDate, formatDateTime } from "../dateFormat";
import type { DeviceSession } from "../types/setup";
import { JaafarCard } from "./JaafarCard";
import { JaafarPlanView } from "./JaafarPlanView";
import { JaafarStaffSettings } from "./JaafarStaffSettings";
import { ScreenHeader } from "./ScreenHeader";
import "./jaafarScreen.css";
import { inBackground } from "./waitingActivity";
import { WaitingText } from "./Waiting";

type View = "chat" | "list" | "memory" | "log" | "plan" | "settings";

const MAX_MESSAGE = 4000;
/** أخطاء اتصال متتالية يتحملها الانتظار قبل أن يتوقف (الجواب نفسه يكمل على الخادم). */
const MAX_POLL_FAILURES = 8;

const examples = [
  "كيف كانت مبيعات اليوم في كل فرع؟",
  "أي طلبات موازنة من أمس لسا ما انتقلت؟",
  "مين أكثر موظف عنده أخطاء جرار هذا الشهر؟",
  "بدي أغيّر سعر صنف",
];

const staffExamples = ["كم باع فرعنا اليوم؟", "قديش سعر صنف وكم باقي منه عنا؟", "شو أكثر أصناف انباعت هذا الأسبوع؟", "شو مهامي اليوم؟"];

export function spendingText(spending: JaafarSpending): string {
  return `استهلاك الشهر: $${spending.spentUsd.toFixed(2)} من $${spending.capUsd}`;
}

function staffBalance(status: JaafarStatus): string {
  const { spentUsd, capUsd } = status.spending;
  return `رصيدك هذا الشهر: صرفت $${spentUsd.toFixed(2)} من $${capUsd}${status.endsOn ? `، ومدتك لغاية ${displayIsoDate(status.endsOn)}` : ""}`;
}

/**
 * «جعفر»: محادثة مدير النظام مع بيانات محلاته (قرار المالك 27 ديسمبر 2026).
 * والموظف الذي سمح له المدير يسأل عن فرعه ضمن رصيد ومدة، وأوامره طلبات يوافق عليها المدير.
 * الجواب يُحضَّر على الخادم وتسأل عنه الشاشة، فإغلاقها أو انقطاع الشبكة لا يضيّعه.
 */
export function JaafarScreen({ session, onBack, pollMs = 1500 }: { session: DeviceSession; onBack: () => void; pollMs?: number }) {
  const api = useMemo(() => jaafarApi(session), [session]);
  const [view, setView] = useState<View>("chat");
  const [status, setStatus] = useState<JaafarStatus | null>(null);
  const [conversations, setConversations] = useState<JaafarConversation[]>([]);
  const [conversationId, setConversationId] = useState<string | null>(null);
  const [messages, setMessages] = useState<JaafarMessage[]>([]);
  const [commands, setCommands] = useState<JaafarCommand[]>([]);
  const [log, setLog] = useState<JaafarCommand[] | null>(null);
  const [memories, setMemories] = useState<JaafarMemory[] | null>(null);
  const [draft, setDraft] = useState("");
  const [turn, setTurn] = useState<{ id: string; conversationId: string } | null>(null);
  const [step, setStep] = useState("");
  const [sending, setSending] = useState(false);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState("");
  const endRef = useRef<HTMLDivElement>(null);
  // المحادثة الظاهرة الآن: جواب يصل بعد فتح غيرها لا يُضاف إليها.
  const shown = useRef<string | null>(null);

  const busy = sending || turn !== null;
  const staff = status?.staff === true;
  const stopped = staff ? !!status.blocked : status?.spending.level === "stopped";
  const answering = turn !== null && turn.conversationId === conversationId;
  const unanswered = !busy && !loading && conversationId !== null && messages.at(-1)?.author === "user";

  const report = useCallback((caught: unknown) => setError(caught instanceof Error ? caught.message : "تعذر الاتصال بجعفر."), []);

  const refresh = useCallback(async () => {
    const [nextStatus, nextConversations] = await Promise.all([api.status(), api.conversations()]);
    setStatus(nextStatus);
    setConversations(nextConversations);
    return { status: nextStatus, conversations: nextConversations };
  }, [api]);

  const open = useCallback(async (id: string | null) => {
    shown.current = id;
    setConversationId(id);
    setMessages([]);
    setCommands([]);
    setError("");
    setView("chat");
    if (id === null) return;
    setLoading(true);
    try {
      const loaded = await api.messages(id);
      if (shown.current === id) {
        setMessages(loaded.messages);
        setCommands(loaded.commands);
      }
    } catch (caught) {
      if (shown.current === id) report(caught);
    } finally {
      setLoading(false);
    }
  }, [api, report]);

  useEffect(() => {
    let active = true;
    void refresh()
      .then(async (loaded) => {
        if (!active) return;
        const running = loaded.status.running;
        if (running) setTurn({ id: running.turnId, conversationId: running.conversationId });
        await open(running?.conversationId ?? loaded.conversations[0]?.id ?? null);
      })
      .catch((caught) => { if (active) report(caught); })
      .finally(() => { if (active) setLoading(false); });
    return () => { active = false; };
  }, [open, refresh, report]);

  useEffect(() => {
    if (!turn) return;
    let active = true;
    let timer = 0;
    let failures = 0;
    const finish = (message: string) => {
      setTurn(null);
      setStep("");
      if (message && shown.current === turn.conversationId) setError(message);
      void refresh().catch(() => undefined);
    };
    const poll = async () => {
      try {
        const answer = await inBackground(() => api.turn(turn.id));
        if (!active) return;
        failures = 0;
        if (answer.done) {
          const reply = answer.message;
          if (reply && shown.current === turn.conversationId) {
            setMessages((current) => current.some((item) => item.id === reply.id) ? current : [...current, reply]);
            // بطاقة جديدة قد تحل محل سابقة على الهدف نفسه: تُقرأ البطاقات كلها من جديد.
            if (answer.commands.length > 0) setCommands((await api.messages(turn.conversationId).catch(() => null))?.commands ?? answer.commands);
          }
          finish(answer.error ?? "");
          return;
        }
        setStep(answer.step);
      } catch (caught) {
        if (!active) return;
        failures += 1;
        const gone = caught instanceof JaafarError && caught.status === 404;
        if (gone || failures >= MAX_POLL_FAILURES) {
          // أُعيد تشغيل الخادم أو انقطعت الشبكة: ربما حُفظ الجواب، فتُقرأ المحادثة من جديد.
          if (shown.current === turn.conversationId) await open(turn.conversationId);
          if (active) finish(gone ? "" : (caught as Error).message);
          return;
        }
      }
      timer = window.setTimeout(() => void poll(), pollMs);
    };
    timer = window.setTimeout(() => void poll(), pollMs);
    return () => {
      active = false;
      window.clearTimeout(timer);
    };
  }, [api, open, pollMs, refresh, turn]);

  useEffect(() => {
    if (view === "chat" && messages.length > 0) endRef.current?.scrollIntoView?.({ block: "end" });
  }, [answering, messages, view]);

  async function send(retry = false) {
    const text = draft.trim();
    if (busy || (!retry && text === "")) return;
    setSending(true);
    setError("");
    try {
      const started = retry ? await api.retry(conversationId!) : await api.send(conversationId, text);
      if (!retry) {
        setMessages((current) => [...current, { id: -Date.now(), author: "user", body: text, createdAt: new Date().toISOString() }]);
        setDraft("");
      }
      shown.current = started.conversationId;
      setConversationId(started.conversationId);
      setStep("أفكر…");
      setTurn({ id: started.turnId, conversationId: started.conversationId });
    } catch (caught) {
      report(caught);
    } finally {
      setSending(false);
    }
  }

  async function removeConversation(conversation: JaafarConversation) {
    if (!window.confirm(`حذف محادثة «${conversation.title}»؟`)) return;
    try {
      await api.deleteConversation(conversation.id);
      setConversations((current) => current.filter((item) => item.id !== conversation.id));
      if (conversation.id === conversationId) {
        const stay = view;
        await open(null);
        setView(stay);
      }
    } catch (caught) {
      report(caught);
    }
  }

  function show(next: View) {
    setError("");
    setView((current) => current === next ? "chat" : next);
    if (next === "log") {
      setLog(null);
      api.commandLog().then(setLog).catch(report);
    }
    if (next === "memory") {
      setMemories(null);
      api.memories().then(setMemories).catch(report);
    }
  }

  function changed(command: JaafarCommand) {
    const swap = (current: JaafarCommand[]) => current.map((item) => item.id === command.id ? command : item);
    setCommands(swap);
    setLog((current) => current && swap(current));
    // طلب موظف قُرِّر فيه: يقل عدد ما ينتظر.
    if (command.requestedBy && !staff) void api.status().then(setStatus).catch(() => undefined);
  }

  async function removeMemory(memory: JaafarMemory) {
    try {
      await api.deleteMemory(memory.id);
      setMemories((current) => current?.filter((item) => item.id !== memory.id) ?? null);
    } catch (caught) {
      report(caught);
    }
  }

  const list = (
    <ul className="jaafar-list">
      {conversations.map((conversation) => (
        <li key={conversation.id} className={conversation.id === conversationId ? "is-open" : undefined}>
          <button type="button" className="jaafar-list-open" onClick={() => void open(conversation.id)}>
            <strong>{conversation.title}</strong>
            <small>{formatDateTime(conversation.updatedAt)}</small>
          </button>
          <button type="button" className="jaafar-icon" aria-label={`حذف محادثة ${conversation.title}`} onClick={() => void removeConversation(conversation)}><Trash2 aria-hidden="true" /></button>
        </li>
      ))}
      {conversations.length === 0 ? <li className="jaafar-empty">لا توجد محادثات بعد.</li> : null}
    </ul>
  );

  return (
    <section className="card settings-screen jaafar-screen">
      <ScreenHeader title="جعفر" context={session.branchName} onBack={onBack} />

      <nav className="jaafar-bar" aria-label="جعفر">
        <button type="button" className="jaafar-tool jaafar-only-narrow" aria-pressed={view === "list"} onClick={() => show("list")}><List aria-hidden="true" /><span>المحادثات</span></button>
        <button type="button" className="jaafar-tool" onClick={() => void open(null)}><Plus aria-hidden="true" /><span>محادثة جديدة</span></button>
        {status?.plan ? (
          <button type="button" className="jaafar-tool" aria-pressed={view === "plan"} onClick={() => show("plan")}><ClipboardList aria-hidden="true" /><span>خطة الشراء</span></button>
        ) : null}
        <button type="button" className="jaafar-tool" aria-pressed={view === "memory"} onClick={() => show("memory")}><Brain aria-hidden="true" /><span>الذاكرة</span></button>
        {staff && !status.canCommand ? null : (
          <button type="button" className="jaafar-tool" aria-pressed={view === "log"} onClick={() => show("log")}><History aria-hidden="true" /><span>{staff ? "طلباتي" : "السجل"}</span></button>
        )}
        {staff ? null : (
          <button type="button" className="jaafar-tool" aria-pressed={view === "settings"} onClick={() => show("settings")}><Settings aria-hidden="true" /><span>الإعدادات</span></button>
        )}
      </nav>

      <div className="jaafar-body">
        <aside className="jaafar-side" aria-label="المحادثات">{list}</aside>

        <div className="jaafar-main">
          {staff ? <p className={stopped ? "form-notice" : "jaafar-hint"}>{status.blocked ?? staffBalance(status)}</p> : null}
          {status && status.waiting > 0 && view !== "log" ? (
            <button type="button" className="jaafar-waiting" onClick={() => show("log")}>{status.waiting === 1 ? "طلب موظف ينتظر موافقتك" : `طلبات موظفين تنتظر موافقتك: ${status.waiting}`}</button>
          ) : null}
          {status && !staff && !status.configured ? <p className="form-notice">اضبط مفتاح Claude أولاً من «الإعدادات».</p> : null}
          {status && !staff && status.spending.level !== "ok" ? (
            <p className={stopped ? "form-error" : "form-notice"}>
              {spendingText(status.spending)}. {stopped ? "توقف جعفر حتى ترفع السقف من «الإعدادات» أو يبدأ شهر جديد." : "اقترب من السقف."}
            </p>
          ) : null}

          {view === "list" ? list : null}

          {view === "memory" ? (
            <div className="jaafar-panel">
              <h2>ما يتذكره جعفر</h2>
              <p className="jaafar-hint">قل له في المحادثة «تذكّر…» فيحفظ المعلومة هنا. لا يحفظ شيئاً دون أن تطلب.</p>
              {memories === null ? (error ? null : <WaitingText className="jaafar-hint">جاري القراءة…</WaitingText>) : (
                <ul className="jaafar-list">
                  {memories.map((memory) => (
                    <li key={memory.id}>
                      <span className="jaafar-memory">{memory.body}</span>
                      <button type="button" className="jaafar-icon" aria-label={`مسح ${memory.body}`} onClick={() => void removeMemory(memory)}><Trash2 aria-hidden="true" /></button>
                    </li>
                  ))}
                  {memories.length === 0 ? <li className="jaafar-empty">الذاكرة فارغة.</li> : null}
                </ul>
              )}
            </div>
          ) : null}

          {view === "log" ? (
            <div className="jaafar-panel">
              <h2>{staff ? "طلباتي" : "سجل الأوامر"}</h2>
              {log === null ? (error ? null : <WaitingText className="jaafar-hint">جاري القراءة…</WaitingText>) : null}
              {log?.map((command) => <JaafarCard key={command.id} api={api} session={session} command={command} onChange={changed} staff={staff} dated />)}
              {log?.length === 0 ? <p className="jaafar-hint">{staff ? "لا طلبات بعد. اطلب من جعفر تعديلاً، فيصل للمدير ليوافق عليه." : "لا أوامر بعد. اطلب من جعفر تعديلاً، فيعرض عليك بطاقة قبل وبعد لتوافق عليها."}</p> : null}
            </div>
          ) : null}

          {view === "plan" ? <JaafarPlanView api={api} /> : null}

          {view === "settings" && status && !staff ? <JaafarSettings api={api} status={status} onSaved={setStatus} /> : null}

          {view === "chat" ? (
            <div className="jaafar-messages" aria-live="polite">
              {messages.length === 0 && !loading && !answering && status ? (
                <div className="jaafar-welcome">
                  <strong>أهلاً، أنا جعفر</strong>
                  <p>{!staff ? "اسألني عن المحلات والموظفين والمبيعات، أو اطلب تعديلاً وأنت توافق عليه." : `اسألني عن ${status.fullData ? "المحلات والموظفين والمبيعات" : "فرعك ومهامك"}${status.canCommand ? "، أو اطلب تعديلاً والمدير يوافق عليه." : "."}`}</p>
                  {(staff && !status.fullData ? staffExamples : status.canCommand ? examples : examples.slice(0, -1)).map((example) => <button key={example} type="button" onClick={() => setDraft(example)}>{example}</button>)}
                </div>
              ) : null}
              {messages.map((message) => (
                <Fragment key={message.id}>
                  <article className={`jaafar-message is-${message.author}`}>
                    <p dir="auto">{message.body}</p>
                    <time dateTime={message.createdAt}>{formatDateTime(message.createdAt)}</time>
                  </article>
                  {commands.filter((command) => command.messageId === message.id).map((command) => (
                    <JaafarCard key={command.id} api={api} session={session} command={command} onChange={changed} staff={staff} />
                  ))}
                </Fragment>
              ))}
              {loading ? <WaitingText className="jaafar-step">جاري القراءة…</WaitingText> : null}
              {answering ? <p className="jaafar-step" role="status">{step}</p> : null}
              {unanswered && !stopped ? (
                <p className="jaafar-step">لم يصل جواب. <button type="button" className="jaafar-retry" onClick={() => void send(true)}>حاول مرة ثانية</button></p>
              ) : null}
            </div>
          ) : null}

          {error ? <p className="form-error" role="alert">{error}</p> : null}

          {view === "chat" ? (
            <form className="jaafar-composer" onSubmit={(event) => { event.preventDefault(); void send(); }}>
              <textarea
                aria-label="رسالتك لجعفر"
                placeholder="اكتب لجعفر…"
                dir="auto"
                rows={1}
                maxLength={MAX_MESSAGE}
                value={draft}
                onChange={(event) => setDraft(event.target.value)}
                onKeyDown={(event) => {
                  // الحاسوب: Enter يرسل و Shift+Enter سطر جديد. الموبايل: Enter سطر جديد والزر يرسل.
                  if (event.key === "Enter" && !event.shiftKey && !event.nativeEvent.isComposing && !isPhoneUi()) {
                    event.preventDefault();
                    void send();
                  }
                }}
              />
              <button type="submit" aria-label="إرسال" disabled={busy || loading || draft.trim() === "" || !status?.configured || stopped}><ArrowUp aria-hidden="true" /></button>
            </form>
          ) : null}
          <div ref={endRef} />
        </div>
      </div>
    </section>
  );
}

function JaafarSettings({ api, status, onSaved }: { api: ReturnType<typeof jaafarApi>; status: JaafarStatus; onSaved: (status: JaafarStatus) => void }) {
  const [cap, setCap] = useState(String(status.spending.capUsd));
  const [key, setKey] = useState("");
  const [saving, setSaving] = useState(false);
  const [note, setNote] = useState<{ text: string; failed: boolean } | null>(null);
  const share = Math.min(100, status.spending.capUsd > 0 ? (status.spending.spentUsd / status.spending.capUsd) * 100 : 100);

  async function save(work: () => Promise<JaafarStatus>, done: string) {
    setSaving(true);
    setNote(null);
    try {
      onSaved(await work());
      setNote({ text: done, failed: false });
    } catch (caught) {
      setNote({ text: (caught as Error).message, failed: true });
    } finally {
      setSaving(false);
    }
  }

  return (
    <div className="jaafar-panel">
      <h2>الاستهلاك</h2>
      <p>{spendingText(status.spending)}</p>
      <div className={`jaafar-meter is-${status.spending.level}`} role="meter" aria-label="استهلاك الشهر" aria-valuemin={0} aria-valuemax={100} aria-valuenow={Math.round(share)}><span style={{ inlineSize: `${share}%` }} /></div>
      <form className="jaafar-setting" onSubmit={(event) => { event.preventDefault(); void save(async () => ({ ...status, spending: await api.saveCap(Number(cap)) }), "حُفظ السقف."); }}>
        <label className="field">
          <span>السقف الشهري بالدولار</span>
          <input type="number" inputMode="decimal" min={1} max={1000} step="any" required value={cap} onChange={(event) => setCap(event.target.value)} />
        </label>
        <button className="primary-button" type="submit" disabled={saving}>حفظ السقف</button>
      </form>
      <p className="jaafar-hint">ينبهك عند 80%، ويتوقف عند السقف حتى ترفعه أو يبدأ شهر جديد.</p>

      <JaafarStaffSettings api={api} capUsd={status.spending.capUsd} />

      <h2>مفتاح Claude</h2>
      <form className="jaafar-setting" onSubmit={(event) => { event.preventDefault(); void save(async () => { const saved = await api.saveKey(key.trim()); setKey(""); return { ...status, configured: true, keyHint: saved.keyHint }; }, "حُفظ المفتاح."); }}>
        <label className="field">
          <span>{status.keyHint ? `المفتاح الحالي ${status.keyHint}` : "لم يُضبط بعد"}</span>
          <input type="password" dir="ltr" autoComplete="off" placeholder="sk-ant-…" value={key} onChange={(event) => setKey(event.target.value)} />
        </label>
        <button className="ghost-button" type="submit" disabled={saving || key.trim() === ""}>حفظ المفتاح</button>
      </form>
      <p className="jaafar-hint">يُحفظ في المركز فقط، ولا يظهر منه إلا آخر 4 أحرف.</p>
      {note ? <p className={note.failed ? "form-error" : "form-notice"} role="status">{note.text}</p> : null}
    </div>
  );
}
