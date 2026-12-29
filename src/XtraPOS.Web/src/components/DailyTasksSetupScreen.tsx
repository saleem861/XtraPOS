import { Archive, ArchiveRestore, ArrowDown, ArrowUp, Check, ClipboardPaste, Copy, Eye, EyeOff, GripVertical, ListChecks, Pencil, Plus, Power, Settings2, Sparkles, Trash2, UserCheck, UserX } from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent, type PointerEvent } from "react";
import { createDailyTasksClient, type DailyTasksClient, type FieldKind, type Named, type RepeatKind, type TaskAudience, type TaskDefinition, type TaskField, type TaskLine, type TaskPreview, type TaskSettings, type TaskSetup, type TaskTemplate, type TemplateDraft, type TimingKind } from "../api/dailyTasks";
import { weekday } from "../attendance/attendanceRules";
import { blankDefinition, blankTask, cleanNumber, copiedTask, copyDefinition, copyTask, dueText, exampleDefinition, FIELD_KINDS, hasOptions, isFile, moveTask, newFieldKey, passedMiddle, pasteTask, PRIORITY_TEXT, proofText, REVIEW_KINDS, repeatText, sectionName, timingText, WEEK, withSection, type CopiedTask } from "../dailyTasks/taskRules";
import { shortDate } from "../dateFormat";
import type { DeviceSession } from "../types/setup";
import { Dialog } from "./AttendanceDialogs";
import { FieldInput, LinesInput } from "./DailyTasks";
import { DateInput } from "./DateInput";
import { ScreenHeader } from "./ScreenHeader";
import { SuccessToast, type SuccessNotice } from "./SuccessToast";
import { Waiting } from "./Waiting";
import "./attendance.css";
import "./dailyTasks.css";

const messageOf = (failure: unknown) => (failure instanceof Error && failure.message ? failure.message : "تعذر تنفيذ الطلب.");

const names = (list: Named[], ids: string[]) => list.filter((entry) => ids.includes(entry.id)).map((entry) => entry.name).join("، ");

/** لمن النموذج، بجملة واحدة. */
export function audienceText(audience: TaskAudience, setup: TaskSetup): string {
  const who = [names(setup.employees, audience.employees), names(setup.roles, audience.roles), names(setup.groups, audience.groups)].filter(Boolean).join("، ") || "كل الموظفين";
  const where = audience.branches.length ? names(setup.branches, audience.branches) : "كل الفروع";
  const out = setup.employees.filter((entry) => setup.excluded?.includes(entry.id) && (audience.employees.length === 0 ? !audience.roles.length && !audience.groups.length : audience.employees.includes(entry.id))).map((entry) => entry.name).join("، ");
  const shift = audience.shift === "morning" ? " · الوردية الصباحية" : audience.shift === "evening" ? " · الوردية المسائية" : "";
  return `${who} · ${where}${shift}${audience.mode === "Shared" ? " · مهمة جماعية للفرع" : ""}${out ? ` · المستثنون: ${out}` : ""}`;
}

