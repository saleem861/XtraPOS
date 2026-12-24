import { useEffect, useRef, useState, type ReactNode } from "react";

export type Fail = (error: unknown, fallback: string) => void;

/** جدول على الشاشة العريضة، وبطاقات على الهاتف بلا تمرير أفقي. */
export function Rows<T>({ rows, id, columns, empty }: {
  rows: T[] | null;
  id: (row: T) => string | number;
  columns: Array<{ label: string; cell: (row: T) => ReactNode }>;
  empty: string;
}) {
  if (!rows) return <p className="form-notice">جاري التحميل…</p>;
  if (!rows.length) return <p className="form-notice">{empty}</p>;
  return (
    <table className="vendor-table vendor-cards">
      <thead><tr>{columns.map((column) => <th key={column.label}>{column.label}</th>)}</tr></thead>
      <tbody>
        {rows.map((row) => (
          <tr key={id(row)}>{columns.map((column) => <td key={column.label} data-label={column.label}>{column.cell(row)}</td>)}</tr>
        ))}
      </tbody>
    </table>
  );
}

/** تأكيد العملية الحساسة مع سببها. السبب إلزامي ويُحفظ في سجل التعديلات باسم المستخدم ووقته. */
export function ReasonDialog({ title, text, action, danger, onClose, onConfirm }: {
  title: string;
  text: string;
  action: string;
  danger?: boolean;
  onClose: () => void;
  onConfirm: (reason: string) => Promise<void>;
}) {
  const [reason, setReason] = useState("");
  const [busy, setBusy] = useState(false);
  const input = useRef<HTMLInputElement>(null);
  useEffect(() => input.current?.focus(), []);
  return (
    <div className="vendor-overlay" onKeyDown={(event) => { if (event.key === "Escape" && !busy) onClose(); }}>
      <form
        className="card vendor-dialog"
        role="dialog"
        aria-modal="true"
        aria-label={title}
        onSubmit={(event) => {
          event.preventDefault();
          if (reason.trim().length < 3 || busy) return;
          setBusy(true);
          void onConfirm(reason.trim()).finally(() => setBusy(false));
        }}
      >
        <h2>{title}</h2>
        <p>{text}</p>
        <label className="field">
          <span>السبب</span>
          <input ref={input} value={reason} maxLength={300} onChange={(event) => setReason(event.target.value)} required />
        </label>
        <div className="vendor-actions">
          <button type="submit" className={danger ? "danger-button" : "primary-button"} disabled={busy || reason.trim().length < 3}>{busy ? "جاري التنفيذ…" : action}</button>
          <button type="button" className="ghost-button" disabled={busy} onClick={onClose}>إلغاء</button>
        </div>
      </form>
    </div>
  );
}

export function LinkBox({ title, url, text, onClose }: { title: string; url: string; text: string; onClose: () => void }) {
  const [copied, setCopied] = useState(false);
  return (
    <div className="vendor-overlay" onKeyDown={(event) => { if (event.key === "Escape") onClose(); }}>
      <div className="card vendor-dialog" role="dialog" aria-modal="true" aria-label={title}>
        <h2>{title}</h2>
        <p>{text}</p>
        <output className="vendor-url" dir="ltr">{url}</output>
        <div className="vendor-actions">
          <button type="button" className="primary-button" autoFocus onClick={() => void navigator.clipboard?.writeText(url).then(() => setCopied(true), () => undefined)}>{copied ? "نُسخ ✓" : "نسخ الرابط"}</button>
          <a className="ghost-button vendor-link" href={`https://wa.me/?text=${encodeURIComponent(url)}`} target="_blank" rel="noopener noreferrer">إرسال عبر واتساب</a>
          <button type="button" className="ghost-button" onClick={onClose}>إغلاق</button>
        </div>
      </div>
    </div>
  );
}
