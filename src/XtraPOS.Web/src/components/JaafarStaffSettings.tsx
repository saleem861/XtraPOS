import { useEffect, useState, type FormEvent } from "react";
import type { JaafarGrant, JaafarStaffList, JaafarStaffMember, jaafarApi } from "../api/jaafar";
import { displayIsoDate } from "../dateFormat";
import { DateInput } from "./DateInput";
import { WaitingText } from "./Waiting";

const stateText: Record<JaafarStaffMember["state"], string> = {
  active: "شغّال",
  waiting: "لم يبدأ بعد",
  expired: "انتهت المدة",
  spent: "خلص الرصيد",
  off: "مطفي",
};

/** بعد شهر من اليوم (yyyy-mm-dd)، وآخر يوم في الشهر إن لم يكن فيه هذا اليوم. */
export function monthLater(day: string): string {
  const [year, month, date] = day.split("-").map(Number);
  const last = new Date(Date.UTC(year, month + 1, 0)).getUTCDate();
  return new Date(Date.UTC(year, month, Math.min(date, last))).toISOString().slice(0, 10);
}

/** ما يبدأ به موظف جديد؛ ومن كان له إعداد سابق وانتهت مدته تبدأ من اليوم. */
function startGrant(member: JaafarStaffMember, today: string): JaafarGrant {
  const over = member.startsOn === null || (member.endsOn !== null && member.endsOn < today);
  return {
    enabled: true,
    limitUsd: member.limitUsd ?? 5,
    startsOn: over ? today : member.startsOn!,
    endsOn: over ? monthLater(today) : member.endsOn,
    canCommand: member.canCommand,
    fullData: member.fullData,
  };
}

function summary(member: JaafarStaffMember): string {
  const period = member.endsOn ? `لغاية ${displayIsoDate(member.endsOn)}` : "مدة مفتوحة";
  return `صرف $${member.spentUsd.toFixed(2)} من $${member.limitUsd ?? 0} · ${period} · ${member.canCommand ? "سؤال وأوامر" : "سؤال فقط"}${member.fullData ? " · كل البيانات" : ""}`;
}

/** «الموظفين المسموح لهم»: الكل مطفي حتى يختاره المدير، ولكل موظف رصيد شهري ومدة وصلاحية. */
export function JaafarStaffSettings({ api, capUsd }: { api: ReturnType<typeof jaafarApi>; capUsd: number }) {
  const [list, setList] = useState<JaafarStaffList | null>(null);
  const [editing, setEditing] = useState<string | null>(null);
  const [error, setError] = useState("");

  useEffect(() => {
    let active = true;
    api.staff().then((value) => { if (active) setList(value); }).catch((caught) => { if (active) setError((caught as Error).message); });
    return () => { active = false; };
  }, [api]);

  const allowed = list?.staff.filter((member) => member.enabled) ?? [];
  const others = list?.staff.filter((member) => !member.enabled) ?? [];
  const added = others.find((member) => member.userId === editing);
  const total = allowed.reduce((sum, member) => sum + (member.limitUsd ?? 0), 0);

  const editor = (member: JaafarStaffMember) => (
    <StaffEditor
      key={member.userId}
      member={member}
      today={list!.today}
      onSave={async (grant) => { setList(await api.saveStaff(member.userId, grant)); setEditing(null); }}
      onClose={() => setEditing(null)}
    />
  );

  return (
    <>
      <h2>الموظفين المسموح لهم</h2>
      <p className="jaafar-hint">الموظف يسأل عن فرعه ومهامه فقط، بدون تكلفة وأرباح ورواتب. والمشرف يشوف كمان مهمات موظفي فروعه. ومن تفتح له «كل البيانات» يجاوبه جعفر مثل ما بجاوبك. وأي تعديل يطلبه يستنى موافقتك.</p>
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {list === null && !error ? <WaitingText className="jaafar-hint">جاري القراءة…</WaitingText> : null}
      {list ? (
        <>
          <ul className="jaafar-list">
            {allowed.map((member) => (
              <li key={member.userId} className="jaafar-staff">
                <button type="button" className="jaafar-staff-row" aria-expanded={editing === member.userId} onClick={() => setEditing(editing === member.userId ? null : member.userId)}>
                  <strong>{member.name}</strong>
                  <span className={`jaafar-staff-state is-${member.state}`}>{stateText[member.state]}</span>
                  <small>{member.branches}</small>
                  <small>{summary(member)}</small>
                </button>
                {editing === member.userId ? editor(member) : null}
              </li>
            ))}
            {allowed.length === 0 ? <li className="jaafar-empty">لا أحد حتى الآن.</li> : null}
          </ul>
          {allowed.length > 0 ? <p className="jaafar-hint">مجموع أرصدتهم ${total} بالشهر، والكل يبقى تحت سقفك ${capUsd}.</p> : null}
          {others.length > 0 ? (
            <label className="field">
              <span>أضف موظفاً</span>
              <select value={added?.userId ?? ""} onChange={(event) => setEditing(event.target.value || null)}>
                <option value="">اختر الموظف</option>
                {others.map((member) => <option key={member.userId} value={member.userId}>{member.branches ? `${member.name} (${member.branches})` : member.name}</option>)}
              </select>
            </label>
          ) : null}
          {added ? <div className="jaafar-staff">{editor(added)}</div> : null}
        </>
      ) : null}
    </>
  );
}

