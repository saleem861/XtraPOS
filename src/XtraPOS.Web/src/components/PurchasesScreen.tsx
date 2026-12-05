import { CheckCheck, CircleCheck, Pencil, Plus, ReceiptText, RefreshCw, RotateCcw, Save, Scale, Search, Trash2, X } from "lucide-react";
import { useCallback, useEffect, useId, useMemo, useRef, useState } from "react";
import {
  costFromTotal,
  createPurchaseClient,
  exactSupplier,
  invoiceTotal,
  lineError,
  lineTotal,
  matchSuppliers,
  parseAmount,
  PAYMENT_TEXT,
  priceWarning,
  STATUS_TEXT,
  toDraftLines,
  type DraftLine,
  type InvoiceFilters,
  type PaymentMethod,
  type PurchaseClient,
  type PurchaseInvoice,
  type PurchaseInvoiceSummary,
  type PurchaseItemInfo,
  type SupplierBalance,
} from "../api/purchases";
import { formatDate, formatDateTime } from "../dateFormat";
import type { DeviceSession } from "../types/setup";
import { DateInput } from "./DateInput";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import "./purchases.css";

type View = { kind: "menu" } | { kind: "edit"; invoiceId: string | null; back: View } | { kind: "browse" } | { kind: "balance"; supplier: string };

const money = (value: number | null | undefined) =>
  value === null || value === undefined ? "—" : value.toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 4 });
const qty = (value: number | null | undefined) =>
  value === null || value === undefined ? "—" : value.toLocaleString("en-US", { maximumFractionDigits: 4 });

function today(): string {
  const now = new Date();
  const month = String(now.getMonth() + 1).padStart(2, "0");
  const day = String(now.getDate()).padStart(2, "0");
  return `${now.getFullYear()}-${month}-${day}`;
}

function monthStart(): string {
  return `${today().slice(0, 8)}01`;
}

function message(error: unknown, fallback: string): string {
  return error instanceof Error && error.message ? error.message : fallback;
}

/** «الفواتير والتجار»: إضافة فاتورة شراء، واستعراض الفواتير، ورصيد التاجر. */
export function PurchasesScreen({ session, onBack }: { session: DeviceSession; onBack: () => void }) {
  const client = useMemo(() => createPurchaseClient(session), [session]);
  const [view, setView] = useState<View>({ kind: "menu" });
  const [suppliers, setSuppliers] = useState<string[]>([]);

  const loadSuppliers = useCallback(async () => {
    try {
      const result = await client.suppliers();
      setSuppliers(result.suppliers);
    } catch {
      setSuppliers([]);
    }
  }, [client]);

  useEffect(() => {
    void loadSuppliers();
  }, [loadSuppliers]);

  if (view.kind === "edit") {
    return (
      <InvoiceEditor
        key={view.invoiceId ?? "new"}
        client={client}
        invoiceId={view.invoiceId}
        suppliers={suppliers}
        onSaved={() => void loadSuppliers()}
        onBack={() => setView(view.back)}
      />
    );
  }

  if (view.kind === "browse") {
    return (
      <InvoiceBrowser
        client={client}
        suppliers={suppliers}
        onOpen={(invoiceId) => setView({ kind: "edit", invoiceId, back: view })}
        onBack={() => setView({ kind: "menu" })}
      />
    );
  }

  if (view.kind === "balance") {
    return (
      <SupplierBalanceView
        client={client}
        suppliers={suppliers}
        initial={view.supplier}
        onOpen={(invoiceId, supplier) => setView({ kind: "edit", invoiceId, back: { kind: "balance", supplier } })}
        onBack={() => setView({ kind: "menu" })}
      />
    );
  }

  return (
    <section className="card home-menu purchases" dir="rtl" aria-label="الفواتير والتجار">
      <ScreenHeader title="الفواتير والتجار" onBack={onBack} />
      <div className="home-nav">
        <button className="home-nav-card" type="button" onClick={() => setView({ kind: "edit", invoiceId: null, back: { kind: "menu" } })}>
          <span className="home-nav-icon" aria-hidden="true"><Plus /></span>
          <span><strong>إضافة فاتورة</strong><small>فاتورة شراء جديدة من تاجر</small></span>
        </button>
        <button className="home-nav-card" type="button" onClick={() => setView({ kind: "browse" })}>
          <span className="home-nav-icon" aria-hidden="true"><ReceiptText /></span>
          <span><strong>استعراض الفواتير</strong><small>فتح فاتورة وتثبيتها أو إلغاء تثبيتها</small></span>
        </button>
        <button className="home-nav-card" type="button" onClick={() => setView({ kind: "balance", supplier: "" })}>
          <span className="home-nav-icon" aria-hidden="true"><Scale /></span>
          <span><strong>رصيد التاجر</strong><small>فواتير التاجر ورصيده</small></span>
        </button>
      </div>
    </section>
  );
}

