import { useCallback, useEffect, useState } from "react";
import { CheckCircle2, Clock3, MonitorSmartphone, Printer, XCircle } from "lucide-react";
import { formatDate, formatDateTime } from "../dateFormat";
import { rememberActivationCode } from "../setup/activation";
import { portal, type Order, type PortalDevice, type Subscription } from "./api";
import { Cancelled, Dialog, errorText, usePortal } from "./context";
import { money } from "./money";
import { monthsText, orderState, QuoteLines } from "./Subscribe";

export type HomeAction = { kind: "new" } | { kind: "renew" | "upgrade" | "devices"; subscription: Subscription } | { kind: "order"; orderId: string };

/** الإعداد يحتاج حاسوب الشركة، فعلى الهاتف نعرض الرمز بدل فتح المعالج. */
const onPhone = () => /Android|iPhone|iPad|iPod/i.test(navigator.userAgent) || (navigator.maxTouchPoints > 1 && /Macintosh/.test(navigator.userAgent));

export function useActivation(navigate: (url: string) => void = (url) => window.location.assign(url)) {
  const { t, guard } = usePortal();
  const [shown, setShown] = useState<{ code: string; expiresAt: string } | null>(null);
  const [copied, setCopied] = useState(false);
  const [pending, setPending] = useState(false);

  async function activate(subscriptionId: string) {
    if (pending) return;
    setPending(true);
    try {
      const ticket = await guard(() => portal.code(subscriptionId));
      if (onPhone()) {
        setCopied(false);
        setShown(ticket);
      } else {
        rememberActivationCode(ticket.code);
        navigate("/");
      }
    } finally {
      setPending(false);
    }
  }

  const dialog = shown ? (
    <Dialog title={t("تفعيل النظام", "Activate the system")} onClose={() => setShown(null)}>
      <ol className="pt-steps">
        <li>{t("على حاسوب الشركة افتح", "On the company computer open")} <bdi dir="ltr" className="pt-strong">{window.location.host}</bdi></li>
        <li>{t("اختر «فرع مستقل» ثم أدخل هذا الرمز.", "Choose “فرع مستقل” and enter this code.")}</li>
      </ol>
      <output className="pt-license" dir="ltr">{shown.code}</output>
      <p className="pt-muted pt-center">{t(`يعمل مرة واحدة، حتى ${formatDate(shown.expiresAt)}.`, `Works once, until ${formatDate(shown.expiresAt)}.`)}</p>
      <button
        type="button"
        className="primary-button pt-wide pt-main"
        onClick={() => void navigator.clipboard?.writeText(shown.code).then(() => setCopied(true), () => undefined)}
      >
        {copied ? t("تم النسخ", "Copied") : t("نسخ الرمز", "Copy the code")}
      </button>
    </Dialog>
  ) : null;

  return { activate, pending, dialog };
}

function statusBadge(item: Subscription, t: (ar: string, en: string) => string) {
  if (item.status === "Suspended") return { tone: "bad", text: t("موقوف", "Suspended") };
  if (item.status === "Expired") return { tone: "bad", text: t("منتهٍ", "Expired") };
  if (item.status === "Unused") return { tone: "wait", text: t("بانتظار التفعيل", "Not activated yet") };
  if (item.daysLeft !== undefined && item.daysLeft <= 30) return { tone: "wait", text: t("ينتهي قريباً", "Ending soon") };
  return { tone: "ok", text: t("فعّال", "Active") };
}

function daysText(days: number, t: (ar: string, en: string) => string) {
  if (days < 0) return "";
  if (days === 0) return t("ينتهي اليوم", "Ends today");
  if (days === 1) return t("بقي يوم واحد", "1 day left");
  if (days === 2) return t("بقي يومان", "2 days left");
  return t(`بقي ${days} ${days <= 10 ? "أيام" : "يوماً"}`, `${days} days left`);
}

