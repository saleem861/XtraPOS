import { useMemo, type CSSProperties } from "react";
import type { LabelItem } from "../api/labels";
import { labelBoxes, labelHtml, labelProblem, type LabelPaper, type LabelShow } from "../labels/layout";
import type { LocalPrinterList } from "../pos/receiptPrinter";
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

export function PrinterSelect({ printers, value, onChange }: { printers: LocalPrinterList | null; value: string; onChange: (name: string) => void }) {
  if (!printers) return <WaitingText className="labels-hint">جاري قراءة الطابعات…</WaitingText>;
  if (!printers.supported) return <p className="labels-hint">الطباعة من هذا الجهاز تفتح نافذة الطباعة: اختر الطابعة منها، والمقياس 100%، وبلا هوامش.</p>;
  if (printers.printers.length === 0) return <p className="labels-none">لا توجد طابعة معرّفة على هذا الجهاز.</p>;
  const known = printers.printers.some((printer) => printer.name === value);
  return (
    <label className="labels-printer">الطابعة
      <select value={value} onChange={(event) => onChange(event.target.value)}>
        <option value="">طابعة ويندوز الافتراضية</option>
        {value && !known ? <option value={value}>{value} (غير موجودة)</option> : null}
        {printers.printers.map((printer) => <option key={printer.name} value={printer.name}>{printer.name}</option>)}
      </select>
    </label>
  );
}
