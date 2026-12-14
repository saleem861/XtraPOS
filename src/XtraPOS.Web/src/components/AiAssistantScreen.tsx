import { useEffect, useState } from "react";
import { deviceHeaders } from "../api/client";
import type { DeviceSession } from "../types/setup";
import { ScreenHeader } from "./ScreenHeader";

export interface AiEstimate {
  queries: number;
  rows: number;
  tokens: number;
  costUsd: number;
  level: "low" | "medium" | "high" | string;
  expensive: boolean;
}

export interface AiUsage {
  inputTokens: number;
  outputTokens: number;
  costUsd: number;
}

export interface AiAnalysis {
  professionalQuestion: string;
  note: string;
  original: AiEstimate;
  professional: AiEstimate;
  usage: AiUsage;
}

export interface AiPendingWrite {
  id: string;
  description: string;
  sql: string;
  table: string;
  affectedRows: number;
}

export interface AiAnswer {
  answer: string;
  pendingWrites: AiPendingWrite[];
  usage: AiUsage;
  truncated: boolean;
}

interface AiStatus {
  ready: boolean;
  configured: boolean;
  keyHint: string;
  model: string;
  canSetKey: boolean;
}

const levelLabels: Record<string, string> = { low: "منخفضة", medium: "متوسطة", high: "عالية" };

export function describeEstimate(estimate: AiEstimate): string {
  const tokens = estimate.tokens.toLocaleString("en-US");
  return `التكلفة المتوقعة ${levelLabels[estimate.level] ?? estimate.level}: نحو ${tokens} رمز (≈ $${formatUsd(estimate.costUsd)})`;
}

export function describeUsage(usage: AiUsage): string {
  return `استُهلك ${(usage.inputTokens + usage.outputTokens).toLocaleString("en-US")} رمز (≈ $${formatUsd(usage.costUsd)})`;
}

export function formatUsd(value: number): string {
  return value < 0.01 ? value.toFixed(4) : value.toFixed(3);
}

