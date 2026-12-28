import { useEffect, useState } from "react";
import { deviceHeaders } from "../api/client";
import type { DeviceSession } from "../types/setup";
import { ScreenHeader } from "./ScreenHeader";
import { WaitingText } from "./Waiting";

export interface FixedCost {
  fixedCostId: string;
  name: string;
  amount: number;
  periodType: string;
  branchId: string | null;
  notes: string | null;
  isActive: boolean;
  perMonth: number;
}

interface BranchOption {
  branchId: string;
  branchName: string;
}

export const periodLabels: Record<string, string> = {
  Daily: "يومي",
  Weekly: "أسبوعي",
  Monthly: "شهري",
  Yearly: "سنوي",
};

interface Draft {
  id: string | null;
  name: string;
  amount: string;
  periodType: string;
  branchId: string;
  notes: string;
  isActive: boolean;
}

const emptyDraft: Draft = { id: null, name: "", amount: "", periodType: "Monthly", branchId: "", notes: "", isActive: true };

/** يعيد نص الخطأ أو null. */
export function fixedCostProblem(draft: Pick<Draft, "name" | "amount">): string | null {
  if (draft.name.trim() === "") return "اكتب اسم البند.";
  const value = Number(draft.amount);
  if (draft.amount.trim() === "" || !Number.isFinite(value) || value <= 0) return "أدخل مبلغ البند.";
  return null;
}

/**
 * «التكاليف الثابتة» (المعطيات المالية): مستحقات الشركة الدورية مثل الإيجار والاتصالات والضريبة.
 * البند يُضاف ويُعدَّل ويُوقف (لا يُحذف). «على الشركة» يُوزَّع على الفروع بنسبة مبيعاتها في التقرير.
 */