// ---------------------------------------------------------------------------
// اختيار التاجر: من سجل التجار الذين لهم فواتير سابقة، أو اسم جديد لأول فاتورة.
// ---------------------------------------------------------------------------

function SupplierField({ value, suppliers, disabled, onChange, label = "التاجر" }: {
  value: string;
  suppliers: string[];
  disabled?: boolean;
  onChange: (value: string) => void;
  label?: string;
}) {
  const [open, setOpen] = useState(false);
  const id = useId();
  const matches = matchSuppliers(suppliers, value);
  const known = exactSupplier(suppliers, value);
  return (
    <div className="purchase-field purchase-supplier">
      <label htmlFor={id}>{label}</label>
      <input
        id={id}
        value={value}
        disabled={disabled}
        maxLength={200}
        autoComplete="off"
        placeholder="اكتب أو اختر من السجل"
        onFocus={() => setOpen(true)}
        onBlur={() => window.setTimeout(() => setOpen(false), 150)}
        onChange={(event) => { onChange(event.target.value); setOpen(true); }}
      />
      {value.trim() && !known && !disabled ? <small className="purchase-hint">تاجر جديد: يُضاف إلى السجل مع أول فاتورة.</small> : null}
      {open && !disabled && matches.length > 0 ? (
        <ul className="purchase-suggestions" role="listbox" aria-label="التجار">
          {matches.map((name) => (
            <li key={name}>
              <button type="button" role="option" aria-selected={name === known} onMouseDown={(event) => event.preventDefault()} onClick={() => { onChange(name); setOpen(false); }}>
                {name}
              </button>
            </li>
          ))}
        </ul>
      ) : null}
    </div>
  );
}

// ---------------------------------------------------------------------------
// إدخال الفاتورة
// ---------------------------------------------------------------------------

type Confirm = "approve" | "unapprove" | "delete" | "leave" | null;

