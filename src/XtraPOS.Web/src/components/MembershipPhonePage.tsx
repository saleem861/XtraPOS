import { useEffect, useState, type ReactNode } from "react";
import { MembershipPhoneShell, MembershipProviderButtons, type MembershipShop, type MembershipTone } from "./MembershipPhoneShell";

const messages: Record<string, string> = {
  MEMBERSHIP_QR_EXPIRED: "انتهت صلاحية الرمز. اطلب من البائع رمزاً جديداً.",
  MEMBERSHIP_COUNTER_IDLE: "نقطة البيع غير جاهزة الآن. اطلب من البائع فتح شاشة البيع ثم امسح الرمز مجدداً.",
  MEMBERSHIP_WRONG_CUSTOMER: "هذا الحساب لا يطابق الزبون المحدد في الفاتورة.",
  MEMBERSHIP_SESSION_REQUIRED: "سجّل دخولك لإتمام التحقق من عضويتك.",
  MEMBERSHIP_SERVER_UNAVAILABLE: "خدمة العضوية غير متاحة الآن. حاول بعد قليل.",
};

/** التنقل من صفحة الموبايل (قابل للاستبدال في الاختبارات). */
export const phoneNavigation = { go: (url: string) => window.location.replace(url) };

type View =
  | { kind: "checking" }
  | { kind: "login" }
  | { kind: "verified" }
  | { kind: "unlinked" }
  | { kind: "error"; text: string; retry: boolean };

