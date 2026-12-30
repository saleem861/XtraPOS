import { BadgeCheck, X } from "lucide-react";
import { useEffect, useState } from "react";
import { createPortal } from "react-dom";
import { cloudAccount, type CloudAccountInfo } from "../api/cloud";
import type { DeviceSession } from "../types/setup";
import { cloudAccountEvent, useCloudNotice } from "./CloudNotice";
import { CloudOrderForm, CloudPayment, stateText } from "./CloudParts";
import "./membershipPhone.css";

/**
 * زر الهيدر لمدير المحل السحابي (المالك 30 ديسمبر 2026): «تفعيل الاشتراك» في النسخة المجانية، و«اشتراكي» بعدها.
 * الخدمة المدفوعة تعمل لحظة الطلب، ويرى أين يحوّل المبلغ خلال 24 ساعة.
 */
export function CloudAccountButton({ session }: { session: DeviceSession }) {
  const [version, setVersion] = useState(0);
  const notice = useCloudNotice(session, version);
  const [open, setOpen] = useState(false);
  const known = notice !== null;
  useEffect(() => {
    if (!known) return;
    const show = () => setOpen(true);
    window.addEventListener(cloudAccountEvent, show);
    return () => window.removeEventListener(cloudAccountEvent, show);
  }, [known]);
  if (!notice) return null;
  const label = notice.state === "Trial" ? "تفعيل الاشتراك" : "اشتراكي";
  return (
    <>
      <button className={notice.state === "Trial" ? "topbar-pill cloud-account-button is-trial" : "topbar-pill cloud-account-button"} type="button" aria-label={label} onClick={() => setOpen(true)}>
        <BadgeCheck aria-hidden="true" /><span>{label}</span>
      </button>
      {open ? <CloudAccountPanel session={session} onClose={() => { setOpen(false); setVersion(version + 1); }} /> : null}
    </>
  );
}

function CloudAccountPanel({ session, onClose }: { session: DeviceSession; onClose: () => void }) {
  const [info, setInfo] = useState<CloudAccountInfo | null>(null);
  const [form, setForm] = useState<"pay" | "add" | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");

  async function run(order?: { points: number; devices: number; add: boolean }) {
    setBusy(true);
    setError("");
    try {
      setInfo(await cloudAccount(session, order));
      setForm(null);
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "تعذر الوصول إلى اشتراكك.");
    } finally {
      setBusy(false);
    }
  }
  useEffect(() => { void run(); }, [session.deviceId]);
  useEffect(() => {
    const close = (event: KeyboardEvent) => { if (event.key === "Escape") onClose(); };
    window.addEventListener("keydown", close);
    return () => window.removeEventListener("keydown", close);
  });

  const problem = error ? <p className="cloud-error" role="alert">{error}</p> : null;
  const shop = info?.shop;
  const permanent = shop?.state === "Active" && !shop.until;
  const title = form === "add" ? "إضافة أجهزة أو فروع" : form === "pay" ? shop?.state === "Active" ? "تجديد الاشتراك" : "الخدمة المدفوعة" : "اشتراكي";
  return createPortal(
    <div className="cloud-ask cloud-page">
      <section role="dialog" aria-modal="true" aria-label={title} dir="rtl">
        <header>
          <h2>{title}</h2>
          <button type="button" className="cloud-close" aria-label="إغلاق" onClick={onClose}><X aria-hidden="true" /></button>
        </header>
        {info && shop ? form ? (
          <CloudOrderForm key={form} shop={shop} price={info.pricePerDevice} maxCount={info.maxCount} add={form === "add"} busy={busy} problem={problem}
            onOrder={(points, devices) => void run({ points, devices, add: form === "add" })} onBack={() => { setError(""); setForm(null); }} />
        ) : (
          <>
            <p className="cloud-state">{stateText(shop)}</p>
            <CloudPayment shop={shop} transferText={info.transferText} receiptLink={info.receiptLink} />
            {problem}
            {permanent ? <p className="cloud-hint">اشتراكك دائم ولا يحتاج تجديداً. لإضافة جهاز راسلنا على واتساب.</p> : (
              <div className="mp-actions">
                {shop.claim ? null : <button className={shop.state === "Active" ? "mp-button is-outline" : "mp-button"} type="button" onClick={() => setForm("pay")}>{shop.state === "Active" ? "تجديد الاشتراك" : "تفعيل الخدمة المدفوعة"}</button>}
                <button className="mp-button is-outline" type="button" onClick={() => setForm(shop.state === "Active" ? "add" : "pay")}>إضافة أجهزة أو فروع</button>
                {info.cancelLink && !shop.cancelled ? <a className="mp-button is-quiet" href={info.cancelLink} target="_blank" rel="noreferrer">إلغاء الاشتراك برسالة واتساب</a> : null}
              </div>
            )}
          </>
        ) : problem ?? <p className="cloud-state" role="status">لحظة واحدة…</p>}
      </section>
    </div>,
    document.body,
  );
}