function InvoiceEditor({ client, invoiceId, suppliers, onSaved, onBack }: {
  client: PurchaseClient;
  invoiceId: string | null;
  suppliers: string[];
  onSaved: () => void;
  onBack: () => void;
}) {
  const [invoice, setInvoice] = useState<PurchaseInvoice | null>(null);
  const [supplier, setSupplier] = useState("");
  const [supplierInvoice, setSupplierInvoice] = useState("");
  const [payment, setPayment] = useState<PaymentMethod>("Credit");
  const [date, setDate] = useState(today());
  const [notes, setNotes] = useState("");
  const [lines, setLines] = useState<DraftLine[]>([]);
  const [dirty, setDirty] = useState(false);
  const [loading, setLoading] = useState(invoiceId !== null);
  const [busy, setBusy] = useState("");
  const [error, setError] = useState("");
  const [info, setInfo] = useState("");
  const [confirm, setConfirm] = useState<Confirm>(null);
  const [search, setSearch] = useState("");
  const [results, setResults] = useState<PurchaseItemInfo[] | null>(null);
  const [highlight, setHighlight] = useState<string | null>(null);
  const searchRef = useRef<HTMLInputElement>(null);
  const approved = invoice?.status === "Approved";

  const fill = useCallback((loaded: PurchaseInvoice) => {
    setInvoice(loaded);
    setSupplier(loaded.supplierName);
    setSupplierInvoice(loaded.supplierInvoiceNumber ?? "");
    setPayment(loaded.paymentMethod);
    setDate(loaded.invoiceDate);
    setNotes(loaded.notes ?? "");
    setLines(toDraftLines(loaded));
    setDirty(false);
  }, []);

  useEffect(() => {
    if (!invoiceId) return;
    let alive = true;
    setLoading(true);
    client.get(invoiceId)
      .then((loaded) => { if (alive) fill(loaded); })
      .catch((cause) => { if (alive) setError(message(cause, "تعذر تحميل الفاتورة.")); })
      .finally(() => { if (alive) setLoading(false); });
    return () => { alive = false; };
  }, [client, fill, invoiceId]);

  const total = invoiceTotal(lines);
  const firstError = lines.map((line) => lineError(line)).find(Boolean) ?? "";

  function touch() {
    setDirty(true);
    setInfo("");
  }

  function updateLine(key: string, patch: Partial<DraftLine>) {
    setLines((current) => current.map((line) => (line.key === key ? { ...line, ...patch } : line)));
    touch();
  }

  function addItem(item: PurchaseItemInfo) {
    setResults(null);
    setSearch("");
    if (!item.valid) {
      setError(`سلسلة وحدات الصنف ${item.itemNumber} غير صالحة. صحّح وحداته أولاً.`);
      return;
    }
    const existing = lines.find((line) => line.item.itemId === item.itemId);
    if (existing) {
      setError(`الصنف ${item.itemNumber} موجود في الفاتورة. عدّل كميته.`);
      setHighlight(existing.key);
      return;
    }
    setError("");
    const key = `new-${item.itemId}-${Date.now()}`;
    setLines((current) => [...current, { key, item, quantity: "1", unitCost: "" }]);
    setHighlight(key);
    touch();
  }

  async function find() {
    const text = search.trim();
    if (!text) return;
    setBusy("search");
    setError("");
    try {
      const found = await client.items(text);
      const exact = found.items.filter((item) => item.itemNumber === text);
      if (exact.length === 1) addItem(exact[0]);
      else if (found.items.length === 1) addItem(found.items[0]);
      else setResults(found.items);
    } catch (cause) {
      setError(message(cause, "تعذر البحث عن الصنف."));
    } finally {
      setBusy("");
      searchRef.current?.focus();
    }
  }

  async function save(): Promise<PurchaseInvoice | null> {
    setError("");
    setInfo("");
    if (!approved) {
      if (!supplier.trim()) { setError("اختر التاجر أو اكتب اسمه."); return null; }
      if (firstError) { setError(firstError); return null; }
    }
    setBusy("save");
    try {
      const saved = await client.save({
        invoiceId: invoice?.invoiceId ?? null,
        supplierName: exactSupplier(suppliers, supplier) ?? supplier.trim(),
        supplierInvoiceNumber: supplierInvoice,
        paymentMethod: payment,
        invoiceDate: date || today(),
        notes,
        lines: lines.map((line) => ({
          itemId: line.item.itemId,
          quantity: parseAmount(line.quantity) ?? 0,
          unitCost: parseAmount(line.unitCost) ?? 0,
        })),
      });
      fill(saved);
      onSaved();
      setInfo(`حُفظت الفاتورة رقم ${saved.invoiceNumber}.`);
      return saved;
    } catch (cause) {
      setError(message(cause, "تعذر حفظ الفاتورة."));
      return null;
    } finally {
      setBusy("");
    }
  }

  async function approve() {
    setConfirm(null);
    const saved = dirty || !invoice ? await save() : invoice;
    if (!saved) return;
    setBusy("approve");
    setError("");
    try {
      const result = await client.approve(saved.invoiceId);
      fill(result);
      onSaved();
      setInfo(result.centralPending > 0
        ? "ثُبّتت الفاتورة وتغيّرت الكمية والتكلفة على هذا الجهاز. قيد التاجر وتكلفة باقي الفروع بانتظار الإرسال إلى المركز."
        : "ثُبّتت الفاتورة: زادت الكميات وتحدّثت التكلفة في كل الفروع وأُضيفت إلى رصيد التاجر.");
    } catch (cause) {
      setError(message(cause, "تعذر تثبيت الفاتورة."));
    } finally {
      setBusy("");
    }
  }

  async function unapprove() {
    setConfirm(null);
    if (!invoice) return;
    setBusy("unapprove");
    setError("");
    try {
      const result = await client.unapprove(invoice.invoiceId);
      fill(result);
      setInfo("أُلغي التثبيت: عادت الكميات والتكلفة كما كانت، وخُصمت الفاتورة من رصيد التاجر.");
    } catch (cause) {
      setError(message(cause, "تعذر إلغاء التثبيت."));
    } finally {
      setBusy("");
    }
  }

  async function remove() {
    setConfirm(null);
    if (!invoice) { onBack(); return; }
    setBusy("delete");
    try {
      await client.remove(invoice.invoiceId);
      onBack();
    } catch (cause) {
      setError(message(cause, "تعذر حذف الفاتورة."));
      setBusy("");
    }
  }

  async function retry() {
    setBusy("retry");
    try {
      const result = await client.retryCentral();
      if (invoice) fill(await client.get(invoice.invoiceId));
      setInfo(result.error ? result.error : "وصل كل شيء إلى المركز.");
    } catch (cause) {
      setError(message(cause, "تعذر الإرسال إلى المركز."));
    } finally {
      setBusy("");
    }
  }

  const title = invoice ? `فاتورة شراء رقم ${invoice.invoiceNumber}` : "فاتورة شراء جديدة";

  return (
    <section className="new-customer sales-review purchases" dir="rtl" aria-label={title}>
      <ScreenHeader title={title} onBack={() => (dirty ? setConfirm("leave") : onBack())} />
      <div className="purchases-body" style={{ position: "relative" }}>
        {loading ? <Waiting label="جاري تحميل الفاتورة…" /> : null}
        {busy && busy !== "search" ? <Waiting variant="overlay" label="يرجى الانتظار…" /> : null}

        {invoice ? (
          <div className={approved ? "purchase-status is-approved" : "purchase-status"}>
            {approved ? <CheckCheck aria-hidden="true" /> : <Pencil aria-hidden="true" />}
            <strong>{STATUS_TEXT[invoice.status]}</strong>
            {approved && invoice.approvedAt ? <span>ثبّتها {invoice.approvedByName ?? "—"} في {formatDateTime(invoice.approvedAt)}</span> : null}
            {!approved && invoice.unapprovedAt ? <span>أُلغي تثبيتها ({invoice.unapprovedByName ?? "—"}، {formatDateTime(invoice.unapprovedAt)})</span> : null}
            {invoice.createdByName ? <span>أدخلها {invoice.createdByName}</span> : null}
          </div>
        ) : null}

        {invoice && invoice.centralPending > 0 ? (
          <div className="purchase-central" role="status">
            <span>قيد التاجر وتكلفة باقي الفروع لم تصل المركز بعد.{invoice.centralError ? ` (${invoice.centralError})` : ""}</span>
            <button type="button" onClick={() => void retry()}><RefreshCw aria-hidden="true" />إعادة الإرسال</button>
          </div>
        ) : null}

        <div className="purchase-header">
          <SupplierField value={supplier} suppliers={suppliers} disabled={approved} onChange={(value) => { setSupplier(value); touch(); }} />
          <label className="purchase-field">رقم فاتورة التاجر
            <input value={supplierInvoice} maxLength={100} onChange={(event) => { setSupplierInvoice(event.target.value); touch(); }} />
          </label>
          <label className="purchase-field">طريقة الدفع
            <select value={payment} onChange={(event) => { setPayment(event.target.value as PaymentMethod); touch(); }}>
              {(Object.keys(PAYMENT_TEXT) as PaymentMethod[]).map((method) => <option key={method} value={method}>{PAYMENT_TEXT[method]}</option>)}
            </select>
          </label>
          <label className="purchase-field">التاريخ
            <DateInput value={date} disabled={approved} onChange={(event) => { setDate(event.target.value); touch(); }} />
          </label>
          <label className="purchase-field purchase-notes">ملاحظات
            <input value={notes} maxLength={1000} onChange={(event) => { setNotes(event.target.value); touch(); }} />
          </label>
        </div>

        {!approved ? (
          <form className="purchase-search" onSubmit={(event) => { event.preventDefault(); void find(); }}>
            <input
              ref={searchRef}
              value={search}
              placeholder="رقم الصنف أو اسمه"
              aria-label="إضافة صنف"
              autoFocus={invoiceId === null}
              onChange={(event) => { setSearch(event.target.value); setResults(null); }}
            />
            <button type="submit" disabled={!search.trim() || busy === "search"}><Search aria-hidden="true" />إضافة</button>
          </form>
        ) : null}

        {results ? (
          <div className="purchase-results" role="listbox" aria-label="نتائج البحث">
            {results.length === 0 ? <p className="purchase-empty">لا يوجد صنف بهذا الرقم أو الاسم.</p> : results.map((item) => (
              <button key={item.itemId} type="button" role="option" aria-selected={false} onClick={() => addItem(item)}>
                <strong>{item.itemNumber}</strong>
                <span>{item.itemName}</span>
                <small>التكلفة {money(item.currentCost)} · الكمية {qty(item.onHand)}</small>
              </button>
            ))}
            <button type="button" className="purchase-results-close" onClick={() => setResults(null)}><X aria-hidden="true" />إغلاق</button>
          </div>
        ) : null}

        {error ? <p className="form-error" role="alert">{error}</p> : null}
        {info ? <p className="update-result is-ok" role="status">{info}</p> : null}

        <div className="purchase-lines">
          {lines.length === 0 ? <p className="purchase-empty">لا توجد أصناف بعد. ابحث برقم الصنف أو اسمه لإضافته.</p> : (
            <table>
              <thead>
                <tr>
                  <th>#</th>
                  <th>الصنف</th>
                  <th>الكمية</th>
                  <th>التكلفة</th>
                  <th>الإجمالي</th>
                  <th>{approved ? "التكلفة قبل ← بعد" : "معلومات"}</th>
                  {!approved ? <th aria-label="حذف" /> : null}
                </tr>
              </thead>
              <tbody>
                {lines.map((line, index) => {
                  const source = invoice?.lines.find((candidate) => candidate.lineId === line.key);
                  const problem = approved ? "" : lineError(line);
                  const warning = priceWarning(line);
                  return (
                    <tr key={line.key} className={line.key === highlight ? "is-highlight" : undefined}>
                      <td>{index + 1}</td>
                      <td className="purchase-item">
                        <strong>{line.item.itemNumber}</strong>
                        <span>{line.item.itemName}</span>
                        {line.item.unitsPerItem !== 1 ? <small>= {qty(line.item.unitsPerItem)} × {line.item.ownerItemName}</small> : null}
                      </td>
                      <td>
                        {approved ? qty(parseAmount(line.quantity)) : (
                          <input
                            inputMode="decimal"
                            aria-label={`كمية ${line.item.itemNumber}`}
                            value={line.quantity}
                            aria-invalid={problem.startsWith("الكمية") || undefined}
                            onChange={(event) => updateLine(line.key, { quantity: event.target.value })}
                          />
                        )}
                      </td>
                      <td>
                        {approved ? money(parseAmount(line.unitCost)) : (
                          <input
                            inputMode="decimal"
                            aria-label={`تكلفة ${line.item.itemNumber}`}
                            value={line.unitCost}
                            placeholder="0"
                            aria-invalid={problem.startsWith("أدخل") || undefined}
                            onChange={(event) => updateLine(line.key, { unitCost: event.target.value })}
                          />
                        )}
                      </td>
                      <td>
                        {approved ? money(lineTotal(line)) : (
                          <input
                            inputMode="decimal"
                            aria-label={`إجمالي ${line.item.itemNumber}`}
                            value={line.unitCost === "" ? "" : String(lineTotal(line))}
                            onChange={(event) => updateLine(line.key, { unitCost: costFromTotal(line.quantity, event.target.value) })}
                          />
                        )}
                      </td>
                      <td className="purchase-info">
                        {approved && source ? (
                          <span>{money(source.costBefore)} ← <strong>{money(source.costAfter)}</strong>{source.companyQuantityBefore !== null ? <small> (كمية الشركة {qty(source.companyQuantityBefore)})</small> : null}</span>
                        ) : (
                          <>
                            <span>الحالية {money(line.item.currentCost)} · الكمية {qty(line.item.onHand)}</span>
                            {line.item.lastCost !== null ? (
                              <span>
                                آخر تكلفة {money(line.item.lastCost)}{line.item.lastSupplier ? ` (${line.item.lastSupplier})` : ""}
                                {!approved && line.unitCost === "" ? (
                                  <button type="button" className="purchase-link" onClick={() => updateLine(line.key, { unitCost: String(line.item.lastCost) })}>استعملها</button>
                                ) : null}
                              </span>
                            ) : null}
                            {line.item.salePrice !== null ? <span>سعر البيع {money(line.item.salePrice)}</span> : null}
                            {warning ? <span className="purchase-warning">{warning}</span> : null}
                          </>
                        )}
                      </td>
                      {!approved ? (
                        <td>
                          <button type="button" className="purchase-remove" aria-label={`حذف ${line.item.itemNumber}`} onClick={() => { setLines((current) => current.filter((candidate) => candidate.key !== line.key)); touch(); }}>
                            <Trash2 aria-hidden="true" />
                          </button>
                        </td>
                      ) : null}
                    </tr>
                  );
                })}
              </tbody>
            </table>
          )}
        </div>

        <div className="purchase-footer">
          <div className="purchase-total">
            <span>{lines.length} صنف</span>
            <strong>المجموع {money(total)}</strong>
          </div>
          <div className="purchase-actions">
            <button type="button" className="primary-button" disabled={!!busy || (approved && !dirty)} onClick={() => void save()}><Save aria-hidden="true" />حفظ</button>
            {!approved ? (
              <button type="button" className="purchase-approve" disabled={!!busy || lines.length === 0} onClick={() => setConfirm("approve")}><CircleCheck aria-hidden="true" />تثبيت</button>
            ) : (
              <button type="button" className="purchase-unapprove" disabled={!!busy} onClick={() => setConfirm("unapprove")}><RotateCcw aria-hidden="true" />إلغاء التثبيت</button>
            )}
            {!approved && invoice ? (
              <button type="button" className="purchase-delete" disabled={!!busy} onClick={() => setConfirm("delete")}><Trash2 aria-hidden="true" />حذف</button>
            ) : null}
          </div>
        </div>
      </div>

      {confirm ? (
        <ConfirmDialog
          kind={confirm}
          total={total}
          count={lines.length}
          supplier={supplier}
          onCancel={() => setConfirm(null)}
          onConfirm={() => {
            if (confirm === "approve") void approve();
            else if (confirm === "unapprove") void unapprove();
            else if (confirm === "delete") void remove();
            else { setConfirm(null); onBack(); }
          }}
        />
      ) : null}
    </section>
  );
}

