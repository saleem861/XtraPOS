import { useEffect, useState, type ReactNode } from "react";
import { deviceHeaders } from "../api/client";
import type { DeviceSession } from "../types/setup";
import { ReceiveIcon, SendIcon } from "./CashTransferDialogs";

/** ما يختاره الموظف من بطاقات زر «الجرار» في شاشة البيع (طلب المالك 16 ديسمبر 2026). */
export type DrawerAction = "count" | "send" | "receive" | "budget" | "expense";

/** يملك الصلاحية بنفسها أو بصلاحية مدير النظام، كما يفحصها الخادم. */
function allowed(permissions: string[], code: string) {
  return permissions.includes("System.Administer") || permissions.includes(code);
}

/** البطاقات حسب الصلاحيات: الموظف يرى عد الجرار والإرسال والاستقبال، والمدير والمشرف يرون الميزانية والنفقات أيضاً. */
export function drawerActionsFor(permissions: string[]): DrawerAction[] {
  const actions: DrawerAction[] = ["count"];
  if (allowed(permissions, "CashDrawer.Transfer")) actions.push("send", "receive");
  if (allowed(permissions, "CashDrawer.Budget")) actions.push("budget");
  if (allowed(permissions, "CashDrawer.Expense")) actions.push("expense");
  return actions;
}

function CountIcon() {
  return (
    <svg viewBox="0 0 24 24" width="34" height="34" aria-hidden="true" focusable="false">
      <path d="M3 7h18v10H3zM7 12h.01M17 12h.01M12 14.5a2.5 2.5 0 1 0 0-5 2.5 2.5 0 0 0 0 5z" fill="none" stroke="currentColor" strokeWidth="2.2" strokeLinecap="round" strokeLinejoin="round" />
    </svg>
  );
}

function ExpenseIcon() {
  return (
    <svg viewBox="0 0 24 24" width="34" height="34" aria-hidden="true" focusable="false">
      <path d="M4 7h16v11H4zM4 11h16M8 15h3" fill="none" stroke="currentColor" strokeWidth="2.2" strokeLinecap="round" strokeLinejoin="round" />
    </svg>
  );
}

function BudgetIcon() {
  return (
    <svg viewBox="0 0 24 24" width="34" height="34" aria-hidden="true" focusable="false">
      <path d="M3 10l9-5 9 5M5 10v8M9.5 10v8M14.5 10v8M19 10v8M3 20h18" fill="none" stroke="currentColor" strokeWidth="2.2" strokeLinecap="round" strokeLinejoin="round" />
    </svg>
  );
}

const CARDS: Record<DrawerAction, { label: string; hint: string; icon: () => ReactNode }> = {
  count: { label: "عد الجرار", hint: "اختر نوع الجرد ثم يُفتح الدرج", icon: CountIcon },
  send: { label: "إرسال", hint: "تحويل مبلغ إلى نقطة أخرى", icon: SendIcon },
  receive: { label: "استقبال", hint: "استلام مبلغ محوَّل إليك", icon: ReceiveIcon },
  budget: { label: "ميزانية", hint: "تسجيل ميزانية من الجرار", icon: BudgetIcon },
  expense: { label: "نفقات", hint: "دفع نفقة من الجرار", icon: ExpenseIcon },
};

export function DrawerActionsMenu({
  session,
  permissions,
  onChoose,
  onClose,
}: {
  session: DeviceSession;
  permissions: string[];
  onChoose: (action: DrawerAction) => void;
  onClose: () => void;
}) {
  const actions = drawerActionsFor(permissions);
  const [incoming, setIncoming] = useState(0);

  useEffect(() => {
    if (!actions.includes("receive")) return;
    let alive = true;
    fetch("/api/cash-transfers", { headers: deviceHeaders(session) })
      .then(async (response) => (response.ok ? await response.json() as { incoming?: unknown[] } : null))
      .then((payload) => { if (alive && Array.isArray(payload?.incoming)) setIncoming(payload.incoming.length); })
      .catch(() => undefined);
    return () => { alive = false; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [session]);

  useEffect(() => {
    const onKey = (event: globalThis.KeyboardEvent) => {
      if (event.key === "Escape") { event.preventDefault(); onClose(); }
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onClose]);

  return (
    <div className="modal-backdrop cash-transfer-backdrop" role="presentation" onClick={(event) => { if (event.target === event.currentTarget) onClose(); }}>
      <div className="modal-card cash-transfer-dialog drawer-actions-dialog" role="dialog" aria-modal="true" aria-label="الجرار" dir="rtl">
        <header className="cash-transfer-head count-type-head">
          <div>
            <h2>الجرار</h2>
            <p>اختر العملية.</p>
          </div>
        </header>
        <div className={`drawer-actions-grid is-${actions.length}`} role="group" aria-label="عمليات الجرار">
          {actions.map((action) => {
            const card = CARDS[action];
            const Icon = card.icon;
            return (
              <button key={action} type="button" className={`drawer-action-card is-${action}`} data-screen={`drawer.${action}`} onClick={() => onChoose(action)}>
                <Icon />
                <strong>{card.label}</strong>
                <span>{card.hint}</span>
                {action === "receive" && incoming > 0 ? <b className="drawer-quick-badge" aria-label={`${incoming} بانتظار الاستلام`}>{incoming}</b> : null}
              </button>
            );
          })}
        </div>
        <div className="cash-transfer-actions">
          <button className="ghost-button" type="button" onClick={onClose}>رجوع</button>
        </div>
      </div>
    </div>
  );
}
