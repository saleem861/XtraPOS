import { useEffect, useRef, useState } from "react";
import QRCode from "qrcode";
import { deviceHeaders } from "../api/client";
import { inBackground } from "../components/waitingActivity";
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

/** أول سؤال بعد ظهور الرمز: لا أحد يمسح ويرسل في أقل من ذلك. */
export const WHATSAPP_ENTRY_POLL_MS = 1000;
/**
 * تسريع الاستجابة للمسح (المالك 25 ديسمبر 2026): السؤال ينتظر على الموقع حتى تصل رسالة الزبون (هذه الثواني على الأكثر)،
 * فيعرف البرنامج بها لحظة وصولها بدل انتظار السؤال التالي.
 */
export const WHATSAPP_WAIT_SECONDS = 5;

/** متى السؤال التالي: فوراً تقريباً إن انتظر الموقع فعلاً، وبعد ثانية إن أجاب فوراً (موقع أقدم لا ينتظر، أو لا اتصال). */
export function nextWhatsAppPollMs(elapsedMs: number, hidden: boolean): number {
  if (hidden) return WHATSAPP_ENTRY_HIDDEN_POLL_MS;
  return Math.max(250, 1000 - elapsedMs);
}

/** ذيل عنوان السؤال: ينتظر الموقع ما دامت الشاشة ظاهرة. */
export function whatsAppWaitQuery(hidden: boolean): string {
  return hidden ? "" : `?wait=${WHATSAPP_WAIT_SECONDS}`;
}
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

    // الرمز وانتظار رسالته في الخلفية: السؤال يبقى معلقاً على الموقع ثواني طويلة، والبائع لا ينتظره.
    async function start() {
      try {
        const response = await inBackground(() => fetch("/api/pos/whatsapp-entry", { ...request, method: "POST" }));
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
      const asked = Date.now();
      try {
        const response = await inBackground(() => fetch(`/api/pos/whatsapp-entry/${encodeURIComponent(id)}${whatsAppWaitQuery(document.hidden)}`, request));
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
      else later(() => void poll(id), nextWhatsAppPollMs(Date.now() - asked, document.hidden));
    }

    void start();
    return () => {
      stop = true;
      window.clearTimeout(timer);
    };
  }, [session]);

  return code;
}
