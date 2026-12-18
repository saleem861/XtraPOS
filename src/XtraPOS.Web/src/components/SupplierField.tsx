import { useId, useState } from "react";
import { distinctBy } from "../distinct";
import { exactSupplier, matchSuppliers } from "../api/purchases";

/**
 * التاجر: الاقتراحات تظهر أثناء الكتابة ولا يُكمَل النص تلقائياً (طلب المالك 18/12/2026):
 * ما يكتبه المستخدم يبقى كما هو، ويختار التاجر من القائمة بالنقر أو بالأسهم ثم Enter.
 * Enter دون اختيار يُبقي النص المكتوب وينتقل للخانة التالية.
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
  const matches = distinctBy(matchSuppliers(suppliers, value), (name) => name);
  const known = exactSupplier(suppliers, value);

  function type(next: string) {
    setActive(0);
    setNavigated(false);
    setOpen(true);
    onChange(next);
  }

  function choose(name: string) {
    setNavigated(false);
    onChange(name);
    setOpen(false);
  }

  return (
    <div className="purchase-field purchase-supplier">
      <label htmlFor={id}>{label}</label>
      <input
        id={id}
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
        onChange={(event) => type(event.target.value)}
        onKeyDown={(event) => {
          if (event.key === "ArrowDown") {
            event.preventDefault();
            setOpen(true);
            setActive((index) => (navigated ? Math.min(matches.length - 1, index + 1) : 0));
            setNavigated(true);
          }
          else if (event.key === "ArrowUp") { event.preventDefault(); setActive((index) => Math.max(0, index - 1)); setNavigated(true); }
          else if (event.key === "Escape") setOpen(false);
          else if (event.key === "Enter") {
            event.preventDefault();
            event.stopPropagation();
            const highlighted = open && matches.length > 0 ? matches[Math.min(active, matches.length - 1)] : undefined;
            const picked = navigated && highlighted ? highlighted : known && known !== value ? known : null;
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
                aria-selected={navigated ? index === active : name === known}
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
