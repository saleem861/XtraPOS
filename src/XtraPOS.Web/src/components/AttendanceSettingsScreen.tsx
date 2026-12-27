import { Users } from "lucide-react";
import { useEffect, useMemo, useState } from "react";
import { createAttendanceClient, type AttendanceLevel, type AttendanceSettings, type SettingDefinition, type SettingScope, type SettingValue, type SettingValues } from "../api/attendance";
import type { DeviceSession } from "../types/setup";
import { Dialog } from "./AttendanceDialogs";
import { AttendanceGroupsDialog } from "./AttendanceGroupsDialog";
import { AttendanceSettingInput, BranchPlaces, settingText } from "./AttendanceSettingInput";
import { DateInput } from "./DateInput";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import "./attendance.css";

interface Target { scope: SettingScope; id: string | null }
const GENERAL: Target = { scope: "General", id: null };

const defaultOf = (item: SettingDefinition): SettingValue => ({ on: item.default, value: item.valueKind ? item.defaultValue ?? "" : null });
const same = (first: SettingValue | undefined, second: SettingValue | undefined) => first?.on === second?.on && (!first?.on || (first.value ?? "") === (second?.value ?? ""));

/** المستوى الجاهز لا يمس التشغيل العام ولا الفترات المقفلة ولا صلاحية المشرف. */
const KEPT = ["enabled", "fingerprint", "newDay", "supervisorSettings", "supervisorGeneral", "supervisorManual", "approvers", "lockPeriods", "keepChecks"];
const levelValues = (level: AttendanceLevel, definitions: SettingDefinition[], current: SettingValues): SettingValues =>
  Object.fromEntries(definitions.map((item) => [item.key, KEPT.includes(item.key) ? current[item.key] : level.values[item.key] ?? defaultOf(item)]));

