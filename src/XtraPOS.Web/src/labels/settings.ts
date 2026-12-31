import { paperProblem, PRESETS, type LabelPaper, type LabelShow } from "./layout";

/** إعداد الورق والطابعة لهذا الجهاز وحده: لكل جهاز طابعته وورقه. */
export interface LabelSettings {
  papers: LabelPaper[];
  paperId: string;
  /** طابعة لكل ورق: الرول على طابعة الملصقات، وA4 على طابعة المكتب. */
  printers: Record<string, string>;
  show: LabelShow;
  /** اسم الشركة كما عدّله المستخدم للملصقات، وبدونه يُطبع الاسم المسجل في البرنامج. */
  company?: string;
}

const KEY = "vellpos.labels.v1";

export const defaultSettings = (): LabelSettings => ({ papers: PRESETS.map((paper) => ({ ...paper })), paperId: "roll", printers: {}, show: { company: true, name: true, details: true, price: true } });

export function readLabelSettings(): LabelSettings {
  const base = defaultSettings();
  try {
    const saved = JSON.parse(localStorage.getItem(KEY) ?? "null") as Partial<LabelSettings> | null;
    if (!saved) return base;
    const papers = Array.isArray(saved.papers) ? saved.papers.filter((paper) => paper && typeof paper.id === "string" && typeof paper.name === "string" && !paperProblem(paper)) : [];
    if (papers.length === 0) return base;
    return {
      papers,
      paperId: papers.some((paper) => paper.id === saved.paperId) ? saved.paperId! : papers[0].id,
      printers: saved.printers && typeof saved.printers === "object" ? saved.printers : {},
      show: { ...base.show, ...saved.show },
      ...(typeof saved.company === "string" && saved.company.trim() ? { company: saved.company } : {}),
    };
  } catch {
    return base;
  }
}

/** false: المتصفح منع الحفظ (وضع خاص أو مساحة ممتلئة). */
export function saveLabelSettings(settings: LabelSettings): boolean {
  try {
    localStorage.setItem(KEY, JSON.stringify(settings));
    return true;
  } catch {
    return false;
  }
}
