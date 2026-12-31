import { ArrowDown, ArrowLeft, ArrowRight, ArrowUp, Plus, Printer, RefreshCw, RotateCcw, Save, Trash2 } from "lucide-react";
import { useState } from "react";
import type { LabelsClient } from "../api/labels";
import { normalizeDigits } from "../inventory/inventoryRules";
import { A4, agentRequest, labelsHtml, paperNote, paperProblem, perPage, PRESETS, type LabelPaper } from "../labels/layout";
import { openLabelsWindow } from "../labels/printWindow";
import type { LabelSettings } from "../labels/settings";
import type { LabelPrinters } from "../labels/printers";
import { LabelFace, LabelSheet, PrinterPin } from "./LabelPreview";
import { ScreenHeader } from "./ScreenHeader";
import { SuccessToast, type SuccessNotice } from "./SuccessToast";
import { Waiting } from "./Waiting";

type NumberKey = "width" | "height" | "columns" | "rows" | "gapX" | "gapY" | "marginLeft" | "marginTop" | "pageWidth";

const FIELDS: { key: NumberKey; label: string; whole?: boolean; sheetOnly?: boolean; rollOnly?: boolean }[] = [
  { key: "width", label: "عرض الملصق" },
  { key: "height", label: "ارتفاع الملصق" },
  { key: "columns", label: "عدد الملصقات بالصف", whole: true },
  { key: "rows", label: "عدد الصفوف بالورقة", whole: true, sheetOnly: true },
  { key: "gapX", label: "الفراغ بين ملصقين" },
  { key: "gapY", label: "الفراغ بين صفين", sheetOnly: true },
  { key: "marginLeft", label: "الهامش الجانبي" },
  { key: "marginTop", label: "الهامش العلوي", sheetOnly: true },
  { key: "pageWidth", label: "عرض الرول كاملاً", rollOnly: true },
];

/** قواعد الشكل: الرول صف واحد بارتفاع الملصق، وA4 مقاسه ثابت، والدائري ارتفاعه كعرضه. */
function shape(paper: LabelPaper): LabelPaper {
  const next = paper.round ? { ...paper, height: paper.width } : paper;
  return next.kind === "roll"
    ? { ...next, rows: 1, gapY: 0, marginTop: 0, pageHeight: next.height }
    : { ...next, pageWidth: A4.width, pageHeight: A4.height };
}

