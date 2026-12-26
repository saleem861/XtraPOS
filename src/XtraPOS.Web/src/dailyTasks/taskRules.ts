import type { DailyTask, ReportRow, FieldKind, FieldValue, FieldValues, FollowedDay, MyTasks, TaskDefinition, TaskField, TaskLine, TaskRepeat, TaskTiming, TimingKind } from "../api/dailyTasks";
import { clock12, dayIn } from "../attendance/attendanceRules";
import { normalizeDigits } from "../inventory/inventoryRules";

/** السبت أول الأسبوع كما في التقارير. */
export const WEEK: { day: number; name: string }[] = [
  { day: 6, name: "السبت" }, { day: 0, name: "الأحد" }, { day: 1, name: "الاثنين" }, { day: 2, name: "الثلاثاء" }, { day: 3, name: "الأربعاء" }, { day: 4, name: "الخميس" }, { day: 5, name: "الجمعة" },
];

export const PRIORITY_TEXT: Record<number, string> = { 1: "عالية", 2: "عادية", 3: "منخفضة" };

export const FIELD_KINDS: { kind: FieldKind; label: string }[] = [
  { kind: "confirm", label: "نعم / لا" },
  { kind: "match", label: "مطابق / غير مطابق" },
  { kind: "choice", label: "اختيار واحد من قائمة" },
  { kind: "multi", label: "عدة اختيارات من قائمة" },
  { kind: "checklist", label: "قائمة خطوات تُعلَّم" },
  { kind: "inspect", label: "فحص بنود: سليم / خلل" },
  { kind: "number", label: "رقم" },
  { kind: "percent", label: "نسبة %" },
  { kind: "text", label: "نص قصير" },
  { kind: "long", label: "نص طويل" },
  { kind: "list", label: "قائمة مفتوحة (مثل النواقص)" },
  { kind: "date", label: "تاريخ" },
  { kind: "time", label: "ساعة" },
  { kind: "photo", label: "صورة" },
  { kind: "video", label: "فيديو قصير" },
];
export const isFile = (kind: FieldKind) => kind === "photo" || kind === "video";
export const REVIEW_KINDS: { kind: "none" | "issue" | "sample" | "all"; label: string }[] = [
  { kind: "none", label: "لا يحتاج اعتماداً" }, { kind: "issue", label: "ما فيه خلل أو تأخير" }, { kind: "sample", label: "عينة عشوائية وما فيه خلل" }, { kind: "all", label: "كل مرة" },
];
export const hasOptions = (kind: FieldKind) => ["choice", "multi", "checklist", "inspect"].includes(kind);

/** موعد المهمة بكلمات قليلة. موعد بعد منتصف الليل يُقال إنه من الغد. */
export function dueText(task: { dueKind: TimingKind; dueAt: string | null }, day: string, timeZone: string): string {
  if (task.dueKind === "start") return task.dueAt ? `حتى ${clock12(task.dueAt, timeZone)}` : "مع بداية الدوام";
  if (task.dueKind === "end") return "قبل نهاية الدوام";
  if (task.dueKind === "times" && task.dueAt) return `${clock12(task.dueAt, timeZone)}${dayIn(task.dueAt, timeZone) > day ? " (بعد منتصف الليل)" : ""}`;
  return "خلال الدوام";
}

export function proofText(fields: TaskField[]): string {
  if (!fields.length) return "تأكيد بضغطة";
  if (fields.length > 1) return `تعبئة ${fields.length} حقول`;
  if (isFile(fields[0].kind)) return fields[0].onlyIssue ? "صورة عند الخلل" : fields[0].kind === "photo" ? "صورة" : "فيديو";
  return fields[0].kind === "checklist" || fields[0].kind === "inspect" ? "قائمة تحقق" : fields[0].kind === "number" || fields[0].kind === "percent" ? "قياس" : "تعبئة حقل";
}

export const isOpen = (task: DailyTask) => task.status === "Pending" || task.status === "Draft";

/** done: ما سُلّم ولم يُرفض. accepted: منه ما لا ينتظر اعتماداً. */
export interface TaskCounts { total: number; done: number; accepted: number; waiting: number; returned: number; left: number; late: number; unable: number; issues: number; exempt: number }

const delivered = (task: DailyTask) => task.status === "Done" && task.review !== "Rejected";
const accepted = (task: DailyTask) => delivered(task) && task.review !== "Waiting";

