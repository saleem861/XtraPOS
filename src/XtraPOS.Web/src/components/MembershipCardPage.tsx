import { useEffect, useRef, useState, type FormEvent } from "react";
import QRCode from "qrcode";
import { CardBarcode, MembershipCardFace, type WalletCardFace } from "./MembershipCardFace";
import { MembershipPhoneShell } from "./MembershipPhoneShell";
import { markCustomerPhone } from "../membership/customerApp";
import { androidScanPath, androidStaffPath, inAndroidApp } from "../membership/androidApp";
import { createPasskey, passkeysSupported, readPasskey, walletOpenedKey } from "../membership/passkey";
import { spacedCardNumber, walletCardLength } from "../membership/walletCard";
import { cacheCardShell, checkOfflinePin, confirmOwner, makeOfflinePin, newCardSecret, offlineCode, offlineCodeSeconds, readCardPasswordId, readCardSecret, readOfflineCard, saveCardPasswordId, saveCardSecret, saveOfflineCard, type OfflinePin } from "../membership/offlineCard";
import { cameraSupported, parseDisplayCode, startDisplayScan } from "../membership/displayScan";

/** بطاقة هذا الهاتف (مشفّرة من الخادم): مسح الرمز مرة أخرى يعيد البطاقة نفسها بدل إنشاء بطاقة جديدة. */
export const walletTicketKey = "vellpos-wallet-card";

interface Context {
  kind?: string;
  shopName?: string | null;
  customerName?: string | null;
  hasCard?: boolean;
  card?: WalletCardFace;
  message?: string;
  /** ختم الرمز قديم (رابط محفوظ أو صورة): يمسح الزبون الرمز الظاهر الآن على شاشة المحل. */
  stale?: boolean;
}

interface Issued {
  kind?: string | null;
  delivered?: boolean | null;
  ticket?: string;
  card?: WalletCardFace;
  message?: string;
  /** بطاقة فُتحت بالبصمة: جلسة قصيرة تجدد الرمز المتغير، والرمز الحالي وعمره بالثواني. */
  passkey?: boolean;
  session?: string;
  code?: string;
  /** أربع خانات يكتبها البائع بيده («إدخال OTP») إن لم يكن عنده قارئ يقرأ من الشاشة. */
  otp?: string | null;
  seconds?: number;
  /** الشركة ونسخة أيقونتها المرفوعة في «تصميم بطاقة العضوية»: أيقونة الشاشة الرئيسية. */
  business?: string | null;
  icon?: string | null;
  /** مفتاح هذه البطاقة: يحفظه الهاتف ليولّد رمزها بلا إنترنت. */
  offlineKey?: string | null;
  /** فُتحت بلا إنترنت: الرمز يولّده الهاتف بهذا المفتاح، ولا رقم قصير. */
  offline?: string;
  /** بطاقة مفعّلة بكلمة سر: معرّفها الذي يحفظه الهاتف. */
  passwordId?: string | null;
}

const passwordMin = 4;

/** فُتحت من بطاقة «العضوية» في تطبيق الموبايل (‎?app=1): يظهر زر العودة إلى التطبيق، ويبقى بعد تحديث الصفحة. */
const fromAppKey = "vellpos-card-from-app";
function openedFromApp() {
  try {
    if (new URLSearchParams(window.location.search).get("app") === "1") sessionStorage.setItem(fromAppKey, "1");
    return sessionStorage.getItem(fromAppKey) === "1";
  } catch {
    return false;
  }
}

/** هذا الهاتف مربوط بتطبيق VellPOS (موظف المحل): بطاقته تفتح من بطاقة «العضوية» في التطبيق، فلا تثبيت ثانٍ. */
function phoneHasApp() {
  try {
    return Boolean(localStorage.getItem("xtrapos.centralHost.device"));
  } catch {
    return false;
  }
}

function takeOpened(): Issued | null {
  try {
    const text = sessionStorage.getItem(walletOpenedKey);
    if (!text) return null;
    sessionStorage.removeItem(walletOpenedKey);
    const issued = JSON.parse(text) as Issued;
    return issued?.card && issued.session && issued.code ? issued : null;
  } catch {
    return null;
  }
}

type View =
  | { kind: "loading" }
  | { kind: "form"; context: Context }
  | { kind: "open"; context?: Context }
  | { kind: "card"; issued: Issued }
  | { kind: "error"; text: string };

interface InstallPrompt extends Event {
  prompt: () => Promise<void>;
}

function readTicket() {
  try {
    return localStorage.getItem(walletTicketKey) ?? "";
  } catch {
    return "";
  }
}

function saveTicket(ticket: string) {
  try {
    localStorage.setItem(walletTicketKey, ticket);
  } catch {
    // بلا تخزين (تصفح خاص): البطاقة تظهر الآن وتُضاف إلى المحفظة كالمعتاد.
  }
}

function isApplePhone() {
  return /iPhone|iPad|iPod/i.test(navigator.userAgent) || (navigator.userAgent.includes("Mac") && navigator.maxTouchPoints > 1);
}

function isInstalled() {
  return window.matchMedia?.("(display-mode: standalone)").matches === true || (navigator as { standalone?: boolean }).standalone === true;
}

async function post<T>(url: string, body: unknown, timeout?: number): Promise<{ ok: boolean; status: number; body: T }> {
  const response = await fetch(url, {
    signal: timeout ? AbortSignal.timeout(timeout) : undefined,
    method: "POST",
    credentials: "same-origin",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body ?? {}),
  });
  return { ok: response.ok, status: response.status, body: await response.json().catch(() => ({})) as T };
}