/** «إعدادات المهمات والنماذج»: للمدير وحده. */
export function DailyTasksSetupScreen({ session, onBack }: { session: DeviceSession; onBack: () => void }) {
  const client = useMemo(() => createDailyTasksClient(session), [session]);
  const [setup, setSetup] = useState<TaskSetup | null>(null);
  const [form, setForm] = useState<TaskSettings | null>(null);
  const [draft, setDraft] = useState<TemplateDraft | null>(null);
  // المالك 27 ديسمبر 2026: الشاشة ثلاث بطاقات، وكل بطاقة تفتح قسمها.
  const [view, setView] = useState<"settings" | "templates" | "new" | "excluded" | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [toast, setToast] = useState<SuccessNotice | null>(null);

  const apply = useCallback((next: TaskSetup) => { setSetup(next); setForm(next.settings); }, []);
  useEffect(() => {
    let active = true;
    client.setup().then((next) => { if (active) apply(next); }, (failure) => { if (active) setError(messageOf(failure)); });
    return () => { active = false; };
  }, [client, apply]);

  async function run(action: () => Promise<TaskSetup>, done: string): Promise<string> {
    setBusy(true);
    setError("");
    try {
      apply(await action());
      setToast({ id: Date.now(), title: done });
      return "";
    } catch (failure) {
      return messageOf(failure);
    } finally {
      setBusy(false);
    }
  }

  if (setup && draft) {
    return (
      <TemplateEditor client={client} setup={setup} initial={draft} busy={busy} onCancel={() => setDraft(null)}
        onSave={async (value, tomorrow) => {
          const problem = await run(() => client.saveTemplate(value, tomorrow), tomorrow ? "حُفظ النموذج ويسري من الغد" : "حُفظ النموذج");
          if (!problem) { setDraft(null); setView("templates"); }
          return problem;
        }} />
    );
  }

  const live = setup?.templates.filter((template) => template.state !== "Archived") ?? [];
  const archived = setup?.templates.filter((template) => template.state === "Archived") ?? [];
  const change = async (action: () => Promise<TaskSetup>, done: string) => setError(await run(action, done));
  const card = (template: TaskTemplate) => (
    <article key={template.id} className={`daily-template${template.state === "Active" ? "" : " is-off"}`}>
      <div>
        <strong>{template.name}<em className={template.state === "Active" ? "is-on" : undefined}>{template.state === "Active" ? "فعّال" : template.state === "Stopped" ? "غير فعّال" : "مؤرشف"}</em></strong>
        <span>{audienceText(template.definition.audience, setup!)}</span>
        <span>{template.definition.tasks.filter((task) => !task.hidden).length} مهمة: {template.definition.tasks.filter((task) => !task.hidden).slice(0, 3).map((task) => task.title).join("، ")}{template.definition.tasks.length > 3 ? "…" : ""}</span>
        <small>الإصدار {template.version} · يسري من {shortDate(template.effectiveFrom)} · {template.updatedBy}</small>
      </div>
      <div className="daily-template-tools">
        {template.state !== "Archived" ? <button type="button" disabled={busy} onClick={() => setDraft({ id: template.id, name: template.name, version: template.version, definition: structuredClone(template.definition) })}><Pencil aria-hidden="true" />تعديل</button> : null}
        <button type="button" disabled={busy} onClick={() => setDraft({ id: null, name: `${template.name} (نسخة)`, version: 0, definition: copyDefinition(template.definition) })}><Copy aria-hidden="true" />نسخ</button>
        {template.state !== "Archived" ? <button type="button" disabled={busy} onClick={() => void change(() => client.setState(template.id, template.state === "Active" ? "Stopped" : "Active"), template.state === "Active" ? "أُوقف النموذج" : "عاد النموذج للعمل")}><Power aria-hidden="true" />{template.state === "Active" ? "إيقاف" : "تشغيل"}</button> : null}
        <button type="button" disabled={busy} onClick={() => void change(() => client.setState(template.id, template.state === "Archived" ? "Stopped" : "Archived"), template.state === "Archived" ? "عاد النموذج موقوفاً" : "نُقل إلى الأرشيف")}>{template.state === "Archived" ? <><ArchiveRestore aria-hidden="true" />استعادة</> : <><Archive aria-hidden="true" />أرشفة</>}</button>
      </div>
    </article>
  );

  const active = live.filter((template) => template.state === "Active").length;
  const titles = { settings: "الإعدادات العامة", templates: "النماذج الحالية", new: "نموذج جديد", excluded: "استثناء موظفين" };
  const tile = (key: keyof typeof titles, Icon: typeof Plus, detail: string) => (
    <button type="button" className="daily-setup-card" aria-label={titles[key]} onClick={() => { setError(""); setView(key); }}>
      <span className="daily-setup-icon"><Icon aria-hidden="true" /></span>
      <strong>{titles[key]}</strong>
      <small>{detail}</small>
    </button>
  );

  return (
    <section className="card settings-screen daily-screen daily-setup" dir="rtl">
      <ScreenHeader title={view ? titles[view] : "إعدادات المهمات والنماذج"} onBack={view ? () => { setError(""); setView(null); } : onBack} />
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {!setup && !error ? <Waiting label="جاري تحميل النماذج…" /> : null}
      {setup && !view ? (
        <>
          {setup.warnings.map((warning) => <p key={warning} className="attendance-notice is-waiting">{warning}</p>)}
          <fieldset className={`daily-panel daily-onoff${setup.settings.enabled ? " is-on" : ""}`} disabled={busy}>
            <legend>سجل المهمات اليومية</legend>
            <div className="daily-onoff-options" role="radiogroup" aria-label="سجل المهمات اليومية">
              {([[true, "مفعّل"], [false, "غير مفعّل"]] as const).map(([value, label]) => (
                <label key={label} className={setup.settings.enabled === value ? "is-chosen" : undefined}>
                  <input type="radio" name="daily-enabled" checked={setup.settings.enabled === value}
                    onChange={() => void change(() => client.saveSettings({ ...setup.settings, enabled: value }), value ? "بدأ سجل المهمات" : "توقف سجل المهمات")} />
                  <span>{label}</span>
                </label>
              ))}
            </div>
            <p>{setup.settings.enabled ? "المهام تُوزَّع على الموظفين حسب النماذج الفعّالة." : "لا مهام على أي موظف، ولا تظهر لهم البطاقة حتى تفعّله."}</p>
          </fieldset>
          <div className="daily-setup-cards">
            {tile("settings", Settings2, "التذكير والتنبيه والبدلاء")}
            {tile("templates", ListChecks, live.length ? `${live.length} نموذج، الفعّال منها ${active}` : "لا توجد نماذج بعد")}
            {tile("new", Plus, "نموذج فارغ أو مثال جاهز")}
            {tile("excluded", UserX, setup.excluded?.length ? `المستثنون الآن: ${setup.excluded.length}` : "لا أحد مستثنى الآن")}
          </div>
        </>
      ) : null}
      {setup && view === "settings" ? (
        <>
          {form ? <SettingsPanel setup={setup} form={form} busy={busy} onChange={setForm}
            onSave={() => void change(() => client.saveSettings({ ...form, enabled: setup.settings.enabled, substitutes: Object.fromEntries(Object.entries(form.substitutes).filter(([, to]) => to)) }), "حُفظت الإعدادات")} /> : null}
        </>
      ) : null}
      {setup && view === "excluded" ? (
        <ExcludedPanel setup={setup} busy={busy} onChange={(person, excluded) => void change(() => client.exclude(person.id, excluded), excluded ? `استُثني ${person.name}` : `عاد ${person.name} إلى السجل`)} />
      ) : null}
      {setup && view === "templates" ? (
        <>
          {!live.length ? <p className="daily-empty">لا توجد نماذج بعد. أنشئ نموذجاً من بطاقة «نموذج جديد».</p> : null}
          <div className="daily-templates">{live.map(card)}</div>
          {archived.length ? <details className="daily-archive"><summary>الأرشيف ({archived.length})</summary><div className="daily-templates">{archived.map(card)}</div></details> : null}
        </>
      ) : null}
      {setup && view === "new" ? (
        <div className="daily-setup-cards is-two">
          <button type="button" className="daily-setup-card" disabled={busy} aria-label="نموذج جديد فارغ" onClick={() => setDraft({ id: null, name: "", version: 0, definition: blankDefinition() })}>
            <span className="daily-setup-icon"><Plus aria-hidden="true" /></span>
            <strong>نموذج جديد</strong>
            <small>يبدأ فارغاً وتضيف مهامه بنفسك</small>
          </button>
          <button type="button" className="daily-setup-card" disabled={busy} aria-label="ابدأ من مثال جاهز" onClick={() => setDraft({ id: null, name: "المهام اليومية", version: 0, definition: exampleDefinition() })}>
            <span className="daily-setup-icon"><Sparkles aria-hidden="true" /></span>
            <strong>ابدأ من مثال جاهز</strong>
            <small>مهام يومية جاهزة تعدّل عليها</small>
          </button>
        </div>
      ) : null}
      <SuccessToast notice={toast} onClose={() => setToast(null)} />
    </section>
  );
}

