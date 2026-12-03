import QRCode from "qrcode";
import { useEffect, useState } from "react";
import { joinLink } from "../api/license";
import type { SetupLicenseOutcome } from "../types/setup";
import { ScreenHeader } from "./ScreenHeader";

/**
 * آخر شاشة في إعداد شركة جديدة بالترخيص (عبر برنامج الفرع): نتيجة تفعيل الترخيص قبل الانتقال لنقطة البيع.
 * مفعّل ← رمز الشركة + QR للأجهزة التي تنضم لاحقاً (نسخ، طباعة). لم يُفعَّل ← السبب وكيف يُكمَّل.
 */
export function SetupLicenseDone({
  license,
  siteOrigin,
  onContinue,
}: {
  license: SetupLicenseOutcome;
  siteOrigin: string;
  onContinue: () => void;
}) {
  const joinCode = license.state === "activated" ? license.joinCode ?? null : null;
  const [qr, setQr] = useState("");
  const [copied, setCopied] = useState(false);

  useEffect(() => {
    if (!joinCode) {
      setQr("");
      return;
    }
    let active = true;
    void QRCode.toDataURL(joinLink(siteOrigin, joinCode), { margin: 1, width: 220 })
      .then((url) => { if (active) setQr(url); })
      .catch(() => { if (active) setQr(""); });
    return () => { active = false; };
  }, [joinCode, siteOrigin]);

  const copy = async () => {
    if (!joinCode) return;
    try {
      await navigator.clipboard.writeText(joinCode);
      setCopied(true);
    } catch {
      setCopied(false);
    }
  };

  if (license.state !== "activated") {
    return (
      <section className="card setup-license-done">
        <ScreenHeader title="اكتمل الإعداد" />
        <div className="form">
          <p className="form-error" role="alert">
            لم يُفعَّل الترخيص بعد{license.message ? `: ${license.message}` : "."}
          </p>
          <p className="vendor-muted">
            الشركة والفرع جاهزان على هذا الحاسوب. بعد الدخول فعّل الترخيص من «الإعدادات ← ترخيص VellPOS» بالرمز نفسه.
          </p>
          <button className="primary-button" type="button" onClick={onContinue}>متابعة إلى نقطة البيع</button>
        </div>
      </section>
    );
  }

  return (
    <section className="card setup-license-done">
      <ScreenHeader title="اكتمل الإعداد وتم تفعيل الترخيص" />
      <div className="form">
        {license.companyName ? <p className="setup-license-company">{license.companyName}</p> : null}
        {joinCode ? (
          <div className="license-join">
            <h2 className="section-title">رمز الشركة</h2>
            <p className="vendor-muted">
              احتفظ به للأجهزة التي تنضم لهذه الشركة لاحقاً (حاسوب إضافي أو موبايل). الانضمام يحتاج أيضاً دخول مدير.
            </p>
            <p className="license-join-code" dir="ltr" data-testid="setup-join-code">{joinCode}</p>
            {qr ? <img className="license-qr" src={qr} alt="QR رمز الشركة" width={220} height={220} /> : null}
            <div className="vendor-actions no-print">
              <button type="button" className="ghost-button" onClick={() => void copy()}>{copied ? "نُسخ ✓" : "نسخ الرمز"}</button>
              <button type="button" className="ghost-button" onClick={() => window.print()}>طباعة</button>
            </div>
          </div>
        ) : null}
        <p className="vendor-muted">تجد الرمز وQR دائماً في «الإعدادات ← ترخيص VellPOS»، ومعهما «تجديد الرمز».</p>
        <button className="primary-button no-print" type="button" onClick={onContinue}>متابعة إلى نقطة البيع</button>
      </div>
    </section>
  );
}
