import { CheckCircle2, Fingerprint, Printer, QrCode, ShieldCheck, TriangleAlert } from "lucide-react";
import QRCode from "qrcode";
import { useEffect, useState } from "react";
import type { PayrollClient, PayrollDocument, VerifyResult } from "../api/payroll";
import { formatDate } from "../dateFormat";
import { documentFacts, documentPrintHtml, documentState, documentTitle, money, periodText, shekel, signedMoney } from "../payroll/payrollRules";
import { signReceipt, SignUnavailableError } from "../payroll/signReceipt";
import type { DeviceSession } from "../types/setup";
import { Dialog, useSaving } from "./AttendanceDialogs";
import { openPrintHtml } from "../inventory/followUpPrint";
import { Waiting } from "./Waiting";
import "./payroll.css";
import { inBackground } from "./waitingActivity";

export interface DocumentPowers { pay: boolean; audit: boolean }

/** القسيمة أو سند الاستلام كما صدر. للموظف: التوقيع أو الاعتراض. وللمسؤول: رمز التوقيع والإثبات الورقي وإعادة التحقق. */
export function PayrollDocumentDialog({ session, client, id, self, powers, onChanged, onClose }: {
  session: DeviceSession;
  client: PayrollClient;
  id: string;
  /** من «مستحقاتي»: مستندات صاحبها وحده. */
  self: boolean;
  powers?: DocumentPowers;
  onChanged: () => void;
  onClose: () => void;
}) {
  const [data, setData] = useState<PayrollDocument | null>(null);
  const [mode, setMode] = useState<"view" | "decline" | "objection" | "paper">("view");
  const [note, setNote] = useState("");
  const [qr, setQr] = useState<{ image: string; minutes: number } | null>(null);
  const [checked, setChecked] = useState<VerifyResult | null>(null);
  const { saving, error, setError, run } = useSaving();

  useEffect(() => {
    let live = true;
    (self ? client.myDocument(id) : client.document(id)).then((loaded) => { if (live) setData(loaded); }).catch((failure: unknown) => { if (live) setError(failure instanceof Error ? failure.message : "تعذر فتح المستند."); });
    return () => { live = false; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [client, id, self]);

  // ما دام الرمز معروضاً: يظهر التوقيع هنا فور تمامه على هاتف الموظف.
  const waitingPhone = !!qr && data?.ack === "Pending";
  useEffect(() => {
    if (!waitingPhone) return;
    const timer = window.setInterval(() => {
      if (window.document.hidden) return;
      void inBackground(() => client.document(id)).then((loaded) => { if (loaded.ack !== "Pending") { setData(loaded); setQr(null); onChanged(); } }).catch(() => undefined);
    }, 4000);
    return () => window.clearInterval(timer);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [waitingPhone, client, id]);

  const content = data?.content;
  const title = content ? documentTitle(content) : "المستند";
  const open = data?.status === "Confirmed" && ["Pending", "Declined", "Objection"].includes(data.ack);

  const sign = () => run(async () => {
    try {
      setData(await signReceipt(session, client, id));
      onChanged();
    } catch (failure) {
      if (failure instanceof SignUnavailableError) throw failure;
      throw failure instanceof Error ? failure : new Error("لم يُسجَّل توقيع. أعد المحاولة.");
    }
  });
  const submitNote = () => run(async () => {
    if (!note.trim()) throw new Error(mode === "paper" ? "اكتب أين حُفظت الورقة ولماذا لم يوقّع ببصمته." : "اكتب السبب.");
    if (mode === "paper") setData(await client.paper(id, note.trim()));
    else {
      await client.respond(id, mode === "decline" ? "decline" : "objection", note.trim());
      setData(await client.myDocument(id));
    }
    setMode("view");
    setNote("");
    onChanged();
  });
  const showQr = () => run(async () => {
    const link = await client.link(id);
    setQr({ image: await QRCode.toDataURL(link.url, { margin: 2, width: 440, errorCorrectionLevel: "M" }), minutes: link.minutes });
  });

  return (
    <Dialog title={title} onCancel={onClose}>
      {!data && !error ? <Waiting label="جاري فتح المستند…" compact /> : null}
      {data && content ? (
        <div className="payroll-document">
          <p className="payroll-company">{content.company}</p>
          {!data.intact ? <p className="form-error" role="alert"><TriangleAlert aria-hidden="true" />محتوى هذا المستند لا يطابق بصمته المحفوظة. لا تعتمد عليه قبل مراجعته.</p> : null}
          <dl className="payroll-facts">
            {documentFacts(content).map(([label, value]) => <div key={label}><dt>{label}</dt><dd>{value}</dd></div>)}
          </dl>
          {content.type === "Slip" ? (
            <>
              <ul className="payroll-lines">
                {(content.lines ?? []).map((line, index) => (
                  <li key={`${line.kind}-${index}`} className={line.amount < 0 ? "is-minus" : undefined}>
                    <span>{line.label}{line.quantity != null && line.rate != null && line.quantity !== 1 ? <small>{Math.round(line.quantity * 100) / 100} × {money(line.rate)}</small> : null}</span>
                    <b>{signedMoney(line.amount)}</b>
                  </li>
                ))}
              </ul>
              <dl className="payroll-totals">
                <div><dt>الإجمالي</dt><dd>{shekel(content.gross ?? 0)}</dd></div>
                <div><dt>الخصميات والسلف</dt><dd>{shekel(content.deductions ?? 0)}</dd></div>
                <div className="is-main"><dt>الصافي المستحق</dt><dd>{shekel(content.net ?? 0)}</dd></div>
                {content.previousUnpaid ? <div><dt>متبقٍ من قسائم سابقة</dt><dd>{shekel(content.previousUnpaid)}</dd></div> : null}
                {content.advancesLeft ? <div><dt>الباقي على السلف</dt><dd>{shekel(content.advancesLeft)}</dd></div> : null}
              </dl>
              {data.payments.length ? <p className="payroll-note">دُفع من هذه القسيمة في: {data.payments.map((payment) => `سند ${payment.number}${payment.status === "Reversed" ? " (معكوس)" : payment.status === "Pending" ? " (بانتظار التأكيد)" : ""}`).join("، ")}.</p> : null}
            </>
          ) : (
            <>
              <p className="payroll-amount"><small>المبلغ المستلم</small><b>{shekel(content.amount ?? 0)}</b></p>
              {content.covers?.length ? (
                <ul className="payroll-lines">
                  {content.covers.map((part) => (
                    <li key={part.slipNumber}><span>قسيمة رقم {part.slipNumber}<small>{periodText(part.from, part.to)}{part.remaining > 0 ? ` · الباقي بعدها ${money(part.remaining)}` : " · سُدّدت كاملة"}</small></span><b>{money(part.amount)}</b></li>
                  ))}
                </ul>
              ) : null}
              {content.ackText ? <p className="payroll-ack">{content.ackText}</p> : null}
            </>
          )}
          {documentState(data) ? (
            <p className={`payroll-state is-${data.status === "Reversed" || data.status === "Cancelled" ? "cancelled" : data.ack.toLowerCase()}`} role="status">
              {data.ack === "Signed" ? <CheckCircle2 aria-hidden="true" /> : null}{documentState(data)}
            </p>
          ) : null}

          {qr ? (
            <div className="payroll-qr" ref={(node) => node?.scrollIntoView?.({ block: "center" })}>
              <img src={qr.image} alt="رمز فتح السند على هاتف الموظف" width={220} height={220} />
              <p>يمسحه الموظف بكاميرا هاتفه، ويدخل بحسابه هو، ثم يوقّع ببصمته. صالح {qr.minutes} دقيقة.</p>
            </div>
          ) : null}
          {checked ? <VerifyView result={checked} title={title} /> : null}

          {mode !== "view" ? (
            <label className="payroll-field">{mode === "paper" ? "أين حُفظت الورقة الموقعة؟ ولماذا لم يوقّع ببصمته؟" : mode === "decline" ? "لماذا لا توقّع؟" : "ما اعتراضك؟"}
              <textarea rows={3} maxLength={mode === "paper" ? 300 : 500} autoFocus value={note} onChange={(event) => setNote(event.target.value)} />
            </label>
          ) : null}
          {error ? <p className="form-error" role="alert">{error}</p> : null}

          {mode !== "view" ? (
            <div className="attendance-dialog-actions">
              <button type="button" className="primary-button" disabled={saving} onClick={() => void submitNote()}>{saving ? "جارٍ الحفظ…" : "حفظ"}</button>
              <button type="button" className="ghost-button" onClick={() => { setMode("view"); setError(""); }}>رجوع</button>
            </div>
          ) : (
            <>
              {self && open ? (
                <button type="button" className="primary-button payroll-sign" disabled={saving} onClick={() => void sign()}><Fingerprint aria-hidden="true" />{saving ? "بانتظار بصمتك…" : "تأكيد الاستلام والتوقيع باستخدام Passkey"}</button>
              ) : null}
              <div className="attendance-dialog-actions">
                {self && open ? <button type="button" className="ghost-button" onClick={() => setMode("decline")}>لا أوقّع</button> : null}
                {self ? <button type="button" className="ghost-button" onClick={() => setMode("objection")}>لدي اعتراض</button> : null}
                {!self && open && powers?.pay ? (
                  <>
                    <button type="button" className="primary-button" disabled={saving} onClick={() => void showQr()}><QrCode aria-hidden="true" />{qr ? "رمز جديد" : "رمز التوقيع"}</button>
                    {!data.mine ? <button type="button" className="ghost-button" onClick={() => setMode("paper")}>استلام بورقة موقعة</button> : null}
                  </>
                ) : null}
                {!self && powers?.audit ? <button type="button" className="ghost-button" disabled={saving} onClick={() => void run(async () => setChecked(await client.verify(id)))}><ShieldCheck aria-hidden="true" />إعادة التحقق</button> : null}
                <button type="button" className="ghost-button" onClick={() => openPrintHtml(documentPrintHtml(data))}><Printer aria-hidden="true" />طباعة / PDF</button>
                <button type="button" className="ghost-button" onClick={onClose}>إغلاق</button>
              </div>
            </>
          )}
          <p className="payroll-hash">أُصدر {formatDate(content.issuedOn)} · إصدار {content.version} · <bdi dir="ltr">{data.hash.slice(0, 16)}…</bdi></p>
        </div>
      ) : null}
      {!data && error ? (
        <>
          <p className="form-error" role="alert">{error}</p>
          <div className="attendance-dialog-actions"><button type="button" className="ghost-button" onClick={onClose}>إغلاق</button></div>
        </>
      ) : null}
    </Dialog>
  );
}

function VerifyView({ result, title }: { result: VerifyResult; title: string }) {
  const ok = result.intact && (!result.signed || result.valid);
  function saveEvidence() {
    const url = URL.createObjectURL(new Blob([JSON.stringify(result, null, 2)], { type: "application/json" }));
    const link = document.createElement("a");
    link.href = url;
    link.download = `${title}.json`;
    link.click();
    URL.revokeObjectURL(url);
  }
  return (
    <div className={ok ? "payroll-verify is-ok" : "payroll-verify is-bad"} role="status">
      <strong>{ok ? (result.signed ? "مطابق: المحتوى والتوقيع سليمان" : "مطابق: المحتوى سليم، وبلا توقيع إلكتروني") : "غير مطابق"}</strong>
      <span>{!result.intact ? "المحتوى تغيّر عما صدر." : result.signed && !result.valid ? result.failure ?? "التوقيع لا يطابق المحتوى." : "أُعيد حساب بصمة المحتوى" + (result.signed ? " والتحقق من توقيع الهاتف بمفتاح الموظف المحفوظ وقت التوقيع." : ".")}</span>
      {result.signed ? <button type="button" onClick={saveEvidence}>حفظ ملف الإثبات</button> : null}
    </div>
  );
}