/** المالك 29 ديسمبر 2026: استثناء موظف من السجل كله في أي وقت، حتى بعد إنشاء النماذج والمهام. كل ضغطة تُحفظ فوراً. */
function ExcludedPanel({ setup, busy, onChange }: { setup: TaskSetup; busy: boolean; onChange: (person: Named, excluded: boolean) => void }) {
  const isOut = (person: Named) => setup.excluded?.includes(person.id) ?? false;
  const group = (title: string, people: Named[], empty: string) => (
    <section className="daily-panel" aria-label={title}>
      <h3>{title} ({people.length})</h3>
      {people.length ? (
        <ul className="daily-excluded">
          {people.map((person) => {
            const out = isOut(person);
            const covered = setup.covered?.includes(person.id) ?? true;
            return (
              <li key={person.id} className={out ? "is-out" : undefined}>
                <div><strong>{person.name}</strong><small>{out ? covered ? "لا تصله مهام النماذج" : "مستثنى، وليس في أي نموذج فعّال" : covered ? "تصله مهام النماذج" : "ليس في أي نموذج فعّال"}</small></div>
                <button type="button" disabled={busy} aria-label={`${out ? "إلغاء استثناء" : "استثناء"} ${person.name}`} onClick={() => onChange(person, !out)}>
                  {out ? <UserCheck aria-hidden="true" /> : <UserX aria-hidden="true" />}{out ? "إلغاء الاستثناء" : "استثناء"}
                </button>
              </li>
            );
          })}
        </ul>
      ) : <p className="daily-empty">{empty}</p>}
    </section>
  );
  return (
    <>
      <p className="attendance-hint">المستثنى لا تصله مهام أي نموذج، حالي أو جديد. يسري فوراً: مهام اليوم التي لم يبدأها تُلغى، وما سلّمه يبقى في السجل. والمهمة الطارئة أو المنقولة إليه باسمه تصله.</p>
      <div className="daily-excluded-groups">
        {group("المستثنون", setup.employees.filter(isOut), "لا أحد مستثنى الآن.")}
        {group("باقي الموظفين", setup.employees.filter((person) => !isOut(person)), "كل الموظفين مستثنون.")}
      </div>
    </>
  );
}

/** إعدادات السجل كلها في مكان واحد، وزر الحفظ يظهر عند أول تغيير. */
function SettingsPanel({ setup, form, busy, onChange, onSave }: { setup: TaskSetup; form: TaskSettings; busy: boolean; onChange: (form: TaskSettings) => void; onSave: () => void }) {
  const number = (key: "keepDays" | "remindMinutes" | "againMinutes" | "escalateMinutes", label: string, unit: string, hint?: string) => (
    <label className="daily-field"><span>{label}</span>
      <span className="daily-unit"><input inputMode="numeric" aria-label={label} value={String(form[key])} onChange={(event) => onChange({ ...form, [key]: Math.round(Number(cleanNumber(event.target.value))) || 0 })} /><b>{unit}</b></span>
      {hint ? <small>{hint}</small> : null}</label>
  );
  const pairs = Object.entries(form.substitutes);
  const name = (id: string) => setup.employees.find((entry) => entry.id === id)?.name ?? "موظف سابق";
  const setPair = (from: string, to: string | null) => {
    const next = { ...form.substitutes };
    if (to === null) delete next[from]; else next[from] = to;
    onChange({ ...form, substitutes: next });
  };
  const dirty = JSON.stringify(form) !== JSON.stringify(setup.settings);
  return (
    <section className="daily-panel daily-settings">
      <strong>الإعدادات</strong>
      <div className="daily-settings-grid">
        <label className="daily-field"><span>اسم البطاقة عند الموظف</span><input maxLength={40} value={form.title} onChange={(event) => onChange({ ...form, title: event.target.value })} /></label>
        {number("keepDays", "حفظ الصور والفيديو", "يوم")}
        {number("remindMinutes", "تذكير الموظف قبل الموعد", "دقيقة", "0: بلا تذكير")}
        {number("escalateMinutes", "تنبيه المسؤول بعد فوات الموعد", "دقيقة", "العالية الأهمية تصله فوراً. 0: لا تنبيه")}
        {number("againMinutes", "إعادة التنبيه ما دام سببه قائماً", "دقيقة", "0: مرة واحدة")}
      </div>
      <details className="daily-picker" open={pairs.length > 0}>
        <summary><span>من ينوب في الإجازة</span><b>{pairs.length || "لا أحد"}</b></summary>
        <div className="daily-subs">
          <small>في يوم إجازة الموظف حسب «إعدادات الدوام» تنتقل مهامه المخصصة له إلى بديله، ويظهر عند البديل أنها بدلاً منه.</small>
          {pairs.map(([from, to]) => (
            <div key={from} className="daily-sub">
              <span>{name(from)}</span>
              <select aria-label={`بديل ${name(from)}`} value={to} onChange={(event) => setPair(from, event.target.value)}><option value="">اختر البديل</option>{setup.employees.filter((entry) => entry.id !== from).map((entry) => <option key={entry.id} value={entry.id}>{entry.name}</option>)}</select>
              <button type="button" className="daily-sub-remove" aria-label={`حذف بديل ${name(from)}`} onClick={() => setPair(from, null)}><Trash2 aria-hidden="true" /></button>
            </div>
          ))}
          <select aria-label="إضافة موظف له بديل" value="" onChange={(event) => { if (event.target.value) setPair(event.target.value, ""); }}>
            <option value="">إضافة موظف…</option>{setup.employees.filter((entry) => !(entry.id in form.substitutes)).map((entry) => <option key={entry.id} value={entry.id}>{entry.name}</option>)}</select>
        </div>
      </details>
      {dirty ? <button type="button" className="primary-button daily-settings-save" disabled={busy} onClick={onSave}>{busy ? "جاري الحفظ…" : "حفظ الإعدادات"}</button> : null}
    </section>
  );
}

