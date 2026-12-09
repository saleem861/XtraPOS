import { useEffect, useId, useRef, useState } from "react";
import { distinctBy } from "../distinct";
import { exactSupplier, matchSuppliers } from "../api/purchases";

/**
 * التاجر: الاقتراحات تظهر أثناء الكتابة، والتعبئة تلقائية: يُكمَل أول اسم يبدأ بما كُتب ويبقى الباقي محدداً.
 * الأسهم تتنقل بين الاقتراحات، وEnter يعتمد المحدد ثم ينتقل للخانة التالية.
 */
export function SupplierField({ value, suppliers, disabled, onChange, onEnter, step, label = "التاجر" }: {
  value: string;
  suppliers: string[];
  disabled?: boolean;
  onChange: (value: string) => void;
  onEnter?: () => void;
  step?: number;
  label?: string;
}) {
  const [open, setOpen] = useState(false);
  const [active, setActive] = useState(0);
  // اختيار مقترح بالأسهم أو بتمرير الماوس: Enter يعتمده حتى لو كانت الخانة فارغة.
  const [navigated, setNavigated] = useState(false);
  const id = useId();
  const inputRef = useRef<HTMLInputElement>(null);
  const completion = useRef<{ typed: string; full: string } | null>(null);
  const matches = distinctBy(matchSuppliers(suppliers, value), (name) => name);
  const known = exactSupplier(suppliers, value);

  useEffect(() => {
    const pending = completion.current;
    const input = inputRef.current;
    if (!pending || !input || input.value !== pending.full || document.activeElement !== input) return;
    input.setSelectionRange(pending.typed.length, pending.full.length);
  }, [value]);

  function type(next: string, native: Event) {
    setActive(0);
    setNavigated(false);
    setOpen(true);
    const adding = typeof InputEvent !== "undefined" && native instanceof InputEvent ? native.inputType.startsWith("insert") : next.length > value.length;
    const lower = next.toLocaleLowerCase();
    const full = adding && next.trim() ? suppliers.find((name) => name.toLocaleLowerCase().startsWith(lower) && name.length > next.length) : undefined;
    completion.current = full ? { typed: next, full } : null;
    onChange(full ?? next);
  }

  function choose(name: string) {
    completion.current = null;
    setNavigated(false);
    onChange(name);
    setOpen(false);
  }

  return (
    <div className="purchase-field purchase-supplier">
      <label htmlFor={id}>{label}</label>
      <input
        id={id}
        ref={inputRef}
        data-step={step}
        value={value}
        disabled={disabled}
        maxLength={200}
        autoComplete="off"
        role="combobox"
        aria-expanded={open && matches.length > 0}
        placeholder="اكتب أو اختر من السجل"
        onFocus={(event) => { setOpen(true); setNavigated(false); setActive(0); event.currentTarget.select(); }}
        onBlur={() => window.setTimeout(() => setOpen(false), 150)}
        onChange={(event) => type(event.target.value, event.nativeEvent)}
        onKeyDown={(event) => {
          if (event.key === "ArrowDown") {
            event.preventDefault();
            setOpen(true);
            setActive((index) => (navigated || value.trim() ? Math.min(matches.length - 1, index + 1) : 0));
            setNavigated(true);
          }
          else if (event.key === "ArrowUp") { event.preventDefault(); setActive((index) => Math.max(0, index - 1)); setNavigated(true); }
          else if (event.key === "Escape") setOpen(false);
          else if (event.key === "Enter") {
            event.preventDefault();
            event.stopPropagation();
            const highlighted = open && matches.length > 0 ? matches[Math.min(active, matches.length - 1)] : undefined;
            const picked = navigated && highlighted ? highlighted : open && value.trim() && !known && highlighted ? highlighted : null;
            if (picked) choose(picked);
            else setOpen(false);
            onEnter?.();
          }
        }}
      />
      {value.trim() && !known && !disabled ? <small className="purchase-hint">تاجر جديد: يُضاف إلى السجل مع أول فاتورة.</small> : null}
      {open && !disabled && matches.length > 0 ? (
        <ul className="purchase-suggestions" role="listbox" aria-label="التجار">
          {matches.map((name, index) => (
            <li key={name}>
              <button
                type="button"
                role="option"
                tabIndex={-1}
                aria-selected={navigated ? index === active : name === known || index === active}
                onMouseEnter={() => { setActive(index); setNavigated(true); }}
                onMouseDown={(event) => event.preventDefault()}
                onClick={() => { choose(name); onEnter?.(); }}
              >
                {name}
              </button>
            </li>
          ))}
        </ul>
      ) : null}
    </div>
  );
}
