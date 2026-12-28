import { useCallback, useEffect, useMemo, useState } from "react";
import { deviceHeaders } from "../api/client";
import { formatDateTime } from "../dateFormat";
import type { DeviceSession } from "../types/setup";
import { ScreenHeader } from "./ScreenHeader";
import { WaitingText } from "./Waiting";

interface InboxMessage {
  inboxId: number;
  fromE164: string | null;
  senderName: string | null;
  messageType: string;
  body: string | null;
  receivedAt: string;
  isRead: boolean;
  /** In: من زبون. Out: رد أرسله المحل إلى toE164. */
  direction?: string;
  toE164?: string | null;
  sentBy?: string | null;
}

const typeText: Record<string, string> = {
  image: "صورة",
  audio: "رسالة صوتية",
  video: "فيديو",
  document: "ملف",
  sticker: "ملصق",
  location: "موقع",
  contacts: "جهة اتصال",
  reaction: "تفاعل",
  button: "ضغطة زر",
  interactive: "رد من قائمة",
};

/** نص الرسالة كما يظهر للمدير: غير النص يظهر باسم نوعه لأن محتواه لا يُحفظ. */
export function inboxText(message: Pick<InboxMessage, "messageType" | "body">) {
  if (message.messageType === "text") return message.body ?? "";
  return `(${typeText[message.messageType] ?? "رسالة غير نصية"})`;
}

/**
 * «رسائل واتساب»: ما يصل رقم VellPOS من رسائل الزبائن غير أكواد التحقق (قرار المالك 25 ديسمبر 2026: داخل برنامج المحل).
 * الرد (canReply من الموقع بعد ضبط رمز الإرسال): نص حر خلال 24 ساعة من آخر رسالة من الزبون، كما تسمح ميتا.
 */
export function WhatsAppInboxScreen({ session, onBack }: { session: DeviceSession; onBack: () => void }) {
  const [messages, setMessages] = useState<InboxMessage[] | null>(null);
  const [error, setError] = useState("");
  const [busy, setBusy] = useState(false);
  const [canReply, setCanReply] = useState(false);
  const [replyTo, setReplyTo] = useState<number | null>(null);
  const [replyText, setReplyText] = useState("");
  const [replyNote, setReplyNote] = useState("");

  const load = useCallback(async () => {
    setBusy(true);
    try {
      const response = await fetch("/api/customers/whatsapp-inbox", { headers: deviceHeaders(session) });
      if (!response.ok) {
        const body = (await response.json().catch(() => ({}))) as { message?: string };
        throw new Error(body.message || "تعذر قراءة رسائل واتساب.");
      }
      const page = (await response.json()) as { messages?: InboxMessage[]; canReply?: boolean };
      setMessages(page.messages ?? []);
      setCanReply(page.canReply === true);
      setError("");
    } catch (caught) {
      setError(caught instanceof Error && caught.message ? caught.message : "تعذر قراءة رسائل واتساب.");
    } finally {
      setBusy(false);
    }
  }, [session]);

  useEffect(() => {
    void load();
  }, [load]);

  const unread = useMemo(() => (messages ?? []).filter((message) => !message.isRead), [messages]);

  async function markRead() {
    const newest = unread[0]?.inboxId;
    if (!newest) return;
    setBusy(true);
    try {
      const response = await fetch("/api/customers/whatsapp-inbox/read", {
        method: "POST",
        headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
        body: JSON.stringify({ upTo: newest }),
      });
      if (!response.ok) throw new Error();
      setMessages((rows) => (rows ?? []).map((row) => (row.inboxId <= newest ? { ...row, isRead: true } : row)));
      setError("");
    } catch {
      setError("تعذر تعليم الرسائل مقروءة. حاول مرة أخرى.");
    } finally {
      setBusy(false);
    }
  }

  async function sendReply(inboxId: number) {
    const text = replyText.trim();
    if (!text) { setReplyNote("اكتب نص الرد أولاً."); return; }
    setBusy(true);
    setReplyNote("");
    try {
      const response = await fetch("/api/customers/whatsapp-inbox/reply", {
        method: "POST",
        headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
        body: JSON.stringify({ inboxId, text }),
      });
      if (!response.ok) {
        const body = (await response.json().catch(() => ({}))) as { message?: string };
        setReplyNote(body.message || "تعذر إرسال الرد.");
        return;
      }
      setReplyTo(null);
      setReplyText("");
      await load();
    } catch {
      setReplyNote("تعذر إرسال الرد. تأكد من الإنترنت وحاول مرة أخرى.");
    } finally {
      setBusy(false);
    }
  }

  return (
    <section className="card settings-screen whatsapp-inbox" dir="rtl" aria-label="رسائل واتساب">
      <ScreenHeader title="رسائل واتساب" onBack={onBack} />
      <div className="whatsapp-inbox-bar">
        <span>{messages === null ? "" : unread.length > 0 ? `${unread.length} رسالة جديدة` : "لا رسائل جديدة"}</span>
        <button type="button" className="ghost-button" disabled={busy} onClick={() => void load()}>تحديث</button>
        {unread.length > 0 ? <button type="button" className="primary-button" disabled={busy} onClick={() => void markRead()}>تعليم الكل مقروء</button> : null}
      </div>
      {error ? <p className="form-error" role="status">{error}</p> : null}
      {messages === null && !error ? <WaitingText className="form-notice">جاري التحميل…</WaitingText> : null}
      {messages?.length === 0 ? <p className="form-notice">لا رسائل بعد. رسائل التحقق لا تظهر هنا.</p> : null}
      {messages && messages.length > 0 ? (
        <ul className="whatsapp-inbox-list">
          {messages.map((message) => message.direction === "Out" ? (
            <li key={message.inboxId} className="is-reply">
              <div className="whatsapp-inbox-who">
                <strong>رد المحل{message.sentBy ? ` · ${message.sentBy}` : ""}</strong>
                <span dir="ltr">{message.toE164 ?? ""}</span>
                <time>{formatDateTime(message.receivedAt)}</time>
              </div>
              <p>{inboxText(message)}</p>
            </li>
          ) : (
            <li key={message.inboxId} className={message.isRead ? undefined : "is-new"}>
              <div className="whatsapp-inbox-who">
                <strong>{message.senderName || "بدون اسم"}</strong>
                <span dir="ltr">{message.fromE164 ?? "رقم مخفي"}</span>
                <time>{formatDateTime(message.receivedAt)}</time>
              </div>
              <p>{inboxText(message)}</p>
              {canReply && message.fromE164 && replyTo !== message.inboxId ? (
                <button type="button" className="ghost-button whatsapp-inbox-reply-open" disabled={busy} onClick={() => { setReplyTo(message.inboxId); setReplyText(""); setReplyNote(""); }}>رد</button>
              ) : null}
              {replyTo === message.inboxId ? (
                <div className="whatsapp-inbox-reply">
                  <textarea aria-label="نص الرد" rows={3} maxLength={4000} value={replyText} autoFocus onChange={(event) => setReplyText(event.target.value)} />
                  <div>
                    <button type="button" className="primary-button" disabled={busy} onClick={() => void sendReply(message.inboxId)}>إرسال الرد</button>
                    <button type="button" className="ghost-button" disabled={busy} onClick={() => setReplyTo(null)}>إلغاء</button>
                  </div>
                  {replyNote ? <p className="form-error" role="status">{replyNote}</p> : null}
                </div>
              ) : null}
            </li>
          ))}
        </ul>
      ) : null}
    </section>
  );
}