/**
 * البصمة لم تكتمل على هاتف حقيقي (19 ديسمبر 2026، Chrome على أندرويد): نقول للزبون السبب المرجّح بدل عبارة عامة،
 * ونترك اسم الخطأ في سجل الموقع (طلب خفيف بلا بيانات عن الزبون) ليُعرف السبب دون الهاتف.
 */
export function passkeyFailure(failure: unknown, step: "create" | "open") {
  const name = failure instanceof Error ? failure.name : failure === null ? "Empty" : "Unknown";
  try {
    void fetch(`/api/membership/config?passkey=${step}-${encodeURIComponent(name)}`, { credentials: "omit" }).catch(() => undefined);
  } catch {
    // السجل اختياري.
  }
  if (name === "InvalidStateError") return "لهذا الهاتف بطاقة مفعّلة من قبل. اضغط «عندي بطاقة من قبل».";
  if (name === "NotSupportedError" || name === "SecurityError") return "هذا المتصفح لا يدعم البصمة هنا. افتح الرمز من متصفح Chrome أو Samsung Internet أو Safari.";
  if (name === "NotAllowedError" || name === "AbortError") {
    return "لم تكتمل البصمة. إن لم تظهر لك نافذة البصمة: فعّل قفل الشاشة بالبصمة في إعدادات الهاتف، وعلى أندرويد تأكد أن حساب Google مضاف للهاتف (أو افتح الرمز من متصفح Samsung Internet)، ثم اضغط الزر مرة أخرى.";
  }
  return "لم تكتمل البصمة. اضغط الزر وحاول مرة أخرى.";
}

/** أيقونة الشاشة الرئيسية تحمل اسم الشركة من تصميم البطاقة، وصورتها إن رفع المالك أيقونة. */
function useCardApp(card: WalletCardFace | undefined, business?: string | null, icon?: string | null) {
  useEffect(() => {
    const link = document.querySelector<HTMLLinkElement>('link[rel="manifest"]');
    const previous = link?.getAttribute("href") ?? null;
    const title = document.querySelector<HTMLMetaElement>('meta[name="apple-mobile-web-app-title"]');
    const previousTitle = title?.getAttribute("content") ?? null;
    const touch = document.querySelector<HTMLLinkElement>('link[rel="apple-touch-icon"]');
    const previousTouch = touch?.getAttribute("href") ?? null;
    const name = card?.title?.trim();
    const own = business && icon ? `&business=${encodeURIComponent(business)}&v=${encodeURIComponent(icon)}` : "";
    // بلا اسم بعد (البطاقة لم تُحمَّل): يبقى ما اختاره index.html (ملف برمز الصفحة أو آخر بطاقة محفوظة).
    const href = name
      ? `/api/membership/card-app.webmanifest?name=${encodeURIComponent(name)}&color=${encodeURIComponent(card?.background ?? "")}${own}`
      : previous ?? "/membership-card.webmanifest";
    link?.setAttribute("href", href);
    // Safari يأخذ ملف التثبيت عند التحميل فقط: index.html يقرأ هذا في التحميل التالي (‎/membership/card بعد التفعيل).
    if (name) {
      try {
        localStorage.setItem("vellpos-card-app", JSON.stringify({ href, title: name }));
      } catch {
        // بلا تخزين: يبقى ملف البطاقة العام.
      }
    }
    if (name) title?.setAttribute("content", name);
    if (own && touch) touch.setAttribute("href", `/api/membership/card-icon/${encodeURIComponent(business!)}/192?v=${encodeURIComponent(icon!)}`);
    return () => {
      if (link && previous) link.setAttribute("href", previous);
      if (title && previousTitle) title.setAttribute("content", previousTitle);
      if (touch && previousTouch) touch.setAttribute("href", previousTouch);
    };
  }, [card?.title, card?.background, business, icon]);
}

/**
 * «مسح الرمز»: الزبون فتح بطاقته ببصمته، فيمسح بكاميرا هاتفه رمز شاشة الزبون وتصل بطاقته الكاشير بجلسته نفسها.
 * يعمل في المتصفح وفي الأيقونة المثبتة، على iPhone كذلك.
 */
function DisplayScanner({ session, onDelivered, onExpired, onClose }: { session: string; onDelivered: () => void; onExpired: () => void; onClose: () => void }) {
  const video = useRef<HTMLVideoElement | null>(null);
  const sending = useRef(false);
  const [note, setNote] = useState("وجّه الكاميرا إلى رمز العضوية على شاشة المحل.");
  const [failed, setFailed] = useState(false);

  useEffect(() => {
    let stop: (() => void) | null = null;
    let closed = false;
    const element = video.current;
    if (!element) return undefined;
    void startDisplayScan(element, (text) => {
      const code = parseDisplayCode(text);
      if (!code) {
        setNote("هذا ليس رمز العضوية. وجّه الكاميرا إلى رمز «بطاقة العضوية» على شاشة المحل.");
        return;
      }
      if (sending.current) return;
      sending.current = true;
      setNote("جارٍ إرسال بطاقتك للبائع…");
      void post<{ delivered?: boolean }>("/api/membership/my-card/deliver", { session, token: code.token, stamp: code.stamp }, 8000)
        .then((result) => {
          if (closed) return;
          if (result.status === 401) onExpired();
          else if (result.ok && result.body.delivered) onDelivered();
          else setNote("الرمز انتهى أو ليس لهذا المحل. امسح الرمز الظاهر الآن على شاشة المحل، أو أظهر رمز بطاقتك للبائع.");
        })
        .catch(() => { if (!closed) setNote("تعذر الاتصال. تحقق من الإنترنت، أو أظهر رمز بطاقتك للبائع ليمسحه."); })
        .finally(() => { sending.current = false; });
    }).then((halt) => {
      if (closed) halt();
      else stop = halt;
    }).catch(() => {
      if (closed) return;
      setFailed(true);
      setNote("تعذر فتح الكاميرا. اسمح للصفحة باستخدام الكاميرا من إعدادات الهاتف، أو أظهر رمز بطاقتك للبائع ليمسحه.");
    });
    return () => {
      closed = true;
      stop?.();
    };
  }, [session, onDelivered, onExpired]);

  return (
    <div className="mcp-scan" role="dialog" aria-modal="true" aria-label="مسح رمز شاشة المحل">
      <div className="mcp-scan-frame">
        <video ref={video} muted playsInline hidden={failed} />
      </div>
      <p className="mcp-scan-note" role="status">{note}</p>
      <button type="button" className="mp-button" onClick={onClose}>إغلاق</button>
    </div>
  );
}