function StaffEditor({ member, today, onSave, onClose }: { member: JaafarStaffMember; today: string; onSave: (grant: JaafarGrant) => Promise<void>; onClose: () => void }) {
  const [grant, setGrant] = useState<JaafarGrant>(() => startGrant(member, today));
  const [limit, setLimit] = useState(String(grant.limitUsd));
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState("");
  const change = (part: Partial<JaafarGrant>) => setGrant((current) => ({ ...current, ...part }));

  async function save(next: JaafarGrant) {
    setSaving(true);
    setError("");
    try {
      await onSave(next);
    } catch (caught) {
      setError((caught as Error).message);
      setSaving(false);
    }
  }

  /** الإيقاف يبقي الإعداد كما كان محفوظاً، لا ما كُتب في الخانات. */
  const stop = () => void save({ enabled: false, limitUsd: member.limitUsd ?? 5, startsOn: member.startsOn ?? today, endsOn: member.endsOn, canCommand: member.canCommand, fullData: member.fullData });

  return (
    <form className="jaafar-staff-editor" aria-label={`إعداد جعفر لـ${member.name}`} onSubmit={(event: FormEvent) => { event.preventDefault(); void save({ ...grant, limitUsd: Number(limit) }); }}>
      <label className="field">
        <span>الرصيد بالدولار كل شهر</span>
        <input type="number" inputMode="decimal" min={0.5} step="any" required value={limit} onChange={(event) => setLimit(event.target.value)} />
      </label>
      <div className="jaafar-staff-dates">
        <label className="field"><span>من</span><DateInput required value={grant.startsOn} onChange={(event) => change({ startsOn: event.target.value })} /></label>
        <label className="field"><span>لغاية</span><DateInput required={grant.endsOn !== null} disabled={grant.endsOn === null} min={grant.startsOn} value={grant.endsOn ?? ""} onChange={(event) => change({ endsOn: event.target.value })} /></label>
      </div>
      <label className="jaafar-check">
        <input type="checkbox" checked={grant.endsOn === null} onChange={(event) => change({ endsOn: event.target.checked ? null : monthLater(grant.startsOn > today ? grant.startsOn : today) })} />
        <span>مدة مفتوحة، بلا نهاية</span>
      </label>
      <label className="jaafar-check">
        <input type="checkbox" checked={grant.canCommand} onChange={(event) => change({ canCommand: event.target.checked })} />
        <span>يقدر يطلب تعديلات (تستنى موافقتك)</span>
      </label>
      <label className="jaafar-check">
        <input type="checkbox" checked={grant.fullData} onChange={(event) => change({ fullData: event.target.checked })} />
        <span>يشوف كل البيانات: كل الفروع والموظفين ودوامهم، والتكلفة والأرباح والرواتب</span>
      </label>
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      <div className="jaafar-card-actions">
        <button type="submit" className="primary-button" disabled={saving}>{saving ? "لحظة…" : member.enabled ? "حفظ" : "تفعيل"}</button>
        {member.enabled
          ? <button type="button" className="ghost-button" disabled={saving} onClick={stop}>إيقاف</button>
          : <button type="button" className="ghost-button" disabled={saving} onClick={onClose}>إلغاء</button>}
      </div>
    </form>
  );
}
