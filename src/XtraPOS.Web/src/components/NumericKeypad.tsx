import { isPhoneUi } from "../centralHost/mobile";

export function NumericKeypad({
  allowDecimal = false,
  onDigit,
  onClear,
  onToggleSign,
}: {
  allowDecimal?: boolean;
  onDigit: (digit: string) => void;
  onClear: () => void;
  /** يضيف زر «±» لجعل القيمة سالبة (الكمية السالبة = مرتجع). */
  onToggleSign?: () => void;
}) {
  const keys = allowDecimal
    ? ["1", "2", "3", "4", "5", "6", "7", "8", "9", "مسح", "0", "."]
    : ["1", "2", "3", "4", "5", "6", "7", "8", "9", "مسح", "0"];
  if (onToggleSign && !allowDecimal) keys.push("±");
  // الموبايل: لوحة أرقام الهاتف نفسه تكفي (زر «±» يبقى في نافذة الكمية).
  if (isPhoneUi()) return null;

  return (
    <div className={`pos-pad pos-num-pad numeric-keypad${allowDecimal ? " is-decimal" : ""}${onToggleSign && !allowDecimal ? " has-sign" : ""}`} dir="ltr">
      {keys.map((key) => (
        <button
          key={key}
          type="button"
          className={key === "مسح" ? "pos-num-clear numeric-keypad-key" : key === "±" ? "pos-num-sign numeric-keypad-key" : "numeric-keypad-key"}
          aria-label={key === "±" ? "سالب / موجب" : undefined}
          onMouseDown={(event) => event.preventDefault()}
          onClick={() => {
            if (key === "مسح") { onClear(); return; }
            if (key === "±") { onToggleSign?.(); return; }
            onDigit(key);
          }}
        >{key}</button>
      ))}
    </div>
  );
}
