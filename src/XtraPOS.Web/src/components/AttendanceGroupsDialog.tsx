import { useState } from "react";
import type { AttendanceClient, AttendanceGroup, AttendanceSettings } from "../api/attendance";
import { Dialog, useSaving } from "./AttendanceDialogs";

type Draft = Omit<AttendanceGroup, "id" | "custom"> & { id?: string };

/** مجموعات الموظفين (مناوبة أو قسم): لكل مجموعة إعداداتها وأوقاتها. */
export function AttendanceGroupsDialog({ data, client, onClose, onChanged, onSettings }: {
  data: AttendanceSettings;
  client: AttendanceClient;
  onClose: () => void;
  onChanged: (next: AttendanceSettings) => void;
  onSettings: (id: string) => void;
}) {
  const [draft, setDraft] = useState<Draft | null>(null);
  const [removing, setRemoving] = useState(false);
  const { saving, error, setError, run } = useSaving();
  const edit = (next: Draft | null) => { setError(""); setRemoving(false); setDraft(next); };

  if (!draft) {
    return (
      <Dialog title="مجموعات الموظفين" onCancel={onClose}>
        {data.groups.length ? (
          <ul className="attendance-groups">
            {data.groups.map((group) => (
              <li key={group.id}>
                <div><strong>{group.name}</strong><small>عدد الموظفين {group.members.length}</small></div>
                <button type="button" className="cash-errors-row-action" onClick={() => edit(group)}>تعديل</button>
                <button type="button" className="cash-errors-row-action" onClick={() => onSettings(group.id)}>إعداداتها</button>
              </li>
            ))}
          </ul>
        ) : <p className="attendance-hint">المجموعة تفيد عندما يعمل بعض الموظفين بأوقات مختلفة، مثل مناوبة صباحية ومسائية.</p>}
        <div className="attendance-dialog-actions">
          <button type="button" className="primary-button" onClick={() => edit({ name: "", priority: data.groups.length + 1, members: [] })}>مجموعة جديدة</button>
          <button type="button" className="ghost-button" onClick={onClose}>إغلاق</button>
        </div>
      </Dialog>
    );
  }

  const toggle = (id: string) => setDraft({ ...draft, members: draft.members.includes(id) ? draft.members.filter((entry) => entry !== id) : [...draft.members, id] });
  return (
    <Dialog title={draft.id ? "تعديل المجموعة" : "مجموعة جديدة"} onCancel={() => edit(null)}>
      <form onSubmit={(event) => {
        event.preventDefault();
        if (!draft.name.trim()) { setError("اكتب اسم المجموعة."); return; }
        void run(async () => { onChanged(await client.saveGroup({ id: draft.id, name: draft.name.trim(), priority: draft.priority, members: draft.members })); edit(null); });
      }}>
        <div className="attendance-fields">
          <label className="is-wide">الاسم<input value={draft.name} maxLength={100} onChange={(event) => setDraft({ ...draft, name: event.target.value })} /></label>
          {data.groups.length > (draft.id ? 1 : 0) ? <label className="is-wide">الأولوية (الأصغر يغلب إذا كان الموظف في مجموعتين)<input type="number" inputMode="numeric" min={1} max={99} value={draft.priority} onChange={(event) => setDraft({ ...draft, priority: Math.max(1, Math.min(99, Number(event.target.value) || 1)) })} /></label> : null}
        </div>
        <fieldset className="attendance-options attendance-members">
          <legend>الموظفون</legend>
          {data.employees.map((employee) => (
            <label key={employee.id} className={draft.members.includes(employee.id) ? "is-selected" : undefined}>
              <input type="checkbox" checked={draft.members.includes(employee.id)} onChange={() => toggle(employee.id)} />{employee.name}
            </label>
          ))}
        </fieldset>
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        {removing ? <p className="attendance-hint">يعود موظفوها إلى إعدادات فرعهم من اليوم. النتائج السابقة لا تتغير.</p> : null}
        <div className="attendance-dialog-actions">
          <button type="submit" className="primary-button" disabled={saving}>{saving ? "جاري الحفظ…" : "حفظ"}</button>
          {draft.id ? (
            <button type="button" className="ghost-button is-danger" disabled={saving} onClick={() => {
              if (!removing) { setRemoving(true); return; }
              void run(async () => { onChanged(await client.removeGroup(draft.id!)); edit(null); });
            }}>{removing ? "تأكيد الحذف" : "حذف المجموعة"}</button>
          ) : null}
          <button type="button" className="ghost-button" onClick={() => edit(null)}>رجوع</button>
        </div>
      </form>
    </Dialog>
  );
}
