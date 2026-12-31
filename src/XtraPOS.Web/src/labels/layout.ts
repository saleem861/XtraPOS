import { isMobileDevice } from "../centralHost/mobile";
import { code128, codeProblem, moduleCount, QUIET } from "./code128";

/** ورق الملصقات. كل المقاسات بالمليمتر. الرول: كل صف صفحة، وارتفاع الصفحة هو ارتفاع الملصق (الفراغ بين الصفوف تضبطه الطابعة). */
export interface LabelPaper {
  id: string;
  name: string;
  kind: "roll" | "sheet";
  round: boolean;
  width: number;
  height: number;
  columns: number;
  rows: number;
  gapX: number;
  gapY: number;
  marginLeft: number;
  marginTop: number;
  pageWidth: number;
  pageHeight: number;
  /** إزاحة الطباعة على هذا الجهاز: يمين/يسار وأعلى/أسفل. */
  dx: number;
  dy: number;
  /** تعريف الطابعة يلفّ الصف ربع دورة (تطلع الملصقات بالطول): يُطلب منه الاتجاه الآخر. */
  turn?: boolean;
}

export const A4 = { width: 210, height: 297 };

export const PRESETS: LabelPaper[] = [
  { id: "roll", name: "رول", kind: "roll", round: false, width: 50, height: 25, columns: 2, rows: 1, gapX: 3, gapY: 0, marginLeft: 1, marginTop: 0, pageWidth: 105, pageHeight: 25, dx: 0, dy: 0 },
  { id: "round", name: "A4 دائري", kind: "sheet", round: true, width: 55, height: 55, columns: 3, rows: 5, gapX: 7.5, gapY: 3, marginLeft: 15, marginTop: 5, pageWidth: 210, pageHeight: 297, dx: 0, dy: 0 },
  { id: "a4", name: "A4 مستطيل", kind: "sheet", round: false, width: 70, height: 37, columns: 3, rows: 8, gapX: 0, gapY: 0, marginLeft: 0, marginTop: 0.5, pageWidth: 210, pageHeight: 297, dx: 0, dy: 0 },
];

export const perPage = (paper: LabelPaper) => paper.columns * paper.rows;

const mm = (value: number) => Number(value.toFixed(2)).toString();

export const paperNote = (paper: LabelPaper) =>
  paper.kind === "roll" ? `${mm(paper.width)}×${mm(paper.height)} ملم، ${paper.columns} بالصف`
    : `${perPage(paper)} ملصقاً، ${paper.round ? `${mm(paper.width)} ملم` : `${mm(paper.width)}×${mm(paper.height)}`}`;

/** سبب عدم صلاحية المقاس، أو null. */
export function paperProblem(paper: LabelPaper): string | null {
  const numbers = [paper.width, paper.height, paper.gapX, paper.gapY, paper.marginLeft, paper.marginTop, paper.pageWidth, paper.pageHeight, paper.dx, paper.dy];
  if (numbers.some((value) => !Number.isFinite(value))) return "أكمل كل المقاسات بالأرقام.";
  if (!paper.name.trim()) return "اكتب اسماً للورق.";
  if (paper.width < 15 || paper.height < 10) return "أصغر ملصق 15×10 ملم.";
  if (!Number.isInteger(paper.columns) || !Number.isInteger(paper.rows) || paper.columns < 1 || paper.rows < 1 || perPage(paper) > 200) return "عدد الملصقات بالصف والصفوف غير صحيح.";
  if (paper.gapX < 0 || paper.gapY < 0 || paper.marginLeft < 0 || paper.marginTop < 0) return "الهوامش والفراغات لا تكون سالبة.";
  if (paper.pageWidth > 330 || paper.pageHeight > 490) return "الورق أكبر من المسموح.";
  if (Math.abs(paper.dx) > 10 || Math.abs(paper.dy) > 10) return "أقصى إزاحة 10 ملم.";
  const across = paper.marginLeft + paper.columns * paper.width + (paper.columns - 1) * paper.gapX;
  const down = paper.marginTop + paper.rows * paper.height + (paper.rows - 1) * paper.gapY;
  if (across > paper.pageWidth + 0.05) return `الملصقات أعرض من الورق: تحتاج ${mm(across)} ملم، وعرض الورق ${mm(paper.pageWidth)} ملم.`;
  if (down > paper.pageHeight + 0.05) return `الملصقات أطول من الورق: تحتاج ${mm(down)} ملم، وطول الورق ${mm(paper.pageHeight)} ملم.`;
  return null;
}