export function Home({ onAction }: { onAction: (action: HomeAction) => void }) {
  const { t, language, config } = usePortal();
  const [items, setItems] = useState<Subscription[] | null>(null);
  const [waiting, setWaiting] = useState<Order[]>([]);
  const [error, setError] = useState("");
  const activation = useActivation();

  const load = useCallback(async () => {
    setError("");
    try {
      const [subscriptions, orders] = await Promise.all([portal.subscriptions(), portal.orders()]);
      setItems(subscriptions);
      setWaiting(orders.filter((order) => order.status === "Paid" || order.paymentStatus === "Review" || order.canPay).slice(0, 3));
    } catch (problem) {
      setError(errorText(problem));
    }
  }, []);
  useEffect(() => { void load(); }, [load]);

  async function activate(id: string) {
    setError("");
    try {
      await activation.activate(id);
    } catch (problem) {
      if (!(problem instanceof Cancelled)) setError(errorText(problem));
    }
  }

  if (!items) {
    return error
      ? <section className="pt-card pt-narrow"><p className="form-error" role="alert">{error}</p><button type="button" className="primary-button pt-wide" onClick={() => void load()}>{t("إعادة المحاولة", "Try again")}</button></section>
      : <p className="pt-center" role="status">{t("جارٍ التحميل…", "Loading…")}</p>;
  }

  return (
    <div className="pt-home">
      <h1 className="pt-sr">{t("اشتراكاتي", "My subscriptions")}</h1>
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {waiting.map((order) => (
        <button key={order.orderId} type="button" className="pt-waiting" onClick={() => onAction({ kind: "order", orderId: order.orderId })}>
          <Clock3 aria-hidden="true" />
          <span><bdi>{order.companyName}</bdi> · {money(order.amountMinor, order.currency, language)}</span>
          <b>{orderState(order, t).text}</b>
        </button>
      ))}
      {!items.length ? (
        <section className="pt-card pt-narrow">
          <h2>{t("لا يوجد اشتراك بعد", "No subscription yet")}</h2>
          <button type="button" className="primary-button pt-wide" onClick={() => onAction({ kind: "new" })}>{t("اشترك الآن", "Subscribe now")}</button>
        </section>
      ) : null}
      <div className="pt-grid">
        {items.map((item) => {
          const badge = statusBadge(item, t);
          return (
            <article key={item.subscriptionId} className="pt-card pt-sub">
              <header>
                <h2>{item.companyName}</h2>
                <span className={`pt-badge pt-${badge.tone}`}>{badge.text}</span>
              </header>
              <dl>
                <div><dt>{t("الباقة", "Plan")}</dt><dd>{(language === "en" ? item.planNameEn : item.planNameAr) ?? (item.kind === "Central" ? t("إدارة مركزية", "Central") : t("فرع مستقل", "Standalone"))}</dd></div>
                <div>
                  <dt>{t("ينتهي في", "Ends on")}</dt>
                  <dd>{item.expiresAt ? formatDate(item.expiresAt) : t("بلا انتهاء", "No end date")}{item.daysLeft !== undefined && item.daysLeft >= 0 && item.daysLeft <= 60 ? <small>{daysText(item.daysLeft, t)}</small> : null}</dd>
                </div>
                <div><dt>{t("الفروع", "Branches")}</dt><dd><bdi dir="ltr">{item.usedBranches} / {item.maxBranches}</bdi></dd></div>
                <div><dt>{t("الأجهزة", "Devices")}</dt><dd><bdi dir="ltr">{item.usedDevices} / {item.maxDevices}</bdi></dd></div>
              </dl>
              {item.status === "Suspended" ? <p className="form-notice">{t("تواصل مع الدعم لإعادة التشغيل. بياناتك محفوظة.", "Contact support to resume. Your data is safe.")}</p> : null}
              {item.status === "Expired" ? <p className="form-notice">{t("بياناتك محفوظة. جدّد ليعود العمل كما كان.", "Your data is safe. Renew to continue as before.")}</p> : null}
              <div className="pt-actions">
                {item.status === "Unused" ? (
                  <button type="button" className="primary-button" disabled={activation.pending} onClick={() => void activate(item.subscriptionId)}>{t("تفعيل النظام", "Activate the system")}</button>
                ) : null}
                {item.expiresAt && item.status !== "Suspended" ? (
                  <button type="button" className={item.status === "Unused" ? "ghost-button" : "primary-button"} onClick={() => onAction({ kind: "renew", subscription: item })}>{t("تجديد", "Renew")}</button>
                ) : null}
                {item.status === "Active" || item.status === "Unused" ? (
                  <button type="button" className="ghost-button" onClick={() => onAction({ kind: "upgrade", subscription: item })}>{t("زيادة الأجهزة", "Add devices")}</button>
                ) : null}
                <button type="button" className="ghost-button" onClick={() => onAction({ kind: "devices", subscription: item })}>{t("إدارة الأجهزة", "Manage devices")}</button>
              </div>
            </article>
          );
        })}
      </div>
      {items.length ? <button type="button" className="pt-link" onClick={() => onAction({ kind: "new" })}>{t("اشتراك لشركة أخرى", "Subscribe another company")}</button> : null}
      {config.supportPhone ? <Support /> : null}
      {activation.dialog}
    </div>
  );
}

