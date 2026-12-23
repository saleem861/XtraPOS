import { useEffect, useMemo, useState } from "react";
import { createAttendanceClient, type AttendanceSettings, type SettingDefinition, type SettingValues } from "../api/attendance";
import type { DeviceSession } from "../types/setup";
import { DateInput } from "./DateInput";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import "./attendance.css";

const defaultsOf = (definitions: SettingDefinition[]): SettingValues =>
  Object.fromEntries(definitions.map((item) => [item.key, { on: item.default, value: item.valueKind ? item.defaultValue ?? "" : null }]));

/** «إعدادات الدوام»: القائمة من الخادم، وخانة القيمة تظهر عند تفعيل خيارها فقط. */
export function AttendanceSettingsScreen({ session, onBack }: { session: DeviceSession; onBack: () => void }) {
  const client = useMemo(() => createAttendanceClient(session), [session]);
  const [data, setData] = useState<AttendanceSettings | null>(null);
  const [values, setValues] = useState<SettingValues>({});
  const [error, setError] = useState("");
  const [info, setInfo] = useState("");
  const [saving, setSaving] = useState(false);

  useEffect(() => {
    let active = true;
    client.settings().then(
      (next) => { if (active) { setData(next); setValues(next.values); } },
      (failure) => { if (active) setError(failure instanceof Error ? failure.message : "تعذر تحميل الإعدادات."); },
    );
    return () => { active = false; };
  }, [client]);

  const sections = [...new Set(data?.definitions.map((item) => item.section))];
  const changed = !!data && JSON.stringify(values) !== JSON.stringify(data.values);
  const defaults = data ? defaultsOf(data.definitions) : {};
  const isDefault = !!data && data.definitions.every((item) => values[item.key]?.on === defaults[item.key].on && (values[item.key]?.value ?? "") === (defaults[item.key].value ?? ""));

  function change(key: string, patch: Partial<SettingValues[string]>) {
    setInfo("");
    setValues((current) => ({ ...current, [key]: { ...current[key], ...patch } }));
  }

  async function save() {
    setSaving(true);
    setError("");
    try {
      const next = await client.saveSettings(values);
      setData(next);
      setValues(next.values);
      setInfo("حُفظت إعدادات الدوام.");
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "تعذر حفظ الإعدادات.");
    } finally {
      setSaving(false);
    }
  }

  return (
    <section className="card settings-screen attendance-settings" dir="rtl">
      <ScreenHeader title="إعدادات الدوام" onBack={onBack} />
      {!data && !error ? <Waiting label="جاري تحميل الإعدادات…" /> : null}
      {data ? (
        <>
          <p className="attendance-hint">{data.canEdit ? "الدوام يعمل كما هو دون أي ضبط. فعّل ما تحتاجه فقط، وما لا تفعّله لا يظهر للموظفين ولا في التقارير." : "تشاهد الإعدادات فقط. التعديل للمدير."}</p>
          {sections.map((section) => (
            <fieldset key={section} disabled={!data.canEdit || saving}>
              <legend>{section}</legend>
              {data.definitions.filter((item) => item.section === section).map((item) => (
                <div key={item.key} className="attendance-setting">
                  <label>
                    <span>{item.label}</span>
                    <input type="checkbox" role="switch" checked={values[item.key]?.on ?? item.default} onChange={(event) => change(item.key, { on: event.target.checked })} />
                  </label>
                  {item.valueKind && values[item.key]?.on ? (
                    <label className="attendance-setting-value">
                      <span>{item.valueLabel}</span>
                      {item.valueKind === "date"
                        ? <DateInput value={values[item.key].value ?? ""} onChange={(event) => change(item.key, { value: event.target.value })} />
                        : <input type="number" inputMode="numeric" min={1} value={values[item.key].value ?? ""} onChange={(event) => change(item.key, { value: event.target.value })} />}
                    </label>
                  ) : null}
                </div>
              ))}
            </fieldset>
          ))}
        </>
      ) : null}
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {info ? <p className="update-result is-ok" role="status">{info}</p> : null}
      {data?.canEdit ? (
        <div className="attendance-settings-actions">
          <button type="button" className="primary-button" disabled={saving || !changed} onClick={() => void save()}>{saving ? "جاري الحفظ…" : "حفظ"}</button>
          <button type="button" className="ghost-button" disabled={saving || isDefault} onClick={() => { setInfo(""); setValues(defaults); }}>استعادة الإعدادات الافتراضية</button>
        </div>
      ) : null}
    </section>
  );
}
