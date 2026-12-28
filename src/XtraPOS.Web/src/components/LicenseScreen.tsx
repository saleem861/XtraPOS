import QRCode from "qrcode";
import { useEffect, useState, type FormEvent } from "react";
import {
  activateLicense,
  cleanLicenseInput,
  getLocalLicense,
  joinLink,
  normalizeLicenseCode,
  previewLicense,
  renewJoinCode,
  type LicensePreview,
  type LocalLicense,
} from "../api/license";
import type { DeviceSession } from "../types/setup";
import { LicenseDevicesPanel } from "./LicenseDevicesPanel";
import { ScreenHeader } from "./ScreenHeader";
import { WaitingText } from "./Waiting";

const kindText = { Central: "مركزي", Standalone: "فرع مستقل", "": "—" } as const;
const statusText = { Unused: "لم يُفعّل", Active: "فعّال", Suspended: "موقوف", Expired: "منتهٍ", "": "—" } as const;

function errorText(error: unknown, fallback: string): string {
  return error instanceof Error ? error.message || fallback : fallback;
}

/**
 * المسار 2: «ترخيص VellPOS» في الإعدادات (المدير). يُدخل رمز الترخيص مرة واحدة لشركة تعمل أصلاً؛
 * بعده يظهر رمز الشركة وQR للأجهزة التي تنضم لاحقاً، مع «تجديد الرمز».
 */
export function LicenseScreen({ session, onBack }: { session: DeviceSession; onBack: () => void }) {
  const [license, setLicense] = useState<LocalLicense | null>(null);
  const [error, setError] = useState("");

  useEffect(() => {
    getLocalLicense(session)
      .then(setLicense)
      .catch((caught: unknown) => setError(errorText(caught, "تعذر قراءة حالة الترخيص.")));
  }, [session]);

  return (
    <section className="card settings-screen license-screen">
      <ScreenHeader title="ترخيص VellPOS" context={session.businessName} onBack={onBack} />
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {!license && !error ? <WaitingText className="form-notice">جاري التحميل…</WaitingText> : null}
      {license && !license.activated ? <ActivateForm session={session} onActivated={setLicense} /> : null}
      {license?.activated ? <ActivatedLicense session={session} license={license} onChange={setLicense} /> : null}
      {license?.activated ? <LicenseDevicesPanel session={session} /> : null}
    </section>
  );
}

function ActivateForm({ session, onActivated }: { session: DeviceSession; onActivated: (license: LocalLicense) => void }) {
  const [code, setCode] = useState("");
  const [preview, setPreview] = useState<LicensePreview | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const normalized = normalizeLicenseCode(code);
  const blocked = preview
    ? preview.activated
      ? "هذا الرمز مستعمل من قبل."
      : preview.status === "Suspended"
        ? "هذا الترخيص موقوف. تواصل مع مزوّد الخدمة."
        : preview.status === "Expired"
          ? "انتهت مدة هذا الترخيص. تواصل مع مزوّد الخدمة."
          : ""
    : "";

  const check = async (event: FormEvent) => {
    event.preventDefault();
    if (!normalized) return;
    setBusy(true);
    setError("");
    setPreview(null);
    try {
      setPreview(await previewLicense(session, normalized));
    } catch (caught) {
      setError(errorText(caught, "تعذر التحقق من الرمز."));
    } finally {
      setBusy(false);
    }
  };

  const activate = async () => {
    if (!normalized) return;
    setBusy(true);
    setError("");
    try {
      onActivated(await activateLicense(session, normalized));
    } catch (caught) {
      setError(errorText(caught, "تعذر تفعيل الترخيص."));
    } finally {
      setBusy(false);
    }
  };

  return (
    <form className="form" onSubmit={check}>
      <p className="form-notice">
        أدخل رمز الترخيص الذي وصلك من مزوّد الخدمة. يُستعمل الرمز مرة واحدة، ولا يغيّر شيئاً في بياناتك:
        تُسجَّل الشركة وفروعها الفعالة ونقاطها على موقع الترخيص فقط.
      </p>
      <label className="field">
        <span>رمز الترخيص</span>
        <input
          dir="ltr"
          autoComplete="off"
          spellCheck={false}
          placeholder="XL-XXXX-XXXX-XX"
          value={code}
          onChange={(event) => {
            setCode(cleanLicenseInput(event.target.value));
            setPreview(null);
            setError("");
          }}
        />
      </label>
      {!preview ? (
        <button type="submit" className="primary-button" disabled={busy || !normalized}>
          {busy ? "جاري التحقق…" : "تحقق من الرمز"}
        </button>
      ) : null}
      {preview ? (
        <div className="license-preview" role="status">
          <dl className="license-facts">
            <div><dt>الشركة</dt><dd>{preview.companyName}</dd></div>
            <div><dt>النوع</dt><dd>{kindText[preview.kind]}</dd></div>
            <div><dt>الفروع</dt><dd>حتى {preview.maxBranches}</dd></div>
            <div><dt>الأجهزة</dt><dd>حتى {preview.maxDevices}</dd></div>
            <div><dt>ينتهي</dt><dd>{preview.expiresAt ?? "بلا انتهاء"}</dd></div>
            {preview.centralDatabase ? <div><dt>قاعدة المركز</dt><dd dir="ltr">{preview.centralDatabase}</dd></div> : null}
          </dl>
          {blocked ? <p className="form-error">{blocked}</p> : null}
          {!blocked ? (
            <button type="button" className="primary-button" disabled={busy} onClick={() => void activate()}>
              {busy ? "جاري التفعيل…" : "تفعيل الترخيص لهذه الشركة"}
            </button>
          ) : null}
          <button type="button" className="ghost-button" disabled={busy} onClick={() => { setPreview(null); setCode(""); }}>
            رمز آخر
          </button>
        </div>
      ) : null}
      {error ? <p className="form-error" role="alert">{error}</p> : null}
    </form>
  );
}

