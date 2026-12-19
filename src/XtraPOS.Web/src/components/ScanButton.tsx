// زر الكاميرا لمسح الباركود أو QR (طلب المالك 19 ديسمبر 2026): في الهاتف فقط، بجانب خانات رقم الصنف والبحث.
// يفتح الكاميرا الخلفية بملء الشاشة، وأول رمز يُقرأ يُكتب في الخانة كأن المستخدم كتبه وضغط بحث.
import { useEffect, useRef, useState, type ReactNode } from "react";
import { createPortal } from "react-dom";
import { Flashlight, ScanBarcode, X } from "lucide-react";
import { scanAvailable, startCodeScan, type CodeScan } from "../scan/codeScanner";
import "./scanButton.css";

/** بعد أن تُكتب القيمة المقروءة وتُرسم الشاشة: كأن المستخدم ضغط بحث (submit) أو Enter في الخانة. */
function afterScan(button: HTMLElement | null, then: "submit" | "enter" | undefined) {
  if (!then || !button) return;
  window.setTimeout(() => {
    if (then === "submit") {
      const form = button.closest("form");
      if (!form) return;
      if (typeof form.requestSubmit === "function") form.requestSubmit();
      else form.dispatchEvent(new Event("submit", { bubbles: true, cancelable: true }));
      return;
    }
    const input = button.closest(".scan-wrap, .scan-field")?.querySelector("input");
    input?.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", code: "Enter", bubbles: true, cancelable: true }));
  }, 60);
}

export function ScanButton({ onScan, className, label = "مسح باركود بالكاميرا", then }: {
  onScan: (text: string) => void;
  className?: string;
  label?: string;
  /** submit: يرسل النموذج الذي فيه الزر. enter: يضغط Enter في خانة ScanWrap أو ‎.scan-field‎. */
  then?: "submit" | "enter";
}) {
  const [open, setOpen] = useState(false);
  const buttonRef = useRef<HTMLButtonElement>(null);
  if (!scanAvailable()) return null;
  return (
    <>
      <button
        ref={buttonRef}
        type="button"
        className={className ? `scan-button ${className}` : "scan-button"}
        aria-label={label}
        title={label}
        onClick={() => setOpen(true)}
      >
        <ScanBarcode aria-hidden="true" />
      </button>
      {open ? <CodeScannerOverlay onClose={() => setOpen(false)} onScan={(text) => { setOpen(false); onScan(text); afterScan(buttonRef.current, then); }} /> : null}
    </>
  );
}

/**
 * يلف خانة إدخال عادية فيضع زر الكاميرا داخلها عند طرفها (يسار الخانة). خارج الهاتف يعيد الخانة كما هي
 * فلا يتغير شيء في الحاسوب والتابلت.
 */
export function ScanWrap({ children, onScan, className, then }: { children: ReactNode; onScan: (text: string) => void; className?: string; then?: "submit" | "enter" }) {
  if (!scanAvailable()) return <>{children}</>;
  return (
    <span className={className ? `scan-wrap ${className}` : "scan-wrap"}>
      {children}
      <ScanButton className="scan-wrap-button" onScan={onScan} then={then} />
    </span>
  );
}

export function CodeScannerOverlay({ onScan, onClose }: { onScan: (text: string) => void; onClose: () => void }) {
  const videoRef = useRef<HTMLVideoElement>(null);
  const scanRef = useRef<CodeScan | null>(null);
  const [error, setError] = useState("");
  const [ready, setReady] = useState(false);
  const [torchOn, setTorchOn] = useState(false);
  const [hasTorch, setHasTorch] = useState(false);
  const handlers = useRef({ onScan, onClose });
  useEffect(() => { handlers.current = { onScan, onClose }; });

  useEffect(() => {
    const video = videoRef.current;
    if (!video) return;
    let cancelled = false;
    const closing = new AbortController();
    startCodeScan(video, (text) => {
      navigator.vibrate?.(60);
      handlers.current.onScan(text);
    }, closing.signal).then((scan) => {
      if (cancelled) { scan.stop(); return; }
      scanRef.current = scan;
      setHasTorch(Boolean(scan.torch));
      setReady(true);
    }).catch((failure: unknown) => {
      if (cancelled) return;
      const name = (failure as { name?: string })?.name ?? "";
      setError(name === "NotAllowedError" || name === "SecurityError"
        ? "لم يُسمح باستخدام الكاميرا. اسمح للموقع بالكاميرا من إعدادات المتصفح ثم أعد المحاولة."
        : name === "NotFoundError" || name === "OverconstrainedError"
          ? "لم نجد كاميرا في هذا الجهاز."
          : "تعذر تشغيل الكاميرا. أغلق النافذة وأعد المحاولة.");
    });
    return () => {
      cancelled = true;
      closing.abort();
      scanRef.current?.stop();
      scanRef.current = null;
    };
  }, []);

  useEffect(() => {
    const onKey = (event: KeyboardEvent) => { if (event.key === "Escape") handlers.current.onClose(); };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, []);

  async function toggleTorch() {
    const next = !torchOn;
    if (await scanRef.current?.torch?.(next)) setTorchOn(next);
  }

  return createPortal(
    <div className="code-scanner" role="dialog" aria-modal="true" aria-label="مسح الباركود">
      <video ref={videoRef} className="code-scanner-video" playsInline muted />
      <div className="code-scanner-shade" aria-hidden="true">
        <div className={ready ? "code-scanner-frame is-ready" : "code-scanner-frame"}><span /></div>
      </div>
      <header className="code-scanner-top">
        <strong>امسح الباركود أو رمز QR</strong>
        <button type="button" aria-label="إغلاق الكاميرا" onClick={onClose}><X aria-hidden="true" /></button>
      </header>
      <footer className="code-scanner-bottom">
        {error
          ? <p className="code-scanner-error" role="alert">{error}</p>
          : <p>{ready ? "ضع الرمز داخل الإطار" : "جاري تشغيل الكاميرا..."}</p>}
        {hasTorch ? (
          <button type="button" className={torchOn ? "code-scanner-torch is-on" : "code-scanner-torch"} aria-pressed={torchOn} onClick={() => void toggleTorch()}>
            <Flashlight aria-hidden="true" />{torchOn ? "إطفاء الضوء" : "تشغيل الضوء"}
          </button>
        ) : null}
      </footer>
    </div>,
    document.body,
  );
}
