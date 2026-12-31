import { Lock, Pencil, RefreshCw } from "lucide-react";
import { useEffect, useMemo, useRef, useState, type CSSProperties } from "react";
import type { LabelItem } from "../api/labels";
import { labelBoxes, labelHtml, labelProblem, type LabelContent, type LabelPaper, type LabelShow } from "../labels/layout";
import type { LabelPrinters } from "../labels/printers";
import { WaitingText } from "./Waiting";

const EXAMPLE = { itemName: "اسم الصنف", details: "الحجم واللون", itemNumber: "01234567", price: 25 };

/** batch: ملصقات الدفعة كلها، لأن توزيع الأسطر واحد لها. */
export function LabelFace({ paper, show, company, batch, item = EXAMPLE }: { paper: LabelPaper; show: LabelShow; company: string; batch?: LabelContent[]; item?: Pick<LabelItem, "itemName" | "details" | "itemNumber" | "price"> }) {
  const scale = Math.min(250 / paper.width, 190 / paper.height);
  const { html, problem } = useMemo(() => {
    const content = { name: item.itemName, details: item.details, number: item.itemNumber, price: item.price };
    const boxes = labelBoxes(paper, show, batch?.length ? batch : [content], company);
    return { html: labelHtml(content, boxes, show, company), problem: labelProblem(content.number, boxes) };
  }, [paper, show, company, batch, item.itemName, item.details, item.itemNumber, item.price]);
  return (
    <div className="labels-face-box">
      <div
        className={paper.round ? "labels-face is-round" : "labels-face"}
        role="img"
        aria-label={`معاينة الملصق: ${item.itemName}`}
        dir="ltr"
        style={{ width: paper.width * scale, height: paper.height * scale, "--u": `${scale}px` } as CSSProperties}
        dangerouslySetInnerHTML={{ __html: html }}
      />
      {problem ? <p className="labels-none">{problem}</p> : null}
    </div>
  );
}

/** رسم مصغر للورقة: المظلل يُطبع، والضغط على خانة يبدأ منها. */
export function LabelSheet({ paper, filled, start, onStart }: { paper: LabelPaper; filled: number; start: number; onStart?: (index: number) => void }) {
  const rows = paper.kind === "roll" ? 4 : paper.rows;
  const step = paper.height + (paper.kind === "roll" ? 3 : paper.gapY);
  const pageHeight = paper.kind === "roll" ? rows * step + 1 : paper.pageHeight;
  const scale = Math.min(130 / paper.pageWidth, 180 / pageHeight);
  return (
    <div className={paper.kind === "roll" ? "labels-sheet is-roll" : "labels-sheet"} style={{ width: paper.pageWidth * scale, height: pageHeight * scale }}>
      {Array.from({ length: rows * paper.columns }, (_, index) => {
        const column = paper.columns - 1 - (index % paper.columns);
        const top = paper.marginTop + Math.floor(index / paper.columns) * step + (paper.kind === "roll" ? 1.5 : 0);
        const first = onStart ? start : 0;
        const on = index >= first && index < first + filled;
        const props = {
          className: `${on ? "is-on" : ""}${paper.round ? " is-round" : ""}${onStart && index === start ? " is-start" : ""}`,
          style: { left: (paper.marginLeft + column * (paper.width + paper.gapX)) * scale, top: top * scale, width: paper.width * scale, height: paper.height * scale },
        };
        return onStart
          ? <button key={index} type="button" aria-label={`ابدأ من الملصق ${index + 1}`} aria-pressed={index === start} onClick={() => onStart(index)} {...props} />
          : <i key={index} {...props} />;
      })}
    </div>
  );
}