export function Support() {
  const { t, config } = usePortal();
  if (!config.supportPhone) return null;
  const digits = config.supportPhone.replace(/\D/g, "");
  return (
    <p className="pt-center pt-support">
      {t("الدعم:", "Support:")} <a href={`https://wa.me/${digits}`} target="_blank" rel="noopener noreferrer">{t("واتساب", "WhatsApp")}</a>
      {" · "}<a href={`tel:+${digits}`} dir="ltr">+{digits}</a>
    </p>
  );
}

const pause = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

/** نتيجة الدفع. العودة من صفحة الدفع لا تعني شيئاً: الخادم يسأل المزود، والصفحة تعرض جوابه. */
export function OrderPage({ orderId, onHome }: { orderId: string; onHome: () => void }) {
  const { t, language } = usePortal();
  const [order, setOrder] = useState<Order | null>(null);
  const [error, setError] = useState("");
  const [paying, setPaying] = useState(false);
  const [round, setRound] = useState(0);
  const activation = useActivation();

  useEffect(() => {
    let active = true;
    void (async () => {
      // السؤال يتباعد ثم يتوقف: الخادم يتابع وحده في الخلفية.
      for (const wait of [0, 3500, 4000, 6000, 10000, 15000, 30000]) {
        await pause(wait);
        if (!active) return;
        try {
          const next = await portal.orderById(orderId);
          if (!active) return;
          setOrder(next);
          setError("");
          if (next.status === "Fulfilled" || next.status === "Refunded" || next.paymentStatus === "Failed") return;
        } catch (problem) {
          if (!active) return;
          setError(errorText(problem));
          return;
        }
      }
    })();
    return () => { active = false; };
  }, [orderId, round]);

  async function pay() {
    setPaying(true);
    try {
      window.location.assign((await portal.pay(orderId)).checkoutUrl);
    } catch (problem) {
      setError(errorText(problem));
      setPaying(false);
      setRound((value) => value + 1);
    }
  }

  async function activate(id: string) {
    try {
      await activation.activate(id);
    } catch (problem) {
      if (!(problem instanceof Cancelled)) setError(errorText(problem));
    }
  }

  if (!order) {
    return (
      <section className="pt-card pt-narrow">
        {error ? <p className="form-error" role="alert">{error}</p> : <p className="pt-center" role="status">{t("نتأكد من الدفع…", "Checking the payment…")}</p>}
        {error ? <button type="button" className="primary-button pt-wide" onClick={() => { setError(""); setRound((value) => value + 1); }}>{t("إعادة المحاولة", "Try again")}</button> : null}
        <button type="button" className="pt-link" onClick={onHome}>{t("حسابي", "My account")}</button>
      </section>
    );
  }

  const done = order.status === "Fulfilled";
  const state = orderState(order, t);
  const title = done
    ? order.orderType === "New" ? t("تم الاشتراك", "You are subscribed") : order.orderType === "Renewal" ? t("تم التجديد", "Renewed") : t("تمت الزيادة", "Added")
    : order.status === "Paid" ? t("وصل الدفع، نجهّز ترخيصك", "Payment received, preparing your license") : state.text;
  return (
    <section className="pt-card pt-narrow pt-result">
      {done ? <CheckCircle2 className="pt-ok-icon" aria-hidden="true" /> : state.tone === "bad" ? <XCircle className="pt-bad-icon" aria-hidden="true" /> : <Clock3 className="pt-wait-icon" aria-hidden="true" />}
      <h1 aria-live="polite">{title}</h1>
      <p className="pt-center"><bdi>{order.companyName}</bdi> · {money(order.amountMinor, order.currency, language)}</p>
      {order.status === "Paid" ? <p className="form-notice">{t("لا تدفع مرة أخرى. يكتمل الترخيص تلقائياً ويظهر في حسابك.", "Do not pay again. The license completes automatically and appears in your account.")}</p> : null}
      {order.paymentStatus === "Review" ? <p className="form-notice">{t("لا تدفع مرة أخرى. فريقنا يراجع الدفعة ونبلغك.", "Do not pay again. Our team is reviewing it and will let you know.")}</p> : null}
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {done && order.orderType === "New" && order.subscriptionId ? (
        <button type="button" className="primary-button pt-wide" disabled={activation.pending} onClick={() => void activate(order.subscriptionId!)}>{t("تفعيل النظام", "Activate the system")}</button>
      ) : null}
      {order.canPay ? (
        <button type="button" className="primary-button pt-wide" disabled={paying} onClick={() => void pay()}>{paying ? t("جارٍ فتح صفحة الدفع…", "Opening the payment page…") : order.paymentStatus === "Failed" ? t("المحاولة مرة أخرى", "Try again") : t("فتح صفحة الدفع", "Open the payment page")}</button>
      ) : null}
      <button type="button" className={done && order.orderType !== "New" ? "primary-button pt-wide" : "ghost-button pt-wide"} onClick={onHome}>{t("حسابي", "My account")}</button>
      <Support />
      {activation.dialog}
    </section>
  );
}