/** المعفاة خارج العدد كله. */
export function countTasks(all: DailyTask[]): TaskCounts {
  const tasks = all.filter((task) => task.status !== "Exempt");
  return {
    total: tasks.length,
    done: tasks.filter(delivered).length,
    accepted: tasks.filter(accepted).length,
    waiting: tasks.filter((task) => task.review === "Waiting").length,
    returned: tasks.filter((task) => task.review === "Returned" && isOpen(task)).length,
    exempt: all.length - tasks.length,
    left: tasks.filter(isOpen).length,
    late: tasks.filter((task) => isOpen(task) && task.late).length,
    unable: tasks.filter((task) => task.status === "Unable").length,
    issues: tasks.filter((task) => task.issue || task.review === "Rejected").length,
  };
}

/** «مهمة»، «مهمتين»، «3 مهام»، «11 مهمة». */
export const tasksWord = (count: number) => (count === 1 ? "مهمة" : count === 2 ? "مهمتين" : count <= 10 ? `${count} مهام` : `${count} مهمة`);

/** ما يُذكَّر به الموظف الآن: المعاد للتصحيح، وما فات موعده، وما بقي على موعده أقل من مدة التذكير. الأهم أولاً. */
export function remindersOf(mine: Pick<MyTasks, "tasks" | "remind">, now: number): { soon: DailyTask[]; late: DailyTask[]; returned: DailyTask[] } {
  const open = sortTasks(mine.tasks.filter((task) => task.id && isOpen(task) && !task.locked)).sort((left, right) => left.priority - right.priority);
  const returned = open.filter((task) => task.review === "Returned");
  const rest = open.filter((task) => task.review !== "Returned");
  const window = (mine.remind ?? 0) * 60_000;
  return {
    returned,
    late: rest.filter((task) => task.late),
    soon: rest.filter((task) => !task.late && task.dueAt && Date.parse(task.dueAt) - now > 0 && Date.parse(task.dueAt) - now <= window && (!task.opensAt || Date.parse(task.opensAt) <= now)),
  };
}

/** المعاد للتصحيح والمتأخر أولاً، ثم الموعد، ثم الأهمية؛ والمنجز في الآخر. */
export function sortTasks(tasks: DailyTask[]): DailyTask[] {
  const rank = (task: DailyTask) => (isOpen(task) ? (task.late || task.review === "Returned" ? 0 : 1) : task.status === "Unable" ? 2 : 3);
  const due = (task: DailyTask) => (task.dueAt ? Date.parse(task.dueAt) : Number.MAX_SAFE_INTEGER);
  return tasks.map((task, index) => ({ task, index }))
    .sort((left, right) => rank(left.task) - rank(right.task) || due(left.task) - due(right.task) || left.task.priority - right.task.priority || left.index - right.index)
    .map((entry) => entry.task);
}

export interface PersonDay {
  key: string;
  name: string;
  branch: string;
  shared: boolean;
  absent: boolean;
  tasks: DailyTask[];
  counts: TaskCounts;
  /** نسبة الإنجاز بالأوزان. null: لا ينطبق. */
  rate: number | null;
  lastAt: string | null;
}

/** نسبة الإنجاز = أوزان المكتمل ÷ أوزان المستحق. ما ينتظر الاعتماد لم يكتمل بعد، والمعفى خارج المقام. لا مهام: لا ينطبق، لا صفر. */
export function completion(all: DailyTask[]): number | null {
  const tasks = all.filter((task) => task.status !== "Exempt");
  const total = tasks.reduce((sum, task) => sum + task.weight, 0);
  return total > 0 ? Math.round((tasks.filter(accepted).reduce((sum, task) => sum + task.weight, 0) / total) * 100) : null;
}

/** سطر لكل موظف، وسطر للمهام الجماعية في كل فرع. من يحتاج تدخلاً أولاً. */
export function peopleOf(data: Pick<FollowedDay, "absent">, tasks: DailyTask[]): PersonDay[] {
  const groups = new Map<string, DailyTask[]>();
  for (const task of tasks) {
    const key = task.employeeId ?? `branch:${task.branchId}`;
    groups.set(key, [...(groups.get(key) ?? []), task]);
  }
  const rows = [...groups].map(([key, own]): PersonDay => {
    const absent = data.absent.includes(key);
    return {
      key, name: own[0].employeeName ?? "مهام جماعية", branch: own[0].branchName, shared: !own[0].employeeId, absent, tasks: sortTasks(own), counts: countTasks(own), rate: absent ? null : completion(own),
      lastAt: own.reduce<string | null>((last, task) => (task.finishedAt && (!last || task.finishedAt > last) ? task.finishedAt : last), null),
    };
  });
  const needs = (row: PersonDay) => (row.absent ? -1 : row.counts.late + row.counts.unable + row.counts.issues + row.counts.waiting);
  return rows.sort((left, right) => needs(right) - needs(left) || left.name.localeCompare(right.name, "ar"));
}

