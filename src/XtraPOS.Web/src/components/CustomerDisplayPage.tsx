import { useEffect, useState } from "react";
import QRCode from "qrcode";
import { customerDisplayChannel, THANKS_SECONDS, VERIFY_STALE_MS, WELCOME_MS, type CustomerDisplayState } from "../customerDisplay/customerDisplay";
import { fillCustomerScreen } from "../customerDisplay/posWindowPlacement";
import { membershipDisplayUpdate } from "../membership/membershipDisplay";
import { membershipDisplayChannel } from "./MembershipQr";
import "./customerDisplay.css";

const waiting: CustomerDisplayState = { phase: "idle", business: "", branch: "", memberQr: "" };

export function CustomerDisplayPage() {
  const [state, setState] = useState<CustomerDisplayState>(waiting);
  const [membership, setMembership] = useState<{ status: string; image: string } | null>(null);
  const [now, setNow] = useState(() => Date.now());
  const [fullscreen, setFullscreen] = useState(false);
  // م4: رمز الإنترنت للزبائن، ظاهر دائماً حتى يُخفيه المدير أو المشرف.
  const [wifi, setWifi] = useState<{ qr: string; ssid: string } | null>(null);
  // رمز بطاقة العضوية لنقطة البيع (قرار المالك 19 ديسمبر 2026: البطاقة فقط، ولا رمز لحساب Google/Apple):
  // يبقى ظاهراً في كل المراحل إلا شاشة الشكر، ويتجدد كل دقيقة، وتظهر عليه علامة النجاح عند التحقق.
  const [member, setMember] = useState<{ qr: string; verified: boolean; whatsApp?: boolean } | null>(null);
  // الرمز نفسه بحجم أكبر لعرض «ربط الحساب».
  const [cardQr, setCardQr] = useState("");
  // «ربط الحساب»: البائع ضغط الزر لزبون بلا عضوية، فيظهر رمز الربط كبيراً مع عبارة تشجيع حتى يربط أو يخفيه البائع.
  const [linkOffer, setLinkOffer] = useState(false);
  // ترحيب كبير لحظة وصول رسالة الزبون (قرار المالك 25 ديسمبر 2026): يظهر لحظات ويختفي وحده.
  const [welcome, setWelcome] = useState<{ name: string; at: number } | null>(null);

  // رمز واتساب لتحقق زبون جديد أو زبون يُعدَّل: يملأ الشاشة حتى يتحقق الزبون أو يغلق الموظف النافذة.
  const [verify, setVerify] = useState<{ qr: string; at: number } | null>(null);

  useEffect(() => {
    document.title = "شاشة الزبون";
    const channel = new BroadcastChannel(customerDisplayChannel);
    channel.onmessage = (event: MessageEvent<{ type?: string; state?: CustomerDisplayState; qr?: string; ssid?: string; verified?: boolean; card?: string; link?: boolean; whatsApp?: boolean; name?: string; reload?: boolean }>) => {
      if (event.data?.type === "close") {
        window.close();
        // ما زلنا هنا بعد لحظة: المتصفح رفض الإغلاق (نافذة فتحها المستخدم بنفسه).
        if (event.data.reload) window.setTimeout(() => window.location.reload(), 500);
        return;
      }
      if (event.data?.type === "member") {
        setMember(event.data.qr ? { qr: event.data.qr, verified: Boolean(event.data.verified), whatsApp: Boolean(event.data.whatsApp) } : null);
        setCardQr(event.data.card ?? "");
        setLinkOffer(Boolean(event.data.link));
      }
      if (event.data?.type === "verify") setVerify(event.data.qr ? { qr: event.data.qr, at: Date.now() } : null);
      if (event.data?.type === "welcome") {
        const name = (event.data.name ?? "").trim();
        // الاسم يصل بعد الترحيب بلحظة: يُكمَّل على الترحيب الظاهر ولا تبدأ مدته من جديد.
        setWelcome((current) => current && Date.now() - current.at < WELCOME_MS ? { name: name || current.name, at: current.at } : { name, at: Date.now() });
      }
      if (event.data?.type === "state" && event.data.state) setState(event.data.state);
      if (event.data?.type === "wifi") setWifi(event.data.qr ? { qr: event.data.qr, ssid: event.data.ssid ?? "" } : null);
      if (event.data?.type === "ping") channel.postMessage({ type: "hello" });
    };
    const hello = () => channel.postMessage({ type: "hello" });
    hello();
    const timer = window.setInterval(hello, 5000);
    return () => {
      window.clearInterval(timer);
      channel.close();
    };
  }, []);

  useEffect(() => {
    const channel = new BroadcastChannel(membershipDisplayChannel);
    let stop = false;
    let hide = 0;
    channel.onmessage = (event: MessageEvent) => {
      const update = membershipDisplayUpdate(event.data ?? {});
      if (!update) return;
      window.clearTimeout(hide);
      if (update.status === "Pending" && update.url) {
        void QRCode.toDataURL(update.url, { margin: 1, width: 360 }).then((image) => { if (!stop) setMembership({ status: "Pending", image }); });
        return;
      }
      if (update.status === "Verified") {
        setMembership({ status: "Verified", image: "" });
        hide = window.setTimeout(() => setMembership(null), 4000);
        return;
      }
      setMembership(null);
    };
    const hello = () => channel.postMessage({ type: "hello" });
    hello();
    const timer = window.setInterval(hello, 2000);
    return () => {
      stop = true;
      window.clearInterval(timer);
      window.clearTimeout(hide);
      channel.close();
    };
  }, []);

  useEffect(() => {
    if (state.phase !== "thanks") return;
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, [state.phase]);

  useEffect(() => {
    const sync = () => setFullscreen(Boolean(document.fullscreenElement));
    document.addEventListener("fullscreenchange", sync);
    return () => document.removeEventListener("fullscreenchange", sync);
  }, []);

  // تكبير تلقائي: النافذة تملأ شاشة الزبون كاملة فور فتحها، ومن جديد إذا سُحبت إليها أو صغُرت.
  // ننتظر حتى تثبت النافذة في مكانها (لا نقاوم السحب)، ولا نملأ شاشة البائع أبداً.
  useEffect(() => {
    if (window.matchMedia?.("(display-mode: fullscreen)").matches) return;
    fillCustomerScreen();
    let lastX = window.screenX;
    let lastY = window.screenY;
    const timer = window.setInterval(() => {
      const still = window.screenX === lastX && window.screenY === lastY;
      lastX = window.screenX;
      lastY = window.screenY;
      if (still && !document.fullscreenElement) fillCustomerScreen();
    }, 700);
    return () => window.clearInterval(timer);
  }, []);

  // Full screen on its own: tried on open, and again on the first touch or key if the browser refused.
  useEffect(() => {
    const enter = () => {
      if (document.fullscreenElement) return;
      void document.documentElement.requestFullscreen?.()?.catch(() => undefined);
    };
    enter();
    window.addEventListener("pointerdown", enter);
    window.addEventListener("keydown", enter);
    return () => {
      window.removeEventListener("pointerdown", enter);
      window.removeEventListener("keydown", enter);
    };
  }, []);

  useEffect(() => {
    if (!welcome) return;
    const timer = window.setTimeout(() => setWelcome(null), Math.max(0, welcome.at + WELCOME_MS - Date.now()));
    return () => window.clearTimeout(timer);
  }, [welcome]);

  useEffect(() => {
    if (!verify) return;
    const timer = window.setTimeout(() => setVerify(null), VERIFY_STALE_MS);
    return () => window.clearTimeout(timer);
  }, [verify]);

  const shown: CustomerDisplayState = state.phase === "thanks" && now - state.at > THANKS_SECONDS * 1000
    ? { phase: "idle", business: state.business, branch: state.branch, memberQr: "" }
    : state;

  const memberCode = member ?? (shown.phase === "idle" && shown.memberQr ? { qr: shown.memberQr, verified: false } : null);
  const codes: DisplayCodes = { member: memberCode, wifi };

  return (
    <div className="cd-root" dir="rtl" lang="ar">
      {shown.phase === "idle" ? <Idle state={shown} codes={codes} /> : null}
      {shown.phase === "sale" ? <Sale state={shown} codes={codes} /> : null}
      {shown.phase === "payment" ? <Payment state={shown} codes={codes} /> : null}
      {shown.phase === "deferred" ? <Deferred state={shown} codes={codes} /> : null}
      {shown.phase === "thanks" ? <Thanks state={shown} /> : null}
      {welcome ? (
        <div className="cd-welcome" role="status" aria-label="ترحيب بالزبون">
          <span className="cd-welcome-mark" aria-hidden="true">✓</span>
          <h2>أهلًا وسهلًا</h2>
          {welcome.name ? <strong>{welcome.name}</strong> : null}
        </div>
      ) : null}
      {membership ? (
        <div className="cd-member" role="dialog" aria-label="رمز العضوية">
          {membership.status === "Verified"
            ? <h2>تم التحقق من العضوية</h2>
            : <><h2>امسح رمز العضوية</h2>{membership.image ? <img src={membership.image} alt="رمز العضوية" width={360} height={360} /> : null}<p>افتح كاميرا هاتفك ووجّهها إلى الرمز</p></>}
        </div>
      ) : null}
      {linkOffer && cardQr && !membership && shown.phase !== "thanks" ? (
        <div className="cd-member cd-link" role="dialog" aria-label="ربط العضوية">
          <h2>اربط عضويتك الآن</h2>
          {/* علامة متحركة تلفت نظر الزبون إلى الرمز: سهمان يتحركان نحوه وإطار ينبض حوله. */}
          <div className="cd-link-target">
            <span className="cd-link-arrow is-left" aria-hidden="true">▶</span>
            <img src={cardQr} alt="رمز ربط العضوية" width={360} height={360} />
            <span className="cd-link-arrow is-right" aria-hidden="true">◀</span>
          </div>
          <p>{member?.whatsApp ? "امسح الرمز بكاميرا هاتفك ثم اضغط إرسال في واتساب" : "امسح الرمز بكاميرا هاتفك وفعّل بطاقتك بلمسة بصمة"}</p>
          <p className="cd-link-cheer">{member?.whatsApp ? "رسالة واحدة: خصمك وعروضك في كل زيارة، بلا انتظار" : "بطاقتك على هاتفك: خصمك وعروضك في كل زيارة، بلا انتظار"}</p>
          {/* رمز الإنترنت يبقى ظاهراً: الزبون قد يحتاجه ليتصل ثم يمسح رمز الربط. */}
          {wifi ? (
            <div className="cd-code is-wifi cd-link-wifi">
              <img src={wifi.qr} alt="رمز الاتصال بالإنترنت" />
              <div>
                <strong>إنترنت مجاني</strong>
                <span dir="ltr" className="cd-code-ssid">{wifi.ssid}</span>
                <span>امسح الرمز للاتصال</span>
              </div>
            </div>
          ) : null}
        </div>
      ) : null}
      {verify ? (
        <div className="cd-member cd-link cd-verify" role="dialog" aria-label="التحقق بالواتساب">
          <h2>تحقق من رقمك بالواتساب</h2>
          <div className="cd-link-target">
            <span className="cd-link-arrow is-left" aria-hidden="true">▶</span>
            <img src={verify.qr} alt="رمز التحقق بالواتساب للزبون" />
            <span className="cd-link-arrow is-right" aria-hidden="true">◀</span>
          </div>
          <p>امسح الرمز بكاميرا هاتفك، ثم اضغط إرسال في واتساب</p>
        </div>
      ) : null}
      {!fullscreen ? (
        <button type="button" className="cd-fullscreen" onClick={() => void document.documentElement.requestFullscreen?.().catch(() => undefined)}>ملء الشاشة</button>
      ) : null}
    </div>
  );
}

function Bar({ business, branch, customerName }: { business: string; branch: string; customerName?: string | null }) {
  return (
    <header className="cd-bar">
      <div className="cd-brand"><strong>VellPOS</strong><span>{[business, branch].filter(Boolean).join(" — ")}</span></div>
      {customerName ? (
        <div className="cd-hello">
          <svg aria-hidden="true" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round"><circle cx="12" cy="8" r="4" /><path d="M4 21c1.5-4 4.5-6 8-6s6.5 2 8 6" /></svg>
          أهلًا {customerName}
        </div>
      ) : null}
    </header>
  );
}

interface DisplayCodes {
  member: { qr: string; verified: boolean; whatsApp?: boolean } | null;
  wifi: { qr: string; ssid: string } | null;
}

/** بطاقتا العضوية والإنترنت بمكان محجوز في التخطيط، فلا تغطّيان شيئاً. */
function Codes({ codes, large = false }: { codes: DisplayCodes; large?: boolean }) {
  if (!codes.member && !codes.wifi) return null;
  return (
    <div className={large ? "cd-codes is-large" : "cd-codes"}>
      {codes.member ? (
        <div className={codes.member.verified ? "cd-code is-verified" : "cd-code"}>
          <img src={codes.member.qr} alt={codes.member.whatsApp ? "رمز التحقق بالواتساب" : "رمز بطاقة العضوية"} />
          <div>
            <strong>{codes.member.verified ? "تم التحقق ✓" : codes.member.whatsApp ? "عضويتك بالواتساب" : "بطاقة العضوية"}</strong>
            <span>{codes.member.verified ? "أسعار عضويتك مفعّلة" : codes.member.whatsApp ? "امسح الرمز واضغط إرسال" : "امسح الرمز وابصم لفتح بطاقتك"}</span>
          </div>
        </div>
      ) : null}
      {codes.wifi ? (
        <div className="cd-code is-wifi">
          <img src={codes.wifi.qr} alt="رمز الاتصال بالإنترنت" />
          <div>
            <strong>إنترنت مجاني</strong>
            <span dir="ltr" className="cd-code-ssid">{codes.wifi.ssid}</span>
            <span>امسح الرمز للاتصال</span>
          </div>
        </div>
      ) : null}
    </div>
  );
}

function Idle({ state, codes }: { state: Extract<CustomerDisplayState, { phase: "idle" }>; codes: DisplayCodes }) {
  return (
    <section className="cd-idle" aria-label="ترحيب">
      <strong className="cd-logo">VellPOS</strong>
      <div className="cd-rule" />
      <h1>أهلًا وسهلًا</h1>
      {state.business || state.branch ? <p>{state.business}{state.branch ? ` — فرع ${state.branch}` : ""}</p> : null}
      <Codes codes={codes} large />
    </section>
  );
}

function Sale({ state, codes }: { state: Extract<CustomerDisplayState, { phase: "sale" }>; codes: DisplayCodes }) {
  const last = state.lines.find((line) => line.id === state.lastLineId) ?? state.lines[state.lines.length - 1];
  const visible = state.lines.slice(-8);
  // 19 ديسمبر: المجموع قبل الخصم يظهر مشطوباً داخل مربع «المطلوب»، والخصم شارة ملوّنة بارزة.
  const hasDiscount = state.discount !== "0.00";
  return (
    <>
      <Bar business={state.business} branch={state.branch} customerName={state.customerName} />
      <main className="cd-sale">
        <section className="cd-items">
          {last ? (
            <div className="cd-last" aria-live="polite">
              <div><span>آخر صنف</span><strong>{last.name}</strong>{last.special ? <em className="cd-special-badge">سعر استثنائي</em> : null}</div>
              <div className="cd-last-price"><span dir="ltr">{last.quantity} × {last.unitPrice} ₪</span><strong>{last.lineTotal} ₪</strong></div>
            </div>
          ) : null}
          <div className="cd-table" role="table" aria-label="أصناف الفاتورة">
            <div className="cd-row cd-head" role="row"><span role="columnheader">الصنف</span><span role="columnheader">الكمية</span><span role="columnheader">السعر</span><span role="columnheader">المجموع</span></div>
            {visible.map((line) => (
              <div key={line.id} className={line.id === state.lastLineId ? "cd-row is-last" : "cd-row"} role="row">
                <span role="cell" className="cd-name-cell"><span className="cd-name">{line.name}</span>{line.special ? <em className="cd-special-badge">سعر استثنائي</em> : null}</span>
                <span role="cell">{line.quantity}</span>
                <span role="cell" className="cd-muted">{line.unitPrice} ₪</span>
                <span role="cell" className="cd-strong">{line.lineTotal} ₪</span>
              </div>
            ))}
          </div>
        </section>
        <aside className="cd-summary">
          <dl className="cd-facts">
            <div><dt>عدد القطع</dt><dd>{state.pieces}</dd></div>
            {hasDiscount ? <div className="cd-discount-row"><dt>الخصم</dt><dd className="cd-discount">− {state.discount} ₪</dd></div> : null}
            {(state.offers ?? []).map((offer) => (
              <div key={offer.name} className="cd-offer-row"><dt>عرض</dt><dd>{offer.name}{offer.count > 1 ? ` × ${offer.count}` : ""}</dd></div>
            ))}
          </dl>
          <div className="cd-due">
            <span>المطلوب</span>
            {hasDiscount ? <s className="cd-was" aria-label={`قبل الخصم ${state.beforeDiscount}`}>{state.beforeDiscount}</s> : null}
            <strong>{state.total}</strong>
            <span>شيكل</span>
          </div>
          <Codes codes={codes} />
        </aside>
      </main>
    </>
  );
}

function Payment({ state, codes }: { state: Extract<CustomerDisplayState, { phase: "payment" }>; codes: DisplayCodes }) {
  return (
    <>
      <Bar business={state.business} branch={state.branch} customerName={state.customerName} />
      <main className="cd-cards">
        <div className="cd-card"><span>المطلوب</span><strong>{state.total}</strong><small>شيكل</small></div>
        <div className="cd-card"><span>المدفوع</span><strong>{state.paid}</strong><small>{state.method === "Card" ? "بطاقة" : state.method === "Split" ? "نقدًا وبطاقة" : "نقدًا"}</small></div>
        <div className="cd-card is-accent"><span>الباقي لك</span><strong className="cd-huge">{state.change}</strong><small>شيكل</small></div>
      </main>
      <div className="cd-codes-bar"><Codes codes={codes} /></div>
    </>
  );
}

function Deferred({ state, codes }: { state: Extract<CustomerDisplayState, { phase: "deferred" }>; codes: DisplayCodes }) {
  return (
    <>
      <Bar business={state.business} branch={state.branch} customerName={state.customerName} />
      <main className="cd-cards">
        <div className="cd-card"><span>المطلوب</span><strong>{state.total}</strong><small>شيكل</small></div>
        <div className="cd-card"><span>المدفوع الآن</span><strong>{state.paidNow}</strong><small>شيكل</small></div>
        <div className="cd-card is-accent"><span>المبلغ المؤجَّل</span><strong className="cd-huge">{state.deferred}</strong><small>شيكل</small></div>
      </main>
      <div className="cd-codes-bar"><Codes codes={codes} /></div>
    </>
  );
}

function Thanks({ state }: { state: Extract<CustomerDisplayState, { phase: "thanks" }> }) {
  return (
    <main className="cd-thanks">
      <div className="cd-thanks-text">
        <div className="cd-check" aria-hidden="true">
          <svg width="52" height="52" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2.5" strokeLinecap="round" strokeLinejoin="round"><path d="M5 12.5l4.5 4.5L19 7.5" /></svg>
        </div>
        <h1>شكرًا لزيارتكم</h1>
        <p>تم إتمام البيع. فاتورتك رقم {state.saleNumber}</p>
        {state.change !== "0.00" ? <p className="cd-change">الباقي لك: <strong>{state.change} ₪</strong></p> : null}
        <p>نتمنى لك يومًا سعيدًا</p>
      </div>
      {state.qr ? (
        <div className="cd-qr">
          <img src={state.qr} alt={state.qrLabel} width={280} height={280} />
          <strong>{state.qrLabel}</strong>
        </div>
      ) : null}
    </main>
  );
}
