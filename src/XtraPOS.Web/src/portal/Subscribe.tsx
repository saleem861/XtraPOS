import { useEffect, useRef, useState } from "react";
import { Check, ShieldCheck } from "lucide-react";
import { portal, PortalError, type Order, type OrderInput, type OrderType, type Plan, type Quote, type Subscription } from "./api";
import { errorText, Stepper, usePortal } from "./context";
import { money } from "./money";

export interface SalesLink {
  token: string;
  companyName: string;
  planId?: string;
  branches?: number;
  devices?: number;
}

const clamp = (value: number, min: number, max: number) => Math.min(Math.max(value, min), max);

export function monthsText(months: number, t: (ar: string, en: string) => string): string {
  if (months % 12 === 0) {
    const years = months / 12;
    return years === 1 ? t("سنة", "1 year") : years === 2 ? t("سنتان", "2 years") : t(`${years} سنوات`, `${years} years`);
  }
  if (months === 1) return t("شهر", "1 month");
  if (months === 2) return t("شهران", "2 months");
  return t(`${months} ${months <= 10 ? "أشهر" : "شهراً"}`, `${months} months`);
}

export function QuoteLines({ quote }: { quote: Quote }) {
  const { t, language } = usePortal();
  const row = (label: string, minor: number) => (minor ? <li><span>{label}</span><b>{money(minor, quote.currency, language)}</b></li> : null);
  return (
    <ul className="pt-lines">
      {row(t("الباقة", "Plan"), quote.planMinor)}
      {row(t("فروع إضافية", "Extra branches"), quote.extraBranchesMinor)}
      {row(t("أجهزة إضافية", "Extra devices"), quote.extraDevicesMinor)}
      {row(t("الإعداد والتدريب", "Setup and training"), quote.setupMinor)}
      {row(quote.offerName ? t(`خصم: ${quote.offerName}`, `Discount: ${quote.offerName}`) : t("خصم", "Discount"), -quote.discountMinor)}
      <li className="pt-total"><span>{t("المجموع", "Total")}</span><b>{money(quote.totalMinor, quote.currency, language)}</b></li>
    </ul>
  );
}

