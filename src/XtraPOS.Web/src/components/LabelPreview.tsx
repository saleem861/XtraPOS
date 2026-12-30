import { Download, Lock, Pencil, RefreshCw } from "lucide-react";
import { useMemo, useState, type CSSProperties } from "react";
import type { LabelItem } from "../api/labels";
import { labelBoxes, labelHtml, labelProblem, type LabelPaper, type LabelShow } from "../labels/layout";
import { SERVICE_SETUP_URL, type LabelPrinters } from "../labels/printers";
import { WaitingText } from "./Waiting";

const EXAMPLE = { itemName: "اسم الصنف", details: "الحجم واللون", itemNumber: "01234567", price: 25 };

export function LabelFace({ paper, show, item = EXAMPLE }: { paper: LabelPaper; show: LabelShow; item?: Pick<LabelItem, "itemName" | "details" | "itemNumber" | "price"> }) {
  const scale = Math.min(250 / paper.width, 190 / paper.height);
  const problem = labelProblem(item.itemNumber, paper, show);
  const html = useMemo(
    () => labelHtml({ name: item.itemName, details: item.details, number: item.itemNumber, price: item.price }, labelBoxes(paper, show)),
    [paper, show, item.itemName, item.details, item.itemNumber, item.price],
  );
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

/** طابعة الباركود: تُختار وتُثبَّت مرة على هذا الجهاز، و«تغيير» يعدّلها لاحقاً. */
export function PrinterPin({ printers, value, onPin, onRefresh }: { printers: LabelPrinters | null; value: string; onPin: (name: string) => void; onRefresh: () => Promise<void> }) {
  const [editing, setEditing] = useState(false);
  const [choice, setChoice] = useState("");
  const [reading, setReading] = useState(false);
  if (!printers || reading) return <WaitingText className="labels-hint">جاري قراءة الطابعات…</WaitingText>;
  const refresh = () => { setReading(true); void onRefresh().finally(() => setReading(false)); };
  if (printers.via === "window") {
    if (!printers.service) return <p className="labels-hint">الطباعة من هذا الجهاز تفتح نافذة الطباعة: اختر الطابعة منها، والمقياس 100%، وبلا هوامش.</p>;
    return (
      <div className="labels-service" role="group" aria-label="طابعة الباركود">
        <strong>{printers.service === "outdated" ? "حدّث خدمة VellPOS لتثبيت طابعة الباركود" : "لتثبيت طابعة الباركود على هذا الكمبيوتر"}</strong>
        <span>نزّل خدمة VellPOS وشغّلها مرة واحدة، ثم اضغط «تحديث». بعدها تطبع الشاشة على طابعتك مباشرة.</span>
        <div>
          <a className="labels-button is-dark" href={SERVICE_SETUP_URL} download><Download aria-hidden="true" />تنزيل الخدمة</a>
          <button type="button" className="labels-button" onClick={refresh}><RefreshCw aria-hidden="true" />تحديث</button>
        </div>
        <small>حتى ذلك الوقت تُفتح نافذة الطباعة: اختر الطابعة، ومقاس ورق الملصقات، والاتجاه «عمودي»، والمقياس 100%.</small>
      </div>
    );
  }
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
      {value ? <button type="button" className="labels-button" onClick={() => setEditing(false)}>إلغاء</button> : null}
    </div>
  );
}
