import { useEffect, useState } from "react";

/** حدث المتصفح «beforeinstallprompt» (Chrome/أندرويد): يُحفظ ليُظهر زر التثبيت عند الطلب. */
interface InstallPromptEvent extends Event {
  prompt: () => Promise<void>;
  userChoice: Promise<{ outcome: "accepted" | "dismissed" }>;
}

let deferred: InstallPromptEvent | null = null;
const listeners = new Set<() => void>();

if (typeof window !== "undefined") {
  window.addEventListener("beforeinstallprompt", (event) => {
    event.preventDefault();
    deferred = event as InstallPromptEvent;
    listeners.forEach((listener) => listener());
  });
  window.addEventListener("appinstalled", () => {
    deferred = null;
    listeners.forEach((listener) => listener());
  });
}

export function isStandalone(): boolean {
  if (typeof window === "undefined") return false;
  const navigatorStandalone = (window.navigator as Navigator & { standalone?: boolean }).standalone === true;
  return navigatorStandalone || (typeof window.matchMedia === "function" && window.matchMedia("(display-mode: standalone)").matches);
}

function isIos(): boolean {
  if (typeof navigator === "undefined") return false;
  return /iphone|ipad|ipod/i.test(navigator.userAgent) || (navigator.platform === "MacIntel" && (navigator.maxTouchPoints ?? 0) > 1);
}

/**
 * «تثبيت التطبيق» على الموبايل (PWA): أندرويد يفتح نافذة التثبيت مباشرة؛ iOS لا يتيح ذلك برمجياً،
 * فيظهر الشرح: المشاركة ← «إضافة إلى الشاشة الرئيسية». لا يظهر شيء إن كان التطبيق مثبّتاً أو المتصفح لا يدعمه.
 */
export function InstallAppButton() {
  const [, setVersion] = useState(0);
  const [showIosHelp, setShowIosHelp] = useState(false);

  useEffect(() => {
    const listener = () => setVersion((value) => value + 1);
    listeners.add(listener);
    return () => { listeners.delete(listener); };
  }, []);

  if (isStandalone()) return null;

  if (deferred) {
    return (
      <button
        type="button"
        className="ghost-button install-app-button"
        onClick={() => {
          const prompt = deferred;
          if (!prompt) return;
          void prompt.prompt().finally(() => { deferred = null; setVersion((value) => value + 1); });
        }}
      >
        تثبيت التطبيق على الشاشة الرئيسية
      </button>
    );
  }

  if (isIos()) {
    return (
      <div className="install-app-help">
        <button type="button" className="ghost-button install-app-button" onClick={() => setShowIosHelp((value) => !value)}>
          تثبيت التطبيق على الشاشة الرئيسية
        </button>
        {showIosHelp ? <p className="inventory-hint">من زر المشاركة في Safari اختر «إضافة إلى الشاشة الرئيسية».</p> : null}
      </div>
    );
  }

  return null;
}
