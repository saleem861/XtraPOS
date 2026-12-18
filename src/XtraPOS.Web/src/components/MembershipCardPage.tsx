import { useEffect, useRef, useState, type FormEvent } from "react";
import { MembershipCardFace, type WalletCardFace } from "./MembershipCardFace";
import { MembershipPhoneShell } from "./MembershipPhoneShell";

/** بطاقة هذا الهاتف (مشفّرة من الخادم): مسح الرمز مرة أخرى يعيد البطاقة نفسها بدل إنشاء بطاقة جديدة. */
export const walletTicketKey = "vellpos-wallet-card";

interface Context {
  kind?: string;
  shopName?: string | null;
  customerName?: string | null;
  hasCard?: boolean;
  google?: boolean;
  apple?: boolean;
  card?: WalletCardFace;
  message?: string;
}

interface Issued {
  kind?: string;
  delivered?: boolean;
  ticket?: string;
  googleUrl?: string | null;
  appleUrl?: string | null;
  card?: WalletCardFace;
  message?: string;
}

type View =
  | { kind: "loading" }
  | { kind: "form"; context: Context }
  | { kind: "card"; issued: Issued }
  | { kind: "error"; text: string };

function readTicket() {
  try {
    return localStorage.getItem(walletTicketKey) ?? "";
  } catch {
    return "";
  }
}

function isApplePhone() {
  return /iPhone|iPad|iPod/i.test(navigator.userAgent) || (navigator.userAgent.includes("Mac") && navigator.maxTouchPoints > 1);
}

/**
 * «بطاقة العضوية في المحفظة»: صفحة هاتف الزبون بعد مسح رمز «بطاقة عضوية» على شاشة الزبون، أو رمز التسجيل من
 * شاشة إضافة/تعديل زبون. يكتب اسمه (إن لم يكن معروفاً) فتظهر بطاقته بباركود خاص به وزر إضافتها إلى المحفظة.
 */