/** خانات الصفحة بالترتيب الذي تُملأ به: من اليمين إلى اليسار ثم الصف التالي. */
export function paperCells(paper: LabelPaper): { x: number; y: number }[] {
  return Array.from({ length: perPage(paper) }, (_, index) => {
    const column = paper.columns - 1 - (index % paper.columns);
    const row = Math.floor(index / paper.columns);
    return { x: paper.marginLeft + column * (paper.width + paper.gapX), y: paper.marginTop + row * (paper.height + paper.gapY) };
  });
}

/** توزيع الملصقات على الصفحات: رقم الصنف في كل خانة، و-1 للفارغة. start: أول خانة فارغة على ورقة مستعملة. */
export function pagesFor(counts: number[], paper: LabelPaper, start = 0): number[][] {
  const size = perPage(paper);
  const first = paper.kind === "sheet" ? Math.min(Math.max(0, start), size - 1) : 0;
  const cells: number[] = Array<number>(first).fill(-1);
  counts.forEach((count, index) => { for (let copy = 0; copy < count; copy += 1) cells.push(index); });
  if (cells.length === first) return [];
  const pages: number[][] = [];
  for (let at = 0; at < cells.length; at += size) {
    const page = cells.slice(at, at + size);
    while (page.length < size) page.push(-1);
    pages.push(page);
  }
  return pages;
}

export interface LabelShow { company: boolean; name: boolean; details: boolean; price: boolean }

export interface LabelBox { kind: "company" | "name" | "bars" | "number" | "price"; x: number; y: number; w: number; h: number; size: number; lines: number }

const round2 = (value: number) => Math.round(value * 100) / 100;

/**
 * مكان كل عنصر داخل الملصق. هو نفسه للمعاينة ولطباعة المتصفح ولبرنامج الفرع.
 * اسم الشركة فوق واسم الصنف ملاصق للباركود (المالك 31 ديسمبر 2026)، فلا يُحجز سطر لا يكتب فيه أي ملصق من الدفعة.
 */
export function labelBoxes(paper: LabelPaper, show: LabelShow, labels: LabelContent[], company = ""): LabelBox[] {
  const { width, height, round } = paper;
  const inset = Math.max(1, Math.min(width, height) * (round ? 0.12 : 0.05));
  const nameWidth = round ? width * 0.7 : width - 2 * inset;
  const longName = labels.some((label) => nameWidth / Math.max(1, textWidth(label.name)) < 3);
  // «الحجم واللون» سطر تحت الاسم، في المكان نفسه.
  const nameLines = (show.name ? (longName ? 2 : 1) : 0) + (show.details && labels.some((label) => label.details.trim()) ? 1 : 0);
  // الرقم والسعر في سطر واحد تحت الباركود.
  const parts: { kind: LabelBox["kind"]; share: number; lines: number }[] = [
    ...(show.company && company.trim() ? [{ kind: "company" as const, share: 15, lines: 1 }] : []),
    ...(nameLines ? [{ kind: "name" as const, share: [0, 17, 29, 42][nameLines], lines: nameLines }] : []),
    { kind: "bars", share: 36, lines: 1 },
    { kind: "number", share: show.price ? 20 : 14, lines: 1 },
  ];
  const total = parts.reduce((sum, part) => sum + part.share, 0);
  const usable = height - 2 * inset;
  const heights = parts.map((part) => Math.min((part.share / total) * usable, part.kind === "bars" ? 18 : part.lines > 1 ? 7 * part.lines : 8));
  let y = inset + (usable - heights.reduce((sum, h) => sum + h, 0)) / 2;
  const boxes = parts.map((part, index): LabelBox => {
    const h = heights[index];
    // الملصق الدائري: عرض السطر هو وتر الدائرة عند أضيق طرفيه، مع ملم فراغ عن الحافة.
    const half = height / 2;
    const reach = Math.max(Math.abs(y - half), Math.abs(y + h - half));
    const w = round ? 2 * Math.sqrt(Math.max(1, (half - 1) ** 2 - reach ** 2)) : width - 2 * inset;
    const box = { kind: part.kind, x: (width - w) / 2, y, w, h, size: Math.min(h * 0.86 / (part.lines > 1 ? 1.15 * part.lines : 1.2), 5.2), lines: part.lines };
    y += h;
    return box;
  });
  const number = boxes.at(-1)!;
  if (show.price) {
    const full = number.w;
    boxes.push({ ...number, kind: "price", w: full * 0.47, x: number.x, size: Math.min(number.h * 0.82, 6) });
    number.x += full * 0.53;
    number.w = full * 0.47;
    number.size = Math.min(number.size, number.h * 0.6);
  }
  return boxes.map((box) => ({ ...box, x: round2(box.x), y: round2(box.y), w: round2(box.w), h: round2(box.h), size: round2(box.size) }));
}

