import { useCallback, useEffect, useState, type FormEvent } from "react";
import { formatDate, formatDateTime } from "../dateFormat";
import { fromMinor, money, toMinor } from "../portal/money";
import { vendorPortal, type Commission, type Lead, type Plan, type SalesCustomer, type SalesUser } from "./api";
import { LinkBox, Rows, type Fail } from "./parts";

const stage: Record<Lead["stage"], string> = { New: "جديد", LinkSent: "أُرسل الرابط", Ordered: "بدأ الطلب", Paid: "دفع", Activated: "فعّل النظام" };
const permissionLabel: Record<string, string> = { Leads: "العملاء المحتملون وروابط الاشتراك", Customers: "حالة عملائه ودفعاتهم", Commissions: "عمولاته" };

export function Leads({ owner, onError }: { owner: boolean; onError: Fail }) {
  const [rows, setRows] = useState<Lead[] | null>(null);
  const [plans, setPlans] = useState<Plan[]>([]);
  const [form, setForm] = useState<Partial<Lead> | null>(null);
  const [busy, setBusy] = useState(false);
  const [link, setLink] = useState<{ url: string; expiresAt: string; name: string } | null>(null);
  const load = useCallback(() => {
    Promise.all([vendorPortal.leads(), vendorPortal.plans()]).then(([leads, all]) => { setRows(leads); setPlans(all.filter((plan) => plan.isActive)); })
      .catch((error: unknown) => onError(error, "تعذر قراءة العملاء."));
  }, [onError]);
  useEffect(load, [load]);

  async function save(event: FormEvent) {
    event.preventDefault();
    if (!form) return;
    setBusy(true);
    try {
      const { leadId, companyName, phone, note, planId, branches, devices } = form;
      await vendorPortal.saveLead({ leadId, companyName, phone, note, planId: planId || undefined, branches: branches || undefined, devices: devices || undefined });
      setForm(null);
      load();
    } catch (error) {
      onError(error, "تعذر الحفظ.");
    } finally {
      setBusy(false);
    }
  }

  async function createLink(lead: Lead) {
    try {
      const created = await vendorPortal.leadLink(lead.leadId);
      setLink({ ...created, name: lead.companyName });
      load();
    } catch (error) {
      onError(error, "تعذر إنشاء الرابط.");
    }
  }

  if (form) {
    return (
      <section className="card vendor-card">
        <div className="card-header"><h2>{form.leadId ? "تعديل العميل" : "عميل جديد"}</h2></div>
        <form className="form" onSubmit={save}>
          <label className="field"><span>اسم الشركة أو المحل</span><input value={form.companyName ?? ""} maxLength={200} onChange={(event) => setForm({ ...form, companyName: event.target.value })} required /></label>
          <label className="field"><span>الهاتف</span><input dir="ltr" type="tel" value={form.phone ?? ""} maxLength={30} onChange={(event) => setForm({ ...form, phone: event.target.value })} /></label>
          <label className="field"><span>الباقة المقترحة</span>
            <select value={form.planId ?? ""} onChange={(event) => { const plan = plans.find((item) => item.planId === event.target.value); setForm({ ...form, planId: event.target.value, branches: plan?.includedBranches, devices: plan?.includedDevices }); }}>
              <option value="">يختارها العميل</option>{plans.map((plan) => <option key={plan.planId} value={plan.planId}>{plan.nameAr} — {money(plan.priceMinor, plan.currency)}</option>)}
            </select>
          </label>
          {form.planId ? (
            <div className="type-grid">
              <label className="field"><span>الفروع</span><input type="number" min={1} max={10000} value={form.branches ?? 1} onChange={(event) => setForm({ ...form, branches: Number(event.target.value) })} /></label>
              <label className="field"><span>الأجهزة</span><input type="number" min={1} max={10000} value={form.devices ?? 1} onChange={(event) => setForm({ ...form, devices: Number(event.target.value) })} /></label>
            </div>
          ) : null}
          <label className="field"><span>ملاحظة</span><input value={form.note ?? ""} maxLength={500} onChange={(event) => setForm({ ...form, note: event.target.value })} /></label>
          <div className="vendor-actions">
            <button type="submit" className="primary-button" disabled={busy}>{busy ? "جاري الحفظ…" : "حفظ"}</button>
            <button type="button" className="ghost-button" onClick={() => setForm(null)}>إلغاء</button>
          </div>
        </form>
      </section>
    );
  }

  return (
    <section className="vendor-section">
      <div className="vendor-section-head">
        <h2 className="section-title">العملاء المحتملون</h2>
        <button type="button" className="primary-button" onClick={() => setForm({})}>عميل جديد</button>
      </div>
      <Rows rows={rows} id={(row) => row.leadId} empty="لا عملاء بعد." columns={[
        { label: "العميل", cell: (row) => <><strong>{row.companyName}</strong>{row.note ? <div className="vendor-muted">{row.note}</div> : null}</> },
        { label: "الهاتف", cell: (row) => <bdi dir="ltr">{row.phone ?? "—"}</bdi> },
        { label: "المرحلة", cell: (row) => stage[row.stage] ?? row.stage },
        ...(owner ? [{ label: "الموظف", cell: (row: Lead) => row.salesperson }] : []),
        { label: "أُضيف", cell: (row) => formatDate(row.createdAt) },
        { label: "", cell: (row) => <div className="vendor-actions"><button type="button" className="primary-button" onClick={() => void createLink(row)}>رابط الاشتراك</button><button type="button" className="ghost-button" onClick={() => setForm(row)}>تعديل</button></div> },
      ]} />
      {link ? <LinkBox title={`رابط اشتراك «${link.name}»`} url={link.url} text={`يفتح الاشتراك باسم العميل وباقته، والسعر من النظام. صالح حتى ${formatDate(link.expiresAt)}، والرابط السابق توقف.`} onClose={() => setLink(null)} /> : null}
    </section>
  );
}