/** «إعدادات الدوام»: القائمة من الخادم. للجميع أولاً، والتخصيص لفرع أو مجموعة أو موظف لمن يحتاجه. */
export function AttendanceSettingsScreen({ session, onBack }: { session: DeviceSession; onBack: () => void }) {
  const client = useMemo(() => createAttendanceClient(session), [session]);
  const [target, setTarget] = useState<Target>(GENERAL);
  const [data, setData] = useState<AttendanceSettings | null>(null);
  const [values, setValues] = useState<SettingValues>({});
  const [from, setFrom] = useState("");
  // المستوى الجاهز يفتح كل الأقسام ليظهر ما فعّله.
  const [expanded, setExpanded] = useState(false);
  const [groups, setGroups] = useState(false);
  const [error, setError] = useState("");
  const [info, setInfo] = useState("");
  const [saving, setSaving] = useState(false);
  const [leaving, setLeaving] = useState(false);

  function apply(next: AttendanceSettings) {
    setData(next);
    setValues(next.values);
    setFrom("");
  }

  useEffect(() => {
    let active = true;
    client.settings(target.scope, target.id).then(
      (next) => { if (active) apply(next); },
      (failure) => { if (active) setError(failure instanceof Error ? failure.message : "تعذر تحميل الإعدادات."); },
    );
    return () => { active = false; };
  }, [client, target]);

  const general = target.scope === "General";
  const definitions = data?.definitions.filter((item) => general || !item.general) ?? [];
  const inherited = (item: SettingDefinition) => data?.inherited[item.key] ?? defaultOf(item);
  const valueOf = (item: SettingDefinition, source: SettingValues = values) => source[item.key] ?? (general ? defaultOf(item) : inherited(item));
  const isOn = (key: string) => { const item = data?.definitions.find((entry) => entry.key === key); return !!item && valueOf(item).on; };
  const own = (key: string) => !general && key in values;
  const sections = [...new Set(definitions.map((item) => item.section))];
  const changes = data ? definitions.filter((item) => !same(valueOf(item), valueOf(item, data.values)) || own(item.key) !== (!general && item.key in data.values)) : [];
  const level = data?.levels.find((entry) => definitions.every((item) => KEPT.includes(item.key) || same(valueOf(item), entry.values[item.key] ?? defaultOf(item))));

  function change(item: SettingDefinition, patch: Partial<SettingValue>) {
    setInfo("");
    setValues((current) => ({ ...current, [item.key]: { ...valueOf(item, current), ...patch } }));
  }

  function inherit(key: string) {
    setInfo("");
    setValues((current) => Object.fromEntries(Object.entries(current).filter(([entry]) => entry !== key)));
  }

  /** true: حُفظت. */
  async function save(): Promise<boolean> {
    setSaving(true);
    setError("");
    try {
      apply(await client.saveSettings(values, target.scope, target.id, from || undefined));
      setInfo("حُفظت إعدادات الدوام.");
      return true;
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "تعذر حفظ الإعدادات.");
      return false;
    } finally {
      setSaving(false);
    }
  }

  function choose(value: string) {
    const [scope, id] = value.split("|");
    setInfo("");
    setError("");
    setTarget(scope === "General" ? GENERAL : { scope: scope as SettingScope, id });
  }

  const option = (scope: SettingScope) => (entry: { id: string; name: string; custom: boolean }) => <option key={entry.id} value={`${scope}|${entry.id}`}>{entry.name}{entry.custom ? " (مخصص)" : ""}</option>;
  const missing = (item: SettingDefinition) => (item.needs?.length && !item.needs.some(isOn) ? item.needs.map((key) => `«${data?.definitions.find((entry) => entry.key === key)?.label}»`).join(" أو ") : "");
  const loaded = !!data && data.scope === target.scope && (data.id ?? null) === target.id;

  return (
    <section className="card settings-screen attendance-settings" dir="rtl">
      <ScreenHeader title="إعدادات الدوام" onBack={() => (data?.canEdit && changes.length ? setLeaving(true) : onBack())} />
      {data ? (
        <div className="attendance-scope">
          <label>الإعدادات لـ
            <select value={general ? "General" : `${target.scope}|${target.id}`} disabled={saving} onChange={(event) => choose(event.target.value)}>
              <option value="General">كل الموظفين</option>
              {data.branches.length ? <optgroup label="فرع">{data.branches.map(option("Branch"))}</optgroup> : null}
              {data.groups.length ? <optgroup label="مجموعة">{data.groups.map(option("Group"))}</optgroup> : null}
              {data.employees.length ? <optgroup label="موظف">{data.employees.map(option("Employee"))}</optgroup> : null}
            </select>
          </label>
          {data.canEditAll ? <button type="button" className="ghost-button" disabled={saving} onClick={() => setGroups(true)}><Users aria-hidden="true" />المجموعات</button> : null}
        </div>
      ) : null}
      {!loaded && !error ? <Waiting label="جاري تحميل الإعدادات…" /> : null}
      {data && loaded ? (
        <>
          <p className="attendance-hint">{!data.canEdit ? "تشاهد الإعدادات فقط. التعديل للمدير."
            : general ? "الدوام يعمل كما هو دون أي ضبط. فعّل ما تحتاجه فقط، وما لا تفعّله لا يظهر للموظفين ولا في التقارير."
              : "ما لا تغيّره هنا يبقى كإعدادات الجميع. المخصص للموظف يغلب مجموعته، والمجموعة تغلب الفرع."}</p>
          {general && data.levels.length ? (
            <div className="attendance-levels" role="group" aria-label="المستويات الجاهزة">
              {data.levels.map((entry) => (
                <button key={entry.key} type="button" aria-pressed={level === entry} disabled={!data.canEdit || saving} onClick={() => { setInfo(""); setExpanded(true); setValues((current) => levelValues(entry, data.definitions, current)); }}>
                  <strong>{entry.title}</strong><span>{entry.description}</span>
                </button>
              ))}
              {level ? null : <p className="attendance-hint">الإعدادات الحالية مخصصة.</p>}
            </div>
          ) : null}
          {sections.map((section, index) => {
            const items = definitions.filter((item) => item.section === section);
            const enabled = items.filter((item) => valueOf(item).on).length;
            return (
              <details key={section} open={index === 0 || expanded || items.some((item) => !same(valueOf(item, data.values), defaultOf(item)))}>
                <summary><h3>{section}</h3><span>{enabled ? `المفعّل ${enabled}` : "غير مفعّل"}</span></summary>
                <fieldset disabled={!data.canEdit || saving} aria-label={section}>
                  {items.map((item) => {
                    const value = valueOf(item);
                    const needs = missing(item);
                    return (
                      <div key={item.key} className="attendance-setting">
                        <label>
                          <span>{item.label}{item.hint ? <small>{item.hint}</small> : null}{needs ? <small>يحتاج تفعيل {needs}</small> : null}</span>
                          <input type="checkbox" role="switch" aria-label={item.label} checked={value.on} disabled={!!needs && !value.on} onChange={(event) => change(item, { on: event.target.checked })} />
                        </label>
                        {item.valueKind && value.on ? <AttendanceSettingInput item={item} data={data} client={client} value={value.value ?? ""} onChange={(next) => change(item, { value: next })} /> : null}
                        {item.key === "location" && value.on ? <BranchPlaces data={data} client={client} range={Number(value.value) || undefined} onSaved={(id, { latitude, longitude }) => setData((current) => current && { ...current, branches: current.branches.map((branch) => (branch.id === id ? { ...branch, hasLocation: true, latitude, longitude } : branch)) })} /> : null}
                        {own(item.key) ? <p className="attendance-own"><span>مخصص هنا</span><button type="button" className="cash-errors-link" onClick={() => inherit(item.key)}>إرجاع إلى الموروث</button></p> : null}
                      </div>
                    );
                  })}
                </fieldset>
              </details>
            );
          })}
        </>
      ) : null}
      {data?.canEdit && loaded && changes.length ? (
        <div className="attendance-changes">
          <strong>سيتغير عند الحفظ:</strong>
          <ul>{changes.map((item) => <li key={item.key}>{item.label}: {general || own(item.key) ? settingText(item, valueOf(item), data) : "كالموروث"}</li>)}</ul>
          {data.canEditAll ? (
            <label>يسري من تاريخ<DateInput value={from || data.today} max={data.today} onChange={(event) => setFrom(event.target.value === data.today ? "" : event.target.value)} /></label>
          ) : null}
          <p className="attendance-hint">{from ? "نتائج الأيام من هذا التاريخ ستُحسب بالإعدادات الجديدة." : "نتائج الأيام السابقة تبقى كما هي."}</p>
        </div>
      ) : null}
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {info ? <p className="update-result is-ok" role="status">{info}</p> : null}
      {data?.canEdit && loaded ? (
        <div className={`attendance-settings-actions${changes.length ? " is-unsaved" : ""}`}>
          {changes.length ? <p role="status">تغييرات لم تُحفظ بعد. اضغط «حفظ» حتى تعمل.</p> : null}
          <button type="button" className="primary-button" disabled={saving || !changes.length} onClick={() => void save()}>{saving ? "جاري الحفظ…" : "حفظ"}</button>
          {general
            ? <button type="button" className="ghost-button" disabled={saving || definitions.every((item) => same(valueOf(item), defaultOf(item)))} onClick={() => { setInfo(""); setValues(Object.fromEntries(definitions.map((item) => [item.key, defaultOf(item)]))); }}>استعادة الإعدادات الافتراضية</button>
            : <button type="button" className="ghost-button" disabled={saving || !Object.keys(values).length} onClick={() => { setInfo(""); setValues({}); }}>إلغاء كل التخصيص</button>}
        </div>
      ) : null}
      {leaving ? (
        <Dialog title="لم تحفظ التغييرات" onCancel={() => setLeaving(false)}>
          <p>ما غيّرته لا يعمل قبل الحفظ.</p>
          <div className="attendance-dialog-actions">
            <button type="button" className="primary-button" autoFocus disabled={saving} onClick={() => void save().then((saved) => (saved ? onBack() : setLeaving(false)))}>{saving ? "جاري الحفظ…" : "حفظ والخروج"}</button>
            <button type="button" className="ghost-button" disabled={saving} onClick={onBack}>خروج بلا حفظ</button>
            <button type="button" className="ghost-button" disabled={saving} onClick={() => setLeaving(false)}>رجوع</button>
          </div>
        </Dialog>
      ) : null}
      {groups && data ? (
        <AttendanceGroupsDialog
          data={data}
          client={client}
          onClose={() => setGroups(false)}
          onSettings={(id) => { setGroups(false); choose(`Group|${id}`); }}
          onChanged={(next) => {
            setData((current) => (current ? { ...current, groups: next.groups } : current));
            if (target.scope === "Group" && !next.groups.some((group) => group.id === target.id)) setTarget(GENERAL);
          }}
        />
      ) : null}
    </section>
  );
}
