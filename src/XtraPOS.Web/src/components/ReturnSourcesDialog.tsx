import { Eye, Link2, RotateCcw, X } from "lucide-react";
import { useEffect, useMemo, useRef, useState } from "react";
import {
  allocateReturn,
  parseAmount,
  round4,
  weightedReturnCost,
  type PurchaseClient,
  type PurchaseInvoice,
  type ReturnLink,
  type ReturnSources,
} from "../api/purchases";
import { formatDate } from "../dateFormat";
import { Waiting } from "./Waiting";

const money = (value: number | null | undefined) =>
  value === null || value === undefined ? "—" : value.toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 4 });
const qty = (value: number | null | undefined) =>
  value === null || value === undefined ? "—" : value.toLocaleString("en-US", { maximumFractionDigits: 4 });

function message(error: unknown, fallback: string): string {
  return error instanceof Error && error.message ? error.message : fallback;
}

/**
 * مرتجع للتاجر: الفواتير المثبّتة التي دخل فيها الصنف من نفس التاجر، الأحدث توريداً أولاً.
 * يختار المستخدم فاتورة أو أكثر، وتُوزَّع كمية المرتجع عليها تلقائياً (ويمكن تعديل الكمية من كل واحدة).
 */
export function ReturnSourcesDialog({ client, supplier, itemId, itemNumber, itemName, needed, excludeInvoiceId, initial, onConfirm, onCancel }: {
  client: PurchaseClient;
  supplier: string;
  itemId: string;
  itemNumber: string;
  itemName: string;
  /** كمية المرتجع (موجبة) بوحدة السطر. */
  needed: number;
  excludeInvoiceId: string | null;
  initial: ReturnLink[];
  onConfirm: (links: ReturnLink[], unitCost: number | null) => void;
  onCancel: () => void;
}) {
  const [data, setData] = useState<ReturnSources | null>(null);
  const [error, setError] = useState("");
  const [selected, setSelected] = useState<string[]>(() => initial.map((link) => link.sourceInvoiceId));
  const [amounts, setAmounts] = useState<Record<string, string>>(() => Object.fromEntries(initial.map((link) => [link.sourceInvoiceId, String(link.quantity)])));
  const [peek, setPeek] = useState<{ invoiceId: string; invoice: PurchaseInvoice | null; error?: string } | null>(null);
  const firstRow = useRef<HTMLInputElement>(null);

  useEffect(() => {
    let alive = true;
    client.returnSources(supplier, itemId, excludeInvoiceId)
      .then((result) => {
        if (!alive) return;
        setData(result);
        // بلا ربط سابق: تُختار الفاتورة الأحدث وحدها إن كفى المتاح فيها، فيكفي Enter للتأكيد.
        if (initial.length === 0) {
          const first = result.sources.find((source) => source.available > 0);
          if (first && first.available >= needed) {
            setSelected([first.invoiceId]);
            setAmounts({ [first.invoiceId]: String(round4(needed)) });
          }
        }
        window.setTimeout(() => firstRow.current?.focus(), 0);
      })
      .catch((cause) => { if (alive) setError(message(cause, "تعذر تحميل فواتير الصنف.")); });
    return () => { alive = false; };
    // يُحمَّل مرة عند الفتح.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [client, supplier, itemId, excludeInvoiceId]);

  useEffect(() => {
    function onKey(event: KeyboardEvent) {
      if (event.key !== "Escape") return;
      event.preventDefault();
      if (peek) setPeek(null);
      else onCancel();
    }
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [peek, onCancel]);

  const sources = useMemo(() => data?.sources ?? [], [data]);
  const links: ReturnLink[] = sources
    .filter((source) => selected.includes(source.invoiceId))
    .map((source) => ({
      sourceInvoiceId: source.invoiceId,
      sourceInvoiceNumber: source.invoiceNumber,
      sourceSupplierInvoiceNumber: source.supplierInvoiceNumber,
      sourceInvoiceDate: source.invoiceDate,
      quantity: round4(parseAmount(amounts[source.invoiceId] ?? "") ?? 0),
      unitCost: source.unitCost,
    }));
  const linked = round4(links.reduce((sum, link) => sum + link.quantity, 0));
  const cost = weightedReturnCost(links);
  const over = sources.find((source) => selected.includes(source.invoiceId) && round4(parseAmount(amounts[source.invoiceId] ?? "") ?? 0) > source.available);
  const invalid = links.find((link) => !(link.quantity > 0));
  const problem = over
    ? `المتاح للإرجاع من فاتورة ${over.invoiceNumber} هو ${qty(over.available)} فقط.`
    : invalid
      ? `أدخل كمية أكبر من صفر لفاتورة ${invalid.sourceInvoiceNumber}.`
      : linked > needed
        ? `المختار ${qty(linked)} أكثر من كمية المرتجع ${qty(needed)}.`
        : "";
  const remaining = round4(needed - linked);
  const canConfirm = links.length > 0 && !problem;

  /** اختيار فاتورة أو إلغاؤه: الكمية توزَّع من جديد على المختار بالترتيب (الأحدث أولاً). */
  function toggle(invoiceId: string) {
    const next = selected.includes(invoiceId) ? selected.filter((id) => id !== invoiceId) : [...selected, invoiceId];
    setSelected(next);
    const plan = allocateReturn(needed, sources, next);
    setAmounts(Object.fromEntries([...plan].map(([id, amount]) => [id, String(amount)])));
  }

  function confirm() {
    if (!canConfirm) return;
    onConfirm(links, cost);
  }

  async function openPeek(invoiceId: string) {
    setPeek({ invoiceId, invoice: null });
    try {
      const invoice = await client.get(invoiceId);
      setPeek((current) => (current?.invoiceId === invoiceId ? { invoiceId, invoice } : current));
    } catch (cause) {
      setPeek((current) => (current?.invoiceId === invoiceId ? { invoiceId, invoice: null, error: message(cause, "تعذر تحميل الفاتورة.") } : current));
    }
  }

  return (
    <div className="purchase-dialog-backdrop return-sources-backdrop" role="presentation">
      <div className="purchase-dialog return-sources" role="dialog" aria-modal="true" aria-label="فواتير الصنف المرتجع">
        <header className="return-sources-head">
          <span className="return-sources-icon" aria-hidden="true"><RotateCcw /></span>
          <div>
            <h3>مرتجع للتاجر: اختر الفواتير</h3>
            <p><strong>{itemNumber}</strong> {itemName}</p>
            <small>{supplier} · الفواتير التي دخل فيها هذا الصنف، الأحدث توريداً أولاً</small>
          </div>
          <button type="button" className="return-sources-close" aria-label="إغلاق" onClick={onCancel}><X aria-hidden="true" /></button>
        </header>

        <div className="return-sources-need" role="status">
          <span>كمية المرتجع <strong>{qty(needed)}</strong></span>
          <span>المربوط <strong className={remaining === 0 ? "is-ok" : undefined}>{qty(linked)}</strong></span>
          {remaining > 0 ? <span>الباقي <strong className="is-warn">{qty(remaining)}</strong></span> : null}
          <span>تكلفة المرتجع <strong>{money(cost)}</strong></span>
        </div>

        <div className="return-sources-body">
          {!data && !error ? <Waiting label="جاري تحميل الفواتير…" /> : null}
          {error ? <p className="form-error" role="alert">{error}</p> : null}
          {data && sources.length === 0 ? (
            <p className="purchase-empty">لا توجد فاتورة مثبّتة من {supplier} دخل فيها هذا الصنف. لا يمكن إرجاع صنف لم يُشترَ من هذا التاجر.</p>
          ) : null}
          {sources.length > 0 ? (
            <ul className="return-sources-list" aria-label="الفواتير">
              <li className="return-sources-row is-head" aria-hidden="true">
                <span />
                <span>الفاتورة</span>
                <span>التاريخ</span>
                <span>الكمية المدخلة</span>
                <span>أُرجع سابقاً</span>
                <span>المتاح</span>
                <span>التكلفة</span>
                <span>كمية الإرجاع</span>
                <span />
              </li>
              {sources.map((source, index) => {
                const checked = selected.includes(source.invoiceId);
                const empty = source.available <= 0;
                return (
                  <li key={source.invoiceId} className={`return-sources-row${checked ? " is-selected" : ""}${empty ? " is-empty" : ""}`}>
                    <input
                      ref={index === 0 ? firstRow : undefined}
                      type="checkbox"
                      className="return-sources-check"
                      aria-label={`فاتورة ${source.invoiceNumber}`}
                      checked={checked}
                      disabled={empty && !checked}
                      onChange={() => toggle(source.invoiceId)}
                      onKeyDown={(event) => {
                        if (event.key !== "Enter") return;
                        event.preventDefault();
                        event.stopPropagation();
                        if (canConfirm) confirm();
                        else if (!empty) toggle(source.invoiceId);
                      }}
                    />
                    <span className="return-sources-number" data-label="الفاتورة">
                      <strong>{source.invoiceNumber}</strong>
                      {source.supplierInvoiceNumber ? <small>التاجر {source.supplierInvoiceNumber}</small> : null}
                      {source.legacy ? <span className="purchase-badge">قديمة</span> : null}
                    </span>
                    <span data-label="التاريخ">{formatDate(source.invoiceDate)}</span>
                    <span data-label="الكمية المدخلة">{qty(source.quantity)}</span>
                    <span data-label="أُرجع سابقاً">{source.returned > 0 ? qty(source.returned) : "—"}</span>
                    <span data-label="المتاح" className={empty ? "is-warn" : undefined}>{qty(source.available)}</span>
                    <span data-label="التكلفة">{money(source.unitCost)}</span>
                    <span data-label="كمية الإرجاع">
                      <input
                        inputMode="decimal"
                        dir="ltr"
                        aria-label={`كمية الإرجاع من فاتورة ${source.invoiceNumber}`}
                        value={checked ? amounts[source.invoiceId] ?? "" : ""}
                        placeholder="—"
                        disabled={!checked}
                        aria-invalid={(checked && (parseAmount(amounts[source.invoiceId] ?? "") ?? 0) > source.available) || undefined}
                        onFocus={(event) => event.currentTarget.select()}
                        onChange={(event) => setAmounts((current) => ({ ...current, [source.invoiceId]: event.target.value }))}
                        onKeyDown={(event) => {
                          if (event.key !== "Enter") return;
                          event.preventDefault();
                          event.stopPropagation();
                          confirm();
                        }}
                      />
                    </span>
                    <button type="button" className="return-sources-view" onClick={() => void openPeek(source.invoiceId)}>
                      <Eye aria-hidden="true" />عرض
                    </button>
                  </li>
                );
              })}
            </ul>
          ) : null}
        </div>

        {problem ? <p className="form-error" role="alert">{problem}</p> : null}
        {!problem && links.length > 0 && remaining > 0 ? (
          <p className="purchase-hint">يمكن الحفظ بربط ناقص، لكن التثبيت يطلب ربط كامل الكمية ({qty(needed)}).</p>
        ) : null}

        <div className="purchase-dialog-actions">
          <button type="button" className="primary-button" disabled={!canConfirm} onClick={confirm}><Link2 aria-hidden="true" />ربط {links.length > 0 ? `(${links.length})` : ""}</button>
          <button type="button" onClick={onCancel}>إلغاء</button>
        </div>
      </div>

      {peek ? (
        <div className="purchase-dialog-backdrop return-peek-backdrop" role="presentation">
          <div className="purchase-dialog return-peek" role="dialog" aria-modal="true" aria-label="عرض الفاتورة">
            {!peek.invoice && !peek.error ? <Waiting label="جاري تحميل الفاتورة…" /> : null}
            {peek.error ? <p className="form-error" role="alert">{peek.error}</p> : null}
            {peek.invoice ? (
              <>
                <h3>فاتورة شراء رقم {peek.invoice.invoiceNumber}</h3>
                <p className="return-peek-meta">
                  {peek.invoice.supplierName} · {formatDate(peek.invoice.invoiceDate)}
                  {peek.invoice.supplierInvoiceNumber ? ` · فاتورة التاجر ${peek.invoice.supplierInvoiceNumber}` : ""}
                  {` · المجموع ${money(peek.invoice.totalCost)}`}
                </p>
                <div className="return-peek-lines">
                  <table>
                    <thead>
                      <tr><th>الصنف</th><th>الكمية</th><th>التكلفة</th><th>الإجمالي</th></tr>
                    </thead>
                    <tbody>
                      {peek.invoice.lines.map((line) => (
                        <tr key={line.lineId} className={line.itemId === itemId ? "is-highlight" : undefined}>
                          <td><strong>{line.itemNumber}</strong> {line.itemName}</td>
                          <td>{qty(line.quantity)}</td>
                          <td>{money(line.unitCost)}</td>
                          <td>{money(line.lineTotal)}</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
              </>
            ) : null}
            <div className="purchase-dialog-actions">
              <button type="button" onClick={() => setPeek(null)}>رجوع</button>
            </div>
          </div>
        </div>
      ) : null}
    </div>
  );
}
