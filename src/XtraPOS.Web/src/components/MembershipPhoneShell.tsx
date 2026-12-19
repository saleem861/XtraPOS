import type { ReactNode } from "react";
import { VellRing } from "./VellRing";
import "./membershipPhone.css";

export type MembershipTone = "welcome" | "wait" | "success" | "info" | "error";

/** اسم المحل (الشركة) والفرع الذي مسح الزبون رمزه، كما يعيده الخادم. */
export type MembershipShop = { name: string; branch?: string | null };

/** إطار صفحات العضوية على موبايل الزبون: علامة VellPOS، بطاقة في الوسط، ورمز الحالة. */
export function MembershipPhoneShell({ tone, title, shop, shopLabel = "عضويتك لدى", brand, children }: { tone: MembershipTone; title: string; shop?: MembershipShop | null; shopLabel?: string; /** صفحة بطاقة العضوية تحمل اسم المحل بدل علامة VellPOS (فارغ = بلا علامة حتى يُعرف الاسم). */ brand?: string; children?: ReactNode }) {
  const own = brand?.trim();
  return (
    <main className="mp-page" dir="rtl" aria-label={brand === undefined ? "عضوية VellPOS" : `عضوية ${own ?? ""}`.trim()}>
      {brand === undefined ? (
        <header className="mp-brand" aria-hidden="true">
          <span className="mp-brand-mark">V</span>
          <span className="mp-brand-name">VellPOS</span>
        </header>
      ) : own ? (
        <header className="mp-brand" aria-hidden="true">
          <span className="mp-brand-mark">{Array.from(own)[0]}</span>
          <span className="mp-brand-name">{own}</span>
        </header>
      ) : null}
      <section className={`mp-card is-${tone}`} aria-live="polite">
        <div className="mp-state">{stateIcon(tone)}</div>
        <h1 className="mp-title">{title}</h1>
        {shop ? <MembershipShopPlate shop={shop} label={shopLabel} /> : null}
        {children}
      </section>
      <footer className="mp-foot">{brand === undefined ? "عضوية آمنة · VellPOS" : "عضوية آمنة"}</footer>
    </main>
  );
}

/** لوحة اسم المحل: حرف أول بدائرة ملوّنة، الاسم بخط كبير، والفرع تحته. */
function MembershipShopPlate({ shop, label }: { shop: MembershipShop; label: string }) {
  const initial = Array.from(shop.name.trim())[0] ?? "";
  return (
    <div className="mp-shop" aria-label={`المحل: ${shop.name}${shop.branch ? ` - ${shop.branch}` : ""}`}>
      <span className="mp-shop-mark" aria-hidden="true">{initial}</span>
      <span className="mp-shop-text">
        <span className="mp-shop-label">{label}</span>
        <strong className="mp-shop-name">{shop.name}</strong>
        {shop.branch ? <span className="mp-shop-branch">{shop.branch}</span> : null}
      </span>
    </div>
  );
}

function stateIcon(tone: MembershipTone) {
  if (tone === "wait") return <div className="mp-ring"><VellRing /></div>;
  if (tone === "success") {
    return (
      <svg className="mp-check" viewBox="0 0 52 52" role="img" aria-label="تم بنجاح">
        <circle className="mp-check-circle" cx="26" cy="26" r="24" fill="none" />
        <path className="mp-check-mark" fill="none" d="M15 27l7 7 15-15" />
      </svg>
    );
  }
  if (tone === "error") return <span className="mp-badge is-error" aria-hidden="true">!</span>;
  if (tone === "info") return <span className="mp-badge is-info" aria-hidden="true">i</span>;
  return <span className="mp-badge is-welcome" aria-hidden="true">★</span>;
}

/** زرّا الدخول بعرض كامل. Apple يظهر فقط حين يكون مفعّلاً على الخادم. */
export function MembershipProviderButtons({ googleHref, appleHref }: { googleHref: string; appleHref?: string | null }) {
  return (
    <div className="mp-providers">
      <a className="mp-provider is-google" href={googleHref}>
        <svg viewBox="0 0 48 48" aria-hidden="true" className="mp-provider-logo">
          <path fill="#EA4335" d="M24 9.5c3.5 0 6.6 1.2 9.1 3.6l6.8-6.8C35.8 2.4 30.3 0 24 0 14.6 0 6.6 5.4 2.6 13.3l7.9 6.1C12.4 13.6 17.7 9.5 24 9.5z" />
          <path fill="#4285F4" d="M46.5 24.5c0-1.6-.1-3.1-.4-4.5H24v9h12.7c-.6 3-2.3 5.5-4.8 7.2l7.7 6c4.5-4.2 6.9-10.3 6.9-17.7z" />
          <path fill="#FBBC05" d="M10.5 28.6c-.5-1.4-.8-3-.8-4.6s.3-3.2.8-4.6l-7.9-6.1C.9 16.6 0 20.2 0 24s.9 7.4 2.6 10.7l7.9-6.1z" />
          <path fill="#34A853" d="M24 48c6.5 0 11.9-2.1 15.9-5.8l-7.7-6c-2.2 1.5-5 2.3-8.2 2.3-6.3 0-11.6-4.1-13.5-9.8l-7.9 6.1C6.6 42.6 14.6 48 24 48z" />
        </svg>
        <span>المتابعة بحساب Google</span>
      </a>
      {appleHref ? (
        <a className="mp-provider is-apple" href={appleHref}>
          <svg viewBox="0 0 24 24" aria-hidden="true" className="mp-provider-logo">
            <path fill="currentColor" d="M16.4 12.6c0-2.6 2.1-3.8 2.2-3.9-1.2-1.8-3.1-2-3.7-2-1.6-.2-3.1.9-3.9.9-.8 0-2-.9-3.4-.9-1.7 0-3.3 1-4.2 2.6-1.8 3.1-.5 7.7 1.3 10.2.9 1.2 1.9 2.6 3.2 2.6 1.3-.1 1.8-.8 3.3-.8 1.6 0 2 .8 3.4.8 1.4 0 2.3-1.3 3.1-2.5 1-1.4 1.4-2.8 1.4-2.9-.1 0-2.7-1-2.7-4.1zM13.9 5c.7-.9 1.2-2 1.1-3.2-1 0-2.3.7-3 1.6-.7.8-1.3 2-1.1 3.1 1.1.1 2.3-.6 3-1.5z" />
          </svg>
          <span>المتابعة بحساب Apple</span>
        </a>
      ) : null}
      <p className="mp-note">نستعمل بريدك للتعرّف عليك فقط، ولا نطّلع على كلمة مرورك.</p>
    </div>
  );
}

/** بريد مخفيّ جزئياً للعرض: sa***@gmail.com */
export function maskEmail(email: string | null | undefined): string {
  const value = (email ?? "").trim();
  const at = value.indexOf("@");
  if (at < 1) return value;
  const name = value.slice(0, at);
  return `${name.slice(0, Math.min(2, name.length))}***${value.slice(at)}`;
}
