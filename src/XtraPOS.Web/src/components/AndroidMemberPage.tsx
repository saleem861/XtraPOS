import { useEffect, useState } from "react";
import { cameraAvailable } from "../scan/codeScanner";
import { requestPersistentStorage, saveAppShell } from "../offline/deviceReady";
import { androidLinkTarget } from "../membership/androidApp";
import { claimMemberCard, memberMessageLink, memberOtp, memberPending, otpStepSeconds, readMemberCards, shopWhatsAppLink, siteReachable, type MemberCard } from "../membership/memberOtp";
import { AndroidStartPage } from "./AndroidStartPage";
import { MembershipPhoneShell } from "./MembershipPhoneShell";
import { CodeScannerOverlay } from "./ScanButton";
import "./androidMember.css";

type View = { name: "home" } | { name: "checking" } | { name: "send"; link: string } | { name: "otp" } | { name: "first" } | { name: "staff" };

const goTo = (url: string) => window.location.assign(url);

/**
 * بداية تطبيق VELLPOS على هاتف غير مربوط بمحل (المالك 25 ديسمبر 2026: «نفس التطبيق للزبون وللموظف»): عضوية الزبون بلا تسجيل دخول،
 * و«دخول الموظفين» زر صغير تحتها.
 */
export function AndroidMemberPage({ navigate = goTo }: { navigate?: (url: string) => void }) {
  const [cards, setCards] = useState(readMemberCards);
  const [view, setView] = useState<View>({ name: "home" });
  const [scanning, setScanning] = useState(false);
  const [verified, setVerified] = useState<MemberCard | null>(null);
  const [error, setError] = useState("");

  // يفتح بلا إنترنت من المرة الثانية، ولا يمسح المتصفح مفتاح العضوية.
  useEffect(() => {
    void requestPersistentStorage();
    void saveAppShell().catch(() => undefined);
  }, []);

  // بعد إرسال الرسالة يعود الزبون للتطبيق: نسأل الموقع حتى تصل، وعند كل فتح خلال يوم.
  useEffect(() => {
    let timer = 0;
    let stop = false;
    async function ask() {
      window.clearTimeout(timer);
      if (document.hidden || !memberPending()) return;
      const card = await claimMemberCard();
      if (stop) return;
      if (card) {
        setCards(readMemberCards());
        setVerified(card);
        setView({ name: "home" });
        return;
      }
      window.clearTimeout(timer);
      timer = window.setTimeout(() => void ask(), 2500);
    }
    const onVisible = () => void ask();
    document.addEventListener("visibilitychange", onVisible);
    void ask();
    return () => {
      stop = true;
      window.clearTimeout(timer);
      document.removeEventListener("visibilitychange", onVisible);
    };
  }, [view.name]);

  function showOtp() {
    setVerified(null);
    setView(cards.length > 0 ? { name: "otp" } : { name: "first" });
  }

  async function scanned(text: string) {
    setScanning(false);
    const staffLink = androidLinkTarget(text);
    if (staffLink) {
      navigate(staffLink);
      return;
    }
    const shop = shopWhatsAppLink(text);
    if (!shop) {
      setError("هذا ليس رمز المحل. امسح الرمز الظاهر على شاشة الزبون عند البائع.");
      return;
    }
    setView({ name: "checking" });
    if (!(await siteReachable())) {
      showOtp();
      return;
    }
    const link = await memberMessageLink(shop);
    setView({ name: "send", link });
    // المتصفح يفتح واتساب وحده بعد اللمس بثوانٍ فقط؛ بعدها يبقى الزر.
    if (navigator.userActivation?.isActive) navigate(link);
  }

  function scan() {
    setError("");
    setVerified(null);
    if (cameraAvailable()) setScanning(true);
    else setError("لا يمكن فتح الكاميرا من هنا.");
  }

  const back = <button type="button" className="mp-button is-quiet" onClick={() => setView({ name: "home" })}>رجوع</button>;

  if (view.name === "staff") return <AndroidStartPage navigate={navigate} onBack={() => setView({ name: "home" })} />;

  if (view.name === "checking") {
    return <MembershipPhoneShell tone="wait" title="لحظة…" />;
  }

  if (view.name === "send") {
    return (
      <MembershipPhoneShell tone="welcome" title="أرسل رسالة واتساب">
        <p className="mp-text">الرسالة جاهزة. افتح واتساب واضغط إرسال كما هي، فيظهر اسمك عند البائع.</p>
        <div className="mp-actions">
          <a className="mp-button" href={view.link}>فتح واتساب</a>
          <button type="button" className="mp-button is-quiet" onClick={showOtp}>ما في إنترنت؟ أظهر رمز OTP</button>
          {back}
        </div>
      </MembershipPhoneShell>
    );
  }

  if (view.name === "otp") return <OtpView cards={cards}>{back}</OtpView>;

  if (view.name === "first") {
    return (
      <MembershipPhoneShell tone="info" title="أول مرة تحتاج إنترنت">
        <p className="mp-text">شغّل الإنترنت مرة واحدة، وامسح رمز المحل، وأرسل رسالة واتساب. بعدها يعمل رمز OTP بلا إنترنت.</p>
        <div className="mp-actions">{back}</div>
      </MembershipPhoneShell>
    );
  }

  return (
    <MembershipPhoneShell tone={verified ? "success" : "welcome"} title={verified ? "تم التحقق" : "بطاقة العضوية"} shop={cards.length === 1 && cards[0].shop ? { name: cards[0].shop } : null}>
      {cards.length === 1 ? <p className="mp-pill" dir="ltr">{cards[0].phone}</p> : null}
      {verified ? null : <p className="mp-text">امسح رمز المحل الظاهر على شاشة الزبون لتحصل على أسعار عضويتك.</p>}
      {error ? <p className="mcp-error" role="alert">{error}</p> : null}
      <div className="mp-actions">
        <button type="button" className="mp-button" onClick={scan}>مسح رمز المحل</button>
        {cards.length > 0 ? <button type="button" className="mp-button is-outline" onClick={showOtp}>رمز OTP بلا إنترنت</button> : null}
        <button type="button" className="mp-button is-quiet" onClick={() => { setError(""); setView({ name: "staff" }); }}>دخول الموظفين</button>
      </div>
      {scanning ? <CodeScannerOverlay onClose={() => setScanning(false)} onScan={(text) => void scanned(text)} /> : null}
    </MembershipPhoneShell>
  );
}