export function Customers({ onError }: { onError: Fail }) {
  const [rows, setRows] = useState<SalesCustomer[] | null>(null);
  useEffect(() => { vendorPortal.customers().then(setRows).catch((error: unknown) => onError(error, "تعذر قراءة العملاء.")); }, [onError]);
  return (
    <section className="vendor-section">
      <h2 className="section-title">عملائي</h2>
      <Rows rows={rows} id={(row) => row.orderNumber} empty="لا طلبات لعملائك بعد." columns={[
        { label: "العميل", cell: (row) => <strong>{row.companyName}</strong> },
        { label: "المبلغ", cell: (row) => money(row.amountMinor, row.currency) },
        { label: "الدفع", cell: (row) => row.status === "AwaitingPayment" ? "لم يدفع" : row.status === "Refunded" ? "مسترد" : "مدفوع" },
        { label: "التفعيل", cell: (row) => row.activated ? "مفعّل" : "لم يُفعّل" },
        { label: "ينتهي", cell: (row) => row.expiresAt ? formatDate(row.expiresAt) : "—" },
        { label: "الطلب", cell: (row) => formatDate(row.createdAt) },
      ]} />
    </section>
  );
}

export function Commissions({ owner, onError }: { owner: boolean; onError: Fail }) {
  const [rows, setRows] = useState<Commission[] | null>(null);
  const [busy, setBusy] = useState("");
  const load = useCallback(() => { vendorPortal.commissions().then(setRows).catch((error: unknown) => onError(error, "تعذر قراءة العمولات.")); }, [onError]);
  useEffect(load, [load]);
  async function pay(row: Commission) {
    if (!window.confirm(`تسجيل أن عمولة ${row.salesperson} (${money(row.amountMinor, row.currency)}) دُفعت؟`)) return;
    setBusy(row.orderId);
    try {
      await vendorPortal.payCommission(row.orderId);
      load();
    } catch (error) {
      onError(error, "تعذر الحفظ.");
    } finally {
      setBusy("");
    }
  }
  return (
    <section className="vendor-section">
      <h2 className="section-title">{owner ? "العمولات" : "عمولاتي"}</h2>
      <Rows rows={rows} id={(row) => row.orderId} empty="لا عمولات بعد." columns={[
        ...(owner ? [{ label: "الموظف", cell: (row: Commission) => <strong>{row.salesperson}</strong> }] : []),
        { label: "العميل", cell: (row) => row.companyName },
        { label: "العمولة", cell: (row) => <strong>{money(row.amountMinor, row.currency)}</strong> },
        { label: "الحالة", cell: (row) => row.status === "Paid" ? `دُفعت ${formatDate(row.paidAt)}` : row.status === "Due" ? "مستحقة" : "ملغاة" },
        { label: "التاريخ", cell: (row) => formatDate(row.createdAt) },
        ...(owner ? [{ label: "", cell: (row: Commission) => row.status === "Due" ? <button type="button" className="ghost-button" disabled={busy === row.orderId} onClick={() => void pay(row)}>دُفعت</button> : null }] : []),
      ]} />
    </section>
  );
}

interface StaffForm { id?: string; username: string; displayName: string; password: string; isActive: boolean; percent: string; permissions: string[]; reason: string }