function ConfirmDialog({ kind, total, count, supplier, onCancel, onConfirm }: {
  kind: Exclude<Confirm, null>;
  total: number;
  count: number;
  supplier: string;
  onCancel: () => void;
  onConfirm: () => void;
}) {
  const text = {
    approve: {
      title: "تثبيت الفاتورة",
      body: `${count} صنف بمجموع ${money(total)} من ${supplier || "التاجر"}. تزيد الكمية في مخزون هذا الفرع، وتُحسب التكلفة الجديدة من كميات كل الفروع وتُحدَّث في كل الفروع، ويُضاف المبلغ إلى رصيد التاجر.`,
      action: "تثبيت",
    },
    unapprove: {
      title: "إلغاء تثبيت الفاتورة",
      body: "تنقص الكمية التي أضافتها الفاتورة، وتعود التكلفة كما كانت قبلها (أو تُعكس إن تغيّرت بعدها)، ويُخصم المبلغ من رصيد التاجر. تبقى الفاتورة مسودة يمكن تعديلها أو حذفها.",
      action: "إلغاء التثبيت",
    },
    delete: { title: "حذف الفاتورة", body: "تُحذف المسودة نهائياً. لا يتغير المخزون ولا رصيد التاجر.", action: "حذف" },
    leave: { title: "تغييرات غير محفوظة", body: "الخروج بدون حفظ يُضيّع التعديلات.", action: "خروج بدون حفظ" },
  }[kind];
  return (
    <div className="purchase-dialog-backdrop" role="presentation">
      <div className="purchase-dialog" role="dialog" aria-modal="true" aria-label={text.title}>
        <h3>{text.title}</h3>
        <p>{text.body}</p>
        <div className="purchase-dialog-actions">
          <button type="button" className={kind === "approve" ? "primary-button" : "purchase-delete"} onClick={onConfirm}>{text.action}</button>
          <button type="button" onClick={onCancel}>رجوع</button>
        </div>
      </div>
    </div>
  );
}