/** رمز واحد لكل محل، يتجدد كل دقيقة. زبون له أكثر من محل يختار محله أولاً. */
function OtpView({ cards, children }: { cards: MemberCard[]; children: React.ReactNode }) {
  const [card, setCard] = useState<MemberCard | null>(cards.length === 1 ? cards[0] : null);
  const [now, setNow] = useState(Date.now);
  const [code, setCode] = useState("");
  const step = Math.floor(now / 1000 / otpStepSeconds);

  useEffect(() => {
    const timer = window.setInterval(() => setNow(Date.now()), 500);
    return () => window.clearInterval(timer);
  }, []);

  useEffect(() => {
    if (!card) return;
    let stop = false;
    void memberOtp(card.key, step * otpStepSeconds * 1000).then((value) => { if (!stop) setCode(value); });
    return () => { stop = true; };
  }, [card, step]);

  if (!card) {
    return (
      <MembershipPhoneShell tone="welcome" title="أنت في أي محل؟">
        <div className="mp-actions">
          {cards.map((item) => <button key={item.business} type="button" className="mp-button is-outline" onClick={() => setCard(item)}>{item.shop ?? item.phone}</button>)}
          {children}
        </div>
      </MembershipPhoneShell>
    );
  }

  const left = otpStepSeconds - (Math.floor(now / 1000) % otpStepSeconds);
  return (
    <MembershipPhoneShell tone="welcome" title="أعطِ هذا الرمز للبائع" shop={card.shop ? { name: card.shop } : null}>
      <p className="am-otp" dir="ltr" aria-label={`رمز OTP ${code}`}>{code ? <><span>{code.slice(0, 3)}</span><span>{code.slice(3)}</span></> : null}</p>
      <p className="mp-text">يتغير بعد {left} ثانية</p>
      <div className="mp-actions">{children}</div>
    </MembershipPhoneShell>
  );
}
