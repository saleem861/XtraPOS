import { useEffect, useRef, useState } from "react";
import { MessageCircle } from "lucide-react";
import QRCode from "qrcode";
import { deviceHeaders } from "../api/client";
import { createDeviceSettingsClient, CUSTOMER_DISPLAY_ENABLED, settingValue } from "../api/deviceSettings";
import { customerDisplayChannel, isCustomerDisplayOpen, openCustomerDisplay, type CustomerVerifyMessage } from "../customerDisplay/customerDisplay";
import type { DeviceSession } from "../types/setup";
import { nextWhatsAppPollMs, whatsAppWaitQuery } from "../membership/whatsAppEntry";
import "./purchases.css";
import { inBackground } from "./waitingActivity";

interface StartedCode {
  id: string;
  code: string;
  link: string;
}

type Phase = "starting" | "waiting" | "offline" | "expired" | "noNumber" | "error";

const pollMs = 1000;

const phaseText: Record<Phase, string> = {
  starting: "جاري تجهيز الرمز…",
  waiting: "بانتظار رسالة الزبون…",
  offline: "الاتصال بالإنترنت ضعيف. ننتظر عودته…",
  expired: "انتهى وقت الرمز. أنشئ رمزاً جديداً.",
  noNumber: "وصلت الرسالة، لكن واتساب الزبون يخفي رقمه. أكمل بطريقة أخرى.",
  error: "تعذر إنشاء الرمز. تأكد من الإنترنت وحاول مرة أخرى.",
};

/**
 * تحقق الزبون برسالة منه (قرار المالك 25 ديسمبر 2026): يمسح الرمز، يفتح واتسابه برسالة جاهزة، يرسلها، فيُعرف رقمه.
 * الزر يظهر فقط بعد ضبط واتساب على الموقع العام.
 */
export function CustomerWhatsAppVerify({ session, onVerified, onAvailable }: {
  /** يُبلَّغ مرة عند معرفة أن واتساب مضبوط على الموقع. */
  onAvailable?: () => void;
  session: DeviceSession;
  onVerified: (phoneE164: string, verificationId: string) => void;
}) {
  const [available, setAvailable] = useState(false);
  const [open, setOpen] = useState(false);
  const announce = useRef(onAvailable);
  announce.current = onAvailable;

  useEffect(() => {
    let stop = false;
    void (async () => {
      try {
        const response = await fetch("/api/customers/whatsapp-verification", { credentials: "same-origin", headers: deviceHeaders(session) });
        const body = response.ok ? await response.json() as { available?: boolean } : {};
        if (stop || body.available !== true) return;
        setAvailable(true);
        announce.current?.();
      } catch {
        // دون اتصال: لا زر.
      }
    })();
    return () => { stop = true; };
  }, [session]);

  if (!available) return null;
  return (
    <>
      <button type="button" className="customer-whatsapp-button" onClick={() => setOpen(true)}><MessageCircle aria-hidden="true" />تحقق بالواتساب</button>
      {open ? <VerifyDialog session={session} onClose={() => setOpen(false)} onVerified={(phone, id) => { setOpen(false); onVerified(phone, id); }} /> : null}
    </>
  );
}

/** الرمز نفسه على شاشة الزبون. إن كانت مفعّلة لهذه النقطة وغير مفتوحة تُفتح، وإن منعها المتصفح يظهر زر لفتحها. */
function useVerifyOnCustomerDisplay(session: DeviceSession, qr: string) {
  const [shown, setShown] = useState(false);
  const [canOpen, setCanOpen] = useState(false);
  const channelRef = useRef<BroadcastChannel | null>(null);
  const qrRef = useRef(qr);

  useEffect(() => {
    if (typeof BroadcastChannel !== "function") return undefined;
    let stop = false;
    const channel = new BroadcastChannel(customerDisplayChannel);
    channelRef.current = channel;
    channel.onmessage = (event: MessageEvent<{ type?: string }>) => {
      if (event.data?.type !== "hello") return;
      setShown(true);
      if (qrRef.current) channel.postMessage({ type: "verify", qr: qrRef.current } satisfies CustomerVerifyMessage);
    };
    void (async () => {
      try {
        if (await isCustomerDisplayOpen() || stop) return;
        const current = await createDeviceSettingsClient(session).current();
        if (stop || !settingValue(current.settings, CUSTOMER_DISPLAY_ENABLED)) return;
        setCanOpen(true);
        await openCustomerDisplay();
      } catch {
        // دون إعدادات النقطة: الرمز على شاشة الموظف يكفي.
      }
    })();
    return () => {
      stop = true;
      channel.postMessage({ type: "verify", qr: "" } satisfies CustomerVerifyMessage);
      channel.close();
      channelRef.current = null;
    };
  }, [session]);

  useEffect(() => {
    qrRef.current = qr;
    channelRef.current?.postMessage({ type: "verify", qr } satisfies CustomerVerifyMessage);
  }, [qr]);

  return {
    shown,
    canOpen: canOpen && !shown,
    /** ترحيب لحظي يؤكد للزبون وصول رسالته. */
    welcome: () => channelRef.current?.postMessage({ type: "welcome", name: "" }),
  };
}

