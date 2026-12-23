import { X } from "lucide-react";
import { useId } from "react";
import type { SettingDefinition, SettingValue } from "../api/attendance";
import { hoursText } from "../attendance/attendanceRules";
import { shortDate } from "../dateFormat";
import { DateInput } from "./DateInput";

/** ترتيب العرض من السبت، والرقم كما على الخادم (الأحد 0). */
const WEEK = [6, 0, 1, 2, 3, 4, 5];
const DAYS = ["الأحد", "الاثنين", "الثلاثاء", "الأربعاء", "الخميس", "الجمعة", "السبت"];
const NEW_SPAN = "08:00-16:00";

const list = (value: string) => value.split(",").filter(Boolean);

/** القيمة نصاً لملخص التغييرات. */
export function settingText(item: SettingDefinition, value: SettingValue): string {
  if (!value.on) return "غير مفعّل";
  const text = value.value ?? "";
  switch (item.valueKind) {
    case null: return "مفعّل";
    case "hours": return Number(text) > 0 ? hoursText(Math.round(Number(text) * 60)) : "—";
    case "time": return text.replace("-", " – ");
    case "week": return `${list(text).filter((day) => day !== "off").length} أيام عمل`;
    case "days": return WEEK.filter((day) => list(text).includes(String(day))).map((day) => DAYS[day]).join("، ") || "—";
    case "dates": return list(text).map(shortDate).join("، ") || "لا يوجد";
    case "date": return text ? shortDate(text) : "بلا تاريخ";
    default: return text;
  }
}

function Span({ label, value, onChange }: { label: string; value: string; onChange: (value: string) => void }) {
  const [from = "", to = ""] = value.split("-");
  return (
    <div className="attendance-span">
      <input type="time" aria-label={`${label}: البداية`} value={from} onChange={(event) => onChange(`${event.target.value}-${to}`)} />
      <span>إلى</span>
      <input type="time" aria-label={`${label}: النهاية`} value={to} onChange={(event) => onChange(`${from}-${event.target.value}`)} />
    </div>
  );
}

/** خانة قيمة الإعداد حسب نوعها. */
export function AttendanceSettingInput({ item, value, onChange }: { item: SettingDefinition; value: string; onChange: (value: string) => void }) {
  const id = useId();
  const label = item.valueLabel ?? item.label;
  if (item.valueKind === "week") {
    const days = value.split(",");
    const set = (day: number, next: string) => onChange(DAYS.map((_, index) => (index === day ? next : days[index] ?? "off")).join(","));
    return (
      <div className="attendance-week">
        {WEEK.map((day) => {
          const works = !!days[day] && days[day] !== "off";
          return (
            <div key={day}>
              <label><input type="checkbox" checked={works} onChange={(event) => set(day, event.target.checked ? days.find((entry) => entry !== "off") ?? NEW_SPAN : "off")} />{DAYS[day]}</label>
              {works ? <Span label={DAYS[day]} value={days[day]} onChange={(next) => set(day, next)} /> : <span className="attendance-hint">عطلة</span>}
            </div>
          );
        })}
      </div>
    );
  }
  if (item.valueKind === "days") {
    const chosen = list(value);
    return (
      <div className="attendance-chips" role="group" aria-label={label}>
        {WEEK.map((day) => {
          const on = chosen.includes(String(day));
          return <button key={day} type="button" aria-pressed={on} onClick={() => onChange((on ? chosen.filter((entry) => entry !== String(day)) : [...chosen, String(day)]).sort().join(","))}>{DAYS[day]}</button>;
        })}
      </div>
    );
  }
  if (item.valueKind === "dates") {
    const chosen = list(value);
    return (
      <div className="attendance-chips">
        <label className="attendance-setting-value" htmlFor={id}><span>أضف يوم عطلة</span>
          <DateInput id={id} value="" onChange={(event) => event.target.value && onChange([...new Set([...chosen, event.target.value])].sort().join(","))} />
        </label>
        {chosen.map((day) => <button key={day} type="button" aria-label={`حذف ${shortDate(day)}`} onClick={() => onChange(chosen.filter((entry) => entry !== day).join(","))}>{shortDate(day)}/{day.slice(0, 4)}<X aria-hidden="true" /></button>)}
      </div>
    );
  }
  if (item.valueKind === "time") return <div className="attendance-setting-value"><span>{label}</span><Span label={label} value={value} onChange={onChange} /></div>;
  return (
    <label className="attendance-setting-value">
      <span>{label}</span>
      {item.valueKind === "date"
        ? <DateInput value={value} onChange={(event) => onChange(event.target.value)} />
        : <input type="number" inputMode={item.valueKind === "hours" ? "decimal" : "numeric"} min={item.valueKind === "hours" ? 0.5 : item.min} max={item.max} step={item.valueKind === "hours" ? 0.5 : 1} value={value} onChange={(event) => onChange(event.target.value)} />}
    </label>
  );
}