/** تفعيل طباعة الباركود مرة واحدة على كمبيوتر المحل السحابي (labels/helper.ts). */
function HelperSetup({ onSetup, onRefresh }: { onSetup: (stopped: () => boolean) => Promise<string>; onRefresh: () => Promise<void> }) {
  const [waiting, setWaiting] = useState(false);
  const [problem, setProblem] = useState("");
  const gone = useRef(false);
  useEffect(() => { gone.current = false; return () => { gone.current = true; }; }, []);
  const activate = () => {
    setWaiting(true);
    setProblem("");
    void onSetup(() => gone.current).then((text) => { if (!gone.current) { setProblem(text); setWaiting(false); } });
  };
  return (
    <div className="labels-pin is-help" role="group" aria-label="تفعيل طباعة الباركود">
      <b>فعّل طباعة الباركود على هذا الكمبيوتر، مرة واحدة</b>
      <ol className="labels-steps">
        <li>اضغط «تفعيل طباعة الباركود»، وافتح الملف الذي ينزل، واضغط «نعم».</li>
        <li>اختر طابعة الباركود وطابعة الوصولات في النافذة الصغيرة. قد يُغلق البرنامج ويُفتح من جديد.</li>
        <li>عند أول طباعة يسألك المتصفح: ضع إشارة «السماح دائماً» واضغط «فتح».</li>
      </ol>
      <button type="button" className="labels-button is-dark" disabled={waiting} onClick={activate}>تفعيل طباعة الباركود</button>
      {waiting ? <p className="labels-hint" role="status">نزل الملف. افتحه من تنزيلات المتصفح، وستظهر الطابعات هنا وحدها.</p> : null}
      {problem ? <p className="labels-none" role="alert">{problem}</p> : null}
      <button type="button" className="labels-link" disabled={waiting} onClick={() => void onRefresh()}>فعّلته من قبل؟ اقرأ الطابعات</button>
      <small>ملف واحد للوصل والباركود. ليس خدمة ولا برنامجاً يبقى شغالاً.</small>
    </div>
  );
}

/** طابعة الباركود: تُختار وتُثبَّت مرة على هذا الجهاز، و«تغيير» يعدّلها لاحقاً. */
export function PrinterPin({ printers, value, onPin, onRefresh, onSetup }: { printers: LabelPrinters | null; value: string; onPin: (name: string) => void; onRefresh: () => Promise<void>; onSetup: (stopped: () => boolean) => Promise<string> }) {
  const [editing, setEditing] = useState(false);
  const [choice, setChoice] = useState("");
  const [reading, setReading] = useState(false);
  if (!printers || reading) return <WaitingText className="labels-hint">جاري قراءة الطابعات…</WaitingText>;
  const refresh = () => { setReading(true); void onRefresh().finally(() => setReading(false)); };
  if (printers.canSetup) return <HelperSetup onSetup={onSetup} onRefresh={onRefresh} />;
  if (printers.via === "window") return <p className="labels-hint">الطباعة من هذا الجهاز تفتح نافذة الطباعة: اختر طابعة الباركود منها أول مرة، والمقياس 100%، وبلا هوامش. يتذكر المتصفح عادةً آخر طابعة اخترتها.</p>;
  const found = printers.printers.some((printer) => printer.name === value);
  if (value && !editing) {
    return (
      <div className="labels-pin" role="group" aria-label="طابعة الباركود">
        <span><Lock aria-hidden="true" /><span><small>طابعة الباركود المثبّتة</small><b dir="auto">{value}</b></span></span>
        <button type="button" className="labels-button" onClick={() => { setChoice(found ? value : ""); setEditing(true); }}><Pencil aria-hidden="true" />تغيير</button>
        {found ? null : <p className="labels-none">هذه الطابعة غير موجودة على هذا الجهاز الآن.</p>}
      </div>
    );
  }
  if (printers.printers.length === 0) return <div className="labels-pin is-open"><p className="labels-none">لا توجد طابعة معرّفة على هذا الجهاز.</p><button type="button" className="labels-button" onClick={refresh}><RefreshCw aria-hidden="true" />تحديث</button></div>;
  return (
    <div className="labels-pin is-open" role="group" aria-label="طابعة الباركود">
      <label className="labels-printer">طابعة الباركود
        <select value={choice} onChange={(event) => setChoice(event.target.value)}>
          <option value="">اختر الطابعة</option>
          {printers.printers.map((printer) => <option key={printer.name} value={printer.name}>{printer.name}{printer.isDefault ? " (الافتراضية)" : ""}</option>)}
        </select>
      </label>
      <button type="button" className="labels-button is-dark" disabled={!choice} onClick={() => { onPin(choice); setEditing(false); }}><Lock aria-hidden="true" />تثبيت الطابعة</button>
      {printers.via === "helper" ? <button type="button" className="labels-button" onClick={refresh}><RefreshCw aria-hidden="true" />تحديث القائمة</button> : null}
      {value ? <button type="button" className="labels-button" onClick={() => setEditing(false)}>إلغاء</button> : null}
    </div>
  );
}
