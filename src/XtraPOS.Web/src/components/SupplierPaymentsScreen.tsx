import { CircleCheck, CirclePlus, RefreshCw, RotateCcw, Scale, Undo2, Wallet } from "lucide-react";
import { distinctBy } from "../distinct";
import { useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent as ReactKeyboardEvent } from "react";
import { SUPPLIER_PAYMENT_METHOD_TEXT, exactSupplier, parseAmount, round4 } from "../api/purchases";
import {
  allocateOldestFirst,
  allocationError,
  createSupplierPaymentClient,
  nextChequeNumber,
  nextMonth,
  SETTLEMENT_TEXT,
  type Bank,
  type SupplierPayment,
  type SupplierStatement,
} from "../api/supplierPayments";
import { formatDate, formatDateTime } from "../dateFormat";
import type { DeviceSession } from "../types/setup";
import { DateInput } from "./DateInput";
import { FullKeyboard, writeFocused } from "./FullKeyboard";
import { KeyboardToggle, useFullKeyboardVisible } from "./keyboardVisibility";
import { PosPadCard } from "./PosNumberPad";
import { ScreenHeader } from "./ScreenHeader";
import { SupplierField } from "./SupplierField";
import { Waiting } from "./Waiting";
import "./purchases.css";

const money = (value: number | null | undefined) =>
  value === null || value === undefined ? "—" : value.toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 4 });

function today(): string {
  const now = new Date();
  return `${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, "0")}-${String(now.getDate()).padStart(2, "0")}`;
}

function message(error: unknown, fallback: string): string {
  return error instanceof Error && error.message ? error.message : fallback;
}

function newRequestId(): string {
  if (typeof crypto !== "undefined" && typeof crypto.randomUUID === "function") return crypto.randomUUID();
  const hex = () => Math.floor(Math.random() * 0x10000).toString(16).padStart(4, "0");
  return `${hex()}${hex()}-${hex()}-4${hex().slice(1)}-a${hex().slice(1)}-${hex()}${hex()}${hex()}`;
}

/** الخانات بترتيب Enter: التاجر ← البنك ← رقم الشيك ← تاريخ الشيك ← المستلم ← المبلغ ← الدفع. */
const AMOUNT_STEP = 6;

function focusStep(step: number) {
  const field = document.querySelector<HTMLInputElement | HTMLSelectElement>(`[data-step="${step}"]`);
  if (!field) return;
  field.focus();
  if (field instanceof HTMLInputElement && field.type !== "date") field.select();
}

type Dialog = null | "pay" | "bank" | { reverse: SupplierPayment };

/**
 * «دفع التجار»: دفعة بشيك لتاجر وتوزيعها على فواتيره (الأقدم أولاً، وقابلة للتعديل)، وإلغاء الدفعة بقيد عكسي.
 * الدفعات تُسجَّل على المركز وحده؛ إن لم يكن متاحاً لا يُحفظ شيء.
 */