async function call<T>(session: DeviceSession, path: string, body?: unknown, method = "POST"): Promise<T> {
  const response = await fetch(path, {
    method,
    headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const payload = await response.json().catch(() => ({})) as T & { message?: string };
  if (!response.ok) throw new Error(payload.message || "تعذر الاتصال بالمساعد الذكي.");
  return payload;
}

/**
 * «الذكاء الاصطناعي» (للمدير فقط): صندوق «سؤال المستخدم»، زر «حلل السؤال»، صندوق «السؤال بصيغة احترافية».
 * قبل التحليل لا يعمل إلا «إجابة سؤالي بدون تعديل»؛ بعده يتفعّل «إجابة السؤال الاحترافي».
 * السؤال المكلف يُنبَّه عليه قبل إرساله. التعديلات المقترحة لا تُنفَّذ إلا بموافقة المدير.
 */
export function AiAssistantScreen({ session, onBack }: { session: DeviceSession; onBack: () => void }) {
  const [status, setStatus] = useState<AiStatus | null>(null);
  const [question, setQuestion] = useState("");
  const [professional, setProfessional] = useState("");
  const [analysis, setAnalysis] = useState<AiAnalysis | null>(null);
  const [answer, setAnswer] = useState<AiAnswer | null>(null);
  const [warning, setWarning] = useState<AiEstimate | null>(null);
  const [busy, setBusy] = useState<"" | "analyze" | "answer" | "write" | "key">("");
  const [message, setMessage] = useState("");
  const [success, setSuccess] = useState("");
  const [keyOpen, setKeyOpen] = useState(false);
  const [keyDraft, setKeyDraft] = useState("");

  useEffect(() => {
    let active = true;
    void call<AiStatus>(session, "/api/ai/status", undefined, "GET")
      .then((value) => { if (active) setStatus(value); })
      .catch((error: Error) => { if (active) setMessage(error.message); });
    return () => { active = false; };
  }, [session]);

  const ready = status?.ready === true && status.configured;
  const working = busy !== "";

  function changeQuestion(value: string) {
    setQuestion(value);
    // سؤال جديد يلغي التحليل السابق: «إجابة السؤال الاحترافي» يعود معطلاً.
    if (analysis) {
      setAnalysis(null);
      setProfessional("");
    }
    setWarning(null);
  }

  async function analyze() {
    if (question.trim() === "") {
      setMessage("اكتب السؤال أولاً.");
      return;
    }
    setBusy("analyze");
    setMessage("");
    setSuccess("");
    setWarning(null);
    try {
      const result = await call<AiAnalysis>(session, "/api/ai/analyze", { question });
      setAnalysis(result);
      setProfessional(result.professionalQuestion);
    } catch (error) {
      setMessage((error as Error).message);
    } finally {
      setBusy("");
    }
  }

  async function answerOriginal(confirmed: boolean) {
    if (question.trim() === "") {
      setMessage("اكتب السؤال أولاً.");
      return;
    }
    setMessage("");
    setSuccess("");
    if (!confirmed) {
      let estimate = analysis?.original ?? null;
      if (!estimate) {
        try {
          estimate = (await call<{ estimate: AiEstimate }>(session, "/api/ai/estimate", { question })).estimate;
        } catch (error) {
          setMessage((error as Error).message);
          return;
        }
      }
      if (estimate?.expensive) {
        setWarning(estimate);
        return;
      }
    }
    setWarning(null);
    await ask(question, "original");
  }

  async function ask(text: string, mode: "original" | "professional") {
    if (text.trim() === "") {
      setMessage("اكتب السؤال أولاً.");
      return;
    }
    setBusy("answer");
    setMessage("");
    setSuccess("");
    setAnswer(null);
    try {
      setAnswer(await call<AiAnswer>(session, "/api/ai/ask", { question: text, mode }));
    } catch (error) {
      setMessage((error as Error).message);
    } finally {
      setBusy("");
    }
  }

  async function decide(write: AiPendingWrite, confirm: boolean) {
    setBusy("write");
    setMessage("");
    setSuccess("");
    try {
      const result = await call<{ message: string }>(session, `/api/ai/actions/${write.id}/${confirm ? "confirm" : "cancel"}`);
      setSuccess(result.message);
    } catch (error) {
      setMessage((error as Error).message);
    } finally {
      setAnswer((current) => current ? { ...current, pendingWrites: current.pendingWrites.filter((item) => item.id !== write.id) } : current);
      setBusy("");
    }
  }

  async function saveKey() {
    setBusy("key");
    setMessage("");
    setSuccess("");
    try {
      const result = await call<{ message: string; keyHint: string }>(session, "/api/ai/settings", { apiKey: keyDraft.trim() }, "PUT");
      setStatus((current) => current ? { ...current, configured: true, keyHint: result.keyHint } : current);
      setKeyDraft("");
      setKeyOpen(false);
      setSuccess(result.message);
    } catch (error) {
      setMessage((error as Error).message);
    } finally {
      setBusy("");
    }
  }

  return (
    <section className="card settings-screen ai-screen">
      <ScreenHeader title="الذكاء الاصطناعي" context={session.branchName} onBack={onBack} />

      {status && !status.ready ? <p className="form-error">المساعد الذكي غير جاهز في المركز بعد. حدّث التطبيق ثم حاول مرة أخرى.</p> : null}
      {status?.ready && !status.configured ? (
        <p className="form-notice">{status.canSetKey ? "اضبط مفتاح الذكاء الاصطناعي أولاً من «إعداد المفتاح»." : "لم يُضبط مفتاح الذكاء الاصطناعي بعد. اطلب ذلك من مدير النظام."}</p>
      ) : null}

      <label className="field">
        <span>سؤال المستخدم</span>
        <textarea
          rows={3}
          value={question}
          maxLength={1000}
          placeholder="مثال: ما أكثر 10 أصناف مبيعاً هذا الشهر؟ أو: أوقف الصنف رقم 125"
          onChange={(event) => changeQuestion(event.target.value)}
        />
      </label>

      <button className="ghost-button ai-analyze" type="button" disabled={!ready || working || question.trim() === ""} onClick={() => void analyze()}>
        {busy === "analyze" ? "جاري التحليل…" : "حلل السؤال"}
      </button>

      <label className="field">
        <span>السؤال بصيغة احترافية</span>
        <textarea
          rows={3}
          value={professional}
          maxLength={1000}
          disabled={!analysis}
          placeholder="يظهر هنا بعد «حلل السؤال»"
          onChange={(event) => setProfessional(event.target.value)}
        />
      </label>

      {analysis ? (
        <div className="ai-estimates">
          {analysis.note ? <p className="form-notice">{analysis.note}</p> : null}
          <p>السؤال الاحترافي — {describeEstimate(analysis.professional)}</p>
          <p className={analysis.original.expensive ? "form-error" : undefined}>
            سؤالك كما هو — {describeEstimate(analysis.original)}{analysis.original.expensive ? ". سؤال مكلف: يُفضَّل السؤال الاحترافي." : ""}
          </p>
        </div>
      ) : null}

      <div className="ai-actions">
        <button
          className="primary-button ai-answer-professional"
          type="button"
          disabled={!ready || working || !analysis || professional.trim() === ""}
          onClick={() => void ask(professional, "professional")}
        >
          إجابة السؤال الاحترافي
        </button>
        <button className="ghost-button" type="button" disabled={!ready || working || question.trim() === ""} onClick={() => void answerOriginal(false)}>
          إجابة سؤالي بدون تعديل
        </button>
      </div>

      {warning ? (
        <div className="ai-warning" role="alert">
          <p className="form-error">تنبيه: هذا السؤال مكلف. {describeEstimate(warning)}. يُفضَّل «حلل السؤال» ثم «إجابة السؤال الاحترافي».</p>
          <div className="ai-actions">
            <button className="ghost-button" type="button" disabled={working} onClick={() => void answerOriginal(true)}>متابعة رغم التكلفة</button>
            <button className="ghost-button" type="button" onClick={() => setWarning(null)}>إلغاء</button>
          </div>
        </div>
      ) : null}

      {busy === "answer" ? <p className="form-notice">جاري الإجابة…</p> : null}
      {message ? <p className="form-error">{message}</p> : null}
      {success ? <p className="form-notice">{success}</p> : null}

      {answer ? (
        <div className="ai-answer">
          <strong>الإجابة</strong>
          <p className="ai-answer-text">{answer.answer}</p>
          {answer.truncated ? <p className="form-notice">الإجابة قد تكون ناقصة: السؤال احتاج خطوات كثيرة. جرّب السؤال الاحترافي.</p> : null}
          <small>{describeUsage(answer.usage)}</small>
        </div>
      ) : null}

      {answer?.pendingWrites.map((write) => (
        <div className="ai-write" key={write.id} role="group" aria-label="تعديل مقترح">
          <strong>تعديل مقترح ينتظر موافقتك</strong>
          <p>{write.description}</p>
          <small>الجدول {write.table} · سيتغير {write.affectedRows} صف · على قاعدة المركز</small>
          <code dir="ltr">{write.sql}</code>
          <div className="ai-actions">
            <button className="primary-button" type="button" disabled={working} onClick={() => void decide(write, true)}>موافقة وتنفيذ</button>
            <button className="ghost-button" type="button" disabled={working} onClick={() => void decide(write, false)}>إلغاء</button>
          </div>
        </div>
      ))}

      {status?.canSetKey ? (
        keyOpen ? (
          <form className="form ai-key" onSubmit={(event) => { event.preventDefault(); void saveKey(); }}>
            <label className="field">
              <span>مفتاح Claude API</span>
              <input type="password" dir="ltr" autoComplete="off" value={keyDraft} onChange={(event) => setKeyDraft(event.target.value)} placeholder="sk-ant-…" />
            </label>
            <p className="form-notice">يُحفظ في المركز فقط ولا يظهر بعد الحفظ إلا آخر 4 أحرف.</p>
            <div className="ai-actions">
              <button className="primary-button" type="submit" disabled={working || keyDraft.trim() === ""}>حفظ المفتاح</button>
              <button className="ghost-button" type="button" onClick={() => setKeyOpen(false)}>إلغاء</button>
            </div>
          </form>
        ) : (
          <button className="ghost-button" type="button" onClick={() => setKeyOpen(true)}>
            إعداد المفتاح{status.keyHint ? ` (${status.keyHint})` : ""}
          </button>
        )
      ) : null}
    </section>
  );
}
