import { FullKeyboard } from "./FullKeyboard";
import { KeyboardToggle, useFullKeyboardVisible } from "./keyboardVisibility";

/**
 * «لوحة المفاتيح الكاملة القابلة للإخفاء» مثبّتة أسفل النافذة، للشاشات التي لا تملأ الشاشة
 * (مثل استعراض الأصناف). يُترك تحت المحتوى فراغ بارتفاعها حتى لا تغطي آخره. على الكمبيوتر فقط.
 */
export function KeyboardDock({ onEnter, lettersOnly = false }: { onEnter: () => void; lettersOnly?: boolean }) {
  const [visible] = useFullKeyboardVisible();
  const desktop = typeof window.matchMedia === "function" && window.matchMedia("(pointer: fine) and (hover: hover)").matches;
  if (!desktop) return null;
  return (
    <>
      <div className={visible ? "keyboard-dock-spacer is-open" : "keyboard-dock-spacer"} aria-hidden="true" />
      <div className="keyboard-dock" role="region" aria-label="لوحة المفاتيح">
        <KeyboardToggle lettersOnly={lettersOnly} />
        {visible ? <FullKeyboard withPad={!lettersOnly} onEnter={onEnter} /> : null}
      </div>
    </>
  );
}