/** الرمز المتغير: QR (أو باركود لقارئ لا يقرأ QR) مع عدّاد، يتجدد تلقائياً قبل انتهائه. */
function LiveCode({ issued, onExpired }: { issued: Issued; onExpired: () => void }) {
  const offline = issued.offline ?? "";
  const number = issued.card?.number ?? "";
  const [code, setCode] = useState(issued.code ?? "");
  const [otp, setOtp] = useState(issued.otp ?? "");
  const [left, setLeft] = useState(issued.seconds ?? 60);
  const [total, setTotal] = useState(issued.seconds ?? 60);
  const [image, setImage] = useState("");
  const [bars, setBars] = useState(false);
  const renewing = useRef(false);
  // الرمز الموقّع (34 رقماً) أطول من أن يُقرأ كباركود على شاشة هاتف: له QR والخانات الأربع فقط.
  const barcode = code.length === walletCardLength;

  useEffect(() => {
    let stop = false;
    if (!code) return undefined;
    void QRCode.toDataURL(code, { margin: 1, width: 460, errorCorrectionLevel: "M" }).then((data) => { if (!stop) setImage(data); }).catch(() => undefined);
    return () => { stop = true; };
  }, [code]);

  useEffect(() => {
    const timer = window.setInterval(() => {
      setLeft((value) => {
        const next = value - 1;
        // يتجدد قبل 8 ثوانٍ من انتهائه، فلا يمسح البائع رمزاً على وشك الانتهاء.
        if (offline) {
          // بلا إنترنت: الهاتف يولّد الرمز التالي بنفسه حين تنتهي الدقيقة.
          if (next <= 0 && !renewing.current) {
            renewing.current = true;
            void offlineCode(number, offline, Date.now())
              .then((fresh) => {
                if (!fresh) return;
                setCode(fresh);
                setLeft(offlineCodeSeconds);
              })
              .catch(() => undefined)
              .finally(() => { renewing.current = false; });
          }
          return Math.max(next, 0);
        }
        if (next <= 8 && !renewing.current) {
          renewing.current = true;
          void post<{ code?: string; otp?: string | null; seconds?: number }>("/api/membership/my-card/code", { session: issued.session })
            .then((result) => {
              if (result.ok && result.body.code) {
                setCode(result.body.code);
                setOtp(result.body.otp ?? "");
                setTotal(result.body.seconds ?? 60);
                setLeft(result.body.seconds ?? 60);
              } else if (result.status === 401) {
                onExpired();
              }
            })
            .catch(() => undefined)
            .finally(() => { renewing.current = false; });
        }
        return Math.max(next, 0);
      });
    }, 1000);
    return () => window.clearInterval(timer);
  }, [issued.session, onExpired, offline, number]);

  return (
    <div className="mc-live">
      {bars && barcode ? <CardBarcode number={code} /> : image ? <img src={image} alt="رمز العضوية" /> : null}
      {bars && barcode ? <span className="mc-number" dir="ltr">{spacedCardNumber(code)}</span> : null}
      {otp ? <span className="mc-live-otp"><small>أو أعطِ البائع هذا الرقم</small><strong dir="ltr" aria-label={`رقم الإدخال ${otp}`}>{otp.split("").join(" ")}</strong></span> : null}
      <div className="mc-live-bar" aria-hidden="true"><span style={{ width: `${Math.round((left / Math.max(total, 1)) * 100)}%` }} /></div>
      {offline ? <span className="mc-live-offline">بلا إنترنت: الرمز يعمل، والرقم القصير متوقف حتى يعود الاتصال.</span> : null}
      <span className="mc-live-note">{left > 0 ? `الرمز يتجدد تلقائياً · ${left} ث` : "جارٍ تجديد الرمز…"}</span>
      {barcode ? <button type="button" className="mc-live-switch" onClick={() => setBars((value) => !value)}>{bars ? "إظهار رمز QR" : "القارئ لا يقرأ QR؟ أظهر باركود"}</button> : null}
    </div>
  );
}

/**
 * «بطاقة العضوية»: صفحة هاتف الزبون بعد مسح رمز «بطاقة عضوية» على شاشة الزبون (أو رمز التسجيل من شاشة الزبون)،
 * وهي نفسها الأيقونة المثبتة على شاشته الرئيسية (بلا رمز في العنوان).
 * بالبصمة: يفعّل بطاقته بلمسة، ثم في كل زيارة يفتحها بالبصمة فيظهر رمز متغير يمسحه البائع.
 * بلا بصمة (هاتف قديم أو صفحة غير آمنة): البطاقة بباركود ثابت كما كانت.
 */
