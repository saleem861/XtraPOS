import { useState } from "react";
import { Fingerprint } from "lucide-react";
import { portal } from "./api";
import { errorText, usePortal } from "./context";
import { OtpForm } from "./OtpForm";
import { askPasskey, passkeysSupported } from "./passkeys";

export function GoogleMark() {
  return (
    <svg viewBox="0 0 48 48" aria-hidden="true" width="22" height="22">
      <path fill="#EA4335" d="M24 9.5c3.5 0 6.7 1.2 9.2 3.6l6.9-6.9C35.9 2.4 30.5 0 24 0 14.6 0 6.5 5.4 2.6 13.2l8 6.2C12.4 13.7 17.7 9.5 24 9.5z" />
      <path fill="#4285F4" d="M46.5 24.6c0-1.6-.2-3.1-.4-4.6H24v9h12.7c-.6 3-2.3 5.5-4.8 7.2l7.7 6c4.5-4.2 6.9-10.3 6.9-17.6z" />
      <path fill="#FBBC05" d="M10.5 28.6c-.5-1.5-.8-3-.8-4.6s.3-3.1.8-4.6l-8-6.2C.9 16.5 0 20.1 0 24s.9 7.5 2.6 10.8l7.9-6.2z" />
      <path fill="#34A853" d="M24 48c6.5 0 11.9-2.1 15.9-5.8l-7.7-6c-2.1 1.5-4.9 2.3-8.2 2.3-6.3 0-11.6-4.2-13.5-9.9l-8 6.2C6.5 42.6 14.6 48 24 48z" />
    </svg>
  );
}

export function AppleMark() {
  return (
    <svg viewBox="0 0 24 24" aria-hidden="true" width="22" height="22" fill="currentColor">
      <path d="M17.05 20.28c-.98.95-2.05.8-3.08.35-1.09-.46-2.09-.48-3.24 0-1.44.62-2.2.44-3.06-.35C2.79 15.25 3.51 7.59 9.05 7.31c1.35.07 2.29.74 3.08.8 1.18-.24 2.31-.93 3.57-.84 1.51.12 2.65.72 3.4 1.8-3.12 1.87-2.38 5.98.48 7.13-.57 1.5-1.31 2.99-2.54 4.09zM12.03 7.25c-.15-2.23 1.66-4.07 3.74-4.25.29 2.58-2.34 4.5-3.74 4.25z" />
    </svg>
  );
}

export const providerName = (provider: string) => (provider.toLowerCase() === "apple" ? "Apple" : "Google");

export function ProviderButtons({ purpose, only }: { purpose: "login" | "stepup"; only?: string[] }) {
  const { t, config } = usePortal();
  return (only ?? config.providers).map((provider) => (
    <a key={provider} className={`pt-provider ${provider.toLowerCase() === "apple" ? "pt-apple" : ""}`} href={`/api/account/oauth/${provider.toLowerCase()}/start?purpose=${purpose}`}>
      {provider.toLowerCase() === "apple" ? <AppleMark /> : <GoogleMark />}
      {t(`المتابعة بحساب ${providerName(provider)}`, `Continue with ${providerName(provider)}`)}
    </a>
  ));
}

export function PasskeyButton({ onDone, onError }: { onDone: () => void; onError: (text: string) => void }) {
  const { t } = usePortal();
  const [pending, setPending] = useState(false);
  if (!passkeysSupported()) return null;

  async function run() {
    setPending(true);
    onError("");
    try {
      const options = await portal.passkeyLoginOptions();
      await portal.passkeyLogin(await askPasskey(options));
      onDone();
    } catch (problem) {
      // إلغاء نافذة البصمة ليس خطأً.
      if (!(problem instanceof DOMException)) onError(errorText(problem));
      setPending(false);
    }
  }

  return (
    <button type="button" className="ghost-button pt-wide" disabled={pending} onClick={() => void run()}>
      <Fingerprint aria-hidden="true" />{t("الدخول بالبصمة أو الوجه", "Use fingerprint or face")}
    </button>
  );
}

export function SignIn({ subscribing, notice, onDone, onBack }: { subscribing: boolean; notice: string; onDone: () => void; onBack: () => void }) {
  const { t, config } = usePortal();
  const [error, setError] = useState(notice);
  const [waiting, setWaiting] = useState(false);
  const hasOther = config.providers.length > 0 || passkeysSupported();
  return (
    <section className="pt-card pt-narrow">
      <h1>{subscribing ? t("اشترك في VellPOS", "Subscribe to VellPOS") : t("الدخول إلى حسابك", "Sign in to your account")}</h1>
      <p className="pt-muted pt-center">{t("بلا كلمة مرور. اختر الأسهل لك.", "No password. Pick what is easiest for you.")}</p>
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {config.otpChannels.length ? <OtpForm purpose="Login" onDone={onDone} onWaiting={setWaiting} /> : null}
      {config.otpChannels.length && hasOther && !waiting ? <div className="pt-or"><span>{t("أو", "or")}</span></div> : null}
      {!waiting ? (
        <div className="pt-stack">
          <ProviderButtons purpose="login" />
          {!subscribing ? <PasskeyButton onDone={onDone} onError={setError} /> : null}
        </div>
      ) : null}
      <button type="button" className="pt-link" onClick={onBack}>{t("رجوع", "Back")}</button>
    </section>
  );
}
