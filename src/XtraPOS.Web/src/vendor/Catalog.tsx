import { useCallback, useEffect, useState, type FormEvent } from "react";
import { DateInput } from "../components/DateInput";
import { formatDate } from "../dateFormat";
import { fromMinor, money, toMinor } from "../portal/money";
import { vendorPortal, ZERO_ID, type Offer, type Plan } from "./api";
import { Rows, type Fail } from "./parts";

type PlanForm = Record<"nameAr" | "nameEn" | "price" | "extraBranch" | "extraDevice" | "setup" | "featuresAr" | "featuresEn" | "reason", string> & {
  planId: string; kind: Plan["kind"]; currency: string; months: number; includedBranches: number; includedDevices: number; maxBranches: number; maxDevices: number; isActive: boolean; sortOrder: number;
};

const planForm = (plan?: Plan): PlanForm => ({
  planId: plan?.planId ?? ZERO_ID, nameAr: plan?.nameAr ?? "", nameEn: plan?.nameEn ?? "", kind: plan?.kind ?? "Standalone", months: plan?.months ?? 12, currency: plan?.currency ?? "ILS",
  price: plan ? fromMinor(plan.priceMinor) : "", extraBranch: fromMinor(plan?.extraBranchMinor ?? 0), extraDevice: fromMinor(plan?.extraDeviceMinor ?? 0), setup: fromMinor(plan?.setupMinor ?? 0),
  includedBranches: plan?.includedBranches ?? 1, includedDevices: plan?.includedDevices ?? 1, maxBranches: plan?.maxBranches ?? 1, maxDevices: plan?.maxDevices ?? 10,
  featuresAr: plan?.featuresAr ?? "", featuresEn: plan?.featuresEn ?? "", isActive: plan?.isActive ?? true, sortOrder: plan?.sortOrder ?? 1, reason: "",
});

export function Catalog({ onError }: { onError: Fail }) {
  const [plans, setPlans] = useState<Plan[] | null>(null);
  const [offers, setOffers] = useState<Offer[] | null>(null);
  const [plan, setPlan] = useState<PlanForm | null>(null);
  const [offer, setOffer] = useState<Offer | null>(null);
  const load = useCallback(() => {
    Promise.all([vendorPortal.plans(), vendorPortal.offers()]).then(([nextPlans, nextOffers]) => {
      setPlans(nextPlans);
      setOffers(nextOffers);
    }).catch((error: unknown) => onError(error, "تعذر قراءة الباقات."));
  }, [onError]);
  useEffect(load, [load]);

  if (plan) return <PlanEditor initial={plan} onError={onError} onDone={() => { setPlan(null); load(); }} />;
  if (offer) return <OfferEditor initial={offer} plans={plans ?? []} onError={onError} onDone={() => { setOffer(null); load(); }} />;
  const newOffer = (): Offer => ({ offerId: ZERO_ID, name: "", appliesTo: "Any", discountBasisPoints: 1000, startsAt: new Date().toISOString(), endsAt: new Date(Date.now() + 30 * 86400000).toISOString(), isActive: true });
  return (
    <>
      <section className="vendor-section">
        <div className="vendor-section-head">
          <h2 className="section-title">الباقات والأسعار</h2>
          <button type="button" className="primary-button" onClick={() => setPlan(planForm())}>باقة جديدة</button>
        </div>
        <Rows rows={plans} id={(row) => row.planId} empty="لا باقات بعد. لا يُباع شيء حتى تضيف باقة وسعرها." columns={[
          { label: "الباقة", cell: (row) => <><strong>{row.nameAr}</strong><div className="vendor-muted">{row.kind === "Central" ? "مركزي" : "مستقل"} · {row.months} شهر</div></> },
          { label: "السعر", cell: (row) => <strong>{money(row.priceMinor, row.currency)}</strong> },
          { label: "يشمل", cell: (row) => `فروع ${row.includedBranches}، أجهزة ${row.includedDevices}` },
          { label: "فرع إضافي", cell: (row) => money(row.extraBranchMinor, row.currency) },
          { label: "جهاز إضافي", cell: (row) => money(row.extraDeviceMinor, row.currency) },
          { label: "الحالة", cell: (row) => row.isActive ? "معروضة" : "مخفية" },
          { label: "", cell: (row) => <button type="button" className="ghost-button" onClick={() => setPlan(planForm(row))}>تعديل</button> },
        ]} />
      </section>
      <section className="vendor-section">
        <div className="vendor-section-head">
          <h2 className="section-title">العروض والخصومات</h2>
          <button type="button" className="primary-button" onClick={() => setOffer(newOffer())}>عرض جديد</button>
        </div>
        <Rows rows={offers} id={(row) => row.offerId} empty="لا عروض." columns={[
          { label: "العرض", cell: (row) => <strong>{row.name}</strong> },
          { label: "الخصم", cell: (row) => `${row.discountBasisPoints / 100}%` },
          { label: "الرمز", cell: (row) => row.code ? <bdi dir="ltr">{row.code}</bdi> : "تلقائي" },
          { label: "المدة", cell: (row) => `${formatDate(row.startsAt)} إلى ${formatDate(row.endsAt)}` },
          { label: "الحالة", cell: (row) => !row.isActive ? "موقوف" : new Date(row.endsAt).getTime() < Date.now() ? "انتهى" : "فعّال" },
          { label: "", cell: (row) => <button type="button" className="ghost-button" onClick={() => setOffer(row)}>تعديل</button> },
        ]} />
      </section>
      <NoticeDays onError={onError} />
    </>
  );
}

