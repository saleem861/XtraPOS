import { useEffect, useState } from "react";
import { portal, type Profile, type Subscription } from "./api";
import { Cancelled, Dialog, errorText, usePortal } from "./context";
import { OtpForm } from "./OtpForm";
import { createPasskey, passkeysSupported } from "./passkeys";
import { providerName } from "./SignIn";

export function AccountSettings({ onSignedOut }: { onSignedOut: () => void }) {
  const { t, me, config, guard, refreshMe, language } = usePortal();
  const profile = me!.profile;
  const [email, setEmail] = useState(profile.email ?? "");
  const [notifyChannel, setNotifyChannel] = useState<Profile["notifyChannel"]>(profile.notifyChannel);
  const [message, setMessage] = useState("");
  const [error, setError] = useState("");
  const [pending, setPending] = useState(false);
  const [changingPhone, setChangingPhone] = useState(false);
  const [subscriptions, setSubscriptions] = useState<Subscription[]>([]);
  const [transferring, setTransferring] = useState<Subscription | null>(null);
  const [transferUrl, setTransferUrl] = useState("");

  useEffect(() => {
    portal.subscriptions().then(setSubscriptions).catch(() => undefined);
  }, []);

  async function run(action: () => Promise<unknown>, done: string) {
    if (pending) return;
    setPending(true);
    setMessage("");
    setError("");
    try {
      await action();
      setMessage(done);
      await refreshMe();
    } catch (problem) {
      if (!(problem instanceof Cancelled) && !(problem instanceof DOMException)) setError(errorText(problem));
    } finally {
      setPending(false);
    }
  }

  /** الخادم يرفض هذا الطلب ما لم تُؤكَّد الهوية حديثاً، فيفتح نافذة التأكيد قبل بدء الخطوة. */
  const confirmIdentity = () => guard(() => portal.passkeyOptions());

  const linkable = config.providers.filter((provider) => !profile.identities.some((item) => item.provider.toLowerCase() === provider.toLowerCase()));
  const channels = ([
    ["WhatsApp", t("واتساب", "WhatsApp"), Boolean(profile.phone)],
    ["Sms", t("رسالة نصية", "Text message"), Boolean(profile.phone)],
    ["Email", t("البريد الإلكتروني", "Email"), true],
    ["None", t("داخل الحساب فقط", "In my account only"), true],
  ] as Array<[Profile["notifyChannel"], string, boolean]>).filter(([value, , usable]) => usable || value === profile.notifyChannel);

  return (
    <div className="pt-grid">
      <h1 className="pt-sr">{t("الإعدادات", "Settings")}</h1>
      {error ? <p className="form-error pt-span" role="alert">{error}</p> : null}
      {message ? <p className="form-notice pt-span" role="status">{message}</p> : null}

      <form className="pt-card" onSubmit={(event) => { event.preventDefault(); void run(() => portal.saveMe({ email: email.trim() || undefined, notifyChannel, language }), t("تم الحفظ.", "Saved.")); }}>
        <h2>{t("التنبيهات", "Notifications")}</h2>
        <label className="field">
          <span>{t("أرسلوا التنبيهات عبر", "Send notifications by")}</span>
          <select value={notifyChannel} onChange={(event) => setNotifyChannel(event.target.value as Profile["notifyChannel"])}>
            {channels.map(([value, text]) => <option key={value} value={value}>{text}</option>)}
          </select>
        </label>
        <label className="field">
          <span>{t("البريد الإلكتروني (اختياري)", "Email (optional)")}</span>
          <input dir="ltr" type="email" autoComplete="email" value={email} onChange={(event) => setEmail(event.target.value)} />
        </label>
        <button type="submit" className="primary-button pt-wide" disabled={pending}>{t("حفظ", "Save")}</button>
      </form>

      <section className="pt-card">
        <h2>{t("طرق الدخول", "Ways to sign in")}</h2>
        <ul className="pt-lines">
          {profile.phone ? <li><span>{t("الهاتف", "Phone")}</span><b dir="ltr">{profile.phone}</b></li> : null}
          {profile.identities.filter((item) => item.provider !== "Phone").map((item) => <li key={item.provider}><span>{providerName(item.provider)}</span><b dir="ltr">{item.display ?? t("مربوط", "Linked")}</b></li>)}
          <li><span>{t("البصمة أو الوجه", "Fingerprint or face")}</span><b>{profile.passkeys ? t("مفعّلة", "On") : t("غير مفعّلة", "Off")}</b></li>
        </ul>
        {config.otpChannels.length ? (
          <button type="button" className="ghost-button pt-wide" disabled={pending} onClick={() => void run(async () => { await confirmIdentity(); setChangingPhone(true); }, "")}>
            {profile.phone ? t("تغيير رقم الهاتف", "Change phone number") : t("إضافة رقم هاتف", "Add a phone number")}
          </button>
        ) : null}
        {linkable.map((provider) => (
          <button
            key={provider}
            type="button"
            className="ghost-button pt-wide"
            disabled={pending}
            onClick={() => void run(async () => {
              await confirmIdentity();
              window.location.assign(`/api/account/oauth/${provider.toLowerCase()}/start?purpose=link`);
            }, "")}
          >
            {t(`ربط حساب ${providerName(provider)}`, `Link ${providerName(provider)}`)}
          </button>
        ))}
        {passkeysSupported() ? (
          <button
            type="button"
            className="ghost-button pt-wide"
            disabled={pending}
            onClick={() => void run(async () => {
              const options = await guard(() => portal.passkeyOptions());
              await portal.passkeySave(await createPasskey({ ...options, name: profile.phone ?? profile.email ?? "VellPOS" }));
            }, t("صار الدخول بالبصمة مفعّلاً على هذا الجهاز.", "Fingerprint sign-in is on for this device."))}
          >
            {t("تفعيل البصمة على هذا الجهاز", "Turn on fingerprint on this device")}
          </button>
        ) : null}
        {profile.passkeys ? <button type="button" className="pt-link" disabled={pending} onClick={() => void run(() => guard(() => portal.passkeyRemove()), t("أُلغي الدخول بالبصمة.", "Fingerprint sign-in is off."))}>{t("إلغاء البصمة", "Turn off fingerprint")}</button> : null}
      </section>

      {subscriptions.length ? (
        <section className="pt-card">
          <h2>{t("نقل ملكية الاشتراك", "Transfer a subscription")}</h2>
          <p className="pt-muted">{t("رابط لمرة واحدة ينقل الاشتراك إلى حساب المالك الجديد.", "A one-time link moves the subscription to the new owner's account.")}</p>
          {subscriptions.map((item) => (
            <button key={item.subscriptionId} type="button" className="ghost-button pt-wide" disabled={pending} onClick={() => { setTransferUrl(""); setTransferring(item); }}>{t(`نقل «${item.companyName}»`, `Transfer “${item.companyName}”`)}</button>
          ))}
        </section>
      ) : null}

      <section className="pt-card">
        <h2>{t("الأجهزة الداخلة إلى الحساب", "Signed-in devices")}: {profile.sessions}</h2>
        {profile.sessions > 1 ? <button type="button" className="ghost-button pt-wide" disabled={pending} onClick={() => void run(() => portal.logoutOthers(), t("خرجت كل الأجهزة الأخرى.", "All other devices are signed out."))}>{t("إخراج الأجهزة الأخرى", "Sign out other devices")}</button> : null}
        <button type="button" className="danger-button pt-wide" disabled={pending} onClick={() => void portal.logout().then(onSignedOut, onSignedOut)}>{t("تسجيل الخروج", "Sign out")}</button>
      </section>

      {changingPhone ? (
        <Dialog title={t("رقم الهاتف الجديد", "New phone number")} onClose={() => setChangingPhone(false)}>
          <OtpForm purpose="ChangePhone" onDone={() => { setChangingPhone(false); setMessage(t("تم حفظ الرقم الجديد.", "The new number is saved.")); void refreshMe(); }} />
        </Dialog>
      ) : null}
      {transferring ? (
        <Dialog title={t(`نقل «${transferring.companyName}»`, `Transfer “${transferring.companyName}”`)} onClose={() => setTransferring(null)}>
          {transferUrl ? (
            <>
              <p>{t("أرسل هذا الرابط إلى المالك الجديد فقط. من يفتحه أولاً يصير الاشتراك في حسابه.", "Send this link only to the new owner. Whoever opens it first gets the subscription.")}</p>
              <output className="pt-url" dir="ltr">{transferUrl}</output>
              <button type="button" className="primary-button pt-wide pt-main" onClick={() => void navigator.clipboard?.writeText(transferUrl)}>{t("نسخ الرابط", "Copy the link")}</button>
            </>
          ) : (
            <>
              <p>{t("بعد النقل لن يظهر الاشتراك في حسابك. النظام في المحل يبقى يعمل كما هو.", "After the transfer the subscription leaves your account. The shop system keeps working as is.")}</p>
              {error ? <p className="form-error" role="alert">{error}</p> : null}
              <button type="button" className="primary-button pt-wide pt-main" disabled={pending} onClick={() => void run(async () => setTransferUrl((await guard(() => portal.transfer(transferring.subscriptionId))).url), "")}>{t("إنشاء رابط النقل", "Create the transfer link")}</button>
            </>
          )}
        </Dialog>
      ) : null}
    </div>
  );
}