/** شاشة واحدة: الباقة والاسم والعدد والسعر ثم الدفع. للاشتراك الجديد والتجديد وزيادة الأجهزة. */
export function Subscribe({ type, subscription, link, onBack }: { type: OrderType; subscription?: Subscription; link?: SalesLink | null; onBack: () => void }) {
  const { t, language, config, me, guard } = usePortal();
  const [plans, setPlans] = useState<Plan[] | null>(null);
  const [planId, setPlanId] = useState("");
  const [companyName, setCompanyName] = useState(link?.companyName ?? "");
  const [branches, setBranches] = useState(1);
  const [devices, setDevices] = useState(1);
  const [withSetup, setWithSetup] = useState(false);
  const [offerCode, setOfferCode] = useState("");
  const [appliedCode, setAppliedCode] = useState("");
  const [email, setEmail] = useState(me?.profile.email ?? "");
  const [quote, setQuote] = useState<Quote | null>(null);
  const [error, setError] = useState("");
  const [paying, setPaying] = useState(false);
  const key = useRef(crypto.randomUUID());
  const plan = plans?.find((item) => item.planId === planId);

  function choose(next: Plan, wantedBranches: number, wantedDevices: number) {
    setPlanId(next.planId);
    setBranches(clamp(wantedBranches, 1, next.maxBranches));
    setDevices(clamp(wantedDevices, 1, next.maxDevices));
    if (!next.setupMinor) setWithSetup(false);
  }

  useEffect(() => {
    let active = true;
    portal.plans().then((all) => {
      if (!active) return;
      // التجديد والزيادة على نوع الترخيص نفسه.
      const usable = subscription ? all.filter((item) => item.kind === subscription.kind) : all;
      setPlans(usable);
      const wanted = usable.find((item) => item.planId === (link?.planId ?? subscription?.planId)) ?? usable[0];
      if (!wanted) return;
      setPlanId(wanted.planId);
      setBranches(clamp(link?.branches ?? subscription?.maxBranches ?? wanted.includedBranches, 1, wanted.maxBranches));
      setDevices(clamp(link?.devices ?? subscription?.maxDevices ?? wanted.includedDevices, 1, wanted.maxDevices));
    }).catch((problem) => {
      if (active) {
        setPlans([]);
        setError(errorText(problem));
      }
    });
    return () => { active = false; };
  }, [link, subscription]);

  const input: OrderInput | null = plan ? {
    orderType: type,
    planId: plan.planId,
    subscriptionId: subscription?.subscriptionId,
    branches,
    devices,
    withSetup,
    offerCode: appliedCode || undefined,
    salesLink: link?.token,
  } : null;
  const signature = input ? JSON.stringify(input) : "";

  useEffect(() => {
    if (!signature) return;
    let active = true;
    // كل تغيير في الطلب طلبٌ جديد؛ وتكرار الضغط على الطلب نفسه يحمل المفتاح نفسه.
    key.current = crypto.randomUUID();
    const timer = setTimeout(() => {
      portal.quote(JSON.parse(signature) as OrderInput).then((next) => {
        if (!active) return;
        setQuote(next);
        setError("");
      }).catch((problem) => {
        if (!active) return;
        setQuote(null);
        setError(errorText(problem));
      });
    }, 150);
    return () => { active = false; clearTimeout(timer); };
  }, [signature]);

  async function pay() {
    if (!input || !quote || paying) return;
    if (type === "New" && !companyName.trim()) {
      setError(t("اكتب اسم الشركة أو المحل.", "Enter the company or shop name."));
      return;
    }
    setPaying(true);
    setError("");
    try {
      const ticket = await guard(() => portal.order({
        ...input,
        companyName: type === "New" ? companyName.trim() : undefined,
        email: email.trim() || undefined,
        idempotencyKey: key.current,
        expectedAmountMinor: quote.totalMinor,
        expectedCurrency: quote.currency,
      }));
      window.location.assign(ticket.checkoutUrl);
    } catch (problem) {
      if (problem instanceof PortalError && problem.code === "PRICE_CHANGED" && problem.data.quote) setQuote(problem.data.quote as Quote);
      setError(errorText(problem));
      setPaying(false);
    }
  }

  const title = type === "New" ? t("اشتراك جديد", "New subscription") : type === "Renewal" ? t("تجديد الاشتراك", "Renew subscription") : t("زيادة الفروع أو الأجهزة", "Add branches or devices");
  if (!plans) return <p className="pt-center" role="status">{t("جارٍ التحميل…", "Loading…")}</p>;
  if (!plans.length) {
    return (
      <section className="pt-card pt-narrow">
        <h1>{title}</h1>
        <p className="form-notice">{error || t("لا توجد باقات متاحة الآن. تواصل معنا.", "No plans are available now. Please contact us.")}</p>
        <button type="button" className="ghost-button pt-wide" onClick={onBack}>{t("رجوع", "Back")}</button>
      </section>
    );
  }

  const choosePlan = type !== "Upgrade";
  return (
    <form className="pt-order" onSubmit={(event) => { event.preventDefault(); void pay(); }}>
      <div className="pt-card">
        <h1>{title}</h1>
        {subscription ? <p className="pt-center pt-strong">{subscription.companyName}</p> : null}
        {choosePlan ? (
          <fieldset className="pt-plans">
            <legend>{t("الباقة", "Plan")}</legend>
            {plans.map((item) => {
              const features = (language === "en" ? item.featuresEn : item.featuresAr)?.split("\n").filter(Boolean) ?? [];
              return (
                <label key={item.planId} className={`pt-plan ${item.planId === planId ? "is-on" : ""}`}>
                  <input type="radio" name="plan" checked={item.planId === planId} onChange={() => choose(item, subscription ? branches : item.includedBranches, subscription ? devices : item.includedDevices)} />
                  <span className="pt-plan-name">{language === "en" ? item.nameEn : item.nameAr}</span>
                  <span className="pt-plan-price">{money(item.priceMinor, item.currency, language)} <small>/ {monthsText(item.months, t)}</small></span>
                  <small>{t(`يشمل: الفروع ${item.includedBranches}، الأجهزة ${item.includedDevices}`, `Includes branches: ${item.includedBranches}, devices: ${item.includedDevices}`)}</small>
                  {features.map((feature) => <small key={feature} className="pt-feature"><Check aria-hidden="true" />{feature}</small>)}
                </label>
              );
            })}
          </fieldset>
        ) : null}
        {type === "New" ? (
          <label className="field">
            <span>{t("اسم الشركة أو المحل", "Company or shop name")}</span>
            <input value={companyName} maxLength={150} autoComplete="organization" onChange={(event) => setCompanyName(event.target.value)} />
          </label>
        ) : null}
        {plan ? (
          <>
            <Stepper label={t("الفروع", "Branches")} value={branches} min={type === "Upgrade" ? Math.min(subscription?.maxBranches ?? 1, plan.maxBranches) : 1} max={plan.maxBranches} onChange={setBranches} />
            <Stepper label={t("الأجهزة", "Devices")} value={devices} min={type === "Upgrade" ? Math.min(subscription?.maxDevices ?? 1, plan.maxDevices) : 1} max={plan.maxDevices} onChange={setDevices} />
          </>
        ) : null}
        {type === "New" && plan?.setupMinor ? (
          <label className="pt-check">
            <input type="checkbox" checked={withSetup} onChange={(event) => setWithSetup(event.target.checked)} />
            <span>{t("أريد الإعداد والتدريب", "Add setup and training")} ({money(plan.setupMinor, plan.currency, language)})</span>
          </label>
        ) : null}
        {config.emailRequired && !me?.profile.email ? (
          <label className="field">
            <span>{t("البريد الإلكتروني لإيصال الدفع", "Email for the payment receipt")}</span>
            <input dir="ltr" type="email" autoComplete="email" value={email} onChange={(event) => setEmail(event.target.value)} />
          </label>
        ) : null}
        {type !== "Upgrade" ? (
          <details className="pt-offer">
            <summary>{t("لدي رمز خصم", "I have a discount code")}</summary>
            <div className="pt-inline">
              <input dir="ltr" aria-label={t("رمز الخصم", "Discount code")} value={offerCode} onChange={(event) => setOfferCode(event.target.value.toUpperCase())} />
              <button type="button" className="ghost-button" onClick={() => setAppliedCode(offerCode.trim())}>{t("تطبيق", "Apply")}</button>
            </div>
          </details>
        ) : null}
      </div>
      <aside className="pt-card pt-summary">
        <h2>{t("المبلغ", "Amount")}</h2>
        {quote ? <QuoteLines quote={quote} /> : null}
        {type === "Renewal" ? <p className="pt-muted">{t("تُضاف المدة إلى اشتراكك الحالي، ولا يتغير شيء في بياناتك.", "The time is added to your current subscription. Your data stays as it is.")}</p> : null}
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        {!config.payments ? <p className="form-notice">{t("الدفع الإلكتروني غير متاح الآن. تواصل معنا.", "Online payment is not available now. Please contact us.")}</p> : null}
        <button type="submit" className="primary-button pt-wide" disabled={!quote || paying || !config.payments}>
          {paying ? t("جارٍ فتح صفحة الدفع…", "Opening the payment page…") : quote ? t(`ادفع ${money(quote.totalMinor, quote.currency, language)}`, `Pay ${money(quote.totalMinor, quote.currency, language)}`) : t("ادفع", "Pay")}
        </button>
        <p className="pt-safe"><ShieldCheck aria-hidden="true" />{t("تدفع في صفحة آمنة لدى Lahza. لا نرى رقم بطاقتك ولا نحفظه، ولا خصم تلقائي.", "You pay on a secure Lahza page. We never see or store your card, and nothing is charged automatically.")}</p>
        <button type="button" className="pt-link" onClick={onBack}>{t("رجوع", "Back")}</button>
      </aside>
    </form>
  );
}

export function orderState(order: Order, t: (ar: string, en: string) => string): { text: string; tone: "ok" | "wait" | "bad" } {
  if (order.status === "Fulfilled") return { text: t("مدفوع", "Paid"), tone: "ok" };
  if (order.status === "Refunded") return { text: t("مُعاد", "Refunded"), tone: "bad" };
  if (order.status === "Paid") return { text: t("مدفوع، نجهّز الترخيص", "Paid, preparing the license"), tone: "wait" };
  if (order.paymentStatus === "Review" || order.paymentStatus === "Disputed") return { text: t("نراجع الدفعة", "Payment under review"), tone: "wait" };
  if (order.paymentStatus === "Failed") return { text: t("لم يكتمل الدفع", "Payment not completed"), tone: "bad" };
  return { text: t("بانتظار الدفع", "Awaiting payment"), tone: "wait" };
}
