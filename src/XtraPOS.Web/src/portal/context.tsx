import { createContext, useCallback, useContext, useEffect, useRef, type FormEvent, type ReactNode } from "react";
import { X } from "lucide-react";
import type { Language, Me, PortalConfig } from "./api";

export interface PortalContextValue {
  language: Language;
  config: PortalConfig;
  me: Me | null;
  /** النص بلغة الواجهة. */
  t: (ar: string, en: string) => string;
  /** ينفذ العملية، وإن طلب الخادم تأكيد الهوية يفتح نافذتها ثم يكملها. */
  guard: <T>(action: () => Promise<T>) => Promise<T>;
  refreshMe: () => Promise<void>;
}

export const PortalContext = createContext<PortalContextValue | null>(null);

export function usePortal(): PortalContextValue {
  const value = useContext(PortalContext);
  if (!value) throw new Error("PortalContext");
  return value;
}

export const errorText = (error: unknown): string => (error instanceof Error ? error.message : String(error));

/** ألغى العميل نافذة التأكيد: ليس خطأً يُعرض. */
export class Cancelled extends Error {}

export function Dialog({ title, onClose, children, onSubmit }: { title: string; onClose: () => void; children: ReactNode; onSubmit?: () => void }) {
  const { t } = usePortal();
  const box = useRef<HTMLFormElement>(null);
  const close = useRef(onClose);
  useEffect(() => {
    close.current = onClose;
  });
  useEffect(() => {
    const before = document.activeElement as HTMLElement | null;
    const first = box.current?.querySelector<HTMLElement>("input, select, textarea, .pt-main") ?? box.current;
    first?.focus();
    return () => before?.focus?.();
  }, []);

  const onKey = useCallback((event: React.KeyboardEvent) => {
    if (event.key === "Escape") {
      event.stopPropagation();
      close.current();
      return;
    }
    if (event.key !== "Tab") return;
    const items = [...(box.current?.querySelectorAll<HTMLElement>("button:not(:disabled), input:not(:disabled), select, textarea, a[href]") ?? [])];
    if (!items.length) return;
    const edge = event.shiftKey ? items[0] : items[items.length - 1];
    if (document.activeElement === edge) {
      event.preventDefault();
      (event.shiftKey ? items[items.length - 1] : items[0]).focus();
    }
  }, []);

  return (
    <div className="pt-overlay" onKeyDown={onKey}>
      <form
        ref={box}
        className="pt-dialog"
        role="dialog"
        aria-modal="true"
        aria-label={title}
        tabIndex={-1}
        onSubmit={(event: FormEvent) => {
          event.preventDefault();
          event.stopPropagation();
          onSubmit?.();
        }}
      >
        <header>
          <h2>{title}</h2>
          <button type="button" className="pt-icon" aria-label={t("إغلاق", "Close")} onClick={onClose}><X aria-hidden="true" /></button>
        </header>
        {children}
      </form>
    </div>
  );
}

export function Stepper({ label, value, min, max, onChange }: { label: string; value: number; min: number; max: number; onChange: (value: number) => void }) {
  const { t } = usePortal();
  return (
    <div className="pt-stepper" role="group" aria-label={label}>
      <span>{label}</span>
      <button type="button" aria-label={t(`إنقاص ${label}`, `Fewer ${label}`)} disabled={value <= min} onClick={() => onChange(value - 1)}>−</button>
      <output aria-live="polite">{value}</output>
      <button type="button" aria-label={t(`زيادة ${label}`, `More ${label}`)} disabled={value >= max} onClick={() => onChange(value + 1)}>+</button>
    </div>
  );
}
