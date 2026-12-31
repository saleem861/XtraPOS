import { useRef, useState } from "react";

// ترتيب لوحة اللمس في ويندوز (عربي 101 وإنجليزي): ثلاثة صفوف حروف ثم صف المسافة، ولكل صف نسخته مع Shift.
type Rows = [string[], string[], string[]];

const arabicRows: Rows = [
  ["ض", "ص", "ث", "ق", "ف", "غ", "ع", "ه", "خ", "ح", "ج", "د"],
  ["ش", "س", "ي", "ب", "ل", "ا", "ت", "ن", "م", "ك", "ط"],
  ["ئ", "ء", "ؤ", "ر", "لا", "ى", "ة", "و", "ز", "ظ", "ذ"],
];
const arabicShiftRows: Rows = [
  ["\u064e", "\u064b", "\u064f", "\u064c", "لإ", "إ", "‘", "÷", "×", "؛", "<", ">"],
  ["\u0650", "\u064d", "]", "[", "لأ", "أ", "ـ", "،", "/", ":", "\""],
  ["~", "\u0652", "}", "{", "لآ", "آ", "’", ",", ".", "؟", "\u0651"],
];
const englishRows: Rows = [
  ["q", "w", "e", "r", "t", "y", "u", "i", "o", "p"],
  ["a", "s", "d", "f", "g", "h", "j", "k", "l"],
  ["z", "x", "c", "v", "b", "n", "m", ",", ".", "?"],
];
const englishShiftRows: Rows = [
  englishRows[0].map((key) => key.toUpperCase()),
  englishRows[1].map((key) => key.toUpperCase()),
  ["Z", "X", "C", "V", "B", "N", "M", ";", ":", "!"],
];
const symbolRows: Rows = [
  ["1", "2", "3", "4", "5", "6", "7", "8", "9", "0", "-", "="],
  ["!", "@", "#", "$", "%", "^", "&", "*", "(", ")", "_"],
  ["،", "؛", "؟", ":", ".", "/", "\\", "+", "~", "\"", "'"],
];
const symbolShiftRows: Rows = [
  ["١", "٢", "٣", "٤", "٥", "٦", "٧", "٨", "٩", "٠", "٪", "ـ"],
  ["«", "»", "[", "]", "{", "}", "<", ">", "|", "`", "€"],
  [",", ";", "?", "÷", "×", "…", "°", "•", "–", "—", "₪"],
];

const hintDigits = ["1", "2", "3", "4", "5", "6", "7", "8", "9", "0"];
const LONG_PRESS_MS = 450;
const DOUBLE_TAP_MS = 400;

/** زر حرف: ضغطة تكتبه، والضغط المطوّل يكتب الرقم الصغير في زاويته (كما في ويندوز). */
function CharKey({ value, hint, onType }: { value: string; hint?: string; onType: (text: string) => void }) {
  const timer = useRef<number | undefined>(undefined);
  const held = useRef(false);
  const cancel = () => window.clearTimeout(timer.current);
  const start = () => {
    held.current = false;
    cancel();
    if (hint) timer.current = window.setTimeout(() => { held.current = true; onType(hint); }, LONG_PRESS_MS);
  };
  // الحركات وحدها لا تظهر على الزر، فتُعرض فوق كشيدة.
  const shown = /^[\u064b-\u0652]$/.test(value) ? `ـ${value}` : value;
  return (
    <button
      type="button"
      aria-label={value}
      onMouseDown={(event) => event.preventDefault()}
      onContextMenu={(event) => event.preventDefault()}
      onPointerDown={start}
      onPointerUp={cancel}
      onPointerLeave={cancel}
      onPointerCancel={cancel}
      onClick={() => {
        if (held.current) held.current = false;
        else onType(value);
      }}
    >
      {hint ? <small aria-hidden="true">{hint}</small> : null}
      {shown}
    </button>
  );
}

function FnKey({ label, name, className = "", pressed, onPress }: { label: string; name: string; className?: string; pressed?: boolean; onPress: () => void }) {
  return <button type="button" className={`is-special ${className}`} aria-label={name} aria-pressed={pressed} onMouseDown={(event) => event.preventDefault()} onClick={onPress}>{label}</button>;
}

function moveCaret(step: number) {
  const field = document.activeElement;
  if (!(field instanceof HTMLInputElement || field instanceof HTMLTextAreaElement) || field.selectionStart === null) return;
  const next = Math.min(field.value.length, Math.max(0, field.selectionStart + step));
  field.setSelectionRange(next, next);
}

