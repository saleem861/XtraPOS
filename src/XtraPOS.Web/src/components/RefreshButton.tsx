import { RefreshCw } from "lucide-react";
import { useEffect, useState } from "react";
import {
  BEFORE_REFRESH,
  canReloadNow,
  hasTypedWork,
  installRefreshTracking,
  reloadPage,
  writesSettled,
  type BeforeRefreshDetail,
} from "../pwa/refreshPage";

type Question = "typed" | "saving" | "offline";

const QUESTIONS: Record<Question, { title: string; message: string }> = {
  typed: { title: "العمل غير محفوظ", message: "ما كتبته في هذه الشاشة ولم تحفظه سيضيع عند التحديث." },
  saving: { title: "الحفظ لم ينتهِ", message: "ما زال حفظ العملية الأخيرة جارياً. انتظر قليلاً ثم حدّث." },
  offline: { title: "لا يوجد اتصال", message: "لا يمكن تحديث الصفحة الآن. حاول عند عودة الاتصال." },
};

/** رمز «تحديث» في هيدر الموبايل، على يمين «الرئيسية». */
export function RefreshButton() {
  const [busy, setBusy] = useState(false);
  const [question, setQuestion] = useState<Question | null>(null);
  useEffect(() => installRefreshTracking(), []);

  async function refresh(force = false) {
    setQuestion(null);
    if (!force) {
      const detail: BeforeRefreshDetail = { checked: false };
      const allowed = window.dispatchEvent(new CustomEvent(BEFORE_REFRESH, { cancelable: true, detail }));
      if (!allowed) return;
      if (!detail.checked && hasTypedWork()) { setQuestion("typed"); return; }
    }
    setBusy(true);
    const problem: Question | null = !(await canReloadNow()) ? "offline" : !(await writesSettled()) ? "saving" : null;
    if (problem) {
      setBusy(false);
      setQuestion(problem);
      return;
    }
    reloadPage();
  }

  return (
    <>
      <button
        className={`topbar-pill topbar-refresh${busy ? " is-busy" : ""}`}
        type="button"
        aria-label="تحديث"
        disabled={busy}
        onClick={() => void refresh()}
      >
        <RefreshCw aria-hidden="true" />
      </button>
      {question ? (
        <div className="inventory-dialog" role="dialog" aria-modal="true" aria-label={QUESTIONS[question].title}>
          <div className="inventory-dialog-card">
            <strong>{QUESTIONS[question].title}</strong>
            <p>{QUESTIONS[question].message}</p>
            <div className="inventory-dialog-actions">
              {question === "typed" ? (
                <button type="button" className="danger-button" onClick={() => void refresh(true)}>تحديث دون حفظ</button>
              ) : null}
              <button type="button" className="ghost-button" onClick={() => setQuestion(null)}>{question === "typed" ? "إلغاء" : "إغلاق"}</button>
            </div>
          </div>
        </div>
      ) : null}
    </>
  );
}