/** أرفع خط نقبله: نقطتان من طابعة 203 نقطة هي 0.25 ملم، ودونها لا تُقرأ بثقة. */
const DOT = 25.4 / 203;
const MIN_MODULE = 2 * DOT;

/** عرض الخط الأرفع بالمليمتر داخل عرض معيّن، أو 0 إن لم يتسع الباركود. */
export function moduleWidth(bars: string, width: number): number {
  const fit = width / (moduleCount(bars) + 2 * QUIET);
  if (fit < MIN_MODULE - 0.001) return 0;
  return Math.min(4, Math.floor(fit / DOT + 0.01)) * DOT;
}

/** سبب عدم إمكان طباعة رقم الصنف على هذا الملصق، أو null. */
export function labelProblem(number: string, boxes: LabelBox[]): string | null {
  const problem = codeProblem(number);
  if (problem) return problem;
  const box = boxes.find((entry) => entry.kind === "bars")!;
  return moduleWidth(code128(number), box.w) ? null : "الرقم طويل على هذا الملصق. اختر ملصقاً أعرض.";
}

/** السعر كما هو دون تقريب: 12 ثم 12.50 ثم 12.255. */
export function priceText(price: number | null): string {
  if (price === null) return "";
  return `₪${price.toLocaleString("en-US", { useGrouping: false, minimumFractionDigits: Number.isInteger(price) ? 0 : 2, maximumFractionDigits: 4 })}`;
}

export interface LabelContent { name: string; details: string; number: string; price: number | null }

