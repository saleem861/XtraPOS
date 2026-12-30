import { Check, WifiOff } from "lucide-react";
import { useEffect, useState } from "react";

type LinkState = "Checking" | "Connected" | "Disconnected";

export interface LinkStatus {
  central: LinkState;
  server: LinkState;
  /** برنامج الفرع نفسه لا يرد (الطلب المحلي فشل). */
  local: boolean;
}

const POLL_MS = 15000;

/**
 * إشارة الاتصال في الهيدر (ملاحظة المالك 13 ديسمبر 2026): الجهاز يبيع بالاتصال ودونه ويرحّل عند العودة،
 * لكن انقطاع السيرفر (الموقع) أو قاعدة المركز يظهر واضحاً بالأحمر، كلٌّ باسمه.
 */
export function connectionLabel(status: LinkStatus): { tone: "checking" | "connected" | "disconnected"; text: string } {
  if (status.local) return { tone: "disconnected", text: "برنامج الفرع لا يستجيب" };
  if (status.central === "Checking" && status.server === "Checking") return { tone: "checking", text: "جاري فحص الاتصال..." };
  const serverDown = status.server === "Disconnected";
  const centralDown = status.central === "Disconnected";
  if (serverDown && centralDown) return { tone: "disconnected", text: "انقطع الاتصال بالسيرفر وقاعدة المركز" };
  if (serverDown) return { tone: "disconnected", text: "انقطع الاتصال بالسيرفر" };
  if (centralDown) return { tone: "disconnected", text: "انقطع الاتصال بقاعدة المركز" };
  return { tone: "connected", text: "متصل بالسيرفر والمركز" };
}

function asState(value: unknown): LinkState {
  return value === "Connected" ? "Connected" : "Disconnected";
}

export function CentralLinkBadge() {
  const [status, setStatus] = useState<LinkStatus>({ central: "Checking", server: "Checking", local: false });

  useEffect(() => {
    let stopped = false;
    async function load() {
      try {
        const response = await fetch("/api/central/connection", { headers: { "X-XtraPOS-Background": "1" } });
        if (!response.ok) {
          if (!stopped) setStatus({ central: "Disconnected", server: "Disconnected", local: false });
          return;
        }
        const body = await response.json() as { state?: string; server?: string };
        if (stopped) return;
        // برنامج فرع أقدم لا يرسل حالة السيرفر: تبقى الإشارة على قاعدة المركز وحدها.
        setStatus({ central: asState(body.state), server: body.server === undefined ? "Connected" : asState(body.server), local: false });
      } catch {
        if (!stopped) setStatus((current) => ({ ...current, local: true }));
      }
    }
    void load();
    const timer = window.setInterval(() => void load(), POLL_MS);
    const recheck = () => void load();
    window.addEventListener("online", recheck);
    window.addEventListener("offline", recheck);
    return () => {
      stopped = true;
      window.clearInterval(timer);
      window.removeEventListener("online", recheck);
      window.removeEventListener("offline", recheck);
    };
  }, []);

  const { tone, text } = connectionLabel(status);
  return (
    <span className={`central-link central-link-${tone}`} role="status" title={text}>
      {tone === "connected" ? <Check aria-hidden="true" /> : null}
      {tone === "disconnected" ? <WifiOff aria-hidden="true" /> : null}
      <span className="central-link-text">{text}</span>
    </span>
  );
}
