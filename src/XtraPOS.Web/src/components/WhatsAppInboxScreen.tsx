import { useCallback, useEffect, useMemo, useState } from "react";
import { deviceHeaders } from "../api/client";
import { formatDateTime } from "../dateFormat";
import type { DeviceSession } from "../types/setup";
import { ScreenHeader } from "./ScreenHeader";

interface InboxMessage {
  inboxId: number;
  fromE164: string | null;
  senderName: string | null;
  messageType: string;
  body: string | null;
  receivedAt: string;
  isRead: boolean;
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
 * قراءة فقط: الرد يحتاج مفتاح إرسال من ميتا لم يُضبط بعد.
 */
export function WhatsAppInboxScreen({ session, onBack }: { session: DeviceSession; onBack: () => void }) {
  const [messages, setMessages] = useState<InboxMessage[] | null>(null);
  const [error, setError] = useState("");
  const [busy, setBusy] = useState(false);

  const load = useCallback(async () => {
    setBusy(true);
    try {
      const response = await fetch("/api/customers/whatsapp-inbox", { headers: deviceHeaders(session) });
      if (!response.ok) {
        const body = (await response.json().catch(() => ({}))) as { message?: string };
        throw new Error(body.message || "تعذر قراءة رسائل واتساب.");
      }
      const page = (await response.json()) as { messages?: InboxMessage[] };
      setMessages(page.messages ?? []);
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

  return (
    <section className="card settings-screen whatsapp-inbox" dir="rtl" aria-label="رسائل واتساب">
      <ScreenHeader title="رسائل واتساب" onBack={onBack} />
      <div className="whatsapp-inbox-bar">
        <span>{messages === null ? "" : unread.length > 0 ? `${unread.length} رسالة جديدة` : "لا رسائل جديدة"}</span>
        <button type="button" className="ghost-button" disabled={busy} onClick={() => void load()}>تحديث</button>
        {unread.length > 0 ? <button type="button" className="primary-button" disabled={busy} onClick={() => void markRead()}>تعليم الكل مقروء</button> : null}
      </div>
      {error ? <p className="form-error" role="status">{error}</p> : null}
      {messages === null && !error ? <p className="form-notice">جاري التحميل…</p> : null}
      {messages?.length === 0 ? <p className="form-notice">لا رسائل بعد. رسائل التحقق لا تظهر هنا.</p> : null}
      {messages && messages.length > 0 ? (
        <ul className="whatsapp-inbox-list">
          {messages.map((message) => (
            <li key={message.inboxId} className={message.isRead ? undefined : "is-new"}>
              <div className="whatsapp-inbox-who">
                <strong>{message.senderName || "بدون اسم"}</strong>
                <span dir="ltr">{message.fromE164 ?? "رقم مخفي"}</span>
                <time>{formatDateTime(message.receivedAt)}</time>
              </div>
              <p>{inboxText(message)}</p>
            </li>
          ))}
        </ul>
      ) : null}
    </section>
  );
}
