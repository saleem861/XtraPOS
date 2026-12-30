import { useCallback, useEffect, useState, type FormEvent } from "react";
import { formatDateTime } from "../dateFormat";
import { money } from "../portal/money";
import { createPasskey, passkeysSupported } from "../portal/passkeys";
import { vendorPortal, type AuditRow, type LedgerRow, type VendorPasskey } from "./api";
import { Rows, type Fail } from "./parts";

const actionLabel: Record<string, string> = {
  PlanSaved: "باقة", OfferSaved: "عرض", NoticeDaysSaved: "مواعيد التذكير", SalesUserSaved: "موظف مبيعات", CommissionPaid: "دفع عمولة", PaymentAccepted: "قبول دفعة", RefundRequested: "طلب استرداد",
  DisputeOpened: "فتح نزاع", DisputeClosed: "إغلاق نزاع", AlertResolved: "إغلاق تنبيه", ClaimLinkIssued: "رابط ربط اشتراك", LicenseClaimed: "ربط اشتراك بحساب", LicenseUpdated: "تعديل ترخيص", LicenseSuspended: "إيقاف ترخيص",
  LicenseResumed: "استئناف ترخيص", VendorPasskeyAdded: "إضافة مفتاح حماية", VendorPasskeyRemoved: "حذف مفتاح حماية", VendorPasskeysReset: "إعادة ضبط المفاتيح",
};
const ledgerLabel: Record<string, string> = {
  OrderCreated: "طلب جديد", PaymentConfirmed: "دفع مؤكد", PaymentFailed: "دفع لم يكتمل", PaymentReview: "دفعة للمراجعة", PaymentAccepted: "قبول دفعة", OrderFulfilled: "صدر الترخيص", RefundRequested: "طلب استرداد",
  RefundConfirmed: "تم الاسترداد", RefundFailed: "فشل الاسترداد", RefundRejected: "رُفض الاسترداد", DisputeOpened: "فتح نزاع", DisputeClosed: "إغلاق نزاع", CommissionPaid: "دفع عمولة",
};

/** الفروق فقط بين ما قبل وما بعد، بدل نصين طويلين. */
export function changes(before?: string, after?: string): string {
  try {
    const old = (before ? JSON.parse(before) : {}) as Record<string, unknown>;
    const next = (after ? JSON.parse(after) : {}) as Record<string, unknown>;
    if (typeof old !== "object" || Array.isArray(old) || Array.isArray(next)) return `${before ?? "—"} ← ${after ?? "—"}`;
    return [...new Set([...Object.keys(old), ...Object.keys(next)])]
      .filter((key) => JSON.stringify(old[key]) !== JSON.stringify(next[key]))
      .map((key) => `${key}: ${before ? `${JSON.stringify(old[key]) ?? "—"} → ` : ""}${JSON.stringify(next[key]) ?? "—"}`)
      .join("\n");
  } catch {
    return after ?? "";
  }
}

