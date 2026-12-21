import { useEffect, useLayoutEffect, useRef, useState, type FormEvent, type KeyboardEvent } from "react";
import { NumericKeypad } from "./NumericKeypad";

function prefersFinePointer(): boolean {
  if (typeof window.matchMedia !== "function") return true;
  return window.matchMedia("(pointer: fine)").matches;
}

function appendDigit(current: string, digit: string, fresh: boolean, allowDecimal: boolean): string {
  const base = fresh ? "" : current;
  if (digit === ".") {
    if (!allowDecimal || base.includes(".")) return base || (allowDecimal ? "0" : "");
    return `${base || "0"}.`;
  }
  const next = `${base}${digit}`.replace(/^0+(?=\d)/, "");
  if (!allowDecimal) return next;
  const fraction = next.split(".")[1];
  if ((fraction?.length ?? 0) > 2) return base;
  return next;
}

export function NumericEditModal({
  title,
  ariaLabel,
  inputLabel,
  initialValue,
  allowDecimal,
  allowNegative = false,
  error,
  resetLabel,
  placeholder,
  onConfirm,
  onCancel,
  onReset,
}: {
  title: string;
  ariaLabel: string;
  inputLabel: string;
  initialValue: string;
  allowDecimal: boolean;
  /** يسمح بقيمة سالبة عبر زر «±» أو مفتاح «-» (للكمية: السالب مرتجع). */
  allowNegative?: boolean;
  error: string;
  resetLabel?: string;
  /** يظهر باهتاً حين يكون المربع فارغاً (مثل الصفر الباهت في الجرد). */
  placeholder?: string;
  onConfirm: (value: string) => void;
  onCancel: () => void;
  onReset?: () => void;
}) {
  const [finePointer, setFinePointer] = useState(prefersFinePointer);
  const [value, setValue] = useState(initialValue);
  const [fresh, setFresh] = useState(true);
  // عدد مرات ضغط الإشارة قبل كتابة أي رقم: الرقم القديم يبقى مظللاً ويستبدله أول رقم مع حفظ الإشارة.
  const [freshSigns, setFreshSigns] = useState(0);
  const inputRef = useRef<HTMLInputElement>(null);
  const [frame, setFrame] = useState<{ top: number; height: number } | null>(null);

  useEffect(() => {
    if (typeof window.matchMedia !== "function") return;
    const query = window.matchMedia("(pointer: fine)");
    const apply = () => setFinePointer(query.matches);
    query.addEventListener("change", apply);
    return () => query.removeEventListener("change", apply);
  }, []);

  useEffect(() => {
    if (finePointer || !window.visualViewport) return;
    const viewport = window.visualViewport;
    const apply = () => setFrame({ top: viewport.offsetTop, height: viewport.height });
    apply();
    viewport.addEventListener("resize", apply);
    viewport.addEventListener("scroll", apply);
    return () => {
      viewport.removeEventListener("resize", apply);
      viewport.removeEventListener("scroll", apply);
    };
  }, [finePointer]);

  useLayoutEffect(() => {
    const input = inputRef.current;
    if (!freshSigns || !input) return;
    input.focus();
    input.setSelectionRange(input.value.startsWith("-") ? 1 : 0, input.value.length);
  }, [freshSigns]);

  function push(digit: string) {
    setValue((current) => {
      const negative = current.startsWith("-");
      const next = appendDigit(negative ? current.slice(1) : current, digit, fresh, allowDecimal);
      return negative && (!fresh || freshSigns > 0) ? `-${next}` : next;
    });
    setFresh(false);
  }

  function toggleSign() {
    setValue((current) => (current.startsWith("-") ? current.slice(1) : `-${current}`));
    if (fresh) setFreshSigns((count) => count + 1);
  }

  function onKeyDown(event: KeyboardEvent<HTMLFormElement>) {
    if (event.key === "Enter") {
      event.preventDefault();
      onConfirm(value);
      return;
    }
    if (event.key === "Escape") {
      event.preventDefault();
      onCancel();
      return;
    }
    if (!finePointer) return;
    const numpad = /^Numpad([0-9])$/.exec(event.code);
    if (/^[0-9]$/.test(event.key) || numpad) {
      event.preventDefault();
      push(numpad ? numpad[1] : event.key);
      return;
    }
    if (allowNegative && (event.key === "-" || event.code === "NumpadSubtract")) {
      event.preventDefault();
      toggleSign();
      return;
    }
    if (allowDecimal && (event.key === "." || event.key === "," || event.code === "NumpadDecimal")) {
      event.preventDefault();
      push(".");
      return;
    }
    if (event.key === "Backspace" || event.key === "Delete") {
      event.preventDefault();
      setFresh(false);
      setValue((current) => event.key === "Delete" ? "" : current.slice(0, -1));
      return;
    }
    if (event.key.length === 1) event.preventDefault();
  }

  function onInput(next: string) {
    const normalized = next.replace(",", ".");
    const sign = allowNegative && normalized.startsWith("-") ? "-" : "";
    const digits = sign ? normalized.slice(1) : normalized;
    if (allowDecimal) {
      if (!/^\d*\.?\d{0,2}$/.test(digits)) return;
    } else if (!/^\d*$/.test(digits)) return;
    setValue(sign + digits.replace(/^0+(?=\d)/, ""));
    setFresh(false);
  }

  return (
    <div
      className={finePointer ? "pos-overlay" : "pos-overlay pos-overlay-top pos-num-overlay"}
      style={frame ? { top: frame.top, height: frame.height, bottom: "auto" } : undefined}
    >
      <form
        className={`pos-modal pos-qty-modal pos-num-modal${allowDecimal ? " pos-num-money" : ""}${finePointer ? "" : " pos-num-touch"}`}
        role="dialog"
        aria-label={ariaLabel}
        onSubmit={(event: FormEvent) => { event.preventDefault(); onConfirm(value); }}
        onKeyDown={onKeyDown}
      >
        {finePointer ? <button className="pos-num-close" type="button" aria-label="إغلاق" onClick={onCancel}>×</button> : null}
        <h3 className="pos-qty-title">{title}</h3>
        <input
          ref={inputRef}
          className="pos-qty-figure"
          aria-label={inputLabel}
          type="text"
          inputMode={finePointer ? "none" : allowDecimal ? "decimal" : "numeric"}
          readOnly={finePointer}
          autoFocus
          placeholder={placeholder}
          value={value}
          onFocus={(event) => { if (fresh && !freshSigns) event.currentTarget.select(); }}
          onChange={(event) => onInput(event.target.value)}
        />
        {allowNegative && !finePointer ? (
          <button className="nav-button pos-num-sign-touch" type="button" aria-label="سالب / موجب" onClick={toggleSign}>± سالب (مرتجع)</button>
        ) : null}
        {error ? <p className="status-error">{error}</p> : null}
        {finePointer ? (
          <NumericKeypad
            allowDecimal={allowDecimal}
            onDigit={push}
            onClear={() => { setValue(""); setFresh(false); }}
            onToggleSign={allowNegative ? toggleSign : undefined}
          />
        ) : null}
        <div className="pos-modal-actions pos-qty-actions">
          <button className="primary-button" type="submit">تأكيد</button>
          <button className="nav-button" type="button" onClick={onCancel}>إلغاء</button>
        </div>
        {resetLabel && onReset ? <button className="pos-num-reset" type="button" onClick={onReset}>{resetLabel}</button> : null}
      </form>
    </div>
  );
}