export function FixedCostsScreen({ session, onBack }: { session: DeviceSession; onBack: () => void }) {
  const [items, setItems] = useState<FixedCost[] | null>(null);
  const [branches, setBranches] = useState<BranchOption[]>([]);
  const [draft, setDraft] = useState<Draft | null>(null);
  const [message, setMessage] = useState("");
  const [success, setSuccess] = useState("");
  const [pending, setPending] = useState(false);

  async function load() {
    try {
      const response = await fetch("/api/finance/fixed-costs", { headers: deviceHeaders(session) });
      const payload = await response.json().catch(() => ({})) as { items?: FixedCost[]; branches?: BranchOption[]; message?: string };
      if (!response.ok) throw new Error(payload.message || "تعذر تحميل التكاليف الثابتة.");
      setItems(Array.isArray(payload.items) ? payload.items : []);
      setBranches(Array.isArray(payload.branches) ? payload.branches : []);
    } catch (error) {
      setItems((current) => current ?? []);
      setMessage((error as Error).message);
    }
  }

  useEffect(() => {
    void load();
  }, [session]);

  function edit(item: FixedCost) {
    setSuccess("");
    setMessage("");
    setDraft({
      id: item.fixedCostId,
      name: item.name,
      amount: String(item.amount),
      periodType: item.periodType,
      branchId: item.branchId ?? "",
      notes: item.notes ?? "",
      isActive: item.isActive,
    });
  }

  async function save() {
    if (!draft) return;
    const problem = fixedCostProblem(draft);
    if (problem) {
      setMessage(problem);
      return;
    }
    setPending(true);
    setMessage("");
    try {
      const response = await fetch(draft.id ? `/api/finance/fixed-costs/${draft.id}` : "/api/finance/fixed-costs", {
        method: draft.id ? "PUT" : "POST",
        headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
        body: JSON.stringify({
          name: draft.name.trim(),
          amount: Number(draft.amount),
          periodType: draft.periodType,
          branchId: draft.branchId || null,
          notes: draft.notes.trim() || null,
          isActive: draft.isActive,
        }),
      });
      const payload = await response.json().catch(() => ({})) as { fixedCostId?: string; message?: string };
      if (!response.ok || !payload.fixedCostId) {
        setMessage(payload.message || "تعذر حفظ البند.");
        return;
      }
      setSuccess(`تم حفظ «${draft.name.trim()}».`);
      setDraft(null);
      await load();
    } catch {
      setMessage("انقطع الاتصال. حاول مرة أخرى.");
    } finally {
      setPending(false);
    }
  }

  const active = (items ?? []).filter((item) => item.isActive);
  const monthly = active.reduce((sum, item) => sum + Number(item.perMonth || 0), 0);
  const branchName = (id: string | null) => (id ? branches.find((branch) => branch.branchId === id)?.branchName ?? "فرع" : "على الشركة");

  return (
    <section className="card settings-screen fixed-costs" dir="rtl" aria-label="التكاليف الثابتة">
      <ScreenHeader title="التكاليف الثابتة" onBack={onBack} />
      <p className="profit-loss-muted">المعطيات المالية: المستحقات الدورية الثابتة (إيجار، اتصالات وإنترنت، ضريبة...). تدخل في تقرير الربح والخسارة حسب قيمتها اليومية.</p>
      <div className="fixed-costs-head">
        <div className="profit-loss-figure">
          <span>المجموع الشهري</span>
          <strong>₪ {Math.round(monthly).toLocaleString("en-US")}</strong>
          <small>{active.length} بند فعّال</small>
        </div>
        <button className="primary-button" type="button" onClick={() => { setDraft({ ...emptyDraft }); setSuccess(""); setMessage(""); }}>+ بند جديد</button>
      </div>
      {success ? <p className="cash-expenses-success" role="status">{success}</p> : null}
      {message && !draft ? <p className="form-error" role="alert">{message}</p> : null}

      {draft ? (
        <form className="fixed-costs-form" onSubmit={(event) => { event.preventDefault(); void save(); }}>
          <strong>{draft.id ? "تعديل بند" : "بند جديد"}</strong>
          <label>اسم البند
            <input autoFocus maxLength={150} aria-label="اسم البند" placeholder="مثال: إيجار فرع 1" value={draft.name} onChange={(event) => setDraft({ ...draft, name: event.target.value })} />
          </label>
          <label>المبلغ
            <input inputMode="decimal" aria-label="المبلغ" value={draft.amount} onChange={(event) => setDraft({ ...draft, amount: event.target.value.replace(/[^\d.]/g, "") })} />
          </label>
          <label>يُدفع كل
            <select aria-label="يُدفع كل" value={draft.periodType} onChange={(event) => setDraft({ ...draft, periodType: event.target.value })}>
              {Object.entries(periodLabels).map(([value, label]) => <option key={value} value={value}>{label}</option>)}
            </select>
          </label>
          <label>على
            <select aria-label="على" value={draft.branchId} onChange={(event) => setDraft({ ...draft, branchId: event.target.value })}>
              <option value="">الشركة كلها</option>
              {branches.map((branch) => <option key={branch.branchId} value={branch.branchId}>{branch.branchName}</option>)}
            </select>
          </label>
          <label>ملاحظة
            <input maxLength={400} aria-label="ملاحظة" placeholder="اختياري" value={draft.notes} onChange={(event) => setDraft({ ...draft, notes: event.target.value })} />
          </label>
          {draft.id ? (
            <label className="check-line">
              <input type="checkbox" checked={draft.isActive} onChange={(event) => setDraft({ ...draft, isActive: event.target.checked })} />
              <span>البند فعّال (أزل العلامة لإيقافه)</span>
            </label>
          ) : null}
          {message ? <p className="form-error" role="alert">{message}</p> : null}
          <div className="fixed-costs-actions">
            <button className="primary-button" type="submit" disabled={pending}>{pending ? "جاري الحفظ…" : "حفظ"}</button>
            <button className="ghost-button" type="button" onClick={() => { setDraft(null); setMessage(""); }}>إلغاء</button>
          </div>
        </form>
      ) : null}

      {items === null ? <WaitingText className="profit-loss-muted">جاري التحميل…</WaitingText> : null}
      {items !== null && items.length === 0 ? <p className="profit-loss-muted">لا توجد بنود بعد. أضف الإيجار والاتصالات والضريبة.</p> : null}
      {items && items.length ? (
        <div className="profit-loss-panel">
          <table>
            <thead><tr><th>البند</th><th>المبلغ</th><th>كل</th><th>شهرياً</th><th>على</th><th></th></tr></thead>
            <tbody>
              {items.map((item) => (
                <tr key={item.fixedCostId} className={item.isActive ? undefined : "is-inactive"}>
                  <td>{item.name}{item.notes ? <small> — {item.notes}</small> : null}{item.isActive ? null : <small> (موقوف)</small>}</td>
                  <td>₪ {Number(item.amount).toLocaleString("en-US")}</td>
                  <td>{periodLabels[item.periodType] ?? item.periodType}</td>
                  <td>₪ {Math.round(item.perMonth).toLocaleString("en-US")}</td>
                  <td>{branchName(item.branchId)}</td>
                  <td><button className="ghost-button" type="button" aria-label={`تعديل ${item.name}`} onClick={() => edit(item)}>تعديل</button></td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : null}
    </section>
  );
}