const escape = (text: string) => text.replace(/[&<>"']/g, (char) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[char]!);

/** تقدير عرض النص بخط ارتفاعه 1. */
const textWidth = (text: string) => text.length * (/[\u0600-\u06ff]/.test(text) ? 0.47 : 0.57);

/** حجم خط يتسع له النص (تقدير لعرض الحروف)، فلا يخرج عن مكانه. */
export function fitSize(text: string, box: LabelBox): number {
  if (box.lines === 1) return Math.max(1.2, Math.min(box.size, box.w / Math.max(1, textWidth(text))));
  // أكثر من سطر: أطول فقرة تلتف على الأسطر الباقية، ويُترك هامش لأن الكلمات لا تنقسم.
  const widths = text.split("\n").map(textWidth).sort((one, other) => other - one);
  const longest = Math.max(widths[0] / Math.max(1, box.lines - widths.length + 1), widths[1] ?? 0);
  return Math.max(1.4, Math.min(box.size, (box.w * 0.86) / Math.max(1, longest)));
}

/**
 * نص مكان الاسم: الاسم ثم «الحجم واللون» تحته. المكان واحد لكل الدفعة، فالاسم القصير ينزل بأسطر فارغة فوقه
 * حتى يلاصق الباركود (المالك 31 ديسمبر 2026: المسافة بين اسم الصنف والباركود كبيرة).
 */
function nameText(content: LabelContent, box: LabelBox, show: LabelShow): string {
  const name = show.name ? content.name.trim() : "";
  const details = show.details ? content.details.trim() : "";
  const room = box.lines - (details ? 1 : 0);
  const used = !name ? 0 : room > 1 && textWidth(name) * box.size > box.w * 0.95 ? 2 : 1;
  return [...Array<string>(Math.max(0, room - used)).fill("\u00a0"), name, details].filter(Boolean).join("\n");
}

/** رسم الملصق. الوحدة --u: ملليمتر عند الطباعة، وبكسل مكبّر في المعاينة. */
export function labelHtml(content: LabelContent, boxes: LabelBox[], show: LabelShow, company = ""): string {
  const unit = (value: number) => `calc(var(--u)*${round2(value)})`;
  return boxes.map((box) => {
    const place = `position:absolute;left:${unit(box.x)};top:${unit(box.y)};width:${unit(box.w)};height:${unit(box.h)}`;
    if (box.kind === "bars") {
      if (codeProblem(content.number)) return "";
      const bars = code128(content.number);
      const module = moduleWidth(bars, box.w);
      if (!module) return "";
      const count = moduleCount(bars);
      let x = 0;
      let path = "";
      [...bars].forEach((width, index) => { if (index % 2 === 0) path += `M${x} 0h${width}v1h-${width}z`; x += Number(width); });
      return `<svg style="position:absolute;left:${`calc(var(--u)*${(box.x + (box.w - count * module) / 2).toFixed(4)})`};top:${unit(box.y)};width:calc(var(--u)*${(count * module).toFixed(4)});height:${unit(box.h)}" viewBox="0 0 ${count} 1" preserveAspectRatio="none" shape-rendering="crispEdges"><path d="${path}" fill="#000"/></svg>`;
    }
    const text = box.kind === "company" ? company.trim() : box.kind === "name" ? nameText(content, box, show) : box.kind === "number" ? content.number : priceText(content.price);
    if (!text) return "";
    const ltr = box.kind === "number" || box.kind === "price";
    return `<div dir="${ltr ? "ltr" : "rtl"}" style="${place};display:flex;align-items:center;justify-content:center;overflow:hidden;text-align:center;line-height:1.15;${box.lines === 1 ? "white-space:nowrap;" : "white-space:pre-line;"}font-weight:${box.kind === "name" || box.kind === "price" ? 700 : 400};font-size:${unit(fitSize(text, box))}"><span>${escape(text)}</span></div>`;
  }).join("");
}

export interface LabelSheetJob { paper: LabelPaper; show: LabelShow; labels: LabelContent[]; pages: number[][]; company?: string; outline?: boolean }

/**
 * صفحة الطباعة من المتصفح (الموبايل والجهاز التابع) بالمقاس الحقيقي.
 * الرول على الكمبيوتر بلا مقاس صفحة: عرض الصف أكبر من ارتفاعه، فيرسله كروم «بالعرض» وتلفّه الطابعة ربع دورة
 * (المالك 30 ديسمبر 2026: كل باركود أخذ ملصقين). بدونه يُستعمل ورق الطابعة كما عرّفته، ويظهر خيار الاتجاه.
 */
export function labelsHtml({ paper, show, labels, pages, company, outline }: LabelSheetJob, phone = isMobileDevice()): string {
  const sized = paper.kind === "sheet" || phone || paper.turn === true;
  const cells = paperCells(paper);
  const boxes = labelBoxes(paper, show, labels, company);
  const faces = labels.map((label) => labelHtml(label, boxes, show, company));
  const body = pages.map((page) => `<section>${page.map((label, index) => label < 0 ? "" :
    `<div class="l" style="left:${round2(cells[index].x + paper.dx)}mm;top:${round2(cells[index].y + paper.dy)}mm">${faces[label]}</div>`).join("")}</section>`).join("");
  return `<!doctype html><html lang="ar"><head><meta charset="utf-8"><title>ملصقات الباركود</title><style>
@page{${sized ? `size:${paper.pageWidth}mm ${paper.pageHeight}mm;` : ""}margin:0}
*{box-sizing:border-box}html,body{margin:0;padding:0;background:#fff;color:#000;font-family:Arial,Tahoma,sans-serif;-webkit-print-color-adjust:exact;print-color-adjust:exact}
section{position:relative;direction:ltr;width:${paper.pageWidth}mm;height:${round2(paper.pageHeight - 0.05)}mm;overflow:hidden;break-after:page;break-inside:avoid}
section:last-child{break-after:auto}
.l{--u:1mm;position:absolute;width:${paper.width}mm;height:${paper.height}mm;overflow:hidden;${outline ? "border:.2mm solid #000;" : ""}${paper.round ? "border-radius:50%;" : ""}}
</style></head><body>${body}</body></html>`;
}

/**
 * الطلب نفسه لبرنامج الفرع: يرسم في الأماكن نفسها بنقاط الطابعة.
 * الأداة المثبتة على أجهزة المحلات لا تعرف «اسم الشركة»، فيُرسل في مكان details الذي ترسمه: لا يعيد أحد تشغيل الملف.
 */
export function agentRequest(jobId: string, printerName: string, { paper, show, labels, pages, company = "", outline }: LabelSheetJob) {
  const boxes = labelBoxes(paper, show, labels, company);
  const nameBox = boxes.find((box) => box.kind === "name");
  return {
    jobId,
    printerName: printerName || null,
    pageWidth: paper.pageWidth,
    pageHeight: paper.pageHeight,
    labelWidth: paper.width,
    labelHeight: paper.height,
    round: paper.round,
    offsetX: paper.dx,
    offsetY: paper.dy,
    cells: paperCells(paper).map((cell) => ({ x: round2(cell.x), y: round2(cell.y) })),
    boxes: boxes.map((box) => (box.kind === "company" ? { ...box, kind: "details" as const } : box)),
    labels: labels.map((label) => ({ name: nameBox ? nameText(label, nameBox, show) : "", details: company.trim(), price: priceText(label.price), number: label.number, bars: codeProblem(label.number) ? "" : code128(label.number) })),
    pages,
    outline: outline === true,
    turn: paper.turn === true,
  };
}