// ---------------------------------------------------------------------------
// استعراض الفواتير
// ---------------------------------------------------------------------------

function InvoiceBrowser({ client, suppliers, onOpen, onBack }: {
  client: PurchaseClient;
  suppliers: string[];
  onOpen: (invoiceId: string) => void;
  onBack: () => void;
}) {
  const [filters, setFilters] = useState<InvoiceFilters>({ from: monthStart(), to: today(), supplier: "", status: "", search: "" });
  const [rows, setRows] = useState<PurchaseInvoiceSummary[] | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState("");
  const request = useRef(0);

  const load = useCallback(async (current: InvoiceFilters) => {
    const id = ++request.current;
    setLoading(true);
    setError("");
    try {
      const result = await client.list(current);
      if (id === request.current) setRows(result.invoices);
    } catch (cause) {
      if (id === request.current) setError(message(cause, "تعذر تحميل الفواتير."));
    } finally {
      if (id === request.current) setLoading(false);
    }
  }, [client]);

  useEffect(() => {
    void load(filters);
    // البحث النصي يُرسل بزر «بحث»، والباقي فور تغييره.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [load, filters.from, filters.to, filters.status]);

  const change = (patch: Partial<InvoiceFilters>) => setFilters((current) => ({ ...current, ...patch }));
  const total = (rows ?? []).filter((row) => row.status === "Approved").reduce((sum, row) => sum + row.totalCost, 0);

  return (
    <section className="new-customer sales-review purchases" dir="rtl" aria-label="استعراض الفواتير">
      <ScreenHeader title="استعراض الفواتير" onBack={onBack} />
      <div className="purchases-body" style={{ position: "relative" }}>
        <form className="purchase-filters" onSubmit={(event) => { event.preventDefault(); void load(filters); }}>
          <label className="purchase-field">من<DateInput value={filters.from} onChange={(event) => change({ from: event.target.value })} /></label>
          <label className="purchase-field">إلى<DateInput value={filters.to} onChange={(event) => change({ to: event.target.value })} /></label>
          <SupplierField value={filters.supplier} suppliers={suppliers} onChange={(value) => change({ supplier: value })} />
          <label className="purchase-field">الحالة
            <select value={filters.status} onChange={(event) => change({ status: event.target.value as InvoiceFilters["status"] })}>
              <option value="">الكل</option>
              <option value="Draft">غير مثبّتة</option>
              <option value="Approved">مثبّتة</option>
            </select>
          </label>
          <label className="purchase-field">رقم
            <input value={filters.search} placeholder="الفاتورة، فاتورة التاجر، أو الصنف" onChange={(event) => change({ search: event.target.value })} />
          </label>
          <div className="purchase-filter-tools">
            <button type="submit"><Search aria-hidden="true" />بحث</button>
            <button type="button" onClick={() => setFilters({ from: "", to: "", supplier: "", status: "", search: "" })}><X aria-hidden="true" />كل الفواتير</button>
          </div>
        </form>

        {error ? <p className="form-error" role="alert">{error}</p> : null}
        {loading && !rows ? <Waiting label="جاري تحميل الفواتير…" /> : null}
        {loading && rows ? <Waiting variant="overlay" label="جاري التحديث…" /> : null}
        {rows ? (
          <div className="purchase-lines purchase-list">
            {rows.length === 0 ? <p className="purchase-empty">لا توجد فواتير بهذه الشروط.</p> : (
              <table>
                <thead>
                  <tr>
                    <th>الرقم</th>
                    <th>التاريخ</th>
                    <th>التاجر</th>
                    <th>فاتورة التاجر</th>
                    <th>الدفع</th>
                    <th>الأصناف</th>
                    <th>المجموع</th>
                    <th>الحالة</th>
                  </tr>
                </thead>
                <tbody>
                  {rows.map((row) => (
                    <tr key={row.invoiceId} className="is-clickable" tabIndex={0} onClick={() => onOpen(row.invoiceId)} onKeyDown={(event) => { if (event.key === "Enter") onOpen(row.invoiceId); }}>
                      <td>{row.invoiceNumber}</td>
                      <td>{formatDate(row.invoiceDate)}</td>
                      <td>{row.supplierName}</td>
                      <td>{row.supplierInvoiceNumber ?? "—"}</td>
                      <td>{PAYMENT_TEXT[row.paymentMethod]}</td>
                      <td>{row.lineCount}</td>
                      <td>{money(row.totalCost)}</td>
                      <td>
                        <span className={row.status === "Approved" ? "purchase-badge is-approved" : "purchase-badge"}>{STATUS_TEXT[row.status]}</span>
                        {row.centralPending > 0 ? <span className="purchase-badge is-pending" title={row.centralError ?? undefined}>بانتظار المركز</span> : null}
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            )}
            {rows.length > 0 ? <p className="purchase-sum">مجموع المثبّت: <strong>{money(total)}</strong></p> : null}
          </div>
        ) : null}
      </div>
    </section>
  );
}

// ---------------------------------------------------------------------------
// رصيد التاجر
// ---------------------------------------------------------------------------

function SupplierBalanceView({ client, suppliers, initial, onOpen, onBack }: {
  client: PurchaseClient;
  suppliers: string[];
  initial: string;
  onOpen: (invoiceId: string, supplier: string) => void;
  onBack: () => void;
}) {
  const [supplier, setSupplier] = useState(initial);
  const [data, setData] = useState<SupplierBalance | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState("");

  useEffect(() => {
    if (initial.trim()) void load(initial);
    // يُحمَّل مرة واحدة عند الرجوع من فاتورة فُتحت من الرصيد.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  async function load(name: string) {
    const chosen = exactSupplier(suppliers, name) ?? name.trim();
    if (!chosen) { setError("اختر التاجر."); return; }
    setLoading(true);
    setError("");
    try {
      setData(await client.balance(chosen));
    } catch (cause) {
      setData(null);
      setError(message(cause, "تعذر تحميل رصيد التاجر."));
    } finally {
      setLoading(false);
    }
  }

  return (
    <section className="new-customer sales-review purchases" dir="rtl" aria-label="رصيد التاجر">
      <ScreenHeader title="رصيد التاجر" onBack={onBack} />
      <div className="purchases-body" style={{ position: "relative" }}>
        <form className="purchase-filters" onSubmit={(event) => { event.preventDefault(); void load(supplier); }}>
          <SupplierField value={supplier} suppliers={suppliers} onChange={(value) => { setSupplier(value); if (exactSupplier(suppliers, value) === value) void load(value); }} />
          <div className="purchase-filter-tools">
            <button type="submit"><Search aria-hidden="true" />عرض</button>
          </div>
        </form>
        {suppliers.length === 0 ? <p className="purchase-empty">لا يوجد تجار بعد. يظهر التاجر هنا بعد أول فاتورة له.</p> : null}
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        {loading ? <Waiting variant={data ? "overlay" : "block"} label="جاري تحميل الرصيد…" /> : null}
        {data ? (
          <>
            <div className="purchase-balance">
              <span>{data.supplierName}</span>
              <strong>الرصيد {money(data.balance)}</strong>
              {data.pending.length > 0 ? <small>بانتظار الإرسال من هذا الجهاز: {money(data.pendingTotal)}</small> : null}
            </div>
            <div className="purchase-lines purchase-list">
              {data.entries.length === 0 ? <p className="purchase-empty">لا توجد قيود لهذا التاجر.</p> : (
                <table>
                  <thead>
                    <tr>
                      <th>التاريخ</th>
                      <th>البيان</th>
                      <th>فاتورة التاجر</th>
                      <th>الفرع</th>
                      <th>المبلغ</th>
                      <th>الرصيد</th>
                    </tr>
                  </thead>
                  <tbody>
                    {data.entries.map((entry) => (
                      <tr key={entry.entryId} className={entry.invoiceId ? "is-clickable" : undefined} onClick={() => { if (entry.invoiceId) onOpen(entry.invoiceId, data.supplierName); }}>
                        <td>{formatDate(entry.entryDate)}</td>
                        <td>{entry.entryType === "Invoice" ? "فاتورة" : "إلغاء تثبيت فاتورة"} {entry.invoiceNumber ?? ""}</td>
                        <td>{entry.supplierInvoiceNumber ?? "—"}</td>
                        <td>{entry.branchName ?? "—"}</td>
                        <td className={entry.amount < 0 ? "is-negative" : undefined}>{money(entry.amount)}</td>
                        <td>{money(entry.balance)}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              )}
            </div>
            <p className="purchase-hint">الدفعات والشيكات تأتي في المرحلة التالية. الرصيد الآن مجموع الفواتير المثبّتة.</p>
          </>
        ) : null}
      </div>
    </section>
  );
}