function Picker({ label, all, list, value, onChange }: { label: string; all: string; list: Named[]; value: string[]; onChange: (value: string[]) => void }) {
  if (!list.length) return null;
  const chosen = names(list, value);
  return (
    <details className="daily-picker">
      <summary><span>{label}</span><b>{chosen || all}</b></summary>
      <div className="daily-checks" role="group" aria-label={label}>
        {list.map((entry) => (
          <label key={entry.id}><input type="checkbox" checked={value.includes(entry.id)} onChange={(event) => onChange(event.target.checked ? [...value, entry.id] : value.filter((id) => id !== entry.id))} /><span>{entry.name}</span></label>
        ))}
      </div>
    </details>
  );
}

function TemplateEditor({ client, setup, initial, busy, onCancel, onSave }: {
  client: DailyTasksClient; setup: TaskSetup; initial: TemplateDraft; busy: boolean; onCancel: () => void; onSave: (draft: TemplateDraft, tomorrow: boolean) => Promise<string>;
}) {
  const [name, setName] = useState(initial.name);
  const [definition, setDefinition] = useState<TaskDefinition>(initial.definition);
  const [editing, setEditing] = useState<TaskLine | null>(null);
  const [previewing, setPreviewing] = useState(false);
  const [leaving, setLeaving] = useState(false);
  const [error, setError] = useState("");
  const [lifted, setLifted] = useState<string | null>(null);
  const [copied, setCopied] = useState<CopiedTask | null>(copiedTask);
  const [note, setNote] = useState("");
  // زر النسخ يصير علامة صح لثوانٍ: إشارة في مكان الضغطة نفسها أن النسخ تم.
  const [marked, setMarked] = useState<string | null>(null);
  useEffect(() => {
    if (!marked) return;
    const timer = window.setTimeout(() => setMarked(null), 2500);
    return () => window.clearTimeout(timer);
  }, [marked]);
  // سحبٌ انتهى للتو: النقرة التي تليه ليست طلب فتح المهمة.
  const moved = useRef(false);
  const stop = useRef<(() => void) | null>(null);
  useEffect(() => () => stop.current?.(), []);
  const draft: TemplateDraft = { id: initial.id, name: name.trim(), version: initial.version, definition };
  const dirty = !initial.id || name !== initial.name || JSON.stringify(definition) !== JSON.stringify(initial.definition);
  const { audience } = definition;
  const setAudience = (patch: Partial<TaskAudience>) => setDefinition((current) => ({ ...current, audience: { ...current.audience, ...patch } }));
  const setTasks = (change: (tasks: TaskLine[]) => TaskLine[]) => setDefinition((current) => ({ ...current, tasks: change(current.tasks) }));
  const shift = (key: string, by: number) => setTasks((tasks) => { const target = tasks[tasks.findIndex((task) => task.key === key) + by]; return target ? moveTask(tasks, key, target.key) : tasks; });

  /**
   * السحب يُتابَع من النافذة كلها، لا من الزر: إعادة ترتيب القائمة تنقل الزر في الصفحة فيفلت منه المؤشر بعد أول تبديل.
   * من المقبض يبدأ فوراً (باللمس أيضاً). ومن جسم السطر بالفأرة يبدأ بعد حركة واضحة، فتبقى النقرة لفتح المهمة واللمس لتمرير الصفحة.
   */
  function grab(event: PointerEvent, key: string, handle: boolean) {
    if (event.button > 0 || stop.current) return;
    if (!handle && (event.pointerType === "touch" || (event.target as HTMLElement).closest(".daily-tool, .daily-grip"))) return;
    if (handle) event.preventDefault();
    const startY = event.clientY;
    let active = handle;
    if (active) setLifted(key);
    const move = (next: globalThis.PointerEvent) => {
      if (!active) {
        if (Math.abs(next.clientY - startY) < 8) return;
        active = true;
        moved.current = true;
        setLifted(key);
      }
      next.preventDefault();
      const row = document.elementFromPoint(next.clientX, next.clientY)?.closest<HTMLElement>("[data-task]");
      const over = row?.dataset.task;
      if (!row || !over || over === key) return;
      const box = row.getBoundingClientRect();
      setTasks((tasks) => (passedMiddle(tasks.findIndex((task) => task.key === key), tasks.findIndex((task) => task.key === over), next.clientY, box.top, box.height) ? moveTask(tasks, key, over) : tasks));
    };
    const end = () => {
      window.removeEventListener("pointermove", move);
      window.removeEventListener("pointerup", end);
      window.removeEventListener("pointercancel", end);
      stop.current = null;
      setLifted(null);
      // النقرة تأتي بعد رفع الإصبع مباشرة.
      window.setTimeout(() => { moved.current = false; }, 0);
    };
    window.addEventListener("pointermove", move, { passive: false });
    window.addEventListener("pointerup", end);
    window.addEventListener("pointercancel", end);
    stop.current = end;
  }
  function step(event: KeyboardEvent, key: string) {
    const by = event.key === "ArrowUp" ? -1 : event.key === "ArrowDown" ? 1 : 0;
    if (!by) return;
    event.preventDefault();
    shift(key, by);
  }
  function copy(task: TaskLine) {
    const next = { task, section: sectionName(definition, task.section) };
    copyTask(next);
    setCopied(next);
    // المالك 26 ديسمبر: بلا رسالة، الإشارة على زر النسخ نفسه.
    setNote("");
    setMarked(task.key);
  }
  function paste(after?: string) {
    if (!copied) return;
    setDefinition((current) => pasteTask(current, copied, after));
    setNote(`أُلصقت «${copied.task.title}».`);
  }

  async function save(tomorrow: boolean) {
    if (!draft.name) { setError("اكتب اسم النموذج."); return; }
    setError(await onSave(draft, tomorrow));
  }

  const order = definition.tasks;
  const row = (task: TaskLine) => {
    const at = order.findIndex((entry) => entry.key === task.key);
    return (
      <li key={task.key} data-task={task.key} className={`daily-line${task.hidden ? " is-hidden" : ""}${lifted === task.key ? " is-lifted" : ""}`} onPointerDown={(event) => grab(event, task.key, false)}>
        <button type="button" className="daily-grip" aria-label={`ترتيب ${task.title}: اسحب أو استعمل الأسهم`} onPointerDown={(event) => grab(event, task.key, true)} onKeyDown={(event) => step(event, task.key)}><GripVertical aria-hidden="true" /></button>
        <button type="button" className="daily-line-main" onClick={() => { if (!moved.current) setEditing(task); }}>
          <strong>{task.title}</strong>
          <small>{[sectionName(definition, task.section), repeatText(task.repeat), timingText(task.timing), proofText(task.fields), task.priority === 1 ? "أهمية عالية" : "", task.hidden ? "مخفية" : ""].filter(Boolean).join(" · ")}</small>
        </button>
        <span className="daily-line-tools">
          <button type="button" className="daily-tool" aria-label={`رفع ${task.title}`} disabled={at <= 0} onClick={() => shift(task.key, -1)}><ArrowUp aria-hidden="true" /></button>
          <button type="button" className="daily-tool" aria-label={`إنزال ${task.title}`} disabled={at < 0 || at >= order.length - 1} onClick={() => shift(task.key, 1)}><ArrowDown aria-hidden="true" /></button>
          <button type="button" className={`daily-tool${marked === task.key ? " is-copied" : ""}`} aria-label={marked === task.key ? `تم نسخ ${task.title}` : `نسخ ${task.title}`} onClick={() => copy(task)}>{marked === task.key ? <Check aria-hidden="true" /> : <Copy aria-hidden="true" />}</button>
          {copied ? <button type="button" className="daily-tool" aria-label={`لصق بعد ${task.title}`} onClick={() => paste(task.key)}><ClipboardPaste aria-hidden="true" /></button> : null}
          <button type="button" className="daily-tool" aria-label={task.hidden ? `إظهار ${task.title}` : `إخفاء ${task.title}`} onClick={() => setTasks((tasks) => tasks.map((entry) => (entry.key === task.key ? { ...entry, hidden: !entry.hidden } : entry)))}>{task.hidden ? <EyeOff aria-hidden="true" /> : <Eye aria-hidden="true" />}</button>
          <button type="button" className="daily-tool is-danger" aria-label={`حذف ${task.title}`} onClick={() => setTasks((tasks) => tasks.filter((entry) => entry.key !== task.key))}><Trash2 aria-hidden="true" /></button>
        </span>
      </li>
    );
  };
  return (
    <section className="card settings-screen daily-screen daily-editor" dir="rtl">
      <ScreenHeader title={initial.id ? "تعديل النموذج" : "نموذج جديد"} onBack={() => (dirty ? setLeaving(true) : onCancel())} />
      <div className="daily-editor-layout">
        <div className="daily-panel">
          <label className="daily-field"><span>اسم النموذج</span><input maxLength={120} value={name} placeholder="مثل: مهام الكاشير الصباحية" onChange={(event) => setName(event.target.value)} /></label>
          <h3>لمن المهام؟</h3>
          <div className="daily-options" role="group" aria-label="نوع المهمة">
            <button type="button" aria-pressed={audience.mode === "Each"} onClick={() => setAudience({ mode: "Each" })}>لكل موظف مهمته</button>
            <button type="button" aria-pressed={audience.mode === "Shared"} onClick={() => setAudience({ mode: "Shared" })}>مهمة واحدة للفرع</button>
          </div>
          {audience.mode === "Shared" ? <p className="attendance-hint">تظهر للمشمولين في الفرع، ومن ينفذها أولاً تُحسب باسمه مرة واحدة.</p> : null}
          <Picker label="الفروع" all="كل الفروع" list={setup.branches} value={audience.branches} onChange={(branches) => setAudience({ branches })} />
          <Picker label="موظفون محددون" all={audience.roles.length || audience.groups.length ? "—" : "الكل عدا المدير"} list={setup.employees.map((entry) => (setup.excluded?.includes(entry.id) ? { ...entry, name: `${entry.name} (مستثنى)` } : entry))} value={audience.employees} onChange={(employees) => setAudience({ employees })} />
          <Picker label="الأدوار" all="—" list={setup.roles} value={audience.roles} onChange={(roles) => setAudience({ roles })} />
          <Picker label="مجموعات الدوام" all="—" list={setup.groups} value={audience.groups} onChange={(groups) => setAudience({ groups })} />
          <div className="daily-field"><span>الوردية</span>
            <div className="daily-options" role="group" aria-label="الوردية">
              {([["all", "الكل"], ["morning", "الصباحية"], ["evening", "المسائية"]] as const).map(([key, text]) => <button key={key} type="button" aria-pressed={audience.shift === key} onClick={() => setAudience({ shift: key })}>{text}</button>)}
            </div>
            {audience.shift !== "all" ? <small>المسائية تبدأ {setup.eveningStart}.{audience.mode === "Each" ? setup.attendance ? " تُعرف وردية الموظف من حضوره في «دوامي»." : " «دوامي» متوقف، فلن تُعرف وردية الموظف ولن تظهر هذه المهام." : ""}</small> : null}
          </div>
        </div>

        <div className="daily-panel">
          <h3>المهام ({definition.tasks.length})</h3>
          <ul className="daily-lines-list">{definition.tasks.map(row)}</ul>
          <div className="daily-setup-new">
            <button type="button" className="primary-button" onClick={() => setEditing(blankTask(null))}><Plus aria-hidden="true" />إضافة مهمة</button>
            {copied ? <button type="button" className="ghost-button" onClick={() => paste()}><ClipboardPaste aria-hidden="true" />لصق «{copied.task.title}»</button> : null}
          </div>
          {note ? <p className="daily-copy-note" role="status">{note}</p> : null}
        </div>
      </div>
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      <div className="daily-save">
        <button type="button" className="ghost-button" disabled={busy || !definition.tasks.length} onClick={() => setPreviewing(true)}>معاينة</button>
        {initial.id ? <button type="button" className="ghost-button" disabled={busy || !dirty} onClick={() => void save(true)}>حفظ من الغد</button> : null}
        <button type="button" className="primary-button" disabled={busy || !dirty} onClick={() => void save(false)}>{busy ? "جاري الحفظ…" : initial.id ? "حفظ من اليوم" : "حفظ النموذج"}</button>
        {initial.id && dirty ? <small>من اليوم: تتغير المهام التي لم تبدأ فقط، وما سُلّم يبقى كما هو.</small> : null}
      </div>
      {editing ? (
        <TaskEditor task={editing} setup={setup} definition={definition} onCancel={() => setEditing(null)}
          onSave={(task, section) => { setDefinition((current) => withSection(current, current.tasks.some((entry) => entry.key === task.key) ? current.tasks.map((entry) => (entry.key === task.key ? task : entry)) : [...current.tasks, task], task.key, section)); setEditing(null); }} />
      ) : null}
      {previewing ? <PreviewDialog client={client} draft={draft} today={setup.today} onClose={() => setPreviewing(false)} /> : null}
      {leaving ? (
        <Dialog title="الخروج دون حفظ النموذج؟" onCancel={() => setLeaving(false)}>
          <p>التعديلات التي لم تُحفظ تضيع.</p>
          <div className="attendance-dialog-actions">
            <button type="button" className="primary-button" onClick={() => setLeaving(false)}>متابعة التعديل</button>
            <button type="button" className="ghost-button is-danger" onClick={onCancel}>خروج دون حفظ</button>
          </div>
        </Dialog>
      ) : null}
    </section>
  );
}

