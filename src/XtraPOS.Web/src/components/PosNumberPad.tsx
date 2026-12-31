import type { ReactNode } from "react";
import { Keyboard } from "lucide-react";
import { isPhoneUi } from "../centralHost/mobile";

const PAD_KEYS = ["Del", "/", "*", "BS", "7", "8", "9", "-", "4", "5", "6", "+", "1", "2", "3", "Enter", "0", "."];

export function PosNumberPad({ onKey }: { onKey: (key: string) => void }) {
  return (
    <div className="pos-side-pad" dir="ltr">
      {PAD_KEYS.map((key) => (
        <button
          key={key}
          type="button"
          className={key === "Enter" ? "is-enter" : key === "0" ? "is-wide" : undefined}
          onMouseDown={(event) => event.preventDefault()}
          aria-label={key === "Enter" ? "إدخال" : `مفتاح ${key}`}
          onClick={() => onKey(key)}
        >{key === "Enter" ? "إدخال" : key}</button>
      ))}
    </div>
  );
}

// بطاقة «لوحة الأرقام» الموحّدة: بشكل وقياس لوحة الأرقام في FullKeyboard، ملتصقة بأسفل الشريط الأيمن في كل الشاشات.
// الشكل والموضع في app.css (.pos-sidebar.pos-pro > .pos-pad-card)، فلا تُضاف أنماط خاصة بشاشة (الاستثناء: شاشة البيع pos-pad-sale على التابلت، أزرارها أعلى للمس).
export function PosPadCard({ onKey, extra, className }: {
  onKey: (key: string) => void;
  extra?: ReactNode;
  className?: string;
}) {
  // الموبايل: لوحة أرقام الهاتف نفسه تكفي.
  if (isPhoneUi()) return null;
  return (
    <section className={className ? `pos-side-card pos-pad-card ${className}` : "pos-side-card pos-pad-card"}>
      <h3>
        <Keyboard aria-hidden="true" />لوحة الأرقام
        {extra}
      </h3>
      <PosNumberPad onKey={onKey} />
    </section>
  );
}