export function writeFocused(text: string, remove = false, clear = false) {
  const field = document.activeElement;
  if (!(field instanceof HTMLInputElement || field instanceof HTMLTextAreaElement) || field.readOnly) return;
  const start = field.selectionStart ?? field.value.length;
  const end = field.selectionEnd ?? field.value.length;
  const from = clear ? 0 : remove && start === end ? Math.max(0, start - 1) : start;
  const next = clear ? "" : field.value.slice(0, from) + (remove ? "" : text) + field.value.slice(end);
  const prototype = field instanceof HTMLTextAreaElement ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
  const descriptor = Object.getOwnPropertyDescriptor(prototype, "value");
  descriptor?.set?.call(field, next);
  field.dispatchEvent(new Event("input", { bubbles: true }));
  const caret = from + (remove ? 0 : text.length);
  field.setSelectionRange(caret, caret);
}

const salesPad = ["Del", "/", "*", "BS", "7", "8", "9", "-", "4", "5", "6", "+", "1", "2", "3", "Enter", "0", "."];

function pressPad(key: string, onEnter: () => void) {
  if (key === "Enter") onEnter();
  else if (key === "Del") writeFocused("", true, true);
  else if (key === "BS") writeFocused("", true);
  else writeFocused(key);
}

/** withPad=false: الأحرف فقط، لشاشة فيها لوحة أرقام ثابتة أصلاً (فاتورة الشراء). */
export function FullKeyboard({ onEnter, withPad = true }: { onEnter: () => void; withPad?: boolean }) {
  const [language, setLanguage] = useState<"ar" | "en">("ar");
  const [symbols, setSymbols] = useState(false);
  // once: للحرف التالي فقط. lock: ضغطتان متتاليتان تثبّتانه.
  const [shift, setShift] = useState<"off" | "once" | "lock">("off");
  const shiftAt = useRef(0);
  const shifted = shift !== "off";
  const rows = symbols
    ? (shifted ? symbolShiftRows : symbolRows)
    : language === "ar"
      ? (shifted ? arabicShiftRows : arabicRows)
      : (shifted ? englishShiftRows : englishRows);

  const type = (text: string) => {
    writeFocused(text);
    if (shift === "once") setShift("off");
  };
  const pressShift = () => {
    const now = Date.now();
    const again = now - shiftAt.current < DOUBLE_TAP_MS;
    shiftAt.current = now;
    setShift((current) => current === "off" ? "once" : current === "once" && again ? "lock" : "off");
  };
  const rowKeys = (row: string[], hints = false) =>
    row.map((key, index) => <CharKey key={index} value={key} hint={hints ? hintDigits[index] : undefined} onType={type} />);

  return (
      <div className={withPad ? "new-customer-keys full-keyboard-screen-keyboard sales-keyboard" : "new-customer-keys full-keyboard-screen-keyboard sales-keyboard is-letters-only"} dir="ltr" aria-label="لوحة المفاتيح">
        <div className="nc-letters">
          <div style={{ gridTemplateColumns: `repeat(${rows[0].length + 1}, minmax(0, 1fr))` }}>
            {rowKeys(rows[0], !symbols)}
            <FnKey label="⌫" name="⌫" onPress={() => writeFocused("", true)} />
          </div>
          <div className="is-offset" style={{ gridTemplateColumns: `0.5fr repeat(${rows[1].length}, minmax(0, 1fr)) 1.5fr` }}>
            <span aria-hidden="true" />
            {rowKeys(rows[1])}
            <FnKey label="↵" name="Enter" onPress={onEnter} />
          </div>
          <div style={{ gridTemplateColumns: `repeat(${rows[2].length + 1}, minmax(0, 1fr))` }}>
            <FnKey label={shift === "lock" ? "⇪" : "⇧"} name="Shift" pressed={shifted} onPress={pressShift} />
            {rowKeys(rows[2])}
          </div>
          <div className="is-sales-actions">
            <FnKey className="is-text" label={symbols ? (language === "ar" ? "أ ب ت" : "abc") : "&123"} name="رموز" onPress={() => { setSymbols(!symbols); setShift("off"); }} />
            <button type="button" className="is-space" aria-label="مسافة" onMouseDown={(event) => event.preventDefault()} onClick={() => writeFocused(" ")} />
            <FnKey label="‹" name="تحريك المؤشر للخلف" onPress={() => moveCaret(-1)} />
            <FnKey label="›" name="تحريك المؤشر للأمام" onPress={() => moveCaret(1)} />
            <FnKey className="is-text" label={language === "ar" ? "ع" : "ENG"} name="اللغة" onPress={() => { setLanguage(language === "ar" ? "en" : "ar"); setSymbols(false); setShift("off"); }} />
          </div>
        </div>
        {withPad ? <div className="nc-pad sales-pad" dir="ltr">
          {salesPad.map((key) => (
            <button key={key} type="button" className={key === "Enter" ? "is-enter" : key === "0" ? "is-wide" : undefined} onMouseDown={(event) => event.preventDefault()} onClick={() => pressPad(key, onEnter)}>{key === "Enter" ? "إدخال" : key}</button>
          ))}
        </div> : null}
      </div>
  );
}