export function Security({ owner, onError, onEnrolled }: { owner: boolean; onError: Fail; onEnrolled: () => void }) {
  const [keys, setKeys] = useState<VendorPasskey[] | null>(null);
  const [password, setPassword] = useState("");
  const [name, setName] = useState("");
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState("");
  const load = useCallback(() => { vendorPortal.passkeys().then(setKeys).catch((error: unknown) => onError(error, "تعذر قراءة المفاتيح.")); }, [onError]);
  useEffect(load, [load]);

  async function add(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    setProblem("");
    try {
      const options = await vendorPortal.passkeyOptions(password);
      const answer = await createPasskey({ ...options, name: options.userName, securityKey: true });
      await vendorPortal.savePasskey(name.trim() || "مفتاح", answer);
      setPassword("");
      setName("");
      load();
      onEnrolled();
    } catch (error) {
      // كلمة مرور خاطئة ليست انتهاء جلسة: تُعرض هنا ولا تُخرج المستخدم.
      setProblem(error instanceof DOMException ? "لم يكتمل تسجيل المفتاح. أعد المحاولة." : error instanceof Error ? error.message : "تعذر تسجيل المفتاح.");
    } finally {
      setBusy(false);
    }
  }

  return (
    <>
      <section className="vendor-section">
        <h2 className="section-title">مفاتيح الحماية</h2>
        {keys && !keys.length ? <p className="form-notice">{owner ? "أضف مفتاحاً (بصمة الجهاز أو مفتاح أمان USB). تغيير الأسعار والاسترداد وصلاحيات الموظفين لا تعمل بدونه." : "أضف مفتاحاً ليصير دخولك بكلمة المرور والبصمة معاً."}</p> : null}
        {keys?.length === 1 ? <p className="form-notice">سجّل مفتاحاً ثانياً على جهاز آخر، حتى لا تُقفل خارج الصفحة إن ضاع الأول.</p> : null}
        {keys?.length ? (
          <Rows rows={keys} id={(row) => row.id} empty="" columns={[
            { label: "المفتاح", cell: (row) => <strong>{row.name}</strong> },
            { label: "أُضيف", cell: (row) => formatDateTime(row.createdAt) },
            { label: "آخر استعمال", cell: (row) => formatDateTime(row.lastUsedAt) },
            { label: "", cell: (row) => keys.length > 1 ? <button type="button" className="ghost-button" onClick={() => { if (window.confirm(`حذف «${row.name}»؟`)) void vendorPortal.removePasskey(row.id).then(load).catch((error: unknown) => onError(error, "تعذر الحذف.")); }}>حذف</button> : null },
          ]} />
        ) : null}
        {passkeysSupported() ? (
          <form className="vendor-inline" onSubmit={add}>
            <label className="field"><span>اسم المفتاح</span><input value={name} maxLength={100} placeholder="حاسوب المكتب" onChange={(event) => setName(event.target.value)} /></label>
            <label className="field"><span>كلمة مرورك للتأكيد</span><input type="password" autoComplete="current-password" value={password} onChange={(event) => setPassword(event.target.value)} required /></label>
            <button type="submit" className="primary-button" disabled={busy || !password}>{busy ? "جاري التسجيل…" : "إضافة مفتاح"}</button>
          </form>
        ) : <p className="form-notice">هذا المتصفح لا يدعم مفاتيح الحماية.</p>}
        {problem ? <p className="form-error" role="alert">{problem}</p> : null}
      </section>
      {owner ? <Logs onError={onError} /> : null}
    </>
  );
}

function Logs({ onError }: { onError: Fail }) {
  const [audit, setAudit] = useState<AuditRow[] | null>(null);
  const [ledger, setLedger] = useState<LedgerRow[] | null>(null);
  useEffect(() => {
    vendorPortal.audit().then(setAudit).catch((error: unknown) => onError(error, "تعذر قراءة سجل التعديلات."));
    vendorPortal.ledger().then(setLedger).catch((error: unknown) => onError(error, "تعذر قراءة سجل المال."));
  }, [onError]);
  return (
    <>
      <section className="vendor-section">
        <h2 className="section-title">سجل التعديلات</h2>
        <Rows rows={audit} id={(row) => row.auditId} empty="لا تعديلات بعد." columns={[
          { label: "الوقت", cell: (row) => formatDateTime(row.occurredAt) },
          { label: "من", cell: (row) => <><strong>{row.actor.startsWith("customer:") ? "عميل" : row.actor}</strong>{row.address ? <div className="vendor-muted"><bdi dir="ltr">{row.address}</bdi></div> : null}</> },
          { label: "العملية", cell: (row) => actionLabel[row.action] ?? row.action },
          { label: "السبب", cell: (row) => row.reason ?? "—" },
          { label: "التغيير", cell: (row) => { const text = changes(row.beforeJson, row.afterJson); return text ? <details><summary>عرض</summary><pre className="vendor-diff" dir="ltr">{text}</pre></details> : "—"; } },
        ]} />
      </section>
      <section className="vendor-section">
        <h2 className="section-title">سجل المال</h2>
        <Rows rows={ledger} id={(row) => row.entryId} empty="لا حركات بعد." columns={[
          { label: "الوقت", cell: (row) => formatDateTime(row.occurredAt) },
          { label: "الحركة", cell: (row) => ledgerLabel[row.entryType] ?? row.entryType },
          { label: "الطلب", cell: (row) => row.orderNumber ? `#${row.orderNumber}` : "—" },
          { label: "المبلغ", cell: (row) => row.amountMinor !== undefined && row.currency ? money(row.amountMinor, row.currency) : "—" },
          { label: "من", cell: (row) => row.actor === "customer" || row.actor.startsWith("customer:") ? "عميل" : row.actor === "system" ? "النظام" : row.actor === "provider" ? "لحظة" : row.actor },
        ]} />
      </section>
    </>
  );
}