/** صفحة الموبايل بعد مسح رمز التحقق (رمز نقطة البيع الثابت أو رمز التحقق المؤقت). */
export function MembershipPhonePage({ pathname }: { pathname: string }) {
  const token = pathname.split("/").filter(Boolean).at(-1) ?? "";
  const counter = pathname.startsWith("/membership/counter/");
  const resource = counter ? `/api/membership/counter/${encodeURIComponent(token)}` : `/api/membership/verify/${encodeURIComponent(token)}`;
  const query = new URLSearchParams(window.location.search);
  const unlinked = query.get("unlinked") === "1";
  const verifiedNow = query.get("verified") === "1";
  const [view, setView] = useState<View>(unlinked ? { kind: "unlinked" } : verifiedNow ? { kind: "verified" } : { kind: "checking" });
  const [apple, setApple] = useState(false);
  const [shop, setShop] = useState<MembershipShop | null>(null);
  const googleStart = `/api/membership/auth/google/start?return=${encodeURIComponent(pathname)}`;

  useEffect(() => {
    let stop = false;
    void fetch("/api/membership/config")
      .then(async (response) => {
        if (!response.ok) return;
        const body = await response.json() as { appleLoginEnabled?: boolean };
        if (!stop) setApple(Boolean(body.appleLoginEnabled));
      })
      .catch(() => undefined);
    return () => { stop = true; };
  }, []);

  useEffect(() => {
    // بعد العودة من الدخول تظهر النتيجة فوراً؛ نسأل عن اسم المحل فقط لنعرضه على الشاشة.
    if (!unlinked && !verifiedNow) return undefined;
    let stop = false;
    void fetch(resource, { credentials: "same-origin" })
      .then(async (response) => {
        if (!response.ok) return;
        const found = readShop(await response.json() as ShopFields);
        if (!stop && found) setShop(found);
      })
      .catch(() => undefined);
    return () => { stop = true; };
  }, [resource, unlinked, verifiedNow]);

  useEffect(() => {
    if (unlinked || verifiedNow) return undefined;
    let stop = false;
    void (async () => {
      const statusResponse = await fetch(resource, { credentials: "same-origin" });
      const csrf = document.cookie.split("; ").find((row) => row.startsWith("xtrapos-membership-csrf="))?.split("=")[1] ?? "";
      const status = await statusResponse.json() as { status?: string; code?: string } & ShopFields;
      if (stop) return;
      setShop(readShop(status));
      if (status.status !== "Pending") {
        setView({ kind: "error", text: messages[status.code ?? ""] ?? "تعذّر التحقق من العضوية.", retry: status.code === "MEMBERSHIP_SERVER_UNAVAILABLE" });
        return;
      }
      const complete = await fetch(`${resource}/complete`, {
        method: "POST",
        credentials: "same-origin",
        headers: { "X-Membership-CSRF": decodeURIComponent(csrf) },
      });
      const body = await complete.json() as { status?: string; code?: string; message?: string };
      if (stop) return;
      if (body.code === "MEMBERSHIP_SESSION_REQUIRED") {
        setView({ kind: "login" });
        // 15 ديسمبر 2026: رمز النقطة يفتح Google مباشرة بلا ضغطة «المتابعة»؛ بعدها يتذكر الموبايل الحساب سنة.
        if (counter) phoneNavigation.go(googleStart);
        return;
      }
      if (body.status === "Verified" || body.status === "Sent") {
        setView({ kind: "verified" });
        return;
      }
      setView({ kind: "error", text: body.message ?? messages[body.code ?? ""] ?? "تعذّر التحقق من العضوية.", retry: false });
    })().catch(() => { if (!stop) setView({ kind: "error", text: messages.MEMBERSHIP_SERVER_UNAVAILABLE, retry: true }); });
    return () => { stop = true; };
  }, [resource, unlinked, verifiedNow, counter, googleStart]);

  const notMe = () => {
    void fetch("/api/membership/forget", { method: "POST", credentials: "same-origin" })
      .catch(() => undefined)
      .finally(() => phoneNavigation.go(googleStart));
  };
  const appleStart = apple ? `/api/membership/auth/apple/start?return=${encodeURIComponent(pathname)}` : null;
  const shell = (tone: MembershipTone, title: string, content: ReactNode, shopLabel?: string) => (
    <MembershipPhoneShell tone={tone} title={title} shop={shopLabel ? shop : null} shopLabel={shopLabel}>{content}</MembershipPhoneShell>
  );

  if (view.kind === "checking") return shell("wait", "جارٍ التحقق…", <p className="mp-text">لحظات ونتعرّف على عضويتك.</p>);
  if (view.kind === "login") {
    return shell("welcome", "مرحباً بك", (
      <>
        <p className="mp-text">{messages.MEMBERSHIP_SESSION_REQUIRED}</p>
        <MembershipProviderButtons googleHref={googleStart} appleHref={appleStart} />
      </>
    ));
  }
  if (view.kind === "verified") {
    return shell("success", "تم التحقق بنجاح", (
      <>
        <span className="mp-pill">عضو موثّق ✓</span>
        <p className="mp-text">{counter ? "البائع يكمل فاتورتك الآن. يمكنك إغلاق هذه الصفحة." : "يمكنك إغلاق هذه الصفحة."}</p>
        {counter ? <div className="mp-actions"><button type="button" className="mp-button is-quiet" onClick={notMe}>لست أنا؟ اختر حساباً آخر</button></div> : null}
      </>
    ), "عضويتك لدى");
  }
  if (view.kind === "unlinked") {
    return shell("info", "تم التحقق من حسابك", (
      <p className="mp-text">حسابك غير مسجّل لدى المحل بعد. البائع يكمل تسجيلك الآن، ثم امسح الرمز مرة أخرى.</p>
    ), "أهلاً بك في");
  }
  return shell("error", "تعذّر الإكمال", (
    <>
      <p className="mp-text">{view.text}</p>
      {view.retry ? <div className="mp-actions"><button type="button" className="mp-button" onClick={() => window.location.reload()}>إعادة المحاولة</button></div> : null}
    </>
  ));
}

type ShopFields = { shopName?: string | null; branchName?: string | null };

function readShop(body: ShopFields | null | undefined): MembershipShop | null {
  const name = body?.shopName?.trim();
  if (!name) return null;
  const branch = body?.branchName?.trim();
  return { name, branch: branch && branch !== name ? branch : null };
}
