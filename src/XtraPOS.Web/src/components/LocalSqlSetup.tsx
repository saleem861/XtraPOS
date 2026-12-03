import { useState } from "react";
import { isLocalSqlInstallRunning, requestLocalSqlInstall, type LocalSqlInstallState } from "../setup/branchAgentLocal";
import { OperationProgress } from "./OperationProgress";

/**
 * «على هذا الجهاز» ولا يوجد SQL Server: خدمة VellPOS تُنزّله من Microsoft وتثبّته بصمت (SQL Server 2022 Express،
 * نسخة VELLPOS، دخول ويندوز بلا كلمة مرور). يُعاد استعماله في كل مسار يحتاج قاعدة على هذا الحاسوب.
 */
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

  async function start() {
    setRequesting(true);
    setNotice("");
    const result = await requestLocalSqlInstall();
    setRequesting(false);
    if (result === "outdated") setNotice("خدمة VellPOS على هذا الجهاز قديمة ولا تستطيع تثبيت SQL Server. حدّثها أولاً.");
    else if (result === "refused") setNotice("رفضت خدمة VellPOS الطلب. افتح هذه الصفحة من موقع XtraPOS.");
    else if (result === "unreachable") setNotice("تعذر الوصول إلى خدمة VellPOS على هذا الجهاز.");
  }

  return (
    <div className="local-sql-setup">
      <p className="form-notice">
        لا يوجد SQL Server على هذا الجهاز. يستطيع VellPOS تنزيله من Microsoft وتثبيته تلقائياً، بلا أي إعدادات أو كلمات مرور.
        يأخذ عادة بين 5 و15 دقيقة حسب سرعة الإنترنت.
      </p>
      {running ? (
        <OperationProgress label={install?.message || "جاري تجهيز SQL Server…"} />
      ) : (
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
            {failed ? "إعادة محاولة تثبيت SQL Server" : "تثبيت SQL Server على هذا الجهاز"}
          </button>
        </>
      )}
      {failed && !running && install?.message ? <p className="form-error">{install.message}</p> : null}
      {notice ? <p className="form-error">{notice}</p> : null}
      {notice.includes("قديمة") ? (
        <button className="ghost-button" type="button" onClick={onUpdateService}>تحديث خدمة VellPOS</button>
      ) : null}
    </div>
  );
}
