import { CircleAlert, X } from "lucide-react";
import { useEffect, useRef } from "react";
import "./failureDialog.css";

/**
 * نافذة فشل مركزية (حوار قرار قصير): تظهر فوق الشاشة على الموبايل والأجهزة الكبيرة،
 * فلا يفوت المستخدم سبب الفشل حتى لو كان نازلاً في نموذج طويل. Enter أو Escape أو «حسناً» تغلقها.
 */
export function FailureDialog({ title, message, onClose }: { title: string; message: string; onClose: () => void }) {
  const okButton = useRef<HTMLButtonElement>(null);
  const opener = useRef<Element | null>(null);

  useEffect(() => {
    opener.current = document.activeElement;
    okButton.current?.focus();
    return () => {
      if (opener.current instanceof HTMLElement && opener.current.isConnected) opener.current.focus();
    };
  }, []);

  return (
    <div className="purchase-dialog-backdrop failure-dialog-backdrop" role="presentation">
      <div
        className="purchase-dialog failure-dialog"
        role="alertdialog"
        aria-modal="true"
        aria-labelledby="failure-dialog-title"
        aria-describedby="failure-dialog-message"
        data-own-enter=""
        onKeyDown={(event) => {
          if (event.key === "Escape" || event.key === "Enter") {
            event.preventDefault();
            event.stopPropagation();
            onClose();
          }
        }}
      >
        <button type="button" className="failure-dialog-close" aria-label="إغلاق" onClick={onClose}>
          <X aria-hidden="true" />
        </button>
        <h3 id="failure-dialog-title"><CircleAlert aria-hidden="true" />{title}</h3>
        <p id="failure-dialog-message">{message}</p>
        <div className="purchase-dialog-actions">
          <button ref={okButton} type="button" className="primary-button" onClick={onClose}>حسناً</button>
        </div>
      </div>
    </div>
  );
}
