import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { FileText, Languages, LayoutGrid, Settings } from "lucide-react";
import { portal, PortalError, setApiLanguage, type Language, type Me, type PortalConfig, type Subscription } from "./api";
import { AccountSettings } from "./AccountSettings";
import { Cancelled, Dialog, errorText, PortalContext, usePortal, type PortalContextValue } from "./context";
import { Devices, Home, Invoices, OrderPage, Support, type HomeAction } from "./Home";
import { OtpForm } from "./OtpForm";
import { PasskeyButton, ProviderButtons, SignIn } from "./SignIn";
import { Subscribe, type SalesLink } from "./Subscribe";
import "./portal.css";

type View =
  | { page: "home" | "invoices" | "settings" | "new" }
  | { page: "renew" | "upgrade" | "devices"; subscription: Subscription }
  | { page: "order"; orderId: string };

const languageKey = "vellpos.portal-language";
const pendingKey = "vellpos.portal-pending";

/** ما جاء العميل من أجله؛ يبقى أثناء الخروج إلى Google أو Apple والعودة. */
interface Pending {
  subscribe?: boolean;
  offer?: string;
  claim?: string;
  order?: string;
}

function readPending(): Pending {
  let saved: Pending;
  try {
    saved = JSON.parse(sessionStorage.getItem(pendingKey) ?? "{}") as Pending;
  } catch {
    saved = {};
  }
  const query = new URLSearchParams(window.location.search);
  const hash = new URLSearchParams(window.location.hash.slice(1));
  if (query.has("subscribe")) saved.subscribe = true;
  if (query.get("offer")) saved = { ...saved, offer: query.get("offer")!, subscribe: true };
  if (query.get("order")) saved.order = query.get("order")!;
  if (hash.get("claim")) saved.claim = hash.get("claim")!;
  sessionStorage.setItem(pendingKey, JSON.stringify(saved));
  return saved;
}

function forget(...names: Array<keyof Pending>) {
  try {
    const saved = JSON.parse(sessionStorage.getItem(pendingKey) ?? "{}") as Pending;
    for (const name of names) delete saved[name];
    sessionStorage.setItem(pendingKey, JSON.stringify(saved));
  } catch {
    sessionStorage.removeItem(pendingKey);
  }
}

/** رمز خطأ عاد من Google أو Apple في العنوان. النص يُختار هنا، ولا يُعرض شيء من العنوان نفسه. */
function returnedError(code: string | null, t: (ar: string, en: string) => string): string {
  switch (code) {
    case null: return "";
    case "IDENTITY_TAKEN": return t("هذه الوسيلة مربوطة بحساب آخر.", "This sign-in method belongs to another account.");
    case "IDENTITY_EXISTS": return t("حسابك مربوط بوسيلة من هذا النوع.", "Your account already has a method of this kind.");
    case "ACCOUNT_STOPPED": return t("هذا الحساب موقوف. تواصل مع الدعم.", "This account is stopped. Please contact support.");
    case "VERIFY_AGAIN": return t("أكّد هويتك ثم أعد المحاولة.", "Confirm it's you, then try again.");
    default: return t("لم يكتمل الدخول. أعد المحاولة أو استعمل رقم الهاتف.", "Sign-in was not completed. Try again or use your phone number.");
  }
}

function readLanguage(): Language {
  try {
    return localStorage.getItem(languageKey) === "en" ? "en" : "ar";
  } catch {
    return "ar";
  }
}

