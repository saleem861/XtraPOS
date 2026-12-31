import { useEffect, useState } from "react";
import { downloadReceiptSetup, helperPrinters, readHelperPrinters, resumeSetup, setReceiptPrinter } from "../labels/helper";
import type { DirectPrintResult } from "../pos/receiptPrinter";
import type { DeviceSession } from "../types/setup";

const defaultOf = (list: ReturnType<typeof helperPrinters>) => list?.find((printer) => printer.isDefault)?.name ?? "";

/** الوصل المباشر على كمبيوتر المحل السحابي: ملف يُفتح مرة واحدة، ثم تُختار طابعة الوصولات من هنا وتُغيَّر متى شاء (المالك 31 ديسمبر 2026). */
export function ReceiptPrinterSetup({ session, disabled }: { session: DeviceSession; disabled: boolean }) {
  const [printers, setPrinters] = useState(helperPrinters);
  const [choice, setChoice] = useState("");
  const [busy, setBusy] = useState(false);
  const [note, setNote] = useState("");
  const current = defaultOf(printers);

  // الملف يغلق المتصفح ويفتحه، فتصل قائمة الطابعات بعد العودة إلى هذه الشاشة.
  useEffect(() => {
    let alive = true;
    const resume = () => { void resumeSetup().then((arrived) => { if (alive && arrived) { setPrinters(helperPrinters()); setNote(""); } }); };
    resume();
    window.addEventListener("focus", resume);
    return () => { alive = false; window.removeEventListener("focus", resume); };
  }, []);

  async function run(work: () => Promise<DirectPrintResult>, done: string) {
    setBusy(true);
    setNote("لحظة… إن سألك المتصفح فضع إشارة «السماح دائماً» واضغط «فتح».");
    const answer = await work();
    setPrinters(helperPrinters());
    if (answer.ok) setChoice("");
    setNote(answer.ok ? done : answer.message);
    setBusy(false);
  }

  return (
    <div className="iv-device-tools" role="group" aria-label="الطباعة المباشرة">
      <span className="iv-field-label">طباعة الوصل مباشرة بدون نافذة</span>
      <ol className="iv-steps">
        <li>اضغط «تفعيل الطباعة المباشرة»، وافتح الملف الذي ينزل مرة واحدة، واضغط «نعم».</li>
        <li>اختر طابعة الوصولات من النافذة الصغيرة. يُغلق البرنامج ويُفتح من جديد.</li>
        <li>افتح البرنامج بعدها دائماً من أيقونته على سطح المكتب.</li>
      </ol>
      <div className="iv-tool-buttons">
        <button type="button" className={printers ? "ghost-button" : "primary-button"} disabled={busy} onClick={() => { void downloadReceiptSetup(session).then(() => setNote("نزل الملف. افتحه من تنزيلات المتصفح، واضغط «نعم».")); }}>تفعيل الطباعة المباشرة</button>
        {printers ? null : <button type="button" className="ghost-button" disabled={busy} onClick={() => void run(() => readHelperPrinters(session), "")}>فعّلتها من قبل؟ اقرأ الطابعات</button>}
      </div>
      {printers ? (
        <>
          <label className="iv-select">
            <span className="iv-field-label">طابعة الوصولات على هذا الجهاز</span>
            <select value={choice || current} disabled={busy || disabled} onChange={(event) => setChoice(event.target.value)}>
              {current ? null : <option value="">اختر الطابعة</option>}
              {printers.map((printer) => <option key={printer.name} value={printer.name}>{printer.name}</option>)}
            </select>
          </label>
          <div className="iv-tool-buttons">
            <button type="button" className="primary-button" disabled={busy || disabled || !choice || choice === current} onClick={() => void run(() => setReceiptPrinter(session, choice), `ثُبّتت طابعة الوصولات: ${choice}`)}>تثبيت الطابعة</button>
            <button type="button" className="ghost-button" disabled={busy} onClick={() => void run(() => readHelperPrinters(session), "حُدّثت القائمة.")}>تحديث القائمة</button>
          </div>
        </>
      ) : null}
      {note ? <p className="device-settings-hint" role="status">{note}</p> : null}
      <small>ليست خدمة ولا برنامجاً يبقى شغالاً. الطابعة المختارة تصبح الافتراضية في ويندوز، وطابعة الباركود تُختار وحدها من شاشة «طباعة الباركود».</small>
    </div>
  );
}