const REPEATS: [RepeatKind, string][] = [["daily", "كل يوم"], ["week", "أيام محددة من الأسبوع"], ["days", "كل عدد من الأيام"], ["weeks", "كل عدد من الأسابيع"], ["date", "تاريخ واحد"]];
const TIMINGS: [TimingKind, string][] = [["day", "في أي وقت خلال الدوام"], ["times", "ساعة محددة أو أكثر"], ["start", "مع بداية الدوام"], ["end", "قبل نهاية الدوام"]];

/** الرقم كما يُكتب، حتى لا يقفز المؤشر. الفارغ يبقى فارغاً ويُعامل كالقيمة الافتراضية. */
function NumberInput({ label, value, unit, onChange }: { label: string; value: number | null | undefined; unit?: string; onChange: (value: number | null) => void }) {
  const [text, setText] = useState(value == null ? "" : String(value));
  return (
    <label className="daily-field"><span>{label}</span>
      <span className="daily-unit"><input aria-label={label} inputMode="decimal" value={text} onChange={(event) => { const next = cleanNumber(event.target.value); setText(next); onChange(next === "" || !Number.isFinite(Number(next)) ? null : Number(next)); }} />{unit ? <b>{unit}</b> : null}</span></label>
  );
}

/** ما ينقص المهمة قبل إضافتها، أو فارغ. الخادم يتحقق مرة أخرى عند الحفظ. */
export function taskProblem(task: TaskLine): string {
  if (!task.title.trim()) return "اكتب اسم المهمة.";
  if (["week", "weeks"].includes(task.repeat.kind) && !task.repeat.days?.length) return "اختر يوماً واحداً على الأقل.";
  if (["days", "weeks"].includes(task.repeat.kind) && !(task.repeat.every && task.repeat.every >= 1)) return "حدد كل كم.";
  if (["days", "weeks", "date"].includes(task.repeat.kind) && !task.repeat.from) return "حدد التاريخ.";
  if (task.timing.kind === "times" && !task.timing.times?.some(Boolean)) return "حدد ساعة واحدة على الأقل.";
  if (!(task.weight > 0)) return "الوزن رقم أكبر من صفر.";
  const field = task.fields.find((entry) => !entry.label.trim() || (hasOptions(entry.kind) && !entry.options?.length));
  return field ? (field.label.trim() ? `أضف بنود «${field.label}».` : "اكتب اسم كل حقل.") : "";
}