export function SupplierPaymentsScreen({ session, suppliers, canReverse, initialSupplier = "", onBack, onOpenBalance }: {
  session: DeviceSession;
  suppliers: string[];
  canReverse: boolean;
  /** تاجر يُفتح كشفه مباشرة (من زر «إجراء دفع» في فاتورة الشراء). */
  initialSupplier?: string;
  onBack: () => void;
  onOpenBalance: (supplier: string) => void;
}) {
  const client = useMemo(() => createSupplierPaymentClient(session), [session]);
  const [supplier, setSupplier] = useState(initialSupplier);
  const [statement, setStatement] = useState<SupplierStatement | null>(null);
  const [banks, setBanks] = useState<Bank[]>([]);
  const [bankId, setBankId] = useState("");
  const [cheque, setCheque] = useState("");
  const [dueDate, setDueDate] = useState(today());
  const [receiver, setReceiver] = useState("");
  const [amount, setAmount] = useState("");
  // الفواتير المحدَّدة بمربعاتها، ومعها نص المبلغ المخصَّص لكل واحدة.
  const [alloc, setAlloc] = useState<Record<string, string>>({});
  const [dialog, setDialog] = useState<Dialog>(null);
  const [bankName, setBankName] = useState("");
  const [reason, setReason] = useState("");
  const [loading, setLoading] = useState(false);
  const [busy, setBusy] = useState("");
  const [error, setError] = useState("");
  const [info, setInfo] = useState("");
  const [keyboardVisible] = useFullKeyboardVisible();
  const desktopKeyboard = typeof window.matchMedia === "function" && window.matchMedia("(pointer: fine) and (hover: hover)").matches;
  // يبقى المعرّف نفسه عند إعادة المحاولة بعد انقطاع، فلا تتكرر الدفعة. أي تعديل في الدفعة يجدّده.
  const requestId = useRef<string | null>(null);
  const loadToken = useRef(0);

  const invoices = useMemo(() => statement?.invoices ?? [], [statement]);
  const allocNumbers = useMemo(() => {
    const result: Record<string, number> = {};
    for (const [id, text] of Object.entries(alloc)) result[id] = parseAmount(text) ?? 0;
    return result;
  }, [alloc]);
  const allocTotal = round4(Object.values(allocNumbers).reduce((sum, value) => sum + value, 0));
  const amountNumber = parseAmount(amount) ?? 0;
  const onAccount = round4(Math.max(0, amountNumber - allocTotal));
  const selectedCount = Object.keys(alloc).length;
  const selectedRemaining = round4(invoices.filter((invoice) => alloc[invoice.invoiceId] !== undefined).reduce((sum, invoice) => sum + invoice.remaining, 0));
  const bank = banks.find((item) => item.bankId === bankId) ?? null;

  const touch = useCallback(() => {
    requestId.current = null;
    setInfo("");
  }, []);

  const bankIdRef = useRef("");
  bankIdRef.current = bankId;

  const applyStatement = useCallback((data: SupplierStatement, keepForm: boolean) => {
    setStatement(data);
    setBanks(data.banks);
    const chosen = data.banks.find((item) => item.bankId === bankIdRef.current) ?? data.banks[0] ?? null;
    setBankId(chosen?.bankId ?? "");
    if (!keepForm) setCheque(chosen?.nextChequeNumber ?? "");
  }, []);

  async function load(name: string) {
    const chosen = exactSupplier(suppliers, name) ?? name.trim();
    if (!chosen) { setError("اختر التاجر."); return; }
    const token = ++loadToken.current;
    setLoading(true);
    setError("");
    setInfo("");
    try {
      const data = await client.statement(chosen);
      if (token !== loadToken.current) return;
      applyStatement(data, false);
      setAlloc({});
      setAmount("");
      setDueDate(today());
      requestId.current = null;
    } catch (cause) {
      if (token !== loadToken.current) return;
      setStatement(null);
      setError(message(cause, "تعذر تحميل كشف التاجر."));
    } finally {
      if (token === loadToken.current) setLoading(false);
    }
  }

  useEffect(() => {
    if (initialSupplier) void load(initialSupplier);
    // يُحمَّل مرة واحدة عند الفتح فقط.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  useEffect(() => {
    // البنوك تظهر قبل اختيار التاجر أيضاً، لتُضاف عند الحاجة.
    let alive = true;
    client.banks().then((result) => {
      if (!alive) return;
      setBanks(result.banks);
      setBankId((current) => current || result.banks[0]?.bankId || "");
    }).catch(() => undefined);
    return () => { alive = false; };
  }, [client]);

  function chooseBank(id: string) {
    setBankId(id);
    const chosen = banks.find((item) => item.bankId === id);
    setCheque(chosen?.nextChequeNumber ?? "");
    touch();
  }

  function sumOf(next: Record<string, string>): number {
    return round4(Object.values(next).reduce((sum, text) => sum + (parseAmount(text) ?? 0), 0));
  }

  function setAmountFrom(next: Record<string, string>) {
    const total = sumOf(next);
    setAmount(total > 0 ? String(total) : "");
  }

  function toggleInvoice(id: string, remaining: number, checked: boolean) {
    const next = { ...alloc };
    if (checked) next[id] = String(remaining);
    else delete next[id];
    setAlloc(next);
    setAmountFrom(next);
    touch();
  }

  function editAllocation(id: string, text: string) {
    const next = { ...alloc, [id]: text };
    setAlloc(next);
    setAmountFrom(next);
    touch();
  }

  /** المبلغ المكتوب يُوزَّع الأقدم أولاً على الفواتير المحدَّدة، وإن لم تُحدَّد فعلى كل غير المسدّد. */
  function editAmount(text: string) {
    setAmount(text);
    touch();
    const value = parseAmount(text);
    if (value === null || value <= 0) { setAlloc({}); return; }
    const only = selectedCount > 0 ? new Set(Object.keys(alloc)) : undefined;
    const distributed = allocateOldestFirst(invoices, value, only);
    setAlloc(Object.fromEntries(Object.entries(distributed).map(([id, part]) => [id, String(part)])));
  }

  function clearForm() {
    setAlloc({});
    setAmount("");
    setError("");
    setInfo("");
    requestId.current = null;
  }

  /** التحقق قبل نافذة التأكيد: لا يُرسَل شيء قبل أن يكون كل شيء صالحاً. */
  function startPay() {
    setError("");
    setInfo("");
    if (!statement) { setError("اختر التاجر أولاً."); focusStep(1); return; }
    if (!bankId) { setError("اختر البنك أو أضفه بزر +."); focusStep(2); return; }
    if (!cheque.trim()) { setError("اكتب رقم الشيك."); focusStep(3); return; }
    if (!dueDate) { setError("اختر تاريخ الشيك."); focusStep(4); return; }
    if (amountNumber <= 0) { setError("اكتب مبلغ الدفعة."); focusStep(AMOUNT_STEP); return; }
    for (const invoice of invoices) {
      const text = alloc[invoice.invoiceId];
      if (text === undefined) continue;
      const problem = text.trim() ? allocationError(text, invoice.remaining) : "المبلغ المخصَّص للفاتورة فارغ.";
      if (problem) { setError(`الفاتورة ${invoice.invoiceNumber ?? ""}: ${problem}`); return; }
    }
    if (allocTotal > amountNumber) { setError("مجموع المخصَّص للفواتير أكبر من مبلغ الدفعة."); return; }
    setDialog("pay");
  }

  async function pay() {
    if (!statement) return;
    setDialog(null);
    setBusy("pay");
    setError("");
    const id = requestId.current ?? newRequestId();
    requestId.current = id;
    const used = cheque;
    try {
      const result = await client.pay({
        clientRequestId: id,
        supplierName: statement.supplierName,
        bankId,
        chequeNumber: cheque.trim(),
        paymentDate: today(),
        dueDate,
        amount: amountNumber,
        receiverName: receiver.trim(),
        allowOnAccount: onAccount > 0,
        allocations: Object.entries(allocNumbers).filter(([, value]) => value > 0).map(([invoiceId, value]) => ({ invoiceId, amount: value })),
      });
      requestId.current = null;
      setAlloc({});
      setAmount("");
      // الشيك التالي: الرقم +1 وتاريخه بعد شهر.
      setCheque(nextChequeNumber(used));
      setDueDate(nextMonth(dueDate));
      setInfo(`تم تسجيل الدفعة${result.replay ? " (كانت محفوظة مسبقاً)" : ""}. رصيد التاجر الآن ${money(result.balance)}.`);
      applyStatement(await client.statement(statement.supplierName), true);
    } catch (cause) {
      setError(message(cause, "تعذر تسجيل الدفعة."));
    } finally {
      setBusy("");
    }
  }

  async function addBank() {
    const name = bankName.trim();
    if (!name) { setError("اكتب اسم البنك."); return; }
    setBusy("bank");
    setError("");
    try {
      const result = await client.addBank(name);
      setBanks(result.banks);
      setBankId(result.bankId);
      const added = result.banks.find((item) => item.bankId === result.bankId);
      setCheque(added?.nextChequeNumber ?? "");
      setBankName("");
      setDialog(null);
      touch();
    } catch (cause) {
      setError(message(cause, "تعذر إضافة البنك."));
    } finally {
      setBusy("");
    }
  }

  async function reverse(payment: SupplierPayment) {
    if (!reason.trim()) { setError("اكتب سبب الإلغاء."); return; }
    setBusy("reverse");
    setError("");
    try {
      const result = await client.reverse(payment.paymentId, reason.trim(), today());
      setDialog(null);
      setReason("");
      setInfo(`أُلغيت الدفعة. رصيد التاجر الآن ${money(result.balance)}.`);
      if (statement) applyStatement(await client.statement(statement.supplierName), true);
    } catch (cause) {
      setError(message(cause, "تعذر إلغاء الدفعة."));
    } finally {
      setBusy("");
    }
  }

  function enterFrom(target: Element | null) {
    if (!(target instanceof HTMLElement)) { focusStep(AMOUNT_STEP); return; }
    const step = Number(target.dataset.step);
    if (step > 0 && step < AMOUNT_STEP) { focusStep(step + 1); return; }
    if (step === AMOUNT_STEP) { startPay(); return; }
    focusStep(AMOUNT_STEP);
  }

  function onEnterKey(event: ReactKeyboardEvent<HTMLElement>) {
    if (event.key !== "Enter") return;
    event.preventDefault();
    event.stopPropagation();
    enterFrom(event.currentTarget);
  }

  function pressPad(key: string) {
    if (key === "Enter") enterFrom(document.activeElement);
    else if (key === "Del") writeFocused("", true, true);
    else if (key === "BS") writeFocused("", true);
    else writeFocused(key);
  }

  const noMovements = !!statement && statement.invoices.length === 0 && statement.payments.length === 0 && statement.balance === 0;
  const actions = [
    { key: "pay", label: "دفع", icon: Wallet, tone: "is-success", disabled: !statement, run: startPay },
    { key: "balance", label: "رصيد التاجر", icon: Scale, tone: undefined, disabled: !statement, run: () => statement && onOpenBalance(statement.supplierName) },
    { key: "refresh", label: "تحديث", icon: RefreshCw, tone: undefined, disabled: !statement, run: () => statement && void load(statement.supplierName) },
    { key: "clear", label: "مسح التوزيع", icon: RotateCcw, tone: undefined, disabled: !statement, run: clearForm },
  ];

  return (
    <section className="new-customer purchase-screen supplier-payments" dir="rtl" aria-label="دفع التجار" data-own-enter="">
      <ScreenHeader title="دفع التجار" onBack={onBack} />
      <div className="pos-desktop-shell purchase-layout">
        <div className="pos-main-workspace purchase-main" style={{ position: "relative" }}>
          {loading ? <Waiting label="جاري تحميل كشف التاجر…" /> : null}
          {busy ? <Waiting variant="overlay" label="يرجى الانتظار…" /> : null}
          {/* المحتوى وحده يتمرّر، ولوحة الأحرف وشريطها ثابتان أسفل الشاشة. */}
          <div className="purchase-body">
            <div className="purchase-header">
              <SupplierField
                step={1}
                value={supplier}
                suppliers={suppliers}
                onChange={(value) => { setSupplier(value); if (exactSupplier(suppliers, value) === value) void load(value); }}
                onEnter={() => focusStep(2)}
              />
              <div className="purchase-field supplier-bank">
                <label htmlFor="payment-bank">البنك</label>
                <div className="supplier-bank-row">
                  <select id="payment-bank" data-step={2} value={bankId} onKeyDown={onEnterKey} onChange={(event) => chooseBank(event.target.value)}>
                    {banks.length === 0 ? <option value="">لا توجد بنوك. أضف بنكاً بزر +</option> : null}
                    {distinctBy(banks, (item) => item.name).map((item) => <option key={item.bankId} value={item.bankId}>{item.name}</option>)}
                  </select>
                  <button type="button" className="supplier-bank-add" aria-label="إضافة بنك" title="إضافة بنك" onClick={() => { setError(""); setDialog("bank"); }}>
                    <CirclePlus aria-hidden="true" />
                  </button>
                </div>
              </div>
              <label className="purchase-field">رقم الشيك
                <input data-step={3} value={cheque} maxLength={30} inputMode="text" onKeyDown={onEnterKey} onFocus={(event) => event.currentTarget.select()} onChange={(event) => { setCheque(event.target.value); touch(); }} />
              </label>
              <label className="purchase-field">تاريخ الشيك
                <DateInput data-step={4} value={dueDate} onKeyDown={onEnterKey} onChange={(event) => { setDueDate(event.target.value); touch(); }} />
              </label>
              <label className="purchase-field">اسم المستلم (اختياري)
                <input data-step={5} value={receiver} maxLength={200} onKeyDown={onEnterKey} onFocus={(event) => event.currentTarget.select()} onChange={(event) => { setReceiver(event.target.value); touch(); }} />
              </label>
              <label className="purchase-field supplier-amount">مبلغ الدفعة
                <input data-step={AMOUNT_STEP} value={amount} inputMode="decimal" onKeyDown={onEnterKey} onFocus={(event) => event.currentTarget.select()} onChange={(event) => editAmount(event.target.value)} />
              </label>
            </div>

            {error ? <p className="form-error" role="alert">{error}</p> : null}
            {info ? <p className="purchase-status is-approved" role="status"><CircleCheck aria-hidden="true" />{info}</p> : null}

            {statement ? (
              <>
                <div className="purchase-balance supplier-summary">
                  <span>{statement.supplierName}</span>
                  <strong>الرصيد {money(statement.balance)}</strong>
                  {statement.onAccount > 0 ? <small>دُفع على الحساب بلا فاتورة: {money(statement.onAccount)}</small> : null}
                </div>

                <div className="purchase-lines purchase-list supplier-invoices">
                  {statement.invoices.length === 0 ? (
                    <p className="purchase-empty">{noMovements ? "لا توجد حركات لهذا التاجر." : "لا توجد فواتير مثبّتة بمتبقٍ على هذا التاجر."}</p>
                  ) : (
                    <table>
                      <thead>
                        <tr>
                          <th aria-label="تحديد" />
                          <th>رقم الفاتورة</th>
                          <th>فاتورة التاجر</th>
                          <th>التاريخ</th>
                          <th>الإجمالي</th>
                          <th>المسدَّد</th>
                          <th>المتبقي</th>
                          <th>الحالة</th>
                          <th>المخصَّص</th>
                        </tr>
                      </thead>
                      <tbody>
                        {statement.invoices.map((invoice) => {
                          const text = alloc[invoice.invoiceId];
                          const checked = text !== undefined;
                          const problem = checked && text.trim() ? allocationError(text, invoice.remaining) : "";
                          return (
                            <tr key={invoice.invoiceId} className={`pay-status-${invoice.status}`}>
                              <td>
                                <input
                                  type="checkbox"
                                  className="supplier-check"
                                  aria-label={`تحديد الفاتورة ${invoice.invoiceNumber ?? ""}`}
                                  checked={checked}
                                  disabled={invoice.remaining <= 0}
                                  onChange={(event) => toggleInvoice(invoice.invoiceId, invoice.remaining, event.target.checked)}
                                />
                              </td>
                              <td>{invoice.invoiceNumber ?? "—"}</td>
                              <td>{invoice.supplierInvoiceNumber ?? "—"}</td>
                              <td>{invoice.invoiceDate ? formatDate(invoice.invoiceDate) : "—"}</td>
                              <td>{money(invoice.total)}</td>
                              <td>{money(invoice.allocated)}</td>
                              <td><strong>{money(invoice.remaining)}</strong></td>
                              <td><span className={`pay-badge pay-badge-${invoice.status}`}>{SETTLEMENT_TEXT[invoice.status]}</span></td>
                              <td>
                                {checked ? (
                                  <input
                                    className="supplier-alloc"
                                    data-alloc={invoice.invoiceId}
                                    value={text}
                                    inputMode="decimal"
                                    aria-label={`المبلغ المخصَّص للفاتورة ${invoice.invoiceNumber ?? ""}`}
                                    aria-invalid={problem ? true : undefined}
                                    title={problem || undefined}
                                    onKeyDown={onEnterKey}
                                    onFocus={(event) => event.currentTarget.select()}
                                    onChange={(event) => editAllocation(invoice.invoiceId, event.target.value)}
                                  />
                                ) : "—"}
                              </td>
                            </tr>
                          );
                        })}
                      </tbody>
                    </table>
                  )}
                </div>

                <div className="purchase-footer supplier-footer">
                  <span>المحدَّد: {selectedCount} فاتورة، متبقيها {money(selectedRemaining)}</span>
                  <span>المخصَّص للفواتير: <strong>{money(allocTotal)}</strong></span>
                  <span className={onAccount > 0 ? "is-warning-text" : undefined}>على الحساب: <strong>{money(onAccount)}</strong></span>
                </div>

                <h3 className="supplier-section">الدفعات (الأحدث أولاً)</h3>
                <div className="purchase-lines purchase-list supplier-history">
                  {statement.payments.length === 0 ? <p className="purchase-empty">لا توجد دفعات لهذا التاجر.</p> : (
                    <table>
                      <thead>
                        <tr>
                          <th>التاريخ والوقت</th>
                          <th>البنك</th>
                          <th>رقم الشيك</th>
                          <th>تاريخ الشيك</th>
                          <th>المبلغ</th>
                          <th>الفواتير</th>
                          <th>الحالة</th>
                          <th>بواسطة</th>
                          <th aria-label="إجراءات" />
                        </tr>
                      </thead>
                      <tbody>
                        {statement.payments.map((payment) => (
                          <tr key={payment.paymentId} className={payment.status === "Reversed" ? "is-reversed" : undefined}>
                            <td>{formatDateTime(payment.createdAt)}</td>
                            <td>{payment.method && payment.method !== "Cheque" ? SUPPLIER_PAYMENT_METHOD_TEXT[payment.method] ?? payment.method : payment.bankName ?? "—"}</td>
                            <td>{payment.chequeNumber ?? "—"}</td>
                            <td>{payment.dueDate ? formatDate(payment.dueDate) : "—"}</td>
                            <td className={payment.status === "Reversed" ? undefined : "is-negative"}>{money(payment.amount)}</td>
                            <td>{payment.allocations.length === 0 ? "على الحساب" : payment.allocations.map((line) => `${line.invoiceNumber ?? "؟"}: ${money(line.amount)}`).join("، ")}</td>
                            <td>
                              {payment.status === "Reversed" ? (
                                <span className="pay-badge pay-badge-Reversed" title={payment.reverseReason}>ملغاة{payment.reversedByName ? ` — ${payment.reversedByName}` : ""}</span>
                              ) : <span className="pay-badge pay-badge-Paid">نشطة</span>}
                            </td>
                            <td>{payment.createdByName ?? "—"}</td>
                            <td>
                              {payment.status === "Active" && canReverse ? (
                                <button type="button" className="supplier-reverse" onClick={() => { setReason(""); setError(""); setDialog({ reverse: payment }); }}>
                                  <Undo2 aria-hidden="true" />إلغاء
                                </button>
                              ) : null}
                            </td>
                          </tr>
                        ))}
                      </tbody>
                    </table>
                  )}
                </div>
              </>
            ) : (
              <p className="purchase-empty">{suppliers.length === 0 ? "لا يوجد تجار بعد. يظهر التاجر هنا بعد أول فاتورة له." : "اختر التاجر لعرض فواتيره وتسجيل دفعة."}</p>
            )}
          </div>

          {desktopKeyboard ? <KeyboardToggle lettersOnly /> : null}
          {desktopKeyboard && keyboardVisible && dialog === null ? <FullKeyboard withPad={false} onEnter={() => pressPad("Enter")} /> : null}
        </div>

        <aside className="pos-sidebar pos-pro purchase-sidebar" aria-label="الإجراءات" onMouseDown={(event) => { if (event.target instanceof Element && event.target.closest("button")) event.preventDefault(); }}>
          <section className="pos-side-card">
            <h3>الإجراءات</h3>
            <div className="pos-quick-grid purchase-actions-grid">
              {actions.map(({ key, label, icon: Icon, tone, disabled, run }) => (
                <button key={key} type="button" className={tone} disabled={!!busy || loading || disabled} onClick={run}>
                  <Icon aria-hidden="true" /><span>{label}</span>
                </button>
              ))}
            </div>
          </section>
          <PosPadCard onKey={pressPad} className="purchase-pad-card" />
        </aside>
      </div>

      {dialog === "pay" && statement ? (
        <div className="purchase-dialog-backdrop" role="presentation">
          <div className="purchase-dialog" role="dialog" aria-modal="true" aria-label="تأكيد الدفع">
            <h3>تأكيد الدفع</h3>
            <p>
              دفع <strong>{money(amountNumber)}</strong> للتاجر {statement.supplierName}
              {" "}بشيك رقم {cheque.trim()} على {bank?.name ?? "—"} بتاريخ {formatDate(dueDate)}.
            </p>
            <p>موزَّع على {Object.values(allocNumbers).filter((value) => value > 0).length} فاتورة بمجموع {money(allocTotal)}.</p>
            {onAccount > 0 ? <p className="form-error" role="alert">سيُسجَّل {money(onAccount)} على حساب التاجر بلا فاتورة.</p> : null}
            <div className="purchase-dialog-actions">
              <button type="button" className="primary-button" onClick={() => void pay()}>تأكيد الدفع</button>
              <button type="button" onClick={() => setDialog(null)}>رجوع</button>
            </div>
          </div>
        </div>
      ) : null}

      {dialog === "bank" ? (
        <div className="purchase-dialog-backdrop" role="presentation">
          <div className="purchase-dialog" role="dialog" aria-modal="true" aria-label="إضافة بنك" data-own-enter="">
            <h3>إضافة بنك</h3>
            <label className="purchase-field">اسم البنك
              <input
                autoFocus
                value={bankName}
                maxLength={100}
                onChange={(event) => setBankName(event.target.value)}
                onKeyDown={(event) => { if (event.key === "Enter") { event.preventDefault(); void addBank(); } }}
              />
            </label>
            {error ? <p className="form-error" role="alert">{error}</p> : null}
            <div className="purchase-dialog-actions">
              <button type="button" className="primary-button" onClick={() => void addBank()}>حفظ</button>
              <button type="button" onClick={() => { setDialog(null); setBankName(""); }}>رجوع</button>
            </div>
          </div>
        </div>
      ) : null}

      {dialog && typeof dialog === "object" ? (
        <div className="purchase-dialog-backdrop" role="presentation">
          <div className="purchase-dialog" role="dialog" aria-modal="true" aria-label="إلغاء الدفعة" data-own-enter="">
            <h3>إلغاء الدفعة</h3>
            <p>
              إلغاء شيك رقم {dialog.reverse.chequeNumber ?? "—"} بمبلغ {money(dialog.reverse.amount)}. تعود فواتيره إلى متبقيها، ويُسجَّل قيد عكسي باسمك ولا تُحذف الدفعة.
            </p>
            <label className="purchase-field">سبب الإلغاء
              <input autoFocus value={reason} maxLength={500} onChange={(event) => setReason(event.target.value)} />
            </label>
            {error ? <p className="form-error" role="alert">{error}</p> : null}
            <div className="purchase-dialog-actions">
              <button type="button" className="purchase-delete" onClick={() => void reverse(dialog.reverse)}>إلغاء الدفعة</button>
              <button type="button" onClick={() => { setDialog(null); setReason(""); }}>رجوع</button>
            </div>
          </div>
        </div>
      ) : null}
    </section>
  );
}