/** هل في الإجابة خلل يلزمه سبب؟ نفس قاعدة الخادم (DailyTaskAnswers). */
export function hasProblem(field: TaskField, value: FieldValue | undefined): boolean {
  if (field.kind === "confirm") return value?.text === "no";
  if (field.kind === "match") return value?.text === "bad";
  if (field.kind === "inspect") return value?.list?.includes("bad") ?? false;
  if (field.kind !== "number" && field.kind !== "percent") return false;
  const number = value?.text ? Number(value.text) : NaN;
  return Number.isFinite(number) && ((field.min != null && number < field.min) || (field.max != null && number > field.max));
}
export const needsReason = (field: TaskField, value: FieldValue | undefined) => hasProblem(field, value) && (!["confirm", "match"].includes(field.kind) || !!field.askReason);

/** ملف «عند الخلل» لا يظهر ولا يلزم حتى يظهر خلل في بقية الإجابات. */
export function shownFields(fields: TaskField[], values: FieldValues): TaskField[] {
  const problem = fields.some((field) => hasProblem(field, values[field.key]));
  return fields.filter((field) => !field.onlyIssue || problem || !!values[field.key]?.list?.length);
}

/** ما ينقص قبل «تم التنفيذ»، أو فارغ. */
export function missingAnswer(all: TaskField[], values: FieldValues): string {
  for (const field of shownFields(all, values)) {
    const value = values[field.key];
    const answered = field.kind === "checklist" ? field.options!.every((option) => value?.list?.includes(option))
      : field.kind === "inspect" ? field.options!.every((_, index) => !!value?.list?.[index])
        : isFile(field.kind) ? (value?.list?.length ?? 0) >= (field.min ?? 1)
        : field.kind === "multi" || field.kind === "list" ? value?.list?.some((line) => line.trim()) ?? false
          : !!value?.text?.trim();
    if (field.required && !answered) return `أكمل «${field.label}».`;
    if (needsReason(field, value) && !value?.reason?.trim()) return `اكتب سبب «${field.label}».`;
  }
  return "";
}

export const cleanNumber = (text: string) => normalizeDigits(text).replace("٫", ".").replace(",", ".").replace(/[^\d.-]/g, "");

export function answerText(field: TaskField, value: FieldValue | undefined): string {
  if (!value) return "—";
  const reason = value.reason ? ` (${value.reason})` : "";
  if (field.kind === "confirm") return (value.text === "yes" ? "نعم" : value.text === "no" ? "لا" : "—") + reason;
  if (field.kind === "match") return (value.text === "ok" ? "مطابق" : value.text === "bad" ? "غير مطابق" : "—") + reason;
  if (field.kind === "inspect") {
    const bad = (field.options ?? []).filter((_, index) => value.list?.[index] === "bad");
    return (bad.length ? `خلل: ${bad.join("، ")}` : "كل البنود سليمة") + reason;
  }
  if (isFile(field.kind)) return `${value.list?.length ?? 0} ${field.kind === "photo" ? "صورة" : "فيديو"}`;
  if (field.kind === "checklist") return `${value.list?.length ?? 0} من ${field.options?.length ?? 0}`;
  if (value.list) return value.list.join("، ") || "—";
  if (field.kind === "percent") return `${value.text}%${reason}`;
  return `${value.text ?? "—"}${field.unit ? ` ${field.unit}` : ""}${reason}`;
}

const dayNames = (days: number[]) => WEEK.filter((entry) => days.includes(entry.day)).map((entry) => entry.name).join("، ");

export function repeatText(repeat: TaskRepeat): string {
  if (repeat.kind === "week") return `كل ${dayNames(repeat.days ?? [])}`;
  if (repeat.kind === "days") return repeat.every === 1 ? "كل يوم" : repeat.every === 2 ? "كل يومين" : `كل ${repeat.every} أيام`;
  if (repeat.kind === "weeks") return `${repeat.every === 1 ? "كل أسبوع" : repeat.every === 2 ? "كل أسبوعين" : `كل ${repeat.every} أسابيع`}: ${dayNames(repeat.days ?? [])}`;
  if (repeat.kind === "date") return `يوم ${repeat.from}`;
  return "كل يوم";
}