export function Staff({ onError }: { onError: Fail }) {
  const [rows, setRows] = useState<SalesUser[] | null>(null);
  const [form, setForm] = useState<StaffForm | null>(null);
  const [busy, setBusy] = useState(false);
  const load = useCallback(() => { vendorPortal.salesUsers().then(setRows).catch((error: unknown) => onError(error, "تعذر قراءة الموظفين.")); }, [onError]);
  useEffect(load, [load]);

  async function save(event: FormEvent) {
    event.preventDefault();
    if (!form) return;
    const commission = toMinor(form.percent);
    if (commission === null) {
      onError(new Error("اكتب نسبة العمولة رقماً."), "");
      return;
    }
    setBusy(true);
    try {
      await vendorPortal.saveSalesUser({ id: form.id, username: form.username.trim(), displayName: form.displayName.trim(), password: form.password || undefined, isActive: form.isActive, commissionBasisPoints: commission, permissions: form.permissions, reason: form.reason });
      setForm(null);
      load();
    } catch (error) {
      onError(error, "تعذر حفظ الموظف.");
    } finally {
      setBusy(false);
    }
  }

  if (form) {
    return (
      <section className="card vendor-card">
        <div className="card-header"><h2>{form.id ? "تعديل موظف المبيعات" : "موظف مبيعات جديد"}</h2><p>لا يستطيع تغيير الأسعار ولا إصدار ترخيص ولا رؤية عملاء غيره.</p></div>
        <form className="form" onSubmit={save} autoComplete="off">
          <div className="type-grid">
            <label className="field"><span>الاسم</span><input value={form.displayName} maxLength={100} onChange={(event) => setForm({ ...form, displayName: event.target.value })} required /></label>
            <label className="field"><span>اسم المستخدم</span><input dir="ltr" value={form.username} maxLength={100} disabled={Boolean(form.id)} onChange={(event) => setForm({ ...form, username: event.target.value })} required /></label>
          </div>
          <div className="type-grid">
            <label className="field"><span>{form.id ? "كلمة مرور جديدة (اختياري)" : "كلمة المرور (12 خانة فأكثر)"}</span><input type="password" autoComplete="new-password" minLength={12} value={form.password} onChange={(event) => setForm({ ...form, password: event.target.value })} required={!form.id} /></label>
            <label className="field"><span>العمولة %</span><input dir="ltr" inputMode="decimal" value={form.percent} onChange={(event) => setForm({ ...form, percent: event.target.value })} required /></label>
          </div>
          <fieldset className="field"><legend>ما يراه</legend>
            {Object.entries(permissionLabel).map(([key, label]) => (
              <label className="vendor-check" key={key}><input type="checkbox" checked={form.permissions.includes(key)} onChange={(event) => setForm({ ...form, permissions: event.target.checked ? [...form.permissions, key] : form.permissions.filter((item) => item !== key) })} /><span>{label}</span></label>
            ))}
          </fieldset>
          <label className="vendor-check"><input type="checkbox" checked={form.isActive} onChange={(event) => setForm({ ...form, isActive: event.target.checked })} /><span>حساب فعّال</span></label>
          <label className="field"><span>سبب التغيير</span><input value={form.reason} maxLength={300} onChange={(event) => setForm({ ...form, reason: event.target.value })} required /></label>
          <div className="vendor-actions">
            <button type="submit" className="primary-button" disabled={busy}>{busy ? "جاري الحفظ…" : "حفظ"}</button>
            <button type="button" className="ghost-button" onClick={() => setForm(null)}>إلغاء</button>
          </div>
        </form>
      </section>
    );
  }

  return (
    <section className="vendor-section">
      <div className="vendor-section-head">
        <h2 className="section-title">موظفو المبيعات</h2>
        <button type="button" className="primary-button" onClick={() => setForm({ username: "", displayName: "", password: "", isActive: true, percent: "0", permissions: Object.keys(permissionLabel), reason: "" })}>موظف جديد</button>
      </div>
      <Rows rows={rows} id={(row) => row.id} empty="لا موظفي مبيعات." columns={[
        { label: "الموظف", cell: (row) => <><strong>{row.displayName ?? row.username}</strong><div className="vendor-muted"><bdi dir="ltr">{row.username}</bdi></div></> },
        { label: "العمولة", cell: (row) => `${row.commissionBasisPoints / 100}%` },
        { label: "الحالة", cell: (row) => row.isActive ? "فعّال" : "موقوف" },
        { label: "مفتاح الحماية", cell: (row) => row.passkeys ? "نعم" : "لا" },
        { label: "آخر دخول", cell: (row) => formatDateTime(row.lastLoginAt) },
        { label: "", cell: (row) => <button type="button" className="ghost-button" onClick={() => setForm({ id: row.id, username: row.username, displayName: row.displayName ?? "", password: "", isActive: row.isActive, percent: fromMinor(row.commissionBasisPoints), permissions: row.permissions, reason: "" })}>تعديل</button> },
      ]} />
    </section>
  );
}
