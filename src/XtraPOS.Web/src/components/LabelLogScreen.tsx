import { Printer, RotateCcw } from "lucide-react";
import { useCallback, useEffect, useState } from "react";
import type { LabelJob, LabelsClient } from "../api/labels";
import { formatDateTime } from "../dateFormat";
import { itemsText, labelsText } from "../labels/rows";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";

const statusText = (job: LabelJob) =>
  job.status === "Sent" ? "أُرسلت إلى الطابعة" : job.status === "Window" ? "فُتحت نافذة الطباعة" : `لم تُرسل${job.statusNote ? `: ${job.statusNote}` : ""}`;

/** «سجل الطباعة»: من طبع ومتى وكم. «إعادة الطباعة» تعيد القائمة إلى الشاشة بأسعار اليوم، ولا تطبع وحدها. */
export function LabelLogScreen({ client, onReprint, onBack }: { client: LabelsClient; onReprint: (job: LabelJob) => void; onBack: () => void }) {
  const [jobs, setJobs] = useState<LabelJob[]>([]);
  const [more, setMore] = useState(false);
  const [busy, setBusy] = useState(true);
  const [error, setError] = useState("");

  const load = useCallback(async (before?: string) => {
    setBusy(true);
    setError("");
    try {
      const page = await client.jobs(before);
      setJobs((current) => before ? [...current, ...page.jobs] : page.jobs);
      setMore(page.more);
    } catch (cause) {
      setError(cause instanceof Error && cause.message ? cause.message : "تعذر تحميل سجل الطباعة.");
    } finally {
      setBusy(false);
    }
  }, [client]);
  // eslint-disable-next-line react-hooks/set-state-in-effect
  useEffect(() => { void load(); }, [load]);

  return (
    <section className="new-customer sales-review cash-errors labels" dir="rtl" aria-label="سجل طباعة الباركود">
      <ScreenHeader title="سجل الطباعة" onBack={onBack} />
      <div className="cash-errors-body">
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        {!busy && !error && jobs.length === 0 ? <p className="labels-empty labels-panel">لم تُطبع ملصقات من هذا الفرع بعد.</p> : null}
        <ul className="labels-log" aria-label="عمليات الطباعة">
          {jobs.map((job) => (
            <li key={job.jobId} className="labels-panel">
              <div>
                <b>{labelsText(job.labelCount)} · {itemsText(job.itemCount)}</b>
                <span className={job.status === "Failed" ? "is-failed" : "is-sent"}>{statusText(job)}</span>
              </div>
              <p>{job.lines.slice(0, 3).map((line) => `${line.itemName ?? line.itemNumber} (${line.count})`).join("، ")}{job.lines.length > 3 ? ` و${job.lines.length - 3} غيرها` : ""}</p>
              <small>{formatDateTime(job.createdAt)} · {job.userName}{job.deviceName ? ` · ${job.deviceName}` : ""}</small>
              <small><Printer aria-hidden="true" />{job.paperName}{job.printerName ? ` · ${job.printerName}` : ""}</small>
              <button type="button" className="labels-button" onClick={() => onReprint(job)}><RotateCcw aria-hidden="true" />إعادة الطباعة</button>
            </li>
          ))}
        </ul>
        {busy ? <Waiting label="جاري تحميل السجل…" /> : more ? <button type="button" className="labels-button" onClick={() => void load(jobs.at(-1)?.createdAt)}>عرض الأقدم</button> : null}
      </div>
    </section>
  );
}