export function timingText(timing: TaskTiming): string {
  if (timing.kind === "times") return (timing.times ?? []).join(" و");
  if (timing.kind === "start") return `أول ${timing.minutes ?? 30} دقيقة من الدوام`;
  if (timing.kind === "end") return "قبل نهاية الدوام";
  return "خلال الدوام";
}

const newKey = () => crypto.randomUUID();
export const newFieldKey = () => newKey().slice(0, 8);

export const blankTask = (section: string | null = null): TaskLine => ({
  key: newKey(), section, title: "", details: null, priority: 2, weight: 1, hidden: false, repeat: { kind: "daily" }, timing: { kind: "day" }, grace: 0, fields: [], review: "none", sample: 20,
});

export const blankDefinition = (): TaskDefinition => ({ audience: { mode: "Each", branches: [], employees: [], roles: [], groups: [], shift: "all" }, sections: [], tasks: [] });

/** نسخة مستقلة: مفاتيح جديدة حتى لا تختلط نتائجها بنتائج الأصل. */
export const copyDefinition = (definition: TaskDefinition): TaskDefinition => ({ ...structuredClone(definition), tasks: structuredClone(definition.tasks).map((task) => ({ ...task, key: newKey() })) });

/** ينقل المهمة إلى مكان مهمة أخرى. قسمها يبقى لها: القسم صفة في المهمة، لا مكان في القائمة (المالك 26 ديسمبر). */
export function moveTask(tasks: TaskLine[], key: string, target: string): TaskLine[] {
  const from = tasks.findIndex((task) => task.key === key);
  const to = tasks.findIndex((task) => task.key === target);
  if (from < 0 || to < 0 || from === to) return tasks;
  const next = [...tasks];
  const [moved] = next.splice(from, 1);
  next.splice(to, 0, moved);
  return next;
}

/**
 * هل يأخذ المسحوب مكان المهمة التي فوقها المؤشر؟ فقط بعد أن يتجاوز المؤشر منتصفها في اتجاه الحركة،
 * وإلا تبادلت مهمتان مختلفتا الارتفاع مكانيهما مع كل حركة صغيرة.
 */
export const passedMiddle = (from: number, to: number, y: number, top: number, height: number) => (from < to ? y > top + height / 2 : from > to && y < top + height / 2);

const COPIED_TASK = "xtrapos.tasks.copiedTask";

/** section: اسم القسم، لأن مفتاحه يخص النموذج الذي نُسخت منه. */
export interface CopiedTask { task: TaskLine; section: string | null }

/** المهمة المنسوخة تبقى على هذا الجهاز، فتُلصق في نموذج آخر أو في نموذج جديد. */
export function copiedTask(): CopiedTask | null {
  try {
    const saved = JSON.parse(localStorage.getItem(COPIED_TASK) ?? "null") as CopiedTask | null;
    return saved?.task && typeof saved.task.title === "string" && Array.isArray(saved.task.fields) ? saved : null;
  } catch {
    return null;
  }
}

export function copyTask(copied: CopiedTask): void {
  try { localStorage.setItem(COPIED_TASK, JSON.stringify(copied)); } catch { /* التخزين ممتلئ أو ممنوع: يبقى النسخ في الشاشة المفتوحة فقط. */ }
}

export const sectionName = (definition: TaskDefinition, key: string | null) => definition.sections.find((section) => section.key === key)?.name || null;

/** المهمة في القسم المسمى: يُستعمل الموجود بالاسم نفسه، وإلا يُنشأ. والأقسام التي لم تبق فيها مهمة تُحذف. */
export function withSection(definition: TaskDefinition, tasks: TaskLine[], key: string, name: string | null): TaskDefinition {
  const wanted = name?.trim() || null;
  const found = wanted ? definition.sections.find((section) => section.name.trim() === wanted) ?? { key: newFieldKey(), name: wanted } : null;
  const next = tasks.map((task) => (task.key === key ? { ...task, section: found?.key ?? null } : task));
  const sections = found && !definition.sections.includes(found) ? [...definition.sections, found] : definition.sections;
  return { ...definition, sections: sections.filter((section) => next.some((task) => task.section === section.key)), tasks: next };
}

/** نسخة مستقلة بمفتاح جديد، فلا تختلط نتائجها بنتائج الأصل. after: تأتي بعد هذه المهمة، وإلا في آخر القائمة. */
export function pasteTask(definition: TaskDefinition, copied: CopiedTask, after?: string): TaskDefinition {
  const index = after ? definition.tasks.findIndex((task) => task.key === after) : -1;
  const task: TaskLine = { ...structuredClone(copied.task), key: newKey(), section: null };
  const tasks = index >= 0 ? [...definition.tasks.slice(0, index + 1), task, ...definition.tasks.slice(index + 1)] : [...definition.tasks, task];
  return withSection(definition, tasks, task.key, copied.section);
}

