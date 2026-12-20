import { useEffect, useState } from "react";
import { isLocalSqlInstallRunning, requestLocalSqlInstall, type LocalSqlInstallState } from "../setup/branchAgentLocal";
import { OperationProgress } from "./OperationProgress";

/**
 * «على هذا الجهاز» ولا يوجد SQL Server: خدمة VellPOS تُنزّله من Microsoft وتثبّته بصمت (SQL Server 2022 Express،
 * نسخة VELLPOS، دخول ويندوز بلا كلمة مرور). يُعاد استعماله في كل مسار يحتاج قاعدة على هذا الحاسوب.
 */
/** كم يُنتظر بعد «تم» قبل إظهار سبب واضح إن لم يظهر الخادم. */
export const finishedCheckMs = 60_000;

export function LocalSqlSetup({
  install,
  onUpdateService,
}: {
  install: LocalSqlInstallState | null | undefined;
  onUpdateService: () => void;
}) {
  const [accepted, setAccepted] = useState(false);
  const [requesting, setRequesting] = useState(false);
  const [notice, setNotice] = useState("");
  const running = requesting || isLocalSqlInstallRunning(install);
  const failed = install?.state === "failed";
  // انتهى التثبيت والمعالج ينتظر أن يرى الخادم يعمل (ثوانٍ): لا يعود زر التثبيت.
  const finished = install?.state === "done";
  // إن بقي غير ظاهر دقيقة بعد «تم»: سبب واضح وزر إعادة الفحص بدل انتظار بلا نهاية.
  const [slowCheck, setSlowCheck] = useState(false);
  useEffect(() => {
    setSlowCheck(false);
    if (!finished) return;
    const timer = window.setTimeout(() => setSlowCheck(true), finishedCheckMs);
    return () => window.clearTimeout(timer);
  }, [finished]);

  async function start() {
    setRequesting(true);
    setNotice("");
    const result = await requestLocalSqlInstall();
    setRequesting(false);
    if (result === "outdated") setNotice("خدمة VellPOS على هذا الجهاز قديمة ولا تستطيع تثبيت SQL Server. حدّثها أولاً.");
    else if (result === "refused") setNotice("رفضت خدمة VellPOS الطلب. افتح هذه الصفحة من موقع VellPOS.");
    else if (result === "unreachable") setNotice("تعذر الوصول إلى خدمة VellPOS على هذا الجهاز.");
  }

  return (
    <div className="local-sql-setup">
      <p className="form-notice">
        لا يوجد SQL Server على هذا الجهاز. يستطيع VellPOS تنزيله من Microsoft وتثبيته تلقائياً، بلا أي إعدادات أو كلمات مرور.
        يأخذ عادة بين 5 و15 دقيقة حسب سرعة الإنترنت.
      </p>
      {running ? (
        <OperationProgress label={install?.message || "جاري تجهيز SQL Server…"} percent={install?.percent ?? undefined} />
      ) : finished && !slowCheck ? (
        <OperationProgress label="تم تثبيت SQL Server. جاري التحقق من تشغيله على هذا الجهاز…" percent={100} />
      ) : finished ? (
        <p className="form-error" role="alert">
          ثُبّت SQL Server، لكن خدمة VellPOS لا تستطيع الاتصال به بعد. أعد تشغيل الحاسوب ثم افتح هذه الصفحة؛
          وإن بقيت الرسالة، اضغط «إعادة محاولة تثبيت SQL Server».
        </p>
      ) : null}
      {!running && (!finished || slowCheck) ? (
        <>
          <label className="check-line">
            <input type="checkbox" checked={accepted} onChange={(event) => setAccepted(event.target.checked)} />
            <span>
              أوافق على{" "}
              <a href="https://aka.ms/useterms" target="_blank" rel="noreferrer">شروط ترخيص Microsoft SQL Server</a>
              {" "}(الإصدار المجاني Express).
            </span>
          </label>
          <button className="primary-button" type="button" disabled={!accepted} onClick={() => void start()}>
            {failed || finished ? "إعادة محاولة تثبيت SQL Server" : "تثبيت SQL Server على هذا الجهاز"}
          </button>
        </>
      ) : null}
      {failed && !running && install?.message ? <p className="form-error">{install.message}</p> : null}
      {notice ? <p className="form-error">{notice}</p> : null}
      {notice.includes("قديمة") ? (
        <button className="ghost-button" type="button" onClick={onUpdateService}>تحديث خدمة VellPOS</button>
      ) : null}
    </div>
  );
}
