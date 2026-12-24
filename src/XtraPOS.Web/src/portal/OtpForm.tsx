import { useEffect, useRef, useState } from "react";
import { MessageCircle, Smartphone } from "lucide-react";
import { portal, PortalError, type OtpTicket } from "./api";
import { errorText, usePortal } from "./context";

const digitsOnly = (value: string) =>
  value.replace(/[٠-٩]/g, (digit) => String("٠١٢٣٤٥٦٧٨٩".indexOf(digit))).replace(/[۰-۹]/g, (digit) => String("۰۱۲۳۴۵۶۷۸۹".indexOf(digit))).replace(/\D/g, "").slice(0, 6);

/** رقم الهاتف ثم الرمز. purpose=StepUp يرسل إلى رقم الحساب نفسه بلا سؤال عنه. */
export function OtpForm({ purpose, onDone, onWaiting }: { purpose: "Login" | "StepUp" | "ChangePhone"; onDone: () => void; onWaiting?: (waiting: boolean) => void }) {
  const { t, config } = usePortal();
  const [phone, setPhone] = useState("");
  const [country, setCountry] = useState("");
  const [ticket, setTicket] = useState<OtpTicket | null>(null);
  const [code, setCode] = useState("");
  const [wait, setWait] = useState(0);
  const [pending, setPending] = useState(false);
  const [error, setError] = useState("");
  const codeInput = useRef<HTMLInputElement>(null);
  const whatsapp = config.otpChannels.includes("whatsapp");
  const sms = config.otpChannels.includes("sms");

  useEffect(() => {
    if (wait <= 0) return;
    const timer = setTimeout(() => setWait((value) => value - 1), 1000);
    return () => clearTimeout(timer);
  }, [wait]);

  useEffect(() => {
    if (ticket) codeInput.current?.focus();
  }, [ticket]);

  async function sendCode(channel: string) {
    if (pending) return;
    if (purpose !== "StepUp" && phone.replace(/\D/g, "").length < 7 && !/[٠-٩]{7}/.test(phone)) {
      setError(t("اكتب رقم هاتفك.", "Enter your phone number."));
      return;
    }
    setPending(true);
    setError("");
    try {
      const next = await portal.sendCode({ purpose, phone: phone || undefined, country: country || undefined, channel });
      setTicket(next);
      onWaiting?.(true);
      setCode("");
      setWait(next.resendAfterSeconds);
    } catch (problem) {
      if (problem instanceof PortalError && problem.code === "WAIT_RESEND") setWait(Number(problem.data.retryAfter ?? 60));
      setError(errorText(problem));
    } finally {
      setPending(false);
    }
  }

  async function verify(value: string) {
    if (pending || !ticket || value.length !== 6) return;
    setPending(true);
    setError("");
    try {
      await portal.verifyCode({ purpose, challengeId: ticket.challengeId, code: value });
      onDone();
    } catch (problem) {
      setCode("");
      setError(errorText(problem));
      setPending(false);
      setTimeout(() => codeInput.current?.focus(), 0);
    }
  }

  const errorLine = error ? <p className="form-error" role="alert">{error}</p> : null;

  if (ticket) {
    return (
      <div className="pt-stack">
        <p className="pt-center">
          {ticket.channel === "sms" ? t("أرسلنا رمزاً برسالة نصية إلى", "We sent a text message code to") : t("أرسلنا رمزاً عبر واتساب إلى", "We sent a WhatsApp code to")}{" "}
          <bdi dir="ltr" className="pt-strong">{ticket.phone}</bdi>
        </p>
        <label className="field">
          <span>{t("الرمز من 6 أرقام", "6-digit code")}</span>
          <input
            ref={codeInput}
            className="pt-code"
            dir="ltr"
            inputMode="numeric"
            autoComplete="one-time-code"
            value={code}
            disabled={pending}
            onChange={(event) => {
              const value = digitsOnly(event.target.value);
              setCode(value);
              if (value.length === 6) void verify(value);
            }}
          />
        </label>
        {errorLine}
        <button type="button" className="primary-button pt-wide" disabled={pending || code.length !== 6} onClick={() => void verify(code)}>
          {pending ? t("جارٍ التحقق…", "Checking…") : t("متابعة", "Continue")}
        </button>
        <div className="pt-row">
          {whatsapp ? (
            <button type="button" className="ghost-button" disabled={pending || wait > 0} onClick={() => void sendCode("whatsapp")}>
              {t("رمز جديد بواتساب", "New WhatsApp code")}{wait > 0 ? ` (${wait})` : ""}
            </button>
          ) : null}
          {sms ? (
            <button type="button" className="ghost-button" disabled={pending || wait > 0} onClick={() => void sendCode("sms")}>
              {t("رمز برسالة نصية", "Code by text message")}{wait > 0 ? ` (${wait})` : ""}
            </button>
          ) : null}
        </div>
        {purpose !== "StepUp" ? (
          <button type="button" className="pt-link" onClick={() => { setTicket(null); setError(""); onWaiting?.(false); }}>{t("تغيير الرقم", "Change the number")}</button>
        ) : null}
      </div>
    );
  }

  return (
    <div className="pt-stack">
      {purpose !== "StepUp" ? (
        <div className="pt-phone">
          <label className="field">
            <span>{purpose === "ChangePhone" ? t("الرقم الجديد", "New number") : t("رقم الهاتف", "Phone number")}</span>
            <input
              dir="ltr"
              type="tel"
              autoComplete="tel"
              placeholder="0599 123 456"
              value={phone}
              onChange={(event) => setPhone(event.target.value)}
              onKeyDown={(event) => {
                if (event.key !== "Enter") return;
                event.preventDefault();
                void sendCode(whatsapp ? "whatsapp" : "sms");
              }}
            />
          </label>
          <label className="field">
            <span>{t("الدولة", "Country")}</span>
            <select value={country} onChange={(event) => setCountry(event.target.value)}>
              <option value="">{t("تلقائي", "Automatic")}</option>
              <option value="962">{t("الأردن 962", "Jordan 962")}</option>
            </select>
          </label>
        </div>
      ) : null}
      {errorLine}
      {whatsapp ? (
        <button type="button" className="primary-button pt-wide pt-main" disabled={pending || wait > 0} onClick={() => void sendCode("whatsapp")}>
          <MessageCircle aria-hidden="true" />{pending ? t("جارٍ الإرسال…", "Sending…") : t("أرسل الرمز على واتساب", "Send the code on WhatsApp")}
        </button>
      ) : null}
      {sms ? (
        <button type="button" className={`${whatsapp ? "ghost-button" : "primary-button"} pt-wide`} disabled={pending || wait > 0} onClick={() => void sendCode("sms")}>
          <Smartphone aria-hidden="true" />{t("أرسل الرمز برسالة نصية", "Send the code by text message")}
        </button>
      ) : null}
    </div>
  );
}