/** بداية جاهزة من أمثلة المواصفات. تُفتح في المحرر ولا تُحفظ إلا بعد مراجعة المدير. */
export function exampleDefinition(): TaskDefinition {
  const field = (kind: FieldKind, label: string, more: Partial<TaskField> = {}): TaskField => ({ key: newFieldKey(), kind, label, required: true, ...more });
  const task = (section: string, title: string, more: Partial<TaskLine> = {}): TaskLine => ({ ...blankTask(section), title, ...more });
  return {
    ...blankDefinition(),
    sections: [{ key: "clean", name: "التنظيف والترتيب" }, { key: "check", name: "الفحص" }, { key: "stock", name: "النواقص" }, { key: "weekly", name: "الأعمال الأسبوعية" }],
    tasks: [
      task("clean", "تنظيف الأرضية والكاونتر والرصيف", { timing: { kind: "start", minutes: 60 } }),
      task("clean", "تنظيف الرفوف", { fields: [field("checklist", "المناطق", { options: ["الواجهة", "الوسط", "خلف الكاونتر"] })] }),
      task("check", "تفقد الزجاج", { fields: [field("match", "الزجاج نظيف", { askReason: true })] }),
      task("check", "تفقد وضع المولد", { priority: 1, fields: [field("inspect", "عناصر الفحص", { options: ["الوقود", "الزيت", "الماء", "البطارية"] })] }),
      task("stock", "تسجيل نواقص غير متوفرة", { fields: [field("list", "الأصناف", { required: false })] }),
      task("weekly", "تنظيف شامل للمحل", { repeat: { kind: "week", days: [1] } }),
      task("weekly", "تشغيل المولد وفحصه", { priority: 1, repeat: { kind: "week", days: [5] }, fields: [field("match", "عمل المولد", { askReason: true })] }),
    ],
  };
}

/** نسبة في التقارير: بلا مهام مستحقة أو مراجعة «لا ينطبق»، لا صفر. */
export const rateText = (value: number | null) => (value === null ? "لا ينطبق" : `${value}%`);

/** حالة المهمة في ملف التصدير بكلمة واحدة، كما يراها المسؤول في المتابعة. */
export function rowState(row: Pick<ReportRow, "status" | "review" | "away">): string {
  if (row.status === "Exempt") return "معفاة";
  if (row.review === "Rejected") return "مرفوضة";
  if (row.review === "Returned") return "أُعيدت للتصحيح";
  if (row.review === "Waiting") return "بانتظار الاعتماد";
  if (row.status === "Done") return row.review === "Approved" ? "معتمدة" : "منجزة";
  if (row.status === "Unable") return "تعذر التنفيذ";
  return row.away ? "لم يداوم" : "لم تُنفذ";
}

const cell = (value: string | number | null | undefined) => {
  const text = String(value ?? "");
  // خانة تبدأ بعلامة معادلة تُكتب نصاً، فلا ينفذها برنامج الجداول.
  const safe = /^[=+\-@\t\r]/.test(text) ? `'${text}` : text;
  return /[",\n\r]/.test(safe) ? `"${safe.replace(/"/g, '""')}"` : safe;
};

/** ملف يفتحه Excel مباشرة بالعربية: سطر لكل مهمة في المدة. */
export function reportCsv(rows: ReportRow[], timeZone: string): string {
  const header = ["التاريخ", "الفرع", "الموظف", "المهمة", "النموذج", "الأهمية", "الوزن", "الحالة", "متأخرة", "فيها خلل", "تُحسب", "الموعد", "وقت التنفيذ", "نفذها", "السبب", "المراجع", "ملاحظة المراجع"];
  const time = (value: string | null) => (value ? clock12(value, timeZone) : "");
  const lines = rows.map((row) => [
    row.day, row.branch, row.employee ?? "مهام جماعية", row.title, row.template ?? "", PRIORITY_TEXT[row.priority] ?? row.priority, row.weight, rowState(row), row.late ? "نعم" : "", row.issue ? "نعم" : "",
    row.away || row.status === "Exempt" ? "لا" : "نعم", time(row.dueAt), time(row.finishedAt), row.doneBy, row.reason, row.reviewedBy, row.reviewNote,
  ].map(cell).join(","));
  return "\uFEFF" + [header.join(","), ...lines].join("\r\n");
}