function PlanEditor({ initial, onDone, onError }: { initial: PlanForm; onDone: () => void; onError: Fail }) {
  const [form, setForm] = useState(initial);
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState("");
  const set = <K extends keyof PlanForm>(key: K, value: PlanForm[K]) => setForm((current) => ({ ...current, [key]: value }));
  const text = (key: "nameAr" | "nameEn" | "price" | "extraBranch" | "extraDevice" | "setup", label: string, ltr = false) => (
    <label className="field"><span>{label}</span><input dir={ltr ? "ltr" : undefined} inputMode={ltr && key !== "nameEn" ? "decimal" : undefined} value={form[key]} onChange={(event) => set(key, event.target.value)} required /></label>
  );
  const count = (key: "months" | "includedBranches" | "includedDevices" | "maxBranches" | "maxDevices" | "sortOrder", label: string) => (
    <label className="field"><span>{label}</span><input type="number" min={1} max={10000} value={form[key]} onChange={(event) => set(key, Number(event.target.value))} required /></label>
  );

  async function submit(event: FormEvent) {
    event.preventDefault();
    const prices = [form.price, form.extraBranch, form.extraDevice, form.setup].map(toMinor);
    if (prices.some((value) => value === null) || !prices[0]) {
      setProblem("اكتب الأسعار أرقاماً، بمنزلتين عشريتين على الأكثر.");
      return;
    }
    setBusy(true);
    setProblem("");
    const { price: _price, extraBranch: _branch, extraDevice: _device, setup: _setup, reason, ...rest } = form;
    try {
      await vendorPortal.savePlan({ ...rest, featuresAr: form.featuresAr.trim() || undefined, featuresEn: form.featuresEn.trim() || undefined, priceMinor: prices[0], extraBranchMinor: prices[1]!, extraDeviceMinor: prices[2]!, setupMinor: prices[3]! }, reason);
      onDone();
    } catch (error) {
      onError(error, "تعذر حفظ الباقة.");
      setProblem(error instanceof Error ? error.message : "تعذر حفظ الباقة.");
      setBusy(false);
    }
  }

  return (
    <section className="card vendor-card">
      <div className="card-header">
        <h2>{form.planId === ZERO_ID ? "باقة جديدة" : "تعديل الباقة"}</h2>
        <p>السعر الجديد للطلبات القادمة فقط. الطلبات السابقة تبقى بسعرها.</p>
      </div>
      <form className="form" onSubmit={submit}>
        <div className="type-grid">{text("nameAr", "الاسم بالعربي")}{text("nameEn", "الاسم بالإنجليزي", true)}</div>
        <div className="type-grid">
          <label className="field"><span>النوع</span>
            <select value={form.kind} onChange={(event) => { const kind = event.target.value as Plan["kind"]; setForm((current) => ({ ...current, kind, ...(kind === "Standalone" ? { includedBranches: 1, maxBranches: 1 } : {}) })); }}>
              <option value="Standalone">مستقل (فرع واحد)</option><option value="Central">مركزي (فروع)</option>
            </select>
          </label>
          <label className="field"><span>العملة</span>
            <select value={form.currency} onChange={(event) => set("currency", event.target.value)}><option value="ILS">شيكل</option><option value="USD">دولار</option><option value="JOD">دينار</option></select>
          </label>
        </div>
        <div className="type-grid">{text("price", "السعر", true)}{count("months", "المدة بالأشهر")}</div>
        <div className="type-grid">{form.kind === "Central" ? count("includedBranches", "الفروع المشمولة") : null}{count("includedDevices", "الأجهزة المشمولة")}
          {form.kind === "Central" ? count("maxBranches", "أقصى فروع") : null}{count("maxDevices", "أقصى أجهزة")}
          {form.kind === "Central" ? text("extraBranch", "سعر الفرع الإضافي", true) : null}{text("extraDevice", "سعر الجهاز الإضافي", true)}
          {text("setup", "الإعداد والتدريب (0 = بلا)", true)}{count("sortOrder", "الترتيب")}</div>
        <label className="field"><span>المزايا بالعربي (سطر لكل ميزة)</span><textarea rows={3} maxLength={1000} value={form.featuresAr} onChange={(event) => set("featuresAr", event.target.value)} /></label>
        <label className="field"><span>المزايا بالإنجليزي</span><textarea dir="ltr" rows={3} maxLength={1000} value={form.featuresEn} onChange={(event) => set("featuresEn", event.target.value)} /></label>
        <label className="vendor-check"><input type="checkbox" checked={form.isActive} onChange={(event) => set("isActive", event.target.checked)} /><span>معروضة للعملاء</span></label>
        <label className="field"><span>سبب التغيير</span><input value={form.reason} maxLength={300} onChange={(event) => set("reason", event.target.value)} required /></label>
        {problem ? <p className="form-error" role="alert">{problem}</p> : null}
        <div className="vendor-actions">
          <button type="submit" className="primary-button" disabled={busy}>{busy ? "جاري الحفظ…" : "حفظ"}</button>
          <button type="button" className="ghost-button" onClick={onDone}>إلغاء</button>
        </div>
      </form>
    </section>
  );
}