function ActivatedLicense({
  session,
  license,
  onChange,
}: {
  session: DeviceSession;
  license: LocalLicense;
  onChange: (license: LocalLicense) => void;
}) {
  const company = license.company;
  const joinCode = company?.joinCode ?? null;
  const [qr, setQr] = useState("");
  const [busy, setBusy] = useState(false);
  const [confirmRenew, setConfirmRenew] = useState(false);
  const [copied, setCopied] = useState(false);
  const [error, setError] = useState("");

  useEffect(() => {
    if (!joinCode) {
      setQr("");
      return;
    }
    let active = true;
    void QRCode.toDataURL(joinLink(license.siteOrigin, joinCode), { margin: 1, width: 220 })
      .then((url) => { if (active) setQr(url); })
      .catch(() => { if (active) setQr(""); });
    return () => { active = false; };
  }, [joinCode, license.siteOrigin]);

  const renew = async () => {
    setBusy(true);
    setError("");
    try {
      onChange(await renewJoinCode(session));
      setConfirmRenew(false);
      setCopied(false);
    } catch (caught) {
      setError(errorText(caught, "تعذر تجديد رمز الشركة."));
    } finally {
      setBusy(false);
    }
  };

  const copy = async () => {
    if (!joinCode) return;
    try {
      await navigator.clipboard.writeText(joinCode);
      setCopied(true);
    } catch {
      setCopied(false);
    }
  };

  return (
    <div className="form">
      {license.offline ? <p className="form-notice">{license.message ?? "موقع الترخيص غير متاح الآن."} تظهر آخر بيانات محفوظة.</p> : null}
      <dl className="license-facts">
        <div><dt>الشركة</dt><dd>{company?.companyName ?? "—"}</dd></div>
        <div><dt>النوع</dt><dd>{kindText[company?.kind ?? ""]}</dd></div>
        <div><dt>الحالة</dt><dd>{statusText[company?.status ?? ""]}</dd></div>
        {company && !license.offline ? (
          <>
            <div><dt>الفروع</dt><dd>{company.usedBranches} من {company.maxBranches}</dd></div>
            <div><dt>الأجهزة</dt><dd>{company.usedDevices} من {company.maxDevices}</dd></div>
            <div><dt>ينتهي</dt><dd>{company.expiresAt ?? "بلا انتهاء"}</dd></div>
          </>
        ) : null}
      </dl>
      {joinCode ? (
        <div className="license-join">
          <h2 className="section-title">رمز الشركة</h2>
          <p className="vendor-muted">للأجهزة التي تنضم لهذه الشركة لاحقاً. من يعرفه يستطيع طلب الانضمام، والانضمام يحتاج دخول مدير.</p>
          <p className="license-join-code" dir="ltr" data-testid="join-code">{joinCode}</p>
          {qr ? <img className="license-qr" src={qr} alt="QR رمز الشركة" width={220} height={220} /> : null}
          <div className="vendor-actions">
            <button type="button" className="ghost-button" onClick={() => void copy()}>{copied ? "نُسخ ✓" : "نسخ الرمز"}</button>
            {!confirmRenew ? (
              <button type="button" className="ghost-button" disabled={busy} onClick={() => setConfirmRenew(true)}>تجديد الرمز</button>
            ) : (
              <>
                <button type="button" className="danger-button" disabled={busy} onClick={() => void renew()}>
                  {busy ? "جاري التجديد…" : "تأكيد: الرمز القديم يتوقف"}
                </button>
                <button type="button" className="ghost-button" disabled={busy} onClick={() => setConfirmRenew(false)}>إلغاء</button>
              </>
            )}
          </div>
        </div>
      ) : null}
      {error ? <p className="form-error" role="alert">{error}</p> : null}
    </div>
  );
}