export function PortalApp() {
  const [language, setLanguage] = useState<Language>(() => {
    const saved = readLanguage();
    setApiLanguage(saved);
    return saved;
  });
  const [config, setConfig] = useState<PortalConfig | null>(null);
  const [me, setMe] = useState<Me | null>(null);
  const [loaded, setLoaded] = useState(false);
  const [error, setError] = useState("");
  const [notice, setNotice] = useState("");
  const [gate, setGate] = useState<"welcome" | "signin">("welcome");
  const [pending, setPending] = useState<Pending>(readPending);
  const [link, setLink] = useState<SalesLink | null>(null);
  const [view, setView] = useState<View>({ page: "home" });
  const [confirming, setConfirming] = useState<{ done: () => void; cancel: () => void } | null>(null);
  const urlError = useRef(new URLSearchParams(window.location.search).get("error"));

  const t = useCallback((ar: string, en: string) => (language === "en" ? en : ar), [language]);

  useEffect(() => {
    const root = document.documentElement;
    const before = { lang: root.lang, dir: root.dir, title: document.title };
    root.lang = language;
    root.dir = language === "en" ? "ltr" : "rtl";
    document.title = language === "en" ? "VellPOS account" : "حساب VellPOS";
    return () => { root.lang = before.lang; root.dir = before.dir; document.title = before.title; };
  }, [language]);

  // زر رجوع المتصفح ينتقل بين صفحات الحساب بدل الخروج منه.
  const go = useCallback((next: View) => {
    setError("");
    setNotice("");
    setView(next);
    window.history.pushState({ portal: next }, "", "/account");
    window.scrollTo(0, 0);
  }, []);
  useEffect(() => {
    const back = (event: PopStateEvent) => setView((event.state as { portal?: View } | null)?.portal ?? { page: "home" });
    window.addEventListener("popstate", back);
    return () => window.removeEventListener("popstate", back);
  }, []);

  const loadMe = useCallback(async (): Promise<Me | null> => {
    try {
      const next = await portal.me();
      setMe(next);
      return next;
    } catch (problem) {
      if (problem instanceof PortalError && problem.status === 401) {
        setMe(null);
        return null;
      }
      throw problem;
    }
  }, []);

  /** بعد الدخول: نكمل ما جاء من أجله، وإلا فمن لا اشتراك له يبدأ الاشتراك مباشرة. */
  const enter = useCallback(async (wanted: Pending) => {
    if (wanted.claim) {
      forget("claim");
      setPending((value) => ({ ...value, claim: undefined }));
      try {
        const { companyName } = await portal.claim(wanted.claim);
        setNotice(t(`أُضيف اشتراك «${companyName}» إلى حسابك.`, `The subscription for “${companyName}” is now in your account.`));
      } catch (problem) {
        setError(errorText(problem));
      }
      setView({ page: "home" });
      return;
    }
    if (wanted.order) {
      forget("order", "subscribe", "offer");
      setPending({});
      setView({ page: "order", orderId: wanted.order });
      return;
    }
    if (wanted.subscribe) {
      setView({ page: "new" });
      return;
    }
    setView({ page: "home" });
  }, [t]);

  const start = useCallback(async () => {
    setError("");
    try {
      const settings = await portal.config();
      setConfig(settings);
      if (settings.enabled) {
        const wanted = readPending();
        window.history.replaceState(null, "", "/account");
        if (wanted.offer) {
          try {
            const offer = await portal.offer(wanted.offer);
            setLink({ ...offer, token: wanted.offer });
          } catch (problem) {
            forget("offer");
            setError(errorText(problem));
          }
        }
        const signedIn = await loadMe();
        const failed = urlError.current;
        urlError.current = null;
        if (signedIn) {
          await enter(wanted);
          if (failed) setError(returnedError(failed, t));
        } else if (failed || wanted.order || wanted.claim) {
          setNotice(failed ? returnedError(failed, t) : "");
          setGate("signin");
        }
      }
      setLoaded(true);
    } catch (problem) {
      setError(errorText(problem));
    }
  }, [enter, loadMe, t]);
  const started = useRef(false);
  useEffect(() => {
    if (started.current) return;
    started.current = true;
    void start();
  }, [start]);

  async function signedIn() {
    setNotice("");
    try {
      await loadMe();
      await enter(readPending());
    } catch (problem) {
      setError(errorText(problem));
    }
  }

  function signedOut() {
    forget("subscribe", "offer", "order", "claim");
    setPending({});
    setLink(null);
    setMe(null);
    setGate("welcome");
    setView({ page: "home" });
  }

  function changeLanguage() {
    const next = language === "en" ? "ar" : "en";
    try {
      localStorage.setItem(languageKey, next);
    } catch {
      // تخزين المتصفح مغلق: اللغة لهذه الزيارة فقط.
    }
    setApiLanguage(next);
    setLanguage(next);
    // لغة الرسائل المرسلة إليه تتبع لغة الواجهة.
    if (me) void portal.saveMe({ email: me.profile.email, notifyChannel: me.profile.notifyChannel, language: next }).catch(() => undefined);
  }

  const guard = useCallback(async <T,>(action: () => Promise<T>): Promise<T> => {
    try {
      return await action();
    } catch (problem) {
      if (!(problem instanceof PortalError)) throw problem;
      if (problem.status === 401) {
        setMe(null);
        setGate("signin");
        throw problem;
      }
      if (problem.code !== "VERIFY_AGAIN") throw problem;
      await new Promise<void>((resolve, reject) => setConfirming({ done: resolve, cancel: () => reject(new Cancelled()) }));
      return action();
    }
  }, []);

  const context = useMemo<PortalContextValue | null>(() => (config ? {
    language, config, me, t, guard, refreshMe: async () => { await loadMe(); },
  } : null), [config, guard, language, loadMe, me, t]);

  function act(action: HomeAction) {
    if (action.kind === "new") go({ page: "new" });
    else if (action.kind === "order") go({ page: "order", orderId: action.orderId });
    else go({ page: action.kind, subscription: action.subscription });
  }

  const home = () => go({ page: "home" });
  const tabs: Array<["home" | "invoices" | "settings", string, typeof LayoutGrid]> = [
    ["home", t("اشتراكي", "Subscription"), LayoutGrid],
    ["invoices", t("الفواتير", "Invoices"), FileText],
    ["settings", t("الإعدادات", "Settings"), Settings],
  ];

  return (
    <div className="pt-page">
      <header className="pt-bar">
        <strong dir="ltr">VellPOS</strong>
        {me ? (
          <nav aria-label={t("الحساب", "Account")}>
            {tabs.map(([page, label, Icon]) => (
              <button key={page} type="button" aria-current={view.page === page ? "page" : undefined} onClick={() => go({ page })}><Icon aria-hidden="true" /><span>{label}</span></button>
            ))}
          </nav>
        ) : <span />}
        <button type="button" className="pt-lang" lang={language === "en" ? "ar" : "en"} onClick={changeLanguage}><Languages aria-hidden="true" />{language === "en" ? "العربية" : "English"}</button>
      </header>
      <main>
        {error && (me || !loaded) ? <p className="form-error" role="alert">{error}</p> : null}
        {!loaded || !context ? (
          error
            ? <button type="button" className="primary-button" onClick={() => void start()}>{t("إعادة المحاولة", "Try again")}</button>
            : <p className="pt-center" role="status">{t("جارٍ التحميل…", "Loading…")}</p>
        ) : (
          <PortalContext.Provider value={context}>
            {!context.config.enabled ? (
              <section className="pt-card pt-narrow">
                <h1>VellPOS</h1>
                <p className="form-notice">{t("الاشتراك الإلكتروني غير متاح بعد. تواصل معنا للاشتراك.", "Online subscription is not available yet. Please contact us.")}</p>
                <Support />
              </section>
            ) : !me ? (
              gate === "welcome" ? (
                <section className="pt-welcome">
                  <h1>{link ? t(`أهلاً «${link.companyName}»`, `Welcome, ${link.companyName}`) : t("نظام محلك يبدأ من هنا", "Your shop system starts here")}</h1>
                  <p>{t("سجّل، اختر الباقة، ادفع. الترخيص يصدر فوراً.", "Sign up, pick a plan, pay. Your license is issued right away.")}</p>
                  {error ? <p className="form-error" role="alert">{error}</p> : null}
                  <button type="button" className="primary-button" onClick={() => {
                    sessionStorage.setItem(pendingKey, JSON.stringify({ ...pending, subscribe: true }));
                    setPending((value) => ({ ...value, subscribe: true }));
                    setGate("signin");
                  }}>{t("اشترك الآن", "Subscribe now")}</button>
                  <button type="button" className="ghost-button" onClick={() => {
                    forget("subscribe");
                    setPending((value) => ({ ...value, subscribe: undefined }));
                    setGate("signin");
                  }}>{t("لدي حساب", "I have an account")}</button>
                  <Support />
                </section>
              ) : <SignIn subscribing={Boolean(pending.subscribe)} notice={notice} onDone={() => void signedIn()} onBack={() => setGate("welcome")} />
            ) : (
              <>
                {notice ? <p className="form-notice" role="status">{notice}</p> : null}
                {view.page === "home" ? <Home onAction={act} /> : null}
                {view.page === "invoices" ? <Invoices onOrder={(orderId) => go({ page: "order", orderId })} /> : null}
                {view.page === "settings" ? <AccountSettings onSignedOut={signedOut} /> : null}
                {view.page === "new" ? <Subscribe type="New" link={link} onBack={() => { forget("subscribe"); setPending((value) => ({ ...value, subscribe: undefined })); home(); }} /> : null}
                {view.page === "renew" ? <Subscribe type="Renewal" subscription={view.subscription} onBack={home} /> : null}
                {view.page === "upgrade" ? <Subscribe type="Upgrade" subscription={view.subscription} onBack={home} /> : null}
                {view.page === "devices" ? <Devices subscription={view.subscription} onBack={home} onUpgrade={() => go({ page: "upgrade", subscription: view.subscription })} /> : null}
                {view.page === "order" ? <OrderPage key={view.orderId} orderId={view.orderId} onHome={home} /> : null}
              </>
            )}
            {confirming ? (
              <ConfirmIdentity
                onDone={() => { confirming.done(); setConfirming(null); }}
                onClose={() => { confirming.cancel(); setConfirming(null); }}
              />
            ) : null}
          </PortalContext.Provider>
        )}
      </main>
    </div>
  );
}

function ConfirmIdentity({ onDone, onClose }: { onDone: () => void; onClose: () => void }) {
  const { t, me, config } = usePortal();
  const [error, setError] = useState("");
  const profile = me?.profile;
  const linked = config.providers.filter((provider) => profile?.identities.some((item) => item.provider.toLowerCase() === provider.toLowerCase()));
  return (
    <Dialog title={t("أكّد أنك أنت", "Confirm it's you")} onClose={onClose}>
      <p>{t("خطوة حماية قبل هذا التغيير.", "A security step before this change.")}</p>
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {profile?.passkeys ? <PasskeyButton onDone={onDone} onError={setError} /> : null}
      {profile?.phone && config.otpChannels.length ? <OtpForm purpose="StepUp" onDone={onDone} /> : null}
      {linked.length ? <ProviderButtons purpose="stepup" only={linked} /> : null}
    </Dialog>
  );
}