export function MembershipCardPage({ pathname }: { pathname: string }) {
  const parts = pathname.split("/").filter(Boolean);
  const token = parts.length > 2 ? parts[parts.length - 1] : "";
  const resource = `/api/membership/card/${encodeURIComponent(token)}`;
  // ختم الدقيقة من رمز شاشة الزبون (‎?s=‎): الموقع يرفض رابطاً محفوظاً أو صورة قديمة للرمز.
  const [stamp] = useState(() => { try { return new URLSearchParams(window.location.search).get("s") ?? ""; } catch { return ""; } });
  const [scanning, setScanning] = useState(false);
  const [sent, setSent] = useState(false);
  const [view, setView] = useState<View>({ kind: "loading" });
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  // هاتف زبون (لا تطبيق موظف): أيقونته المثبتة إن بدأت من «/» تعود إلى البطاقة.
  useEffect(() => {
    if (!openedFromApp()) markCustomerPhone();
  }, []);
  const [install, setInstall] = useState<InstallPrompt | null>(null);
  const [steps, setSteps] = useState(false);
  const [installed, setInstalled] = useState(() => isInstalled());
  const [fromApp] = useState(openedFromApp);
  const [hasApp] = useState(phoneHasApp);
  const [android] = useState(inAndroidApp);
  const started = useRef(false);
  // «تفعيل بطاقة جديدة» بعد أن عُرفت بطاقة الهاتف: لا تُستثنى بطاقته هذه المرة.
  const another = useRef(false);
  // تعذر الوصول إلى الموقع في هذه الجلسة: الضغطة التالية تفتح البطاقة المحفوظة مباشرة (البصمة تحتاج لمسة حديثة).
  const unreachable = useRef(false);
  const credential = useRef<string | null>(null);
  const passkeys = passkeysSupported();
  // هاتف بلا بصمة ولا قفل شاشة، أو بصمة لم تكتمل: الدخول بلمسة واحدة بلا كلمة سر (المالك، 23 ديسمبر 2026: «الأصل إنه ما
  // يطلب إدخال كلمة سر»). تُطلب كلمة السر مرة واحدة فقط ممن فعّل بطاقته بها قبل ذلك، ثم يتذكرها الهاتف.
  const [fingerprint, setFingerprint] = useState<boolean | null>(passkeys ? null : false);
  const [choice, setChoice] = useState<"fingerprint" | "direct" | null>(null);
  const [password, setPassword] = useState("");
  const [passwordId, setPasswordId] = useState(readCardPasswordId);
  // بطاقة فُعّلت بكلمة سر كتبها الزبون ولم يحفظها الهاتف بعد (أو تغيّر سرّها): تُكتب مرة واحدة.
  const [askPassword, setAskPassword] = useState(() => !readCardSecret());
  const pin = useRef<OfflinePin | null>(null);
  const canFingerprint = passkeys && fingerprint !== false;
  const mode: "fingerprint" | "direct" = choice ?? (canFingerprint ? "fingerprint" : "direct");
  useEffect(() => {
    if (!passkeys) return;
    let stop = false;
    const ask = (window.PublicKeyCredential as unknown as { isUserVerifyingPlatformAuthenticatorAvailable?: () => Promise<boolean> }).isUserVerifyingPlatformAuthenticatorAvailable;
    if (typeof ask !== "function") return;
    void ask.call(window.PublicKeyCredential).then((available) => { if (!stop) setFingerprint(available); }).catch(() => undefined);
    return () => { stop = true; };
  }, [passkeys]);
  useCardApp(
    view.kind === "card" ? view.issued.card : view.kind === "form" ? view.context.card : undefined,
    view.kind === "card" ? view.issued.business : null,
    view.kind === "card" ? view.issued.icon : null,
  );

  function show(issued: Issued) {
    if (issued.ticket) saveTicket(issued.ticket);
    setView({ kind: "card", issued });
    if (issued.passwordId) {
      saveCardPasswordId(issued.passwordId);
      setPasswordId(issued.passwordId);
    } else if (issued.passkey && !issued.offline) {
      // بطاقة بالبصمة: لا يبقى معرّف بطاقة قديمة بكلمة سر يحجب زر البصمة في الزيارة التالية.
      saveCardPasswordId(null);
      saveCardSecret("");
      setPasswordId("");
    }
    if (issued.passkey && issued.offlineKey && issued.card?.number) {
      unreachable.current = false;
      saveOfflineCard({ key: issued.offlineKey, card: issued.card, business: issued.business, icon: issued.icon, credential: issued.passwordId ? null : credential.current, pin: pin.current });
      void cacheCardShell();
    }
    // العنوان بلا رمز: ما يُثبَّت على الشاشة الرئيسية هو صفحة «بطاقتي» لا رمز المحل.
    if (issued.passkey && token) window.history.replaceState(null, "", "/membership/card");
  }

  /** «ادخل إلى بطاقتي» بلا بصمة: تُنشأ البطاقة بسر يولّده الهاتف ويحفظه، وتُسلَّم للبائع، ثم تفتح وحدها من هذا الهاتف. */
  async function activateDirect() {
    setBusy(true);
    setError("");
    try {
      const secret = newCardSecret();
      pin.current = await makeOfflinePin(secret);
      const result = await post<Issued>(`${resource}/password`, { ticket: readTicket(), ...(stamp ? { stamp } : {}), password: secret });
      if (!result.ok || !result.body.card) return result.body.message || "تعذر إنشاء البطاقة الآن. حاول بعد قليل.";
      saveCardSecret(secret);
      setAskPassword(false);
      show(result.body);
      return "";
    } catch {
      return "تعذر الاتصال. تحقق من الإنترنت ثم حاول مجدداً.";
    } finally {
      setBusy(false);
    }
  }

  /**
   * فتح بطاقة بلا بصمة: معرّفها المحفوظ في الهاتف وسرّها المحفوظ (يفتح وحده)، أو كلمة سر كتبها الزبون قديماً فتُحفظ بعد
   * أول فتح ناجح ولا تُطلب ثانية. بلا إنترنت يتحقق الهاتف منها بنفسه.
   */
  async function openPassword(typed = "") {
    const password = typed || readCardSecret();
    if (password.length < passwordMin) {
      setAskPassword(true);
      setError(`اكتب كلمة السر (${passwordMin} خانات على الأقل).`);
      return;
    }
    setBusy(true);
    setError("");
    const remember = () => {
      saveCardSecret(password);
      setAskPassword(false);
      setPassword("");
    };
    const offline = async () => {
      const saved = readOfflineCard();
      if (!saved?.pin) {
        setError("يجب الاتصال بالإنترنت لإعادة تفعيل بطاقة عضويتك. اتصل بالإنترنت ثم افتح البطاقة بكلمة السر مرة واحدة، وبعدها تعمل بلا إنترنت.");
        return;
      }
      if (!await checkOfflinePin(saved, password)) {
        setAskPassword(true);
        setError("كلمة السر غير صحيحة.");
        return;
      }
      const code = await offlineCode(saved.card.number, saved.key, Date.now()).catch(() => "");
      if (!code) {
        setError("تعذر توليد الرمز بلا إنترنت. اتصل بالإنترنت ثم افتح بطاقتك.");
        return;
      }
      remember();
      setView({ kind: "card", issued: { passkey: true, card: saved.card, business: saved.business, icon: saved.icon, code, seconds: offlineCodeSeconds, offline: saved.key } });
    };
    try {
      if (navigator.onLine === false) {
        await offline();
        return;
      }
      let result: Awaited<ReturnType<typeof post<Issued>>>;
      try {
        result = await post<Issued>("/api/membership/my-card/password", { id: passwordId, password, ...(token ? { token, stamp } : {}) }, 8000);
      } catch {
        await offline();
        return;
      }
      if (!result.ok || !result.body.card) {
        if (result.body.code === "MEMBERSHIP_PASSWORD_WRONG") setAskPassword(true);
        setError(result.body.message || "تعذر فتح البطاقة الآن. حاول بعد قليل.");
        return;
      }
      pin.current = await makeOfflinePin(password);
      remember();
      show(result.body);
    } finally {
      setBusy(false);
    }
  }

  /** «ادخل إلى بطاقتي» (المالك، 22 ديسمبر 2026: دخول مباشر بلا اسم ولا جوال): يسجّل مفتاح البصمة وينشئ البطاقة ويسلّمها للبائع. */
  async function activate(context: Context) {
    setBusy(true);
    setError("");
    try {
      const options = await post<{ state?: string; publicKey?: Parameters<typeof createPasskey>[0]; message?: string }>(`${resource}/passkey/options`, { ticket: readTicket(), ...(stamp ? { stamp } : {}), ...(another.current ? { another: true } : {}) });
      if (!options.ok || !options.body.publicKey || !options.body.state) return options.body.message || "تعذر إنشاء البطاقة الآن. حاول بعد قليل.";
      let created: Awaited<ReturnType<typeof createPasskey>>;
      let failure: unknown = null;
      try {
        created = await createPasskey(options.body.publicKey);
      } catch (caught) {
        created = null;
        failure = caught;
      }
      if (!created) {
        passkeyFailure(failure, "create");
        if (failure instanceof Error && failure.name === "InvalidStateError") {
          // زبون عائد: بطاقته على هذا الهاتف وإن ضاع ما حفظته الصفحة (iPhone). تُفتح هي وتصل البائع.
          setView({ kind: "open", context });
          void open(true);
          return "";
        }
        // البصمة معطلة أو رفضها الهاتف: يدخل بدونها بلمسة، ويبقى الرجوع إلى البصمة متاحاً.
        setChoice("direct");
        return "لم تكتمل البصمة على هذا الهاتف. اضغط الزر لتدخل بدونها.";
      }
      credential.current = created.id;
      const result = await post<Issued>(`${resource}/passkey`, { ...created, state: options.body.state });
      if (!result.ok || !result.body.card) return result.body.message || "تعذر إنشاء البطاقة الآن. حاول بعد قليل.";
      show(result.body);
      return "";
    } catch {
      return "تعذر الاتصال. تحقق من الإنترنت ثم حاول مجدداً.";
    } finally {
      setBusy(false);
    }
  }

  /** فتح البطاقة من الأيقونة المثبتة: بصمة صاحبها فقط، ثم يظهر الرمز المتغير. */
  /** بلا إنترنت: بصمة صاحب الهاتف ثم رمز يولّده الهاتف من البطاقة المحفوظة فيه. */
  async function openOffline(quiet: boolean) {
    const saved = readOfflineCard();
    if (!saved) {
      // لا بطاقة محفوظة في هذا الهاتف (لم تُفتح بعد التحديث، أو مُسحت بيانات التصفح).
      setError("يجب الاتصال بالإنترنت لإعادة تفعيل بطاقة عضويتك. اتصل بالإنترنت ثم افتح البطاقة ببصمتك مرة واحدة، وبعدها تعمل بلا إنترنت.");
      return;
    }
    if (!await confirmOwner(saved)) {
      if (!quiet) setError("لم تكتمل البصمة. اضغط الزر وحاول مرة أخرى.");
      return;
    }
    const code = await offlineCode(saved.card.number, saved.key, Date.now()).catch(() => "");
    if (!code) {
      setError("تعذر توليد الرمز بلا إنترنت. اتصل بالإنترنت ثم افتح بطاقتك.");
      return;
    }
    setError("");
    setView({ kind: "card", issued: { passkey: true, card: saved.card, business: saved.business, icon: saved.icon, code, seconds: offlineCodeSeconds, offline: saved.key } });
  }

  async function open(quiet = false) {
    setBusy(true);
    if (!quiet) setError("");
    try {
      if (navigator.onLine === false || unreachable.current) {
        // الضغطة الثانية بعد تعذر الاتصال: نجرب الموقع سريعاً إن قال الهاتف إنه متصل، وإلا فالبطاقة المحفوظة.
        const back = navigator.onLine !== false && await fetch("/api/membership/my-card/options", { method: "POST", credentials: "same-origin", headers: { "Content-Type": "application/json" }, body: "{}", signal: AbortSignal.timeout(2500) }).then((response) => response.ok, () => false);
        if (!back) {
          await openOffline(quiet);
          return;
        }
        unreachable.current = false;
      }
      let options: Awaited<ReturnType<typeof post<{ state?: string; publicKey?: Parameters<typeof readPasskey>[0] }>>>;
      try {
        options = await post<{ state?: string; publicKey?: Parameters<typeof readPasskey>[0] }>("/api/membership/my-card/options", {}, 6000);
      } catch {
        unreachable.current = true;
        await openOffline(quiet);
        return;
      }
      if (!options.ok || !options.body.publicKey || !options.body.state) throw new Error("options");
      let read: Awaited<ReturnType<typeof readPasskey>>;
      let failure: unknown = null;
      try {
        read = await readPasskey(options.body.publicKey);
      } catch (caught) {
        read = null;
        failure = caught;
      }
      if (!read) {
        // الفتح التلقائي عند التحميل يُرفض عادة (يحتاج لمسة)، فلا يُسجَّل ولا تظهر له رسالة.
        if (!quiet) setError(passkeyFailure(failure, "open"));
        return;
      }
      credential.current = read.id;
      let result: Awaited<ReturnType<typeof post<Issued>>>;
      try {
        // فُتحت من رمز شاشة الزبون: الرمز وختمه يذهبان مع البصمة، فتصل البطاقة ذلك الكاشير ويدخل الزبون البيع تلقائياً.
        result = await post<Issued>("/api/membership/my-card/open", { ...read, state: options.body.state, ...(token ? { token, stamp } : {}) }, 8000);
      } catch {
        // انقطع الاتصال بعد البصمة: البصمة تمّت للتو، فتظهر البطاقة المحفوظة برمز يولّده الهاتف.
        unreachable.current = true;
        const saved = readOfflineCard();
        const code = saved ? await offlineCode(saved.card.number, saved.key, Date.now()).catch(() => "") : "";
        if (saved && code) setView({ kind: "card", issued: { passkey: true, card: saved.card, business: saved.business, icon: saved.icon, code, seconds: offlineCodeSeconds, offline: saved.key } });
        else setError("يجب الاتصال بالإنترنت لإعادة تفعيل بطاقة عضويتك. اتصل بالإنترنت ثم افتح البطاقة ببصمتك مرة واحدة، وبعدها تعمل بلا إنترنت.");
        return;
      }
      if (!result.ok || !result.body.card) {
        setError(result.body.message || "تعذر فتح البطاقة الآن. حاول بعد قليل.");
        return;
      }
      show(result.body);
    } catch {
      if (!quiet) setError("تعذر الاتصال. تحقق من الإنترنت ثم حاول مجدداً.");
    } finally {
      setBusy(false);
    }
  }

  useEffect(() => {
    const remember = (event: Event) => {
      event.preventDefault();
      setInstall(event as InstallPrompt);
    };
    const done = () => setInstalled(true);
    window.addEventListener("beforeinstallprompt", remember);
    window.addEventListener("appinstalled", done);
    return () => {
      window.removeEventListener("beforeinstallprompt", remember);
      window.removeEventListener("appinstalled", done);
    };
  }, []);

  useEffect(() => {
    if (started.current) return;
    started.current = true;
    document.title = "بطاقة العضوية";
    const opened = token ? null : takeOpened();
    if (opened) {
      show(opened);
      return;
    }
    if (!token) {
      // الأيقونة المثبتة: تُطلب البصمة فوراً إن سمح المتصفح، وإلا يضغط الزبون الزر.
      setView({ kind: "open" });
      if (readCardPasswordId()) {
        if (readCardSecret()) void openPassword();
      } else if (passkeys) void open(true);
      return;
    }
    const ticket = readTicket();
    void (async () => {
      const query = new URLSearchParams();
      if (ticket) query.set("ticket", ticket);
      if (stamp) query.set("s", stamp);
      const response = await fetch(`${resource}${query.toString() ? `?${query.toString()}` : ""}`, { credentials: "same-origin" });
      const context = await response.json().catch(() => ({})) as Context;
      if (!response.ok) {
        setView({ kind: "error", text: context.message || "الرمز غير معروف. امسح الرمز الظاهر على شاشة المحل مرة أخرى." });
        return;
      }
      if (context.kind === "Expired") {
        setView({ kind: "error", text: context.stale
          ? "هذا الرمز قديم. امسح الرمز الظاهر الآن على الشاشة."
          : "انتهت صلاحية الرمز. اطلب من البائع رمزاً جديداً." });
        return;
      }
      // لهذا الهاتف بطاقة مفعّلة بالبصمة: يبصم فتُفتح بطاقته نفسها وتصل الكاشير، بلا تسجيل جديد.
      // رمز التسجيل من شاشة إضافة الزبون أو تعديله يُنشئ بطاقة تُربط بذلك الزبون، فلا يُختصر.
      if ((passkeys || readCardPasswordId()) && context.kind !== "Enrollment" && readOfflineCard()) {
        setView({ kind: "open", context });
        if (!readCardPasswordId()) void open(true);
        else if (readCardSecret()) void openPassword();
        return;
      }
      if (context.kind === "Used" && passkeys) {
        // قد يكون صاحب البطاقة نفسه عاد من هاتف لم يحفظ الصفحة: يفتح بطاقته ببصمته.
        setView({ kind: "open", context });
        return;
      }
      if (context.kind === "Used") {
        setView({ kind: "error", text: "أُنشئت بطاقة هذا الزبون من هذا الرمز. لبطاقة أخرى اطلب من البائع إدخال رقمك من جديد." });
        return;
      }
      setView({ kind: "form", context });
    })().catch(() => setView({ kind: "error", text: "تعذر الاتصال. تحقق من الإنترنت ثم حاول مجدداً." }));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [resource]);

  async function submit(event: FormEvent) {
    event.preventDefault();
    if (busy) return;
    const failure = mode === "fingerprint" ? await activate(view.kind === "form" ? view.context : {}) : await activateDirect();
    if (failure) setError(failure);
  }

  const back = fromApp ? (
    <div className="mp-actions"><button type="button" className="mcp-back" onClick={() => { try { sessionStorage.removeItem(fromAppKey); } catch { /* بلا تخزين */ } window.location.assign("/"); }}>العودة إلى التطبيق</button></div>
  ) : android ? (
    <div className="mp-actions">
      {hasApp ? (
        <button type="button" className="mcp-back" onClick={() => window.location.assign("/")}>العودة إلى التطبيق</button>
      ) : (
        <>
          {view.kind === "card" ? null : <button type="button" className="mcp-back" onClick={() => window.location.assign(androidScanPath)}>مسح رمز شاشة المحل</button>}
          <button type="button" className="mcp-switch mcp-staff" onClick={() => window.location.assign(androidStaffPath)}>دخول الموظفين</button>
        </>
      )}
    </div>
  ) : null;

  if (view.kind === "loading") {
    return <MembershipPhoneShell tone="wait" title="جارٍ تجهيز بطاقتك…"><p className="mp-text">لحظات قليلة.</p></MembershipPhoneShell>;
  }
  if (view.kind === "error") {
    return (
      <MembershipPhoneShell tone="error" title="تعذّر الإكمال">
        <p className="mp-text">{view.text}</p>
        <div className="mp-actions"><button type="button" className="mp-button" onClick={() => window.location.reload()}>إعادة المحاولة</button></div>
        {back}
      </MembershipPhoneShell>
    );
  }
  if (view.kind === "open") {
    return (
      <MembershipPhoneShell tone="welcome" title="بطاقة عضويتي">
        {passwordId ? (
          <form className="mcp-form" onSubmit={(event) => { event.preventDefault(); if (!busy) void openPassword(askPassword ? password : ""); }}>
            <p className="mp-text">{askPassword ? "اكتب كلمة سر بطاقتك مرة واحدة، وبعدها تفتح من هذا الهاتف بلا كلمة سر." : "افتح بطاقتك وأظهر رمزها للبائع."}</p>
            {askPassword ? (
              <label>
                <span>كلمة السر</span>
                <input aria-label="كلمة السر" type="password" autoComplete="current-password" enterKeyHint="go" maxLength={64} value={password} onChange={(event) => setPassword(event.target.value)} />
              </label>
            ) : null}
            {error ? <p className="mcp-error" role="alert">{error}</p> : null}
            <button type="submit" className="mp-button" disabled={busy}>{busy ? "جارٍ الفتح…" : "افتح بطاقتي"}</button>
            {view.context && view.context.kind !== "Used" ? (
              <button type="button" className="mcp-back" disabled={busy} onClick={() => { setError(""); setPassword(""); another.current = true; setView({ kind: "form", context: view.context! }); }}>ليست لي بطاقة على هذا الهاتف: تفعيل بطاقة جديدة</button>
            ) : null}
          </form>
        ) : passkeys ? (
          <>
            <p className="mp-text">المس البصمة لتظهر بطاقتك ورمزها، ثم أظهر الرمز للبائع.</p>
            {error ? <p className="mcp-error" role="alert">{error}</p> : null}
            <div className="mp-actions"><button type="button" className="mp-button" disabled={busy} onClick={() => void open()}>{busy ? "جارٍ الفتح…" : "افتح بطاقتي بالبصمة"}</button></div>
            {view.context && view.context.kind !== "Used" ? (
              <div className="mp-actions"><button type="button" className="mcp-back" disabled={busy} onClick={() => { setError(""); another.current = true; setView({ kind: "form", context: view.context! }); }}>ليست لي بطاقة على هذا الهاتف: تفعيل بطاقة جديدة</button></div>
            ) : null}
          </>
        ) : (
          <p className="mp-text">امسح رمز العضوية على شاشة المحل لتفعيل بطاقتك.</p>
        )}
        {fromApp ? <p className="mcp-hint">لا بطاقة لك بعد؟ امسح رمز العضوية الظاهر على شاشة المحل بكاميرا جوالك وفعّلها بالبصمة مرة واحدة.</p> : null}
        {back}
      </MembershipPhoneShell>
    );
  }
  if (view.kind === "form") {
    const shop = view.context.shopName?.trim();
    const known = Boolean(view.context.customerName);
    const preview = view.context.card;
    return (
      <MembershipPhoneShell tone="welcome" title={known ? "بطاقة عضويتك" : "بطاقة عضويتك المجانية"} shop={!known && shop ? { name: shop } : null} shopLabel="عضوية">
        {known && preview ? <MembershipCardFace card={preview} /> : null}
        <p className="mp-text">{mode === "fingerprint"
          ? "اضغط الزر وأكّد ببصمتك أو وجهك، فتظهر بطاقتك فوراً."
          : "اضغط الزر فتظهر بطاقتك فوراً."}</p>
        <form className="mcp-form" onSubmit={(event) => void submit(event)}>
          {error ? <p className="mcp-error" role="alert">{error}</p> : null}
          <button type="submit" className="mp-button" disabled={busy}>
            {busy ? "جارٍ الدخول…" : "ادخل إلى بطاقتي"}
          </button>
          {passwordId
            ? <button type="button" className="mcp-back" disabled={busy} onClick={() => { setError(""); setPassword(""); setView({ kind: "open", context: view.context }); if (readCardSecret()) void openPassword(); }}>عندي بطاقة من قبل</button>
            : passkeys ? <button type="button" className="mcp-back" disabled={busy} onClick={() => { setError(""); setView({ kind: "open", context: view.context }); void open(); }}>عندي بطاقة من قبل</button> : null}
          {mode === "fingerprint"
            ? <button type="button" className="mcp-switch" disabled={busy} onClick={() => { setError(""); setChoice("direct"); }}>البصمة لا تعمل؟ ادخل بدونها</button>
            : canFingerprint ? <button type="button" className="mcp-switch" disabled={busy} onClick={() => { setError(""); setChoice("fingerprint"); }}>الدخول بالبصمة</button> : null}
        </form>
      </MembershipPhoneShell>
    );
  }

  const { issued } = view;
  const card = issued.card!;
  const apple = isApplePhone();
  const live = Boolean(issued.passkey && issued.code && (issued.session || issued.offline));
  // «مسح الرمز» يحتاج جلسة مفتوحة بالبصمة وإنترنت (البطاقة المفتوحة بلا إنترنت يمسحها البائع).
  const canScan = live && Boolean(issued.session) && !issued.offline && cameraSupported();
  return (
    <MembershipPhoneShell tone="success" title={live ? "أظهر الرمز للبائع" : "بطاقتك جاهزة"}>
      {/* زر التثبيت أعلى الصفحة: يظهر بلا تمرير. المتصفح لا يفتح نافذة التثبيت إلا بلمسة من الزبون. */}
      {live && hasApp && !fromApp ? (
        <p className="mcp-in-app" role="status">تم تثبيت بطاقة العضوية في تطبيقك. افتح تطبيق VellPOS واضغط «العضوية» لتظهر بطاقتك.</p>
      ) : live && !installed && !fromApp ? (
        <>
          <button
            type="button"
            className="mcp-install"
            onClick={() => {
              if (install) void install.prompt().catch(() => undefined);
              else setSteps((value) => !value);
            }}
          >
            تثبيت العضوية على الشاشة الرئيسية
          </button>
          {steps && !install ? (
            <p className="mcp-steps">{apple
              ? "١. اضغط زر المشاركة أسفل المتصفح (مربع فيه سهم للأعلى). ٢. اختر «إضافة إلى الشاشة الرئيسية». ٣. اضغط «إضافة»."
              : "١. افتح قائمة المتصفح (⋮). ٢. اختر «إضافة إلى الشاشة الرئيسية» أو «تثبيت التطبيق». ٣. اضغط «تثبيت»."}</p>
          ) : null}
        </>
      ) : null}
      <MembershipCardFace card={card} live={live ? <LiveCode key={issued.offline ? "offline" : issued.session} issued={issued} onExpired={() => { setError(""); setView({ kind: "open" }); }} /> : undefined} />
      {!live ? <p className="mcp-hint">صوّر الشاشة أو احتفظ بهذه الصفحة، وأظهر الباركود للبائع في زيارتك القادمة.</p> : null}
      {canScan ? (
        <div className="mp-actions"><button type="button" className="mcp-scan-button" onClick={() => { setSent(false); setScanning(true); }}>مسح رمز شاشة المحل</button></div>
      ) : null}
      {scanning && issued.session ? (
        <DisplayScanner
          session={issued.session}
          onDelivered={() => { setScanning(false); setSent(true); }}
          onExpired={() => { setScanning(false); setError(""); setView({ kind: "open" }); }}
          onClose={() => setScanning(false)}
        />
      ) : null}
      {sent ? (
        <p className="mcp-hint mcp-sent" role="status">وصلت بطاقتك للبائع ✓</p>
      ) : issued.delivered ? (
        <p className="mcp-hint">{issued.kind === "Enrollment" ? "وصلت بطاقتك للبائع، وهو يربطها بحسابك الآن." : "وصلت بطاقتك للبائع الآن."}</p>
      ) : live && issued.delivered === false ? (
        <p className="mcp-hint">لم تصل بطاقتك للبائع تلقائياً. أظهر هذا الرمز للبائع ليمسحه، أو أعطه الرقم القصير.</p>
      ) : live && issued.offline ? (
        <p className="mcp-hint">بطاقتك تعمل بلا إنترنت. الرمز يتجدد كل دقيقة ولمسح واحد.</p>
      ) : live ? (
        <p className="mcp-hint">الرمز صالح دقيقة واحدة ولمسح واحد، فصورته لا تنفع أحداً.</p>
      ) : null}
      {back}
    </MembershipPhoneShell>
  );
}