const localDay = (iso: string) => {
  const date = new Date(iso);
  return `${date.getFullYear()}-${String(date.getMonth() + 1).padStart(2, "0")}-${String(date.getDate()).padStart(2, "0")}`;
};

function OfferEditor({ initial, plans, onDone, onError }: { initial: Offer; plans: Plan[]; onDone: () => void; onError: Fail }) {
  const [form, setForm] = useState({ ...initial, percent: String(initial.discountBasisPoints / 100), from: localDay(initial.startsAt), to: localDay(initial.endsAt), reason: "" });
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState("");

  async function submit(event: FormEvent) {
    event.preventDefault();
    const basisPoints = toMinor(form.percent);
    if (!basisPoints || !form.from || !form.to) {
      setProblem("اكتب نسبة الخصم وتاريخي البداية والنهاية.");
      return;
    }
    setBusy(true);
    setProblem("");
    try {
      await vendorPortal.saveOffer({
        offerId: form.offerId, name: form.name, code: form.code?.trim() || undefined, planId: form.planId || undefined, appliesTo: form.appliesTo, discountBasisPoints: basisPoints,
        startsAt: new Date(`${form.from}T00:00:00`).toISOString(), endsAt: new Date(`${form.to}T23:59:59`).toISOString(), isActive: form.isActive,
      }, form.reason);
      onDone();
    } catch (error) {
      onError(error, "تعذر حفظ العرض.");
      setProblem(error instanceof Error ? error.message : "تعذر حفظ العرض.");
      setBusy(false);
    }
  }

  return (
    <section className="card vendor-card">
      <div className="card-header"><h2>{form.offerId === ZERO_ID ? "عرض جديد" : "تعديل العرض"}</h2></div>
      <form className="form" onSubmit={submit}>
        <div className="type-grid">
          <label className="field"><span>اسم العرض</span><input value={form.name} maxLength={100} onChange={(event) => setForm({ ...form, name: event.target.value })} required /></label>
          <label className="field"><span>الخصم %</span><input dir="ltr" inputMode="decimal" value={form.percent} onChange={(event) => setForm({ ...form, percent: event.target.value })} required /></label>
        </div>
        <div className="type-grid">
          <label className="field"><span>من</span><DateInput value={form.from} onChange={(event) => setForm({ ...form, from: event.target.value })} /></label>
          <label className="field"><span>إلى</span><DateInput value={form.to} onChange={(event) => setForm({ ...form, to: event.target.value })} /></label>
        </div>
        <div className="type-grid">
          <label className="field"><span>لمن</span>
            <select value={form.appliesTo} onChange={(event) => setForm({ ...form, appliesTo: event.target.value })}><option value="Any">الكل</option><option value="New">اشتراك جديد</option><option value="Renewal">تجديد</option></select>
          </label>
          <label className="field"><span>الباقة</span>
            <select value={form.planId ?? ""} onChange={(event) => setForm({ ...form, planId: event.target.value })}><option value="">كل الباقات</option>{plans.map((plan) => <option key={plan.planId} value={plan.planId}>{plan.nameAr}</option>)}</select>
          </label>
        </div>
        <label className="field"><span>رمز الخصم (فارغ = يُطبَّق تلقائياً)</span><input dir="ltr" value={form.code ?? ""} maxLength={40} onChange={(event) => setForm({ ...form, code: event.target.value.toUpperCase() })} /></label>
        <label className="vendor-check"><input type="checkbox" checked={form.isActive} onChange={(event) => setForm({ ...form, isActive: event.target.checked })} /><span>فعّال</span></label>
        <label className="field"><span>سبب التغيير</span><input value={form.reason} maxLength={300} onChange={(event) => setForm({ ...form, reason: event.target.value })} required /></label>
        {problem ? <p className="form-error" role="alert">{problem}</p> : null}
        <div className="vendor-actions">
          <button type="submit" className="primary-button" disabled={busy}>{busy ? "جاري الحفظ…" : "حفظ"}</button>
          <button type="button" className="ghost-button" onClick={onDone}>إلغاء</button>
        </div>
      </form>
    </section>
  );
}

function NoticeDays({ onError }: { onError: Fail }) {
  const [days, setDays] = useState("");
  const [saved, setSaved] = useState(false);
  useEffect(() => {
    vendorPortal.noticeDays().then((value) => setDays(value.days.join("، "))).catch((error: unknown) => onError(error, "تعذر قراءة مواعيد التذكير."));
  }, [onError]);
  return (
    <section className="vendor-section">
      <h2 className="section-title">تذكير التجديد</h2>
      <form className="vendor-inline" onSubmit={(event) => {
        event.preventDefault();
        setSaved(false);
        const list = (days.match(/\d+/g) ?? []).map(Number);
        void vendorPortal.saveNoticeDays(list).then(() => setSaved(true)).catch((error: unknown) => onError(error, "تعذر الحفظ."));
      }}>
        <label className="field"><span>قبل الانتهاء بكم يوم (مثال: 30، 7، 1)</span><input value={days} inputMode="numeric" onChange={(event) => { setSaved(false); setDays(event.target.value); }} required /></label>
        <button type="submit" className="primary-button">{saved ? "حُفظ ✓" : "حفظ"}</button>
      </form>
    </section>
  );
}