/** «إعداد الورق والطابعة»: مرة واحدة لكل جهاز. يُحفظ على الجهاز نفسه لأن لكل جهاز طابعته. */
export function LabelPaperScreen({ company, client, settings, printers, onRefreshPrinters, onSetup, onPin, onSave, onBack }: {
  company: string;
  client: LabelsClient;
  settings: LabelSettings;
  printers: LabelPrinters | null;
  onRefreshPrinters: () => Promise<void>;
  onSetup: (stopped: () => boolean) => Promise<string>;
  /** التثبيت يُحفظ فوراً، دون انتظار «حفظ على هذا الجهاز». */
  onPin: (paperId: string, name: string) => void;
  onSave: (settings: LabelSettings) => boolean;
  onBack: () => void;
}) {
  const [draft, setDraft] = useState<LabelSettings>(settings);
  const [typed, setTyped] = useState<Partial<Record<NumberKey, string>>>({});
  const [busy, setBusy] = useState("");
  const [error, setError] = useState("");
  const [notice, setNotice] = useState<SuccessNotice | null>(null);
  const paper = draft.papers.find((entry) => entry.id === draft.paperId) ?? draft.papers[0];
  const preset = PRESETS.find((entry) => entry.id === paper.id);
  const problem = paperProblem(paper);
  const dirty = JSON.stringify(draft) !== JSON.stringify(settings);
  const drawable = !problem || perPage(paper) <= 200 && paper.width > 0 && paper.height > 0 && paper.columns > 0 && paper.rows > 0;

  function change(patch: Partial<LabelPaper>) {
    setError("");
    setDraft((current) => ({ ...current, papers: current.papers.map((entry) => entry.id === paper.id ? shape({ ...entry, ...patch }) : entry) }));
  }

  function select(paperId: string) {
    setDraft((current) => ({ ...current, paperId }));
    setTyped({});
    setError("");
  }

  function typeNumber(key: NumberKey, value: string, whole?: boolean) {
    const clean = normalizeDigits(value).replace("٫", ".").replace(",", ".").replace(whole ? /\D/g : /[^\d.]/g, "").slice(0, 6);
    setTyped((current) => ({ ...current, [key]: clean }));
    change({ [key]: clean === "" ? Number.NaN : Number(clean) });
  }

  function add() {
    const created = shape({ ...PRESETS[0], id: crypto.randomUUID(), name: "ورق جديد" });
    setDraft((current) => ({ ...current, papers: [...current.papers, created], paperId: created.id }));
    setTyped({});
  }

  function removePaper() {
    setDraft((current) => {
      const papers = current.papers.filter((entry) => entry.id !== paper.id);
      return { ...current, papers, paperId: papers[0].id };
    });
    setTyped({});
  }

  function save() {
    const bad = draft.papers.find((entry) => paperProblem(entry));
    if (bad) { select(bad.id); setError(`${bad.name}: ${paperProblem(bad)}`); return; }
    if (!onSave(draft)) { setError("تعذر الحفظ على هذا الجهاز: ذاكرة المتصفح ممتلئة أو ممنوعة."); return; }
    setNotice({ id: Date.now(), title: "حُفظ إعداد الورق على هذا الجهاز" });
  }

  async function test() {
    if (problem || busy) return;
    if (!printers) { setError("جاري قراءة الطابعات. انتظر لحظة ثم اطبع."); return; }
    if (printers.canSetup && paper.kind === "roll") { setError("فعّل طباعة الباركود على هذا الكمبيوتر أولاً."); return; }
    if (printers.via !== "window" && !draft.printers[paper.id]) { setError("اختر طابعة الباركود واضغط «تثبيت الطابعة» أولاً."); return; }
    setBusy("جاري إرسال ورقة التجربة…");
    setError("");
    const job = {
      paper,
      company,
      show: { company: true, name: true, details: true, price: true },
      labels: [{ name: "تجربة المقاس", details: paper.name, number: "01234567", price: 25 }],
      pages: [Array<number>(perPage(paper)).fill(0)],
      outline: true,
    };
    try {
      const direct = await client.print(agentRequest(crypto.randomUUID(), draft.printers[paper.id] ?? "", job), printers);
      const opened = direct.unsupported && openLabelsWindow(labelsHtml(job));
      if (direct.ok || opened) setNotice({ id: Date.now(), title: opened ? "فُتحت نافذة الطباعة" : "أُرسلت ورقة التجربة إلى الطابعة", detail: "إن لم تقع الحدود على الملصقات، حرّك الطباعة بالأسهم." });
      if (direct.later) void direct.later.then((final) => { if (!final.ok) { setNotice(null); setError(`لم تُطبع: ${final.message}`); } });
      if (!direct.ok && !opened) setError(`لم تُرسل: ${direct.unsupported ? "تعذر فتح نافذة الطباعة." : direct.message}`);
    } finally {
      setBusy("");
    }
  }

  const nudge = (dx: number, dy: number) => change({ dx: Math.round((paper.dx + dx) * 10) / 10, dy: Math.round((paper.dy + dy) * 10) / 10 });

  return (
    <section className="new-customer sales-review cash-errors labels" dir="rtl" aria-label="إعداد الورق والطابعة">
      <ScreenHeader title="إعداد الورق والطابعة" onBack={onBack} />
      <div className="cash-errors-body labels-body">
        <div className="labels-main">
          <div className="labels-panel labels-setup">
            <div className="labels-papers" role="group" aria-label="أنواع الورق">
              {draft.papers.map((entry) => (
                <button key={entry.id} type="button" aria-pressed={entry.id === paper.id} onClick={() => select(entry.id)}>
                  <b>{entry.name}</b><small>{paperProblem(entry) ? "مقاس غير مكتمل" : paperNote(entry)}</small>
                </button>
              ))}
              <button type="button" className="is-add" disabled={draft.papers.length >= 12} onClick={add}><Plus aria-hidden="true" /><b>ورق جديد</b></button>
            </div>
            <div className="labels-fields">
              <label className="is-wide">اسم الورق<input type="text" maxLength={40} value={paper.name} onChange={(event) => change({ name: event.target.value })} /></label>
              <label>النوع
                <select value={paper.kind} onChange={(event) => { setTyped({}); change({ kind: event.target.value as LabelPaper["kind"] }); }}>
                  <option value="roll">رول</option><option value="sheet">ورق A4</option>
                </select>
              </label>
              <label>شكل الملصق
                <select value={paper.round ? "round" : "rect"} onChange={(event) => { setTyped({}); change({ round: event.target.value === "round" }); }}>
                  <option value="rect">مستطيل</option><option value="round">دائري</option>
                </select>
              </label>
              {FIELDS.filter((field) => !(field.sheetOnly && paper.kind === "roll") && !(field.rollOnly && paper.kind !== "roll") && !(field.key === "height" && paper.round)).map((field) => (
                <label key={field.key}>{field.key === "width" && paper.round ? "قطر الملصق" : field.label}
                  <span className="labels-unit">
                    <input type="text" inputMode={field.whole ? "numeric" : "decimal"} value={typed[field.key] ?? (Number.isFinite(paper[field.key]) ? String(paper[field.key]) : "")} onFocus={(event) => event.currentTarget.select()} onChange={(event) => typeNumber(field.key, event.target.value, field.whole)} />
                    {field.whole ? null : <small>ملم</small>}
                  </span>
                </label>
              ))}
            </div>
            {problem ? <p className="labels-none" role="status">{problem}</p> : <p className="labels-fits" role="status">المقاسات صحيحة: الملصقات تتسع في الورق.</p>}
            <div className="labels-setup-actions">
              {preset ? <button type="button" className="labels-button" onClick={() => { setTyped({}); change({ ...preset }); }}><RotateCcw aria-hidden="true" />المقاس الأصلي</button> : null}
              {!preset && draft.papers.length > 1 ? <button type="button" className="labels-button is-danger" onClick={removePaper}><Trash2 aria-hidden="true" />حذف هذا الورق</button> : null}
            </div>
          </div>
        </div>
        <aside className="labels-side labels-panel" aria-label="الطابعة والتجربة">
          <header><strong>الطابعة لهذا الورق</strong><button type="button" onClick={() => void onRefreshPrinters()}><RefreshCw aria-hidden="true" />تحديث</button></header>
          <PrinterPin key={paper.id} printers={printers} value={draft.printers[paper.id] ?? ""} onRefresh={onRefreshPrinters} onSetup={onSetup}
            onPin={(name) => { setError(""); onPin(paper.id, name); setDraft((current) => ({ ...current, printers: { ...current.printers, [paper.id]: name } })); }} />
          {drawable ? (
            <div className="labels-preview">
              <LabelFace paper={paper} show={draft.show} company={company} />
              <div className="labels-sheet-box"><LabelSheet paper={paper} filled={perPage(paper) * 4} start={0} /></div>
            </div>
          ) : null}
          <button type="button" className="labels-button is-wide" disabled={!!problem || !!busy} onClick={() => void test()}><Printer aria-hidden="true" />اطبع ورقة تجربة</button>
          <label className="labels-turn"><input type="checkbox" checked={paper.turn === true} onChange={(event) => change({ turn: event.target.checked })} />طلعت الملصقات بالطول؟ اقلب الاتجاه</label>
          <div className="labels-nudge" role="group" aria-label="تحريك الطباعة نصف ملم">
            <span>الطباعة مزاحة؟ كل ضغطة نصف ملم</span>
            <div>
              <button type="button" aria-label="إلى اليمين" onClick={() => nudge(0.5, 0)}><ArrowRight aria-hidden="true" /></button>
              <button type="button" aria-label="إلى الأعلى" onClick={() => nudge(0, -0.5)}><ArrowUp aria-hidden="true" /></button>
              <button type="button" aria-label="إلى الأسفل" onClick={() => nudge(0, 0.5)}><ArrowDown aria-hidden="true" /></button>
              <button type="button" aria-label="إلى اليسار" onClick={() => nudge(-0.5, 0)}><ArrowLeft aria-hidden="true" /></button>
            </div>
            <small>الإزاحة الآن: أفقياً <bdi>{paper.dx}</bdi> ملم، وعمودياً <bdi>{paper.dy}</bdi> ملم</small>
          </div>
          {error ? <p className="form-error" role="alert">{error}</p> : null}
          <button type="button" className="labels-print" disabled={!dirty} onClick={save}><Save aria-hidden="true" />حفظ على هذا الجهاز</button>
        </aside>
      </div>
      {busy ? <Waiting variant="overlay" label={busy} /> : null}
      <SuccessToast notice={notice} onClose={() => setNotice(null)} />
    </section>
  );
}
