import { X } from "lucide-react";
import { useEffect, useId, useState } from "react";
import { currentPosition, type GeoPoint } from "../api/branchLocations";
import type { AttendanceClient, AttendanceSettings, SettingDefinition, SettingValue } from "../api/attendance";
import { hoursText } from "../attendance/attendanceRules";
import { shortDate } from "../dateFormat";
import { Dialog, useSaving } from "./AttendanceDialogs";
import { BranchMap } from "./BranchMap";
import { DateInput } from "./DateInput";

/** ترتيب العرض من السبت، والرقم كما على الخادم (الأحد 0). */
const WEEK = [6, 0, 1, 2, 3, 4, 5];
const DAYS = ["الأحد", "الاثنين", "الثلاثاء", "الأربعاء", "الخميس", "الجمعة", "السبت"];
const NEW_SPAN = "08:00-16:00";

const list = (value: string) => value.split(",").filter(Boolean);

const named = (value: string, rows: { id: string; name: string }[] = []) => list(value).map((id) => rows.find((row) => row.id === id)?.name ?? "غير معروف");

/** القيمة نصاً لملخص التغييرات. */
export function settingText(item: SettingDefinition, value: SettingValue, data?: AttendanceSettings): string {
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
    case "branch": return data?.branches.find((branch) => branch.id === text)?.name ?? "—";
    case "employees": return named(text, data?.employees).join("، ") || "—";
    case "devices": return named(text, data?.devices).join("، ") || "—";
    case "ips": return list(text).join("، ") || "—";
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
export function AttendanceSettingInput({ item, value, data, client, onChange }: { item: SettingDefinition; value: string; data: AttendanceSettings; client: AttendanceClient; onChange: (value: string) => void }) {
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
  if (item.valueKind === "employees" || item.valueKind === "devices") {
    return <Picker label={label} value={value} rows={item.valueKind === "employees" ? data.employees : data.devices ?? []} onChange={onChange} />;
  }
  if (item.valueKind === "ips") return <Addresses label={label} value={value} client={client} onChange={onChange} />;
  if (item.valueKind === "branch") {
    return (
      <label className="attendance-setting-value"><span>{label}</span>
        <select value={value} onChange={(event) => onChange(event.target.value)}>
          <option value="">اختر الفرع</option>
          {data.branches.map((branch) => <option key={branch.id} value={branch.id}>{branch.name}</option>)}
        </select>
      </label>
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

const without = (value: string, entry: string) => list(value).filter((known) => known !== entry).join(",");

function Chosen({ value, name, onChange }: { value: string; name: (entry: string) => string; onChange: (value: string) => void }) {
  return <>{list(value).map((entry) => <button key={entry} type="button" aria-label={`حذف ${name(entry)}`} onClick={() => onChange(without(value, entry))}>{name(entry)}<X aria-hidden="true" /></button>)}</>;
}

/** اختيار عدة موظفين أو أجهزة. */
function Picker({ label, value, rows, onChange }: { label: string; value: string; rows: { id: string; name: string }[]; onChange: (value: string) => void }) {
  const chosen = list(value);
  return (
    <div className="attendance-chips">
      <label className="attendance-setting-value"><span>{label}</span>
        <select value="" onChange={(event) => event.target.value && onChange([...chosen, event.target.value].join(","))}>
          <option value="">أضف…</option>
          {rows.filter((row) => !chosen.includes(row.id)).map((row) => <option key={row.id} value={row.id}>{row.name}</option>)}
        </select>
      </label>
      <Chosen value={value} name={(entry) => rows.find((row) => row.id === entry)?.name ?? "غير معروف"} onChange={onChange} />
    </div>
  );
}

function Addresses({ label, value, client, onChange }: { label: string; value: string; client: AttendanceClient; onChange: (value: string) => void }) {
  const [text, setText] = useState("");
  const [error, setError] = useState("");
  const add = (address: string) => { if (address.trim()) onChange([...new Set([...list(value), address.trim()])].join(",")); };
  return (
    <div className="attendance-chips">
      <label className="attendance-setting-value"><span>{label}</span>
        <input value={text} dir="ltr" placeholder="203.0.113.7" onChange={(event) => setText(event.target.value)} />
      </label>
      <button type="button" disabled={!text.trim()} onClick={() => { add(text); setText(""); }}>إضافة العنوان</button>
      <button type="button" onClick={() => { setError(""); client.network().then(({ address }) => (address ? add(address) : setError("تعذر معرفة عنوان شبكتك.")), () => setError("تعذر معرفة عنوان شبكتك.")); }}>إضافة شبكتي الحالية</button>
      <Chosen value={value} name={(entry) => entry} onChange={onChange} />
      {error ? <p className="form-error" role="alert">{error}</p> : null}
    </div>
  );
}

type Place = AttendanceSettings["branches"][number];

/** لا موقع محفوظاً ولا موقع للجهاز: تبدأ الخريطة من الضفة الغربية مصغرة. */
const FAR_START = { point: { latitude: 32.0, longitude: 35.2 }, zoom: 9 };

const placeOf = (branch?: Place): GeoPoint | null => (branch?.latitude != null && branch.longitude != null ? { latitude: branch.latitude, longitude: branch.longitude } : null);

/** اختيار موقع الفرع على الخريطة دون الحاجة إلى الوقوف فيه. لا يُحفظ قبل أن يحرّك المسؤول الدبوس. */
function PlaceDialog({ branch, branches, client, range, onClose, onSaved }: { branch: Place; branches: Place[]; client: AttendanceClient; range?: number; onClose: () => void; onSaved: (point: GeoPoint) => void }) {
  const saved = placeOf(branch);
  const [near] = useState(() => branches.find((other) => placeOf(other)));
  const [start, setStart] = useState(() => { const point = saved ?? placeOf(near); return point && { point, zoom: saved ? 18 : 16 }; });
  const [picked, setPicked] = useState<GeoPoint | null>(null);
  const [locating, setLocating] = useState(false);
  const [missing, setMissing] = useState(false);
  const { saving, error, run } = useSaving();

  useEffect(() => {
    if (start) return;
    let active = true;
    void currentPosition(8000).then((here) => { if (active) setStart(here ? { point: here, zoom: 17 } : FAR_START); });
    return () => { active = false; };
  }, [start]);

  async function here() {
    setLocating(true);
    setMissing(false);
    const place = await currentPosition();
    setLocating(false);
    if (place) setPicked(place);
    else setMissing(true);
  }

  return (
    <Dialog title={`موقع ${branch.name}`} onCancel={onClose}>
      <p className="attendance-hint">اسحب الخريطة حتى يقف الدبوس على الفرع، أو انقر على مكانه.{!saved && near ? ` تبدأ الخريطة من ${near.name}.` : ""}</p>
      {start ? <BranchMap point={picked ?? start.point} startZoom={start.zoom} saved={!!saved && !picked} range={range} onPick={setPicked} /> : <p className="attendance-hint" role="status">جاري فتح الخريطة…</p>}
      {range ? <p className="attendance-hint attendance-map-range">الدائرة هي نطاق الفرع: {range} متر.</p> : null}
      {missing ? <p className="form-error" role="alert">تعذر تحديد موقعك. حرّك الخريطة بيدك.</p> : null}
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      <div className="attendance-dialog-actions">
        <button type="button" className="primary-button" disabled={!picked || saving || locating} onClick={() => { if (picked) void run(async () => { await client.setLocation(branch.id, picked.latitude, picked.longitude); onSaved(picked); }); }}>{saving ? "جاري الحفظ…" : "تثبيت الموقع"}</button>
        <button type="button" className="ghost-button" disabled={saving || locating} onClick={() => void here()}>{locating ? "جاري التحديد…" : "مكاني الآن"}</button>
        <button type="button" className="ghost-button" disabled={saving} onClick={onClose}>إلغاء</button>
      </div>
    </Dialog>
  );
}

/** موقع كل فرع: بلا موقع محفوظ لا يُحكم على أحد بأنه خارج الفرع. */
export function BranchPlaces({ data, client, range, onSaved }: { data: AttendanceSettings; client: AttendanceClient; range?: number; onSaved: (branchId: string, point: GeoPoint) => void }) {
  const [busy, setBusy] = useState("");
  const [mapped, setMapped] = useState<Place | null>(null);
  const [note, setNote] = useState<{ text: string; ok: boolean } | null>(null);
  async function save(branch: { id: string; name: string }) {
    setBusy(branch.id);
    setNote(null);
    try {
      const place = await currentPosition();
      if (!place) throw new Error("تعذر تحديد موقعك. اسمح للتطبيق بالموقع ثم أعد المحاولة.");
      if ((place.accuracy ?? 0) > 150) throw new Error("موقع هذا الجهاز غير دقيق. ثبّت الموقع من هاتف داخل الفرع.");
      await client.setLocation(branch.id, place.latitude, place.longitude);
      onSaved(branch.id, place);
      setNote({ text: `ثُبّت موقع ${branch.name}.`, ok: true });
    } catch (failure) {
      setNote({ text: failure instanceof Error ? failure.message : "تعذر حفظ الموقع.", ok: false });
    } finally {
      setBusy("");
    }
  }
  return (
    <div className="attendance-places">
      <p className="attendance-hint">ثبّت موقع الفرع وأنت داخله، أو اختره على الخريطة. الفرع بلا موقع لا يُمنع التسجيل فيه.</p>
      {data.branches.map((branch) => (
        <div key={branch.id}><span>{branch.name}<small>{branch.hasLocation ? "موقعه محفوظ" : "بلا موقع"}</small></span>
          <div className="attendance-place-actions">
            <button type="button" className="ghost-button" disabled={!!busy} aria-label={`موقع ${branch.name} على الخريطة`} onClick={() => { setNote(null); setMapped(branch); }}>على الخريطة</button>
            <button type="button" className="ghost-button" disabled={!!busy} onClick={() => void save(branch)}>{busy === branch.id ? "جاري التحديد…" : branch.hasLocation ? "تغيير إلى مكاني الآن" : "تثبيت مكاني الآن"}</button>
          </div>
        </div>
      ))}
      {note ? <p className={note.ok ? "update-result is-ok" : "form-error"} role={note.ok ? "status" : "alert"}>{note.text}</p> : null}
      {mapped ? (
        <PlaceDialog branch={mapped} branches={data.branches} client={client} range={range} onClose={() => setMapped(null)}
          onSaved={(point) => { onSaved(mapped.id, point); setMapped(null); setNote({ text: `ثُبّت موقع ${mapped.name}.`, ok: true }); }} />
      ) : null}
    </div>
  );
}