function TaskEditor({ task: initial, setup, definition, onCancel, onSave }: { task: TaskLine; setup: TaskSetup; definition: TaskDefinition; onCancel: () => void; onSave: (task: TaskLine, section: string | null) => void }) {
  const [task, setTask] = useState(initial);
  const [section, setSection] = useState(() => sectionName(definition, initial.section) ?? "");
  const [error, setError] = useState("");
  const set = (patch: Partial<TaskLine>) => { setError(""); setTask((current) => ({ ...current, ...patch })); };
  const { repeat, timing } = task;
  const times = timing.times?.length ? timing.times : [""];
  const setField = (key: string, patch: Partial<TaskField>) => set({ fields: task.fields.map((field) => (field.key === key ? { ...field, ...patch } : field)) });

  function save() {
    const clean: TaskLine = { ...task, title: task.title.trim(), details: task.details?.trim() || null, timing: { ...timing, times: timing.kind === "times" ? [...new Set(times.filter(Boolean))].sort() : null } };
    const problem = taskProblem(clean);
    if (problem) setError(problem); else onSave(clean, section.trim() || null);
  }

  return (
    <Dialog title={initial.title ? "تعديل المهمة" : "مهمة جديدة"} onCancel={onCancel}>
      <form className="daily-dialog daily-task-editor" onSubmit={(event) => { event.preventDefault(); save(); }}>
        <label className="daily-field"><span>اسم المهمة</span><input maxLength={150} value={task.title} onChange={(event) => set({ title: event.target.value })} /></label>
        <label className="daily-field"><span>تعليمات مختصرة (اختياري)</span><textarea maxLength={1000} value={task.details ?? ""} onChange={(event) => set({ details: event.target.value })} /></label>
        <div className="daily-two">
          <label className="daily-field"><span>التكرار</span>
            <select value={repeat.kind} onChange={(event) => { const kind = event.target.value as RepeatKind; set({ repeat: { kind, days: repeat.days ?? [], every: kind === "daily" || kind === "week" || kind === "date" ? null : repeat.every ?? 2, from: kind === "daily" || kind === "week" ? null : repeat.from ?? setup.today } }); }}>{REPEATS.map(([kind, text]) => <option key={kind} value={kind}>{text}</option>)}</select></label>
          {repeat.kind === "days" || repeat.kind === "weeks" ? <NumberInput key={repeat.kind} label="كل" unit={repeat.kind === "days" ? "يوم" : "أسبوع"} value={repeat.every} onChange={(every) => set({ repeat: { ...repeat, every } })} /> : null}
          {repeat.kind === "date" || repeat.kind === "days" || repeat.kind === "weeks" ? <label className="daily-field"><span>{repeat.kind === "date" ? "التاريخ" : "ابتداء من"}</span><DateInput aria-label="التاريخ" value={repeat.from ?? ""} onChange={(event) => set({ repeat: { ...repeat, from: event.target.value || null } })} /></label> : null}
        </div>
        {repeat.kind === "week" || repeat.kind === "weeks" ? (
          <div className="daily-options" role="group" aria-label="أيام الأسبوع">
            {WEEK.map(({ day, name }) => { const on = repeat.days?.includes(day) ?? false; return <button key={day} type="button" aria-pressed={on} onClick={() => set({ repeat: { ...repeat, days: on ? repeat.days!.filter((entry) => entry !== day) : [...(repeat.days ?? []), day] } })}>{name}</button>; })}
          </div>
        ) : null}
        <div className="daily-two">
          <label className="daily-field"><span>الموعد</span>
            <select value={timing.kind} onChange={(event) => { const kind = event.target.value as TimingKind; set({ timing: { kind, times: null, minutes: kind === "start" || kind === "end" ? 30 : null } }); }}>{TIMINGS.map(([kind, text]) => <option key={kind} value={kind}>{text}</option>)}</select></label>
          {timing.kind === "start" ? <NumberInput key="start" label="تُنجز خلال" unit="دقيقة" value={timing.minutes} onChange={(minutes) => set({ timing: { ...timing, minutes } })} /> : null}
          {timing.kind === "end" ? <NumberInput key="end" label="تُفتح قبل النهاية بـ" unit="دقيقة" value={timing.minutes} onChange={(minutes) => set({ timing: { ...timing, minutes } })} /> : null}
          {timing.kind === "times" ? <NumberInput key="times" label="تُفتح قبل الموعد بـ (فارغ: في أي وقت)" unit="دقيقة" value={timing.minutes} onChange={(minutes) => set({ timing: { ...timing, minutes } })} /> : null}
          <NumberInput label="مدة السماح بعد الموعد" unit="دقيقة" value={task.grace} onChange={(grace) => set({ grace: grace ?? 0 })} />
        </div>
        {timing.kind === "times" ? (
          <div className="daily-times">
            {times.map((time, index) => (
              <span key={index}><input type="time" aria-label={`الساعة ${index + 1}`} value={time} onChange={(event) => { const text = event.target.value; set({ timing: { ...timing, times: times.map((entry, position) => (position === index ? text : entry)) } }); }} />
                {times.length > 1 ? <button type="button" className="daily-tool is-danger" aria-label={`حذف الساعة ${index + 1}`} onClick={() => set({ timing: { ...timing, times: times.filter((_, position) => position !== index) } })}><Trash2 aria-hidden="true" /></button> : null}</span>
            ))}
            <button type="button" className="ghost-button" onClick={() => set({ timing: { ...timing, times: [...times, ""] } })}><Plus aria-hidden="true" />ساعة أخرى</button>
          </div>
        ) : null}
        <div className="daily-two">
          <label className="daily-field"><span>الأهمية</span><select value={task.priority} onChange={(event) => set({ priority: Number(event.target.value) })}>{[1, 2, 3].map((value) => <option key={value} value={value}>{PRIORITY_TEXT[value]}</option>)}</select></label>
          <NumberInput label="الوزن في نسبة الإنجاز" value={task.weight} onChange={(weight) => set({ weight: weight ?? 0 })} />
          <label className="daily-field"><span>الاعتماد</span><select value={task.review ?? "none"} onChange={(event) => set({ review: event.target.value as TaskLine["review"], sample: task.sample || 20 })}>{REVIEW_KINDS.map((entry) => <option key={entry.kind} value={entry.kind}>{entry.label}</option>)}</select></label>
          {task.review === "sample" ? <NumberInput label="نسبة العينة" unit="%" value={task.sample} onChange={(sample) => set({ sample: Math.round(sample ?? 0) })} /> : null}
          <label className="daily-field"><span>تُنفَّذ من شاشة</span><select value={task.link ?? ""} onChange={(event) => set({ link: event.target.value === "inventory" ? "inventory" : null })}><option value="">لا ربط</option><option value="inventory">الجرد (يظهر للموظف زر «فتح الجرد»)</option></select></label>
          <label className="daily-field"><span>القسم (اختياري)</span><input list="daily-sections" maxLength={80} value={section} placeholder="مثل: التنظيف" onChange={(event) => setSection(event.target.value)} />
            <datalist id="daily-sections">{definition.sections.map((entry) => <option key={entry.key} value={entry.name} />)}</datalist></label>
        </div>

        <h3>ماذا يعبّئ الموظف؟</h3>
        {!task.fields.length ? <p className="attendance-hint">لا شيء: يكفي زر «تم».</p> : null}
        {task.fields.map((field) => (
          <fieldset key={field.key} className="daily-field-editor">
            <div className="daily-two">
              <label className="daily-field"><span>اسم الحقل</span><input maxLength={150} value={field.label} onChange={(event) => setField(field.key, { label: event.target.value })} /></label>
              <label className="daily-field"><span>النوع</span><select value={field.kind} onChange={(event) => { const kind = event.target.value as FieldKind; setField(field.key, isFile(kind) !== isFile(field.kind) ? { kind, min: isFile(kind) ? 1 : null, max: isFile(kind) ? 1 : null } : { kind }); }}>{FIELD_KINDS.map((entry) => <option key={entry.kind} value={entry.kind}>{entry.label}</option>)}</select></label>
            </div>
            {hasOptions(field.kind) ? <LinesInput label={field.label || "البنود"} lines={field.options ?? []} placeholder="اسم البند" onChange={(options) => setField(field.key, { options })} /> : null}
            {field.kind === "number" || field.kind === "percent" ? (
              <div className="daily-three">
                {field.kind === "number" ? <label className="daily-field"><span>الوحدة</span><input maxLength={30} value={field.unit ?? ""} onChange={(event) => setField(field.key, { unit: event.target.value })} /></label> : null}
                <NumberInput label="أدنى قيمة طبيعية" value={field.min} onChange={(min) => setField(field.key, { min })} />
                <NumberInput label="أعلى قيمة طبيعية" value={field.max} onChange={(max) => setField(field.key, { max })} />
              </div>
            ) : null}
            {isFile(field.kind) ? (
              <div className="daily-three">
                <NumberInput key={`${field.kind}-min`} label="أقل عدد" value={field.min} onChange={(min) => setField(field.key, { min: min ?? 1 })} />
                <NumberInput key={`${field.kind}-max`} label="أكثر عدد" value={field.max} onChange={(max) => setField(field.key, { max: max ?? 1 })} />
              </div>
            ) : null}
            <div className="daily-field-flags">
              {field.kind === "photo" ? <label><input type="checkbox" checked={field.gallery ?? false} onChange={(event) => setField(field.key, { gallery: event.target.checked })} />السماح بالمعرض</label> : null}
              {isFile(field.kind) ? <label><input type="checkbox" checked={field.onlyIssue ?? false} onChange={(event) => setField(field.key, { onlyIssue: event.target.checked })} />عند وجود خلل فقط</label> : null}
              <label><input type="checkbox" checked={field.required} onChange={(event) => setField(field.key, { required: event.target.checked })} />إلزامي</label>
              {field.kind === "confirm" || field.kind === "match" ? <label><input type="checkbox" checked={field.askReason ?? false} onChange={(event) => setField(field.key, { askReason: event.target.checked })} />السبب مطلوب عند «{field.kind === "confirm" ? "لا" : "غير مطابق"}»</label> : null}
              <button type="button" className="daily-tool is-danger" aria-label={`حذف الحقل ${field.label}`} onClick={() => set({ fields: task.fields.filter((entry) => entry.key !== field.key) })}><Trash2 aria-hidden="true" /></button>
            </div>
          </fieldset>
        ))}
        <button type="button" className="ghost-button" onClick={() => set({ fields: [...task.fields, { key: newFieldKey(), kind: "match", label: "", required: true, askReason: true }] })}><Plus aria-hidden="true" />إضافة حقل</button>
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <div className="attendance-dialog-actions daily-dialog-foot">
          <button type="submit" className="primary-button">{initial.title ? "تم" : "إضافة المهمة"}</button>
          <button type="button" className="ghost-button" onClick={onCancel}>إلغاء</button>
        </div>
      </form>
    </Dialog>
  );
}

