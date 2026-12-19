import { Printer, X } from "lucide-react";
import { useState } from "react";
import { createDeviceSettingsClient } from "../api/deviceSettings";
import type { A4Document } from "../cart/saleA4";
import { NO_PRINTER, printReceipt, readReceiptConfig, type ReceiptData } from "../pos/receiptPrinter";
import type { DeviceSession } from "../types/setup";
import { InvoicePreview } from "./SaleA4Sheet";
import { ScreenHeader } from "./ScreenHeader";
import "./debtScreens.css";
import { formatDateTime } from "../dateFormat";

export interface DebtDocument {
  kind?: string;
  saleNumber?: string | null;
  customerNumber?: string | null;
  customerName?: string | null;
  branchName?: string | null;
  posNumber?: number | null;
  cashier?: string | null;
  when?: string | null;
  subtotal?: number;
  discount?: number;
  total?: number;
  immediate?: number;
  deferred?: number;
  notes?: string | null;
  amount?: number;
  lines?: Array<{ number?: number; itemNumber?: string | null; name?: string; unit?: string; quantity?: number; unitPrice?: number; discount?: number; total?: number }>;
  allocations?: Array<{ receivableId?: string; amount?: number }>;
}

export function OrderDetailsScreen({
  title,
  document: sheet,
  onClose,
  embedded = false,
  session,
}: {
  title: string;
  document: DebtDocument;
  onClose: () => void;
  embedded?: boolean;
  /** مع الجلسة يُطبع الوصل مباشرة على طابعة الجهاز عبر برنامج الفرع، دون نافذة الطابعة. */
  session?: DeviceSession;
}) {
  const [preview, setPreview] = useState<A4Document | null>(null);
  const [printingReceipt, setPrintingReceipt] = useState(false);
  const [printStatus, setPrintStatus] = useState("");
  const [printBusy, setPrintBusy] = useState(false);

  async function printReceiptNow() {
    if (!session) {
      setPrintingReceipt(true);
      window.setTimeout(() => { window.print(); setPrintingReceipt(false); }, 50);
      return;
    }
    setPrintBusy(true);
    setPrintStatus("");
    try {
      let config = NO_PRINTER;
      try {
        config = readReceiptConfig((await createDeviceSettingsClient(session).current()).settings);
      } catch {
        config = NO_PRINTER;
      }
      const result = await printReceipt(session, config, toReceipt(sheet, session));
      setPrintStatus(result.ok ? "أُرسل الوصل إلى الطابعة." : `تعذرت طباعة الوصل. ${result.message}`);
    } finally {
      setPrintBusy(false);
    }
  }

  const lines = sheet.lines ?? [];
  const a4 = toA4(title, sheet);
  return (
    <section className={printingReceipt ? "new-customer debt-screen is-printing-receipt" : preview ? "new-customer debt-screen is-printing-a4" : "new-customer debt-screen"} dir="rtl" aria-label={title}>
      {embedded ? null : <ScreenHeader title={title} onBack={onClose} />}
      <div className="debt-details">
        <div className="debt-facts">
          <Fact icon="user" label="اسم الزبون" value={sheet.customerName || "—"} />
          <Fact icon="id" label="رقم الزبون" value={sheet.customerNumber || "—"} />
          <Fact icon="date" label="تاريخ الطلبية" value={sheet.when ? formatDateTime(sheet.when) : "—"} />
          <Fact icon="doc" label="رقم الطلبية" value={sheet.saleNumber || "—"} />
          <Fact icon="ok" label="حالة الطلبية" value="مكتملة" />
          <Fact icon="sum" label="المجموع بعد الخصم" value={money(sheet.total)} />
        </div>
        {lines.length > 0 ? (
          <div className="debt-table-card">
            <h3>تفاصيل الأصناف</h3>
            <table>
              <thead>
                <tr><th>#</th><th>رقم الصنف</th><th>الصنف</th><th>الوحدة</th><th>الكمية</th><th>سعر الوحدة</th><th>الخصم</th><th>الإجمالي</th></tr>
              </thead>
              <tbody>
                {lines.map((line, index) => (
                  <tr key={`${line.number ?? index}`}>
                    <td>{line.number ?? index + 1}</td>
                    <td>{line.itemNumber || "—"}</td>
                    <td>{line.name}</td>
                    <td>{line.unit || "—"}</td>
                    <td>{line.quantity}</td>
                    <td>{money(line.unitPrice)}</td>
                    <td>{money(line.discount)}</td>
                    <td>{money(line.total)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        ) : (
          <div className="debt-table-card">
            <h3>تفاصيل سند التسديد</h3>
            <p>المبلغ {money(sheet.amount ?? sheet.total)} · الصندوق {sheet.cashier || "—"} · الفرع {sheet.branchName || "—"}</p>
            {(sheet.allocations ?? []).map((row) => <p key={row.receivableId}>تخصيص {money(row.amount)}</p>)}
          </div>
        )}
        <div className="debt-totals">
          <Fact icon="sum" label="الإجمالي قبل الخصم" value={money(sheet.subtotal)} />
          <Fact icon="tag" label="قيمة الخصم" value={money(sheet.discount)} tone="danger" />
          <Fact icon="sum" label="المجموع النهائي" value={money(sheet.total)} tone="strong" />
          <Fact icon="pay" label="طريقة الدفع" value={sheet.kind === "receipt" ? "تسديد نقدي" : "تأجيل دفع"} />
          <Fact icon="note" label="ملاحظات" value={sheet.notes || "—"} />
        </div>
        <p className="debt-pay-split">المدفوع فوراً {money(sheet.immediate)} · المؤجل {money(sheet.deferred)}</p>
        <div className="debt-actions">
          <button type="button" className="debt-print" onClick={() => setPreview(a4)}><Printer aria-hidden="true" />طباعة A4</button>
          <button type="button" className="debt-print is-receipt" disabled={printBusy} onClick={() => void printReceiptNow()}><Printer aria-hidden="true" />{printBusy ? "جاري الطباعة…" : "طباعة وصل"}</button>
          <button type="button" className="debt-close" onClick={onClose}><X aria-hidden="true" />إغلاق</button>
        </div>
        {printStatus ? <p className="debt-print-status" role="status">{printStatus}</p> : null}
      </div>
      <article className="debt-receipt-sheet" aria-hidden={!printingReceipt}>
        <h1>وصل {sheet.kind === "receipt" ? "تسديد" : "بيع"}</h1>
        <p>{sheet.customerName || "—"} · {sheet.customerNumber || "—"}</p>
        <p>{sheet.saleNumber || "سند"} · {sheet.branchName || "—"}</p>
        <p>المبلغ {money(sheet.kind === "receipt" ? (sheet.amount ?? sheet.total) : sheet.deferred)}</p>
        {lines.length > 0 ? (
          <table className="debt-receipt-lines">
            <tbody>
              {lines.map((line, index) => (
                <tr key={`r-${line.number ?? index}`}>
                  <td>{line.itemNumber || "—"}</td>
                  <td>{line.name}</td>
                  <td>{line.quantity}</td>
                  <td>{money(line.total)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        ) : null}
        <p>{sheet.notes || "—"}</p>
      </article>
      {preview ? (
        <InvoicePreview
          document={preview}
          shareUrl={null}
          branchName={sheet.branchName || "—"}
          stationName={sheet.posNumber ? `نقطة ${sheet.posNumber}` : "—"}
          userName={sheet.cashier || "—"}
          onPrint={() => window.print()}
          onWhatsApp={() => undefined}
          onBack={() => setPreview(null)}
        />
      ) : null}
    </section>
  );
}

/** بيانات الوصل الحراري من تفاصيل الفاتورة أو سند التسديد. */
export function toReceipt(sheet: DebtDocument, session: Pick<DeviceSession, "businessName" | "businessDisplayName" | "branchName">): ReceiptData {
  const isVoucher = sheet.kind === "receipt";
  const when = sheet.when ? new Date(sheet.when) : new Date();
  const payments: ReceiptData["payments"] = [];
  if (isVoucher) {
    payments.push({ method: "Cash", amount: plain(sheet.amount ?? sheet.total), tenderedAmount: null, changeAmount: "0" });
  } else {
    if ((sheet.immediate ?? 0) !== 0) payments.push({ method: "Cash", amount: plain(sheet.immediate), tenderedAmount: null, changeAmount: "0" });
    if ((sheet.deferred ?? 0) !== 0) payments.push({ method: "Credit", amount: plain(sheet.deferred), tenderedAmount: null, changeAmount: "0" });
  }
  const number = Number(sheet.saleNumber);
  return {
    businessName: session.businessDisplayName || session.businessName,
    branchName: sheet.branchName || session.branchName,
    cashierName: sheet.cashier || "—",
    saleNumber: sheet.saleNumber && Number.isFinite(number) ? number : null,
    when: Number.isNaN(when.getTime()) ? new Date() : when,
    customerName: sheet.customerName || null,
    lines: (sheet.lines ?? []).map((line) => ({
      name: line.name || line.itemNumber || "—",
      quantity: String(line.quantity ?? ""),
      unitPrice: plain(line.unitPrice),
      total: plain(line.total),
    })),
    discountTotal: plain(sheet.discount ?? 0),
    total: plain(isVoucher ? (sheet.amount ?? sheet.total) : (sheet.total ?? sheet.amount)),
    payments,
  };
}

function toA4(title: string, sheet: DebtDocument): A4Document {
  return {
    title,
    businessName: "VellPOS",
    branchName: sheet.branchName || "—",
    cashierName: sheet.cashier || "—",
    customerNumber: sheet.customerNumber || "—",
    customerName: sheet.customerName || "—",
    when: sheet.when ? formatDateTime(sheet.when) : "—",
    reference: sheet.saleNumber ?? null,
    lines: (sheet.lines ?? []).map((line, index) => ({
      number: line.itemNumber || String(line.number ?? index + 1),
      name: line.name || "—",
      quantity: String(line.quantity ?? ""),
      unitPrice: money(line.unitPrice),
      discount: money(line.discount),
      total: money(line.total),
    })),
    itemCount: sheet.lines?.length ?? 0,
    discountTotal: money(sheet.discount),
    total: money(sheet.total ?? sheet.amount),
    draft: false,
  };
}

function Fact({ label, value, tone }: { icon?: string; label: string; value: string; tone?: "danger" | "strong" }) {
  return <div className={tone ? `debt-fact is-${tone}` : "debt-fact"}><span>{label}</span><strong>{value}</strong></div>;
}

function money(value: number | null | undefined) {
  if (value == null || Number.isNaN(Number(value))) return "—";
  return Number(value).toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 2 });
}

function plain(value: number | null | undefined) {
  const number = Number(value ?? 0);
  return (Number.isFinite(number) ? number : 0).toFixed(2);
}
