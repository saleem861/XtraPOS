import { CirclePlus } from "lucide-react";
import { distinctBy } from "../distinct";
import { useEffect, useId, useRef, useState } from "react";
import { findValue, matchValues, type AttributeValue } from "../api/itemCreate";

/**
 * خاصية من قائمة مقيّدة: الاقتراحات أثناء الكتابة، والتعبئة تلقائية بأول قيمة تبدأ بما كُتب.
 * Enter يعتمد المقترح المحدد ثم ينتقل للخانة التالية. زر «+» يضيف قيمة جديدة إلى القائمة.
 * autoFill={false} (التاجر): اقتراحات فقط دون إكمال النص، ولا يُعتمد مقترح إلا إذا اختاره المستخدم.
 */
export function AttributeField({ label, value, values, required, step, disabled, autoFill = true, onChange, onEnter, onAdd }: {
  label: string;
  value: string;
  values: AttributeValue[];
  required?: boolean;
  step: number;
  disabled?: boolean;
  autoFill?: boolean;
  onChange: (value: string) => void;
  onEnter: () => void;
  onAdd?: (typed: string) => void;
}) {
  const [open, setOpen] = useState(false);
  const [active, setActive] = useState(0);
  // اختار المستخدم مقترحاً بالأسهم أو بتمرير الماوس: Enter يعتمده حتى لو كانت الخانة فارغة.
  const [navigated, setNavigated] = useState(false);
  const id = useId();
  const inputRef = useRef<HTMLInputElement>(null);
  const completion = useRef<{ typed: string; full: string } | null>(null);
  const matches = distinctBy(matchValues(values, value), (item) => item.value);
  const known = findValue(values, value);
  const unknown = value.trim() !== "" && !known;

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
    const full = autoFill && adding && next.trim() ? matchValues(values, next, 50).find((item) => item.value.length > next.length && item.value.startsWith(next))?.value : undefined;
    completion.current = full ? { typed: next, full } : null;
    onChange(full ?? next);
  }

  function choose(text: string) {
    completion.current = null;
    setNavigated(false);
    onChange(text);
    setOpen(false);
  }

  return (
    <div className={unknown ? "purchase-field item-attr is-unknown" : "purchase-field item-attr"}>
      <label htmlFor={id}>{label}{required ? <span className="item-required" aria-label="إلزامي"> *</span> : null}</label>
      <div className="supplier-bank-row">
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
          aria-invalid={unknown ? true : undefined}
          onFocus={(event) => { setNavigated(false); setActive(0); event.currentTarget.select(); }}
          onMouseDown={() => setOpen(true)}
          onBlur={() => {
            window.setTimeout(() => setOpen(false), 150);
            if (known && known.value !== value) onChange(known.value);
          }}
          onChange={(event) => type(event.target.value, event.nativeEvent)}
          onKeyDown={(event) => {
            if (event.key === "ArrowDown") {
              event.preventDefault();
              const wasOpen = open;
              setOpen(true);
              setActive((index) => (wasOpen && (navigated || (autoFill && value.trim())) ? Math.min(matches.length - 1, index + 1) : 0));
              setNavigated(true);
            }
            else if (event.key === "ArrowUp") { event.preventDefault(); setActive((index) => Math.max(0, index - 1)); setNavigated(true); }
            else if (event.key === "Escape") setOpen(false);
            else if (event.key === "Enter") {
              event.preventDefault();
              event.stopPropagation();
              const highlighted = open && matches.length > 0 ? matches[Math.min(active, matches.length - 1)] : undefined;
              const picked = navigated && highlighted
                ? highlighted.value
                : known
                  ? known.value
                  : autoFill && value.trim() && highlighted ? highlighted.value : null;
              if (picked) choose(picked);
              else setOpen(false);
              onEnter();
            }
          }}
        />
        {onAdd ? (
          <button
            type="button"
            className="supplier-bank-add"
            aria-label={`إضافة إلى قائمة ${label}`}
            title={`إضافة إلى قائمة ${label}`}
            disabled={disabled}
            onMouseDown={(event) => event.preventDefault()}
            onClick={() => onAdd(known ? "" : value.trim())}
          >
            <CirclePlus aria-hidden="true" />
          </button>
        ) : null}
      </div>
      {unknown ? <small className="purchase-hint">غير موجودة في القائمة. اخترها من الاقتراحات أو أضفها بزر +.</small> : null}
      {open && !disabled && matches.length > 0 ? (
        <ul className="purchase-suggestions" role="listbox" aria-label={`قائمة ${label}`}>
          {matches.map((item, index) => (
            <li key={item.attributeValueId}>
              <button
                type="button"
                role="option"
                tabIndex={-1}
                aria-selected={navigated ? index === active : item === known || (autoFill && value.trim() !== "" && index === active)}
                onMouseEnter={() => { setActive(index); setNavigated(true); }}
                onMouseDown={(event) => event.preventDefault()}
                onClick={() => { choose(item.value); onEnter(); }}
              >
                {item.value}
              </button>
            </li>
          ))}
        </ul>
      ) : null}
    </div>
  );
}
