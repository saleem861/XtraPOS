import { useEffect, useRef } from "react";
import "./successToast.css";

export interface SuccessNotice {
  /** يتغير مع كل حفظ، فتظهر الرسالة من جديد ولو تكرر النص. */
  id: number;
  title: string;
  detail?: string;
}

export const SUCCESS_TOAST_MS = 3500;

/**
 * رسالة نجاح وسط الشاشة (موبايل وشاشات كبيرة) تختفي وحدها أو بلمسها.
 * لا تأخذ التركيز ولا تحجب الشاشة: يبقى إدخال الصنف التالي وقارئ الباركود يعملان.
 */
export function SuccessToast({ notice, onClose }: { notice: SuccessNotice | null; onClose: () => void }) {
  const close = useRef(onClose);
  useEffect(() => { close.current = onClose; });
  const id = notice?.id;

  useEffect(() => {
    if (id === undefined) return;
    const timer = window.setTimeout(() => close.current(), SUCCESS_TOAST_MS);
    return () => window.clearTimeout(timer);
  }, [id]);

  return (
    <div className="success-toast-layer" role="status">
      {notice ? (
        <div key={notice.id} className="success-toast" onMouseDown={(event) => event.preventDefault()} onClick={onClose}>
          <svg className="success-toast-icon" viewBox="0 0 52 52" aria-hidden="true">
            <circle cx="26" cy="26" r="24" />
            <path d="M15 27.5l7.5 7.5L37.5 19" />
          </svg>
          <strong>{notice.title}</strong>
          {notice.detail ? <span>{notice.detail}</span> : null}
        </div>
      ) : null}
    </div>
  );
}