export function Devices({ subscription, onBack, onUpgrade }: { subscription: Subscription; onBack: () => void; onUpgrade: () => void }) {
  const { t, guard } = usePortal();
  const [devices, setDevices] = useState<PortalDevice[] | null>(null);
  const [error, setError] = useState("");
  const [stopping, setStopping] = useState<PortalDevice | null>(null);
  const [pending, setPending] = useState(false);

  const load = useCallback(async () => {
    try {
      setDevices(await portal.devices(subscription.subscriptionId));
    } catch (problem) {
      setError(errorText(problem));
      setDevices([]);
    }
  }, [subscription.subscriptionId]);
  useEffect(() => { void load(); }, [load]);

  async function change(device: PortalDevice, active: boolean) {
    setStopping(null);
    setPending(true);
    setError("");
    try {
      await guard(() => portal.setDevice(subscription.subscriptionId, device.deviceId, active));
      await load();
    } catch (problem) {
      if (!(problem instanceof Cancelled)) setError(errorText(problem));
    } finally {
      setPending(false);
    }
  }

  return (
    <section className="pt-card">
      <h1>{t("الأجهزة", "Devices")}</h1>
      <p className="pt-center pt-muted">{subscription.companyName}</p>
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {!devices ? <p className="pt-center" role="status">{t("جارٍ التحميل…", "Loading…")}</p> : null}
      {devices && !devices.length && !error ? <p className="pt-center">{t("لا أجهزة بعد. فعّل النظام على حاسوب الشركة أولاً.", "No devices yet. Activate the system on the company computer first.")}</p> : null}
      <ul className="pt-list">
        {devices?.map((device) => (
          <li key={device.deviceId}>
            <MonitorSmartphone aria-hidden="true" />
            <div>
              <b>{device.name}</b>
              <small>{[device.branchName, device.lastSeenAt ? t(`آخر ظهور ${formatDateTime(device.lastSeenAt)}`, `Last seen ${formatDateTime(device.lastSeenAt)}`) : ""].filter(Boolean).join(" · ")}</small>
            </div>
            {device.active
              ? <button type="button" className="ghost-button" disabled={pending} onClick={() => setStopping(device)}>{t("إيقاف", "Stop")}</button>
              : device.canResume
                ? <button type="button" className="ghost-button" disabled={pending} onClick={() => void change(device, true)}>{t("تشغيل", "Resume")}</button>
                : <span className="pt-badge pt-bad">{t("موقوف", "Stopped")}</span>}
          </li>
        ))}
      </ul>
      <div className="pt-row">
        <button type="button" className="ghost-button" onClick={onBack}>{t("رجوع", "Back")}</button>
        {subscription.status === "Active" ? <button type="button" className="primary-button" onClick={onUpgrade}>{t("زيادة الأجهزة", "Add devices")}</button> : null}
      </div>
      {stopping ? (
        <Dialog title={t(`إيقاف «${stopping.name}»؟`, `Stop “${stopping.name}”?`)} onClose={() => setStopping(null)}>
          <p>{t("لن يفتح النظام على هذا الجهاز، ويصير مكانه متاحاً لجهاز آخر. لا تُحذف أي بيانات.", "The system will stop opening on this device and its place becomes free. No data is deleted.")}</p>
          <div className="pt-row">
            <button type="button" className="ghost-button" onClick={() => setStopping(null)}>{t("إلغاء", "Cancel")}</button>
            <button type="button" className="danger-button" onClick={() => void change(stopping, false)}>{t("إيقاف", "Stop")}</button>
          </div>
        </Dialog>
      ) : null}
    </section>
  );
}

