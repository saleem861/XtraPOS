import { useEffect, useState } from "react";
import { saveAppShell } from "../offline/deviceReady";
import { idleScreen, isIdle, newVersion, rememberAttempt, triedRecently } from "../pwa/autoUpdate";
import { listenForUpdates, type LiveMessage } from "../pwa/liveUpdates";
import { canReloadNow, installRefreshTracking, reloadPage } from "../pwa/refreshPage";
import { BACKGROUND_HEADER } from "./waitingActivity";

/** بعد وصول نسخة جديدة فقط: كم مرة يُنظر هل سكنت الشاشة. لا يعمل في الأحوال العادية. */
const LOOK_MS = 15_000;
/** الخدمة تعود خلال أقل من دقيقة عادة؛ بعد هذه المدة تُرفع الرسالة كي لا تحبس الشاشة. */
const NOTICE_LIMIT_MS = 3 * 60_000;
const SAVE_LIMIT_MS = 60_000;

/** يعمل مع التطبيق كله، ولا يظهر منه شيء إلا رسالة قصيرة أثناء توقف خدمة الفرع لاستبدال ملفاتها. */
export function AutoUpdate({ enabled = import.meta.env.PROD }: { enabled?: boolean }) {
  const [updating, setUpdating] = useState(false);

  useEffect(() => {
    if (!enabled) return undefined;
    let stopped = false;
    let lastActivity = Date.now();
    let found: string | null = null;
    let reloading = false;
    let held = false;
    let notice = false;
    let noticeTimer = 0;
    let lookTimer = 0;
    const stopTracking = installRefreshTracking();

    function showNotice(on: boolean) {
      notice = on;
      window.clearTimeout(noticeTimer);
      if (on) noticeTimer = window.setTimeout(() => showNotice(false), NOTICE_LIMIT_MS);
      setUpdating(on);
    }

    async function check() {
      const version = await newVersion();
      if (version && version !== found) {
        // تُنزَّل النسخة وتُحفظ في الخلفية الآن، فيكون الانتقال إليها لحظة ولو كانت الشبكة ضعيفة.
        await Promise.race([
          saveAppShell().catch(() => false),
          new Promise((resolve) => window.setTimeout(resolve, SAVE_LIMIT_MS)),
        ]);
      }
      found = version;
    }

    /** afterService: الخدمة استُبدلت والشاشة كانت ساكنة ومحجوبة، فلا تنتظر دقيقتين جديدتين. */
    async function moveToNew(afterService = false) {
      window.clearTimeout(lookTimer);
      if (!found || reloading || stopped) return;
      const ready = () => afterService || isIdle(lastActivity);
      if (!triedRecently(found) && ready() && (await canReloadNow()) && ready() && !stopped && rememberAttempt(found)) {
        reloading = true;
        // شاشة البيع تعود كما كانت، ولو لم تُفتح من بطاقتها (بعد تحديث سابق مثلاً).
        reloadPage(idleScreen() === "pos" ? "home.pos" : undefined);
        return;
      }
      window.clearTimeout(lookTimer);
      lookTimer = window.setTimeout(() => void moveToNew(), LOOK_MS);
    }

    /** جواب خدمة الفرع: هل هذه النافذة ساكنة؟ */
    async function answer(idle: boolean) {
      held = idle;
      try {
        const response = await fetch("/api/local-update/answer", {
          method: "POST",
          headers: { "Content-Type": "application/json", [BACKGROUND_HEADER]: "1" },
          body: JSON.stringify({ idle }),
        });
        if (response.ok && ((await response.json()) as { state?: string }).state === "stopping") showNotice(true);
      } catch {
        // الخدمة توقفت قبل الجواب: رسالة stopping أو عودة الاتصال تكمل.
      }
    }

    async function onMessage(message: LiveMessage) {
      if (stopped || reloading) return;
      if (message === "hold") {
        await answer(isIdle(lastActivity));
      } else if (message === "stopping") {
        showNotice(true);
      } else if (message === "none") {
        held = false;
      } else {
        const afterService = notice;
        held = false;
        await check();
        await moveToNew(afterService);
        if (afterService && !reloading) showNotice(false);
      }
    }

    const onActivity = () => {
      lastActivity = Date.now();
      // الخدمة تنتظر سكون هذه النافذة: تعرف فوراً أن الموظف عاد للعمل.
      if (held) void answer(false);
    };
    const events = ["pointerdown", "keydown", "input", "wheel", "touchstart"] as const;
    for (const name of events) window.addEventListener(name, onActivity, { capture: true, passive: true });
    // حاسوب الفرع يفتح البرنامج من خدمته على الجهاز نفسه، والباقي من الموقع.
    const stopListening = listenForUpdates((message) => void onMessage(message), !["127.0.0.1", "localhost"].includes(window.location.hostname));
    return () => {
      stopped = true;
      window.clearTimeout(lookTimer);
      window.clearTimeout(noticeTimer);
      for (const name of events) window.removeEventListener(name, onActivity, { capture: true });
      stopListening();
      stopTracking();
    };
  }, [enabled]);

  if (!updating) return null;
  return (
    <div className="auto-update-notice" role="alert">
      <div>
        <strong>يجري تحديث البرنامج</strong>
        <p>أقل من دقيقة، ثم تعود الشاشة وحدها.</p>
      </div>
    </div>
  );
}
