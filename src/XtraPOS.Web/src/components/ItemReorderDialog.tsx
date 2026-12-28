import { useEffect, useState } from "react";
import type { ItemCatalogClient, ItemReorderView } from "../catalog/types";
import { normalizeDigits } from "../inventory/inventoryRules";
import { WaitingText } from "./Waiting";

/** رقم مختصر للعرض: حتى منزلتين عشريتين. */
function num(value: number | null | undefined): string {
  if (value === null || value === undefined) return "—";
  return Number.isInteger(value) ? String(value) : value.toFixed(2).replace(/\.?0+$/, "");
}

function when(value: string | null): string {
  if (!value) return "لم تُحسب بعد";
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? "—" : date.toLocaleString("ar-PS-u-nu-latn", { dateStyle: "medium", timeStyle: "short" });
}

/**
 * زر «أرقام الطلب» في «استعراض الأصناف» (المالك 19 ديسمبر 2026): لكل فرع والمجموع، للعرض فقط إلا مدة التوريد.
 * العبوة تعرض أرقام صنفها الداخلي بالعبوات، ومدة التوريد تُحفظ للصنف الداخلي.
 */
export function ItemReorderDialog({ catalog, itemId, title, onClose }: {
  catalog: ItemCatalogClient;
  itemId: string;
  title: string;
  onClose: () => void;
}) {
  const [view, setView] = useState<ItemReorderView | null>(null);
  const [error, setError] = useState("");
  const [days, setDays] = useState("");
  const [busy, setBusy] = useState(false);
  const [info, setInfo] = useState("");

  useEffect(() => {
    let cancelled = false;
    if (!catalog.loadReorder) {
      setError("أرقام الطلب غير متاحة على هذا الجهاز.");
      return;
    }
    void catalog.loadReorder(itemId)
      .then((result) => {
        if (cancelled) return;
        setView(result);
        setDays(num(result.figures.leadTime.days));
      })
      .catch((failure: unknown) => { if (!cancelled) setError(failure instanceof Error ? failure.message : "تعذر تحميل أرقام الطلب."); });
    return () => { cancelled = true; };
  }, [catalog, itemId]);

  async function save(value: number | null) {
    if (!catalog.saveLeadTime) return;
    setBusy(true);
    setError("");
    setInfo("");
    try {
      const result = await catalog.saveLeadTime(itemId, value);
      setView(result);
      setDays(num(result.figures.leadTime.days));
      setInfo(value === null ? "رجعت مدة التوريد للحساب التلقائي." : "حُفظت مدة التوريد، ولا يغيّرها الحساب التلقائي.");
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "تعذر حفظ مدة التوريد.");
    } finally {
      setBusy(false);
    }
  }

  function submit() {
    const value = Number(normalizeDigits(days.trim()));
    if (!Number.isFinite(value) || value < 1 || value > 90) {
      setError("مدة التوريد من 1 إلى 90 يوماً.");
      return;
    }
    void save(value);
  }

  const figures = view?.figures;
  const lead = figures?.leadTime;
  return (
    <div className="purchase-dialog-backdrop" role="presentation">
      <div className="purchase-dialog reorder-dialog" role="dialog" aria-modal="true" aria-label="أرقام الطلب">
        <h3>أرقام الطلب</h3>
        <p className="reorder-title">{title}</p>
        {!figures && !error ? <WaitingText>جارٍ التحميل…</WaitingText> : null}
        {figures ? (
          <>
            {figures.isPackage ? (
              <p className="reorder-note">
                عبوة من الصنف الداخلي {figures.ownerItemNumber} — {figures.ownerItemName ?? ""}. الأرقام بالعبوات (÷ {num(figures.unitsPerPackage)}).
              </p>
            ) : null}
            <p className="reorder-note">من مبيعات آخر {figures.windowDays} يوماً بأيام التوفر فقط · آخر حساب: {when(figures.computedAt)}</p>
            <div className="reorder-table-wrap">
              <table className="reorder-table">
                <thead>
                  <tr>
                    <th>الفرع</th>
                    <th>الرصيد</th>
                    <th>متوسط الطلب اليومي</th>
                    <th>أيام التوفر</th>
                    <th>المباع</th>
                    <th>أعلى بيع يومي</th>
                    <th>مخزون الأمان</th>
                    <th>نقطة إعادة الطلب</th>
                  </tr>
                </thead>
                <tbody>
                  {figures.branches.map((branch) => (
                    <tr key={branch.branchId} className={branch.belowReorderPoint ? "is-below" : undefined}>
                      <td>{branch.branchName ?? "فرع"}</td>
                      <td>{num(branch.onHand)}</td>
                      <td>{num(branch.dailyDemand)}</td>
                      <td>{branch.inStockDays} من {branch.windowDays}</td>
                      <td>{num(branch.soldQuantity)}</td>
                      <td>{num(branch.maxDailySold)}{branch.cappedDays > 0 ? " *" : ""}</td>
                      <td>{num(branch.safetyStock)}</td>
                      <td>{num(branch.reorderPoint)}</td>
                    </tr>
                  ))}
                </tbody>
                <tfoot>
                  <tr className={figures.total.belowReorderPoint ? "is-below" : undefined}>
                    <td>المجموع</td>
                    <td>{num(figures.total.onHand)}</td>
                    <td>{num(figures.total.dailyDemand)}</td>
                    <td colSpan={3}>في الطريق: {num(figures.total.onOrder)}</td>
                    <td>{num(figures.total.safetyStock)}</td>
                    <td>{num(figures.total.reorderPoint)}</td>
                  </tr>
                </tfoot>
              </table>
            </div>
            {figures.branches.some((branch) => branch.cappedDays > 0) ? (
              <p className="reorder-note">* يوم بيع استثنائي (أكثر من 3 أضعاف المعتاد) حُسب بثلاثة أضعاف فقط.</p>
            ) : null}
            {figures.branches.some((branch) => branch.belowReorderPoint) || figures.total.belowReorderPoint ? (
              <p className="reorder-note is-below">السطر الملوّن: الرصيد عند نقطة إعادة الطلب أو تحتها.</p>
            ) : null}
            <div className="reorder-lead">
              <strong>مدة التوريد: {num(lead?.days)} يوم</strong>
              <span>
                {lead?.sourceLabel}
                {lead?.supplierName ? ` · آخر تاجر: ${lead.supplierName}` : ""}
                {lead?.manualDays !== null && lead?.autoDays !== null ? ` · التلقائية ${num(lead?.autoDays)} يوم (${lead?.autoSourceLabel})` : ""}
              </span>
              {view?.canEditLeadTime && catalog.saveLeadTime ? (
                <div className="reorder-lead-edit">
                  <label>
                    تعديل مدة التوريد (أيام)
                    <input
                      inputMode="decimal"
                      value={days}
                      aria-label="مدة التوريد بالأيام"
                      onChange={(event) => setDays(event.target.value)}
                      onKeyDown={(event) => { if (event.key === "Enter") submit(); }}
                    />
                  </label>
                  <button type="button" className="primary-button" disabled={busy} onClick={submit}>حفظ</button>
                  {lead?.manualDays !== null ? (
                    <button type="button" disabled={busy} onClick={() => void save(null)}>رجوع للتلقائي</button>
                  ) : null}
                </div>
              ) : null}
            </div>
            <p className="reorder-note">
              مخزون الأمان = 1.65 × الانحراف المعياري للبيع اليومي × √مدة التوريد (الفرع يوم واحد من المخزن، والمجموع مدة التاجر).
              نقطة إعادة الطلب = متوسط الطلب × مدة التوريد + مخزون الأمان.
            </p>
          </>
        ) : null}
        {info ? <p className="form-info" role="status">{info}</p> : null}
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <div className="purchase-dialog-actions">
          <button type="button" onClick={onClose}>إغلاق</button>
        </div>
      </div>
    </div>
  );
}