export function Invoices({ onOrder }: { onOrder: (orderId: string) => void }) {
  const { t, language } = usePortal();
  const [orders, setOrders] = useState<Order[] | null>(null);
  const [error, setError] = useState("");
  const [open, setOpen] = useState<Order | null>(null);

  useEffect(() => {
    portal.orders().then(setOrders).catch((problem) => {
      setOrders([]);
      setError(errorText(problem));
    });
  }, []);

  const typeText = (order: Order) => order.orderType === "New" ? t("اشتراك جديد", "New subscription") : order.orderType === "Renewal" ? t("تجديد", "Renewal") : t("زيادة", "Added devices");
  if (open) {
    const state = orderState(open, t);
    return (
      <section className="pt-card pt-narrow pt-invoice">
        <h1>{open.paidAt ? t("إيصال", "Receipt") : t("طلب", "Order")} <bdi dir="ltr">#{open.orderNumber}</bdi></h1>
        <p className="pt-center pt-strong"><bdi>{open.companyName}</bdi></p>
        <ul className="pt-lines">
          <li><span>{t("التاريخ", "Date")}</span><b>{formatDateTime(open.paidAt ?? open.createdAt)}</b></li>
          <li><span>{t("النوع", "Type")}</span><b>{typeText(open)}</b></li>
          <li><span>{t("الباقة", "Plan")}</span><b>{language === "en" ? open.planNameEn : open.planNameAr}</b></li>
          {open.orderType !== "Upgrade" ? <li><span>{t("المدة", "Duration")}</span><b>{monthsText(open.months, t)}</b></li> : null}
          <li><span>{t("الفروع / الأجهزة", "Branches / devices")}</span><b dir="ltr">{open.branches} / {open.devices}</b></li>
          <li><span>{t("الحالة", "Status")}</span><b>{state.text}</b></li>
        </ul>
        <QuoteLines quote={open.quote} />
        <div className="pt-row pt-no-print">
          <button type="button" className="ghost-button" onClick={() => setOpen(null)}>{t("رجوع", "Back")}</button>
          {open.canPay
            ? <button type="button" className="primary-button" onClick={() => onOrder(open.orderId)}>{t("إكمال الدفع", "Complete payment")}</button>
            : <button type="button" className="primary-button" onClick={() => window.print()}><Printer aria-hidden="true" />{t("طباعة", "Print")}</button>}
        </div>
      </section>
    );
  }

  return (
    <section className="pt-card">
      <h1>{t("الفواتير والمدفوعات", "Invoices and payments")}</h1>
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {!orders ? <p className="pt-center" role="status">{t("جارٍ التحميل…", "Loading…")}</p> : null}
      {orders && !orders.length && !error ? <p className="pt-center">{t("لا فواتير بعد.", "No invoices yet.")}</p> : null}
      <ul className="pt-list">
        {orders?.map((order) => {
          const state = orderState(order, t);
          return (
            <li key={order.orderId}>
              <button type="button" className="pt-invoice-row" onClick={() => setOpen(order)}>
                <span><b>{order.companyName}</b><small>{typeText(order)} · {formatDate(order.paidAt ?? order.createdAt)}</small></span>
                <span><b>{money(order.amountMinor, order.currency, language)}</b><span className={`pt-badge pt-${state.tone}`}>{state.text}</span></span>
              </button>
            </li>
          );
        })}
      </ul>
    </section>
  );
}
