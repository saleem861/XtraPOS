import { useEffect, useRef, useState } from "react";
import QRCode from "qrcode";
import { deviceHeaders } from "../api/client";
import type { DeviceSession } from "../types/setup";

/** نتيجة رسالة الزبون: زبون مسجل يدخل البيع، أو رقم غير مسجل يُربط بزبون أو يُسجَّل به زبون جديد. */
export type WhatsAppEntryResult =
  | { kind: "customer"; customerId: string }
  | { kind: "unknown"; phoneE164: string; verificationId: string };

export interface WhatsAppEntryCode {
  /** صورة الرمز لشريط شاشة الزبون ونوافذ البيع. */
  qr: string;
  /** الرمز نفسه بحجم أكبر. */
  largeQr: string;
}

export const WHATSAPP_ENTRY_POLL_MS = 2000;
export const WHATSAPP_ENTRY_HIDDEN_POLL_MS = 5000;
export const WHATSAPP_ENTRY_RETRY_MS = 30_000;

/**
 * دخول الزبون برسالة واتساب في شاشة البيع (قرار المالك 25 ديسمبر 2026، بدل البطاقة): رمز واحد ظاهر دائماً،
 * وكل رسالة تصل تنهيه فيُنشأ رمز جديد للزبون التالي. null ما دام واتساب غير مضبوط على الموقع أو لا إنترنت،
 * فتبقى شاشة البيع على رمز البطاقة.
 */
export function useWhatsAppEntry(session: DeviceSession, onResult: (result: WhatsAppEntryResult) => void): WhatsAppEntryCode | null {
  const [code, setCode] = useState<WhatsAppEntryCode | null>(null);
  const handler = useRef(onResult);
  handler.current = onResult;

  useEffect(() => {
    let stop = false;
    let timer = 0;
    const request = { credentials: "same-origin" as const, headers: deviceHeaders(session) };
    const later = (run: () => void, ms: number) => { timer = window.setTimeout(run, ms); };

    async function start() {
      try {
        const response = await fetch("/api/pos/whatsapp-entry", { ...request, method: "POST" });
        if (!response.ok) throw new Error("unavailable");
        const body = await response.json() as { id?: string; link?: string };
        if (!body.id || !body.link) throw new Error("unavailable");
        const id = body.id;
        const [qr, largeQr] = await Promise.all([
          QRCode.toDataURL(body.link, { margin: 0, width: 220 }),
          QRCode.toDataURL(body.link, { margin: 0, width: 440 }),
        ]);
        if (stop) return;
        setCode({ qr, largeQr });
        later(() => void poll(id), WHATSAPP_ENTRY_POLL_MS);
      } catch {
        if (stop) return;
        setCode(null);
        later(() => void start(), WHATSAPP_ENTRY_RETRY_MS);
      }
    }

    async function poll(id: string) {
      let renew = false;
      try {
        const response = await fetch(`/api/pos/whatsapp-entry/${encodeURIComponent(id)}`, request);
        if (response.ok) {
          const body = await response.json() as { status?: string; customerId?: string; phoneE164?: string; verificationId?: string };
          if (stop) return;
          if (body.status === "Customer" && body.customerId) {
            handler.current({ kind: "customer", customerId: body.customerId });
            renew = true;
          } else if (body.status === "Unknown" && body.phoneE164 && body.verificationId) {
            handler.current({ kind: "unknown", phoneE164: body.phoneE164, verificationId: body.verificationId });
            renew = true;
          } else if (body.status === "Expired" || body.status === "NoNumber") {
            renew = true;
          }
        }
      } catch {
        // انقطاع عابر: يُعاد السؤال.
      }
      if (stop) return;
      if (renew) void start();
      else later(() => void poll(id), document.hidden ? WHATSAPP_ENTRY_HIDDEN_POLL_MS : WHATSAPP_ENTRY_POLL_MS);
    }

    void start();
    return () => {
      stop = true;
      window.clearTimeout(timer);
    };
  }, [session]);

  return code;
}