function VerifyDialog({ session, onClose, onVerified }: {
  session: DeviceSession;
  onClose: () => void;
  onVerified: (phoneE164: string, verificationId: string) => void;
}) {
  const [round, setRound] = useState(0);
  const [phase, setPhase] = useState<Phase>("starting");
  const [started, setStarted] = useState<StartedCode | null>(null);
  const [image, setImage] = useState("");
  const verified = useRef(onVerified);
  const dead = phase === "expired" || phase === "error" || phase === "noNumber";
  const display = useVerifyOnCustomerDisplay(session, dead ? "" : image);
  verified.current = (phone, id) => {
    display.welcome();
    onVerified(phone, id);
  };

  useEffect(() => {
    let stop = false;
    let timer = 0;
    setPhase("starting");
    setStarted(null);
    setImage("");
    const request = { credentials: "same-origin" as const, headers: deviceHeaders(session) };

    async function poll(id: string) {
      let next: Phase = "offline";
      const asked = Date.now();
      try {
        const response = await inBackground(() => fetch(`/api/customers/whatsapp-verification/${encodeURIComponent(id)}${whatsAppWaitQuery(document.hidden)}`, request));
        if (response.ok) {
          const body = await response.json() as { status: string; phoneE164?: string | null; verificationId?: string | null };
          if (stop) return;
          if (body.status === "Verified" && body.phoneE164 && body.verificationId) {
            verified.current(body.phoneE164, body.verificationId);
            return;
          }
          if (body.status === "Expired") next = "expired";
          else if (body.status === "NoNumber") next = "noNumber";
          else if (body.status === "Pending") next = "waiting";
        }
      } catch {
        // يبقى «offline» ويُعاد السؤال.
      }
      if (stop) return;
      setPhase(next);
      // لا اتصال: لا يُلحّ على الخادم. وإلا فالسؤال التالي فوري تقريباً لأن الموقع نفسه ينتظر الرسالة.
      if (next !== "expired") timer = window.setTimeout(() => void poll(id), next === "offline" ? 2000 : nextWhatsAppPollMs(Date.now() - asked, document.hidden));
    }

    void (async () => {
      try {
        const response = await fetch("/api/customers/whatsapp-verification", { ...request, method: "POST" });
        if (!response.ok) throw new Error("start");
        const code = await response.json() as StartedCode;
        const qr = await QRCode.toDataURL(code.link, { margin: 1, width: 960 });
        if (stop) return;
        setStarted(code);
        setImage(qr);
        setPhase("waiting");
        timer = window.setTimeout(() => void poll(code.id), pollMs);
      } catch {
        if (!stop) setPhase("error");
      }
    })();
    return () => {
      stop = true;
      window.clearTimeout(timer);
    };
  }, [session, round]);

  return (
    <div className="purchase-dialog-backdrop" role="presentation">
      <div className="purchase-dialog customer-whatsapp-dialog" role="dialog" aria-modal="true" aria-labelledby="customer-whatsapp-title">
        <h3 id="customer-whatsapp-title">تحقق بالواتساب</h3>
        {image && !dead ? (
          <>
            <p>يمسح الزبون الرمز بكاميرا هاتفه، ثم يضغط إرسال في واتساب.</p>
            <img src={image} alt="رمز واتساب للزبون" />
            <p className="customer-whatsapp-code" dir="ltr">{started?.code}</p>
            {display.shown ? <p>الرمز ظاهر أيضاً على شاشة الزبون.</p> : null}
            {display.canOpen ? <button type="button" onClick={() => void openCustomerDisplay()}>فتح شاشة الزبون</button> : null}
          </>
        ) : null}
        <p role="status" className={dead ? "form-error" : "customer-whatsapp-status"}>{phaseText[phase]}</p>
        <div className="purchase-dialog-actions">
          {dead ? <button type="button" className="primary-button" onClick={() => setRound((value) => value + 1)}>رمز جديد</button> : null}
          <button type="button" onClick={onClose}>إغلاق</button>
        </div>
      </div>
    </div>
  );
}