/** ما يراه الموظف، ومن تصله المهام في يوم تختاره. لا يحفظ شيئاً. */
function PreviewDialog({ client, draft, today, onClose }: { client: DailyTasksClient; draft: TemplateDraft; today: string; onClose: () => void }) {
  const [day, setDay] = useState(today);
  const [preview, setPreview] = useState<TaskPreview | null>(null);
  const [error, setError] = useState("");
  const body = JSON.stringify(draft);
  useEffect(() => {
    let active = true;
    setPreview(null);
    setError("");
    client.preview(JSON.parse(body) as TemplateDraft, day).then((next) => { if (active) setPreview(next); }, (failure) => { if (active) setError(messageOf(failure)); });
    return () => { active = false; };
  }, [client, body, day]);
  const withFields = draft.definition.tasks.filter((task) => !task.hidden && task.fields.length);
  return (
    <Dialog title="معاينة النموذج" onCancel={onClose}>
      <div className="daily-dialog">
        <label className="daily-field"><span>من تصله المهام يوم {weekday(day)}</span><DateInput aria-label="يوم المعاينة" value={day} onChange={(event) => { if (event.target.value) setDay(event.target.value); }} /></label>
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        {!preview && !error ? <Waiting label="جاري الحساب…" compact /> : null}
        {preview?.warnings.map((warning) => <p key={warning} className="attendance-notice is-waiting">{warning}</p>)}
        {preview?.waitsForShift ? <p className="attendance-hint">من لم تُعرف ورديته بعد تظهر مهامه عند تسجيل حضوره.</p> : null}
        {preview && !preview.people.length ? <p className="daily-empty">لا أحد تصله مهام في هذا اليوم.</p> : null}
        {preview?.people.map((person) => (
          <details key={person.id} className="daily-picker"><summary><span>{person.name ?? "مهمة جماعية"} · {person.branch}</span><b>{person.tasks.length} مهمة</b></summary>
            <ul className="daily-preview">{person.tasks.map((task, index) => <li key={index}>{task.title}<small>{dueText(task, preview.day, preview.timeZone)}</small></li>)}</ul></details>
        ))}
        {withFields.length ? <h3>ما يعبّئه الموظف</h3> : null}
        {withFields.map((task) => (
          <details key={task.key} className="daily-picker"><summary><span>{task.title}</span><b>{proofText(task.fields)}</b></summary>
            {task.fields.map((field) => <FieldInput key={field.key} field={field} value={undefined} disabled onChange={() => undefined} />)}</details>
        ))}
        <div className="attendance-dialog-actions"><button type="button" className="primary-button" onClick={onClose}>إغلاق</button></div>
      </div>
    </Dialog>
  );
}