export function MembershipCardPage({ pathname }: { pathname: string }) {
  const token = pathname.split("/").filter(Boolean).at(-1) ?? "";
  const resource = `/api/membership/card/${encodeURIComponent(token)}`;
  const [view, setView] = useState<View>({ kind: "loading" });
  const [name, setName] = useState("");
  const [phone, setPhone] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const started = useRef(false);

  async function issue(body: { name?: string; phone?: string; ticket?: string }) {
    setBusy(true);
    setError("");
    try {
      const response = await fetch(resource, {
        method: "POST",
        credentials: "same-origin",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(body),
      });
      const issued = await response.json().catch(() => ({})) as Issued;
      if (!response.ok || !issued.card || !issued.ticket) {
        return issued.message || "تعذر إنشاء البطاقة الآن. حاول بعد قليل.";
      }
      try {
        localStorage.setItem(walletTicketKey, issued.ticket);
      } catch {
        // بلا تخزين (تصفح خاص): البطاقة تظهر الآن وتُضاف إلى المحفظة كالمعتاد.
      }
      setView({ kind: "card", issued });
      return "";
    } catch {
      return "تعذر الاتصال. تحقق من الإنترنت ثم حاول مجدداً.";
    } finally {
      setBusy(false);
    }
  }

  useEffect(() => {
    if (started.current) return;
    started.current = true;
    document.title = "بطاقة العضوية";
    const ticket = readTicket();
    void (async () => {
      const response = await fetch(`${resource}${ticket ? `?ticket=${encodeURIComponent(ticket)}` : ""}`, { credentials: "same-origin" });
      const context = await response.json().catch(() => ({})) as Context;
      if (!response.ok) {
        setView({ kind: "error", text: context.message || "الرمز غير معروف. امسح الرمز الظاهر على شاشة المحل مرة أخرى." });
        return;
      }
      if (context.kind === "Expired") {
        setView({ kind: "error", text: "انتهت صلاحية الرمز. اطلب من البائع رمزاً جديداً." });
        return;
      }
      // الاسم معروف (رمز لزبون محدد) أو لهذا الهاتف بطاقة: تظهر البطاقة فوراً بلا أسئلة.
      if (context.customerName || context.hasCard) {
        const failure = await issue(context.hasCard ? { ticket } : {});
        if (!failure) return;
        if (context.customerName) {
          setView({ kind: "error", text: failure });
          return;
        }
      }
      setView({ kind: "form", context });
    })().catch(() => setView({ kind: "error", text: "تعذر الاتصال. تحقق من الإنترنت ثم حاول مجدداً." }));
  }, [resource]);

  async function submit(event: FormEvent) {
    event.preventDefault();
    if (busy) return;
    const failure = await issue({ name, phone });
    if (failure) setError(failure);
  }

  if (view.kind === "loading") {
    return <MembershipPhoneShell tone="wait" title="جارٍ تجهيز بطاقتك…"><p className="mp-text">لحظات قليلة.</p></MembershipPhoneShell>;
  }
  if (view.kind === "error") {
    return (
      <MembershipPhoneShell tone="error" title="تعذّر الإكمال">
        <p className="mp-text">{view.text}</p>
        <div className="mp-actions"><button type="button" className="mp-button" onClick={() => window.location.reload()}>إعادة المحاولة</button></div>
      </MembershipPhoneShell>
    );
  }
  if (view.kind === "form") {
    const shop = view.context.shopName?.trim();
    return (
      <MembershipPhoneShell tone="welcome" title="بطاقة عضويتك المجانية" shop={shop ? { name: shop } : null} shopLabel="عضوية">
        <p className="mp-text">اكتب اسمك لتظهر بطاقتك، ثم أضفها إلى محفظة هاتفك. في زيارتك القادمة يمسحها البائع فيعرفك فوراً.</p>
        <form className="mcp-form" onSubmit={(event) => void submit(event)}>
          <label>
            <span>الاسم</span>
            <input aria-label="الاسم" autoComplete="name" enterKeyHint="next" maxLength={60} value={name} onChange={(event) => setName(event.target.value)} />
          </label>
          <label>
            <span>رقم الجوال <small>(اختياري)</small></span>
            <input aria-label="رقم الجوال" type="tel" inputMode="tel" autoComplete="tel" dir="ltr" enterKeyHint="done" maxLength={20} value={phone} onChange={(event) => setPhone(event.target.value)} />
          </label>
          {error ? <p className="mcp-error" role="alert">{error}</p> : null}
          <button type="submit" className="mp-button" disabled={busy || name.trim().length < 2}>{busy ? "جارٍ الإنشاء…" : "أنشئ بطاقتي"}</button>
        </form>
      </MembershipPhoneShell>
    );
  }

  const { issued } = view;
  const card = issued.card!;
  const apple = isApplePhone();
  const showGoogle = Boolean(issued.googleUrl) && !apple;
  const showApple = Boolean(issued.appleUrl) && apple;
  return (
    <MembershipPhoneShell tone="success" title="بطاقتك جاهزة">
      <MembershipCardFace card={card} />
      <div className="mcp-wallets">
        {showGoogle ? (
          <a className="mcp-wallet" href={issued.googleUrl!} target="_blank" rel="noreferrer">
            <svg viewBox="0 0 24 24" aria-hidden="true"><rect x="2" y="5" width="20" height="14" rx="3" fill="#4285F4" /><rect x="2" y="9" width="20" height="3" fill="#FBBC05" /><rect x="2" y="12" width="20" height="3" fill="#34A853" /><rect x="2" y="15" width="20" height="4" rx="2" fill="#EA4335" /></svg>
            <span>إضافة إلى Google Wallet</span>
          </a>
        ) : null}
        {showApple ? (
          <a className="mcp-wallet" href={issued.appleUrl!}>
            <svg viewBox="0 0 24 24" aria-hidden="true"><rect x="3" y="4" width="18" height="16" rx="3" fill="#fff" /><rect x="5" y="7" width="14" height="2.5" rx="1" fill="#3aa0f5" /><rect x="5" y="10.5" width="14" height="2.5" rx="1" fill="#f5b800" /><rect x="5" y="14" width="14" height="2.5" rx="1" fill="#34c759" /></svg>
            <span>إضافة إلى Apple Wallet</span>
          </a>
        ) : null}
      </div>
      {!showGoogle && !showApple ? <p className="mcp-hint">صوّر الشاشة أو احتفظ بهذه الصفحة، وأظهر الباركود للبائع في زيارتك القادمة.</p> : null}
      {issued.delivered ? (
        <p className="mcp-hint">{issued.kind === "Enrollment" ? "وصلت بطاقتك للبائع، وهو يربطها بحسابك الآن." : "وصلت بطاقتك للبائع الآن."}</p>
      ) : showGoogle || showApple ? (
        <p className="mcp-hint">في زيارتك القادمة أظهر الباركود للبائع ليمسحه.</p>
      ) : null}
    </MembershipPhoneShell>
  );
}
