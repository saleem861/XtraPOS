import { useEffect, useMemo, useState } from "react";
import {
  createMembershipRoutingClient,
  describeRule,
  newRoutingRule,
  routingKinds,
  routingProblem,
  type RoutingCondition,
  type RoutingKind,
  type RoutingRule,
} from "../api/membershipRouting";
import type { DeviceSession } from "../types/setup";
import { formatDateTime } from "../dateFormat";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import "./membershipRouting.css";

type Draft = RoutingRule & { values: Record<RoutingKind, string> };

function toDraft(rule: RoutingRule): Draft {
  const values = Object.fromEntries(routingKinds.map((spec) => [spec.kind, ""])) as Record<RoutingKind, string>;
  for (const condition of rule.conditions) values[condition.kind] = String(condition.value);
  return { ...rule, values };
}

function fromDraft(draft: Draft): RoutingRule {
  const conditions: RoutingCondition[] = draft.conditions.map((condition) => ({ ...condition, value: Number(draft.values[condition.kind]) }));
  return { name: draft.name, enabled: draft.enabled, membership: draft.membership, mode: draft.mode, windowDays: Number(draft.windowDays), conditions };
}

/**
 * «توجيه التحقق»: المدير يختار متى يُطلب من البائع التحقق من عضوية الزبون أو إضافتها.
 * كل قاعدة: لمن (لهم عضوية / ليست لهم / الكل)، وخصائص مشتريات الزبون (ضرورية، أو يكفي أن تنطبق واحدة)،
 * وإجباري أو اختياري. الحفظ يضيف صفاً جديداً ويُرحَّل إلى المركز ليصل إلى كل الفروع.
 */
export function MembershipRoutingSettingsScreen({ session, onBack }: { session: DeviceSession; onBack: () => void }) {
  const client = useMemo(() => createMembershipRoutingClient(session), [session]);
  const [loaded, setLoaded] = useState(false);
  const [canManage, setCanManage] = useState(false);
  const [maxRules, setMaxRules] = useState(5);
  const [drafts, setDrafts] = useState<Draft[]>([]);
  const [updated, setUpdated] = useState<{ at: string | null; by: string | null; isDefault: boolean }>({ at: null, by: null, isDefault: true });
  const [pending, setPending] = useState(false);
  const [error, setError] = useState("");
  const [message, setMessage] = useState("");

  useEffect(() => {
    let stop = false;
    void client.rules()
      .then((result) => {
        if (stop) return;
        setCanManage(result.canManage);
        setMaxRules(result.maxRules || 5);
        setDrafts(result.rules.map(toDraft));
        setUpdated({ at: result.updatedAt, by: result.updatedByName, isDefault: result.isDefault });
        setLoaded(true);
      })
      .catch((caught: unknown) => { if (!stop) setError(caught instanceof Error ? caught.message : "تعذر قراءة القواعد."); });
    return () => { stop = true; };
  }, [client]);

  const rules = drafts.map(fromDraft);
  const problem = routingProblem(rules, maxRules);
  const locked = !canManage || pending;

  function change(index: number, patch: Partial<Draft>) {
    setMessage("");
    setDrafts((current) => current.map((draft, at) => (at === index ? { ...draft, ...patch } : draft)));
  }

  function toggleCondition(index: number, kind: RoutingKind, on: boolean) {
    const draft = drafts[index];
    const conditions = on
      ? [...draft.conditions, { kind, value: Number(draft.values[kind]) || 0, must: true }]
      : draft.conditions.filter((condition) => condition.kind !== kind);
    change(index, { conditions });
  }

  function setMust(index: number, kind: RoutingKind, must: boolean) {
    change(index, { conditions: drafts[index].conditions.map((condition) => (condition.kind === kind ? { ...condition, must } : condition)) });
  }

  async function save() {
    if (problem) {
      setError(problem);
      return;
    }
    setPending(true);
    setError("");
    setMessage("");
    try {
      const result = await client.save(rules);
      setMessage(result.message);
      const fresh = await client.rules();
      setDrafts(fresh.rules.map(toDraft));
      setUpdated({ at: fresh.updatedAt, by: fresh.updatedByName, isDefault: fresh.isDefault });
    } catch (caught) {
      setError(caught instanceof Error ? caught.message : "تعذر حفظ القواعد.");
    } finally {
      setPending(false);
    }
  }

  return (
    <section className="card settings-screen routing-settings" style={{ position: "relative" }}>
      <ScreenHeader title="توجيه التحقق" onBack={onBack} />
      {!loaded && !error ? <Waiting label="جاري قراءة القواعد…" /> : null}
      {loaded ? (
        <form className="routing-form" onSubmit={(event) => { event.preventDefault(); void save(); }}>
          <p className="routing-hint">
            حين يُدخل البائع رقم زبون تنطبق عليه قاعدة، تظهر له شاشة: <b>يجب التحقق</b> من عضوية الزبون إن كانت له عضوية، أو <b>يجب إضافة عضوية</b> إن لم تكن.
            الخاصية <b>الضرورية</b> يجب أن تنطبق، والخصائص <b>غير الضرورية</b> يكفي أن تنطبق واحدة منها. قاعدة بلا خصائص تنطبق على كل من تختارهم.
          </p>
          <p className="routing-hint">
            في التحقق <b>الإجباري</b> لا يتم البيع قبل التحقق، فإن رفض الزبون يضغط البائع «الزبون رفض» فينزل التسعير درجة دون إبلاغ الزبون
            (مستهلك كبير ← ذهبي ← فضي ← برونزي ← عادي، وتنزل نسبة خصم الوزن كذلك). في <b>الاختياري</b> يستطيع البائع التخطي.
          </p>
          {updated.isDefault ? <p className="routing-hint">لا قواعد محفوظة بعد؛ لا يظهر أي طلب تحقق.</p> : (
            <p className="routing-hint">آخر تعديل: {updated.by ?? "—"} {updated.at ? formatDateTime(updated.at) : ""}</p>
          )}
          {drafts.length === 0 ? <p className="routing-empty">لا توجد قواعد. أضف قاعدة لتبدأ.</p> : null}
          {drafts.map((draft, index) => (
            <fieldset key={index} className={`routing-rule${draft.enabled ? "" : " is-off"}`} disabled={locked}>
              <div className="routing-rule-head">
                <input aria-label="اسم القاعدة" className="routing-rule-name" value={draft.name} maxLength={60} onChange={(event) => change(index, { name: event.target.value })} />
                <label className="routing-switch">
                  <input type="checkbox" checked={draft.enabled} onChange={(event) => change(index, { enabled: event.target.checked })} />
                  مفعّلة
                </label>
                <button type="button" className="routing-remove" onClick={() => { setMessage(""); setDrafts((current) => current.filter((_, at) => at !== index)); }}>حذف</button>
              </div>
              <div className="routing-row">
                <span className="routing-label">الزبائن</span>
                <div className="routing-choices" role="radiogroup" aria-label="الزبائن">
                  {([["Any", "الكل"], ["Member", "لهم عضوية (تحقق)"], ["NonMember", "ليست لهم عضوية (إضافة)"]] as const).map(([value, label]) => (
                    <button key={value} type="button" role="radio" aria-checked={draft.membership === value} className={draft.membership === value ? "is-on" : ""} onClick={() => change(index, { membership: value })}>{label}</button>
                  ))}
                </div>
              </div>
              <div className="routing-row">
                <span className="routing-label">نوع التحقق</span>
                <div className="routing-choices" role="radiogroup" aria-label="نوع التحقق">
                  {([["Required", "إجباري"], ["Optional", "اختياري"]] as const).map(([value, label]) => (
                    <button key={value} type="button" role="radio" aria-checked={draft.mode === value} className={draft.mode === value ? "is-on" : ""} onClick={() => change(index, { mode: value })}>{label}</button>
                  ))}
                </div>
              </div>
              <div className="routing-row">
                <label className="routing-label" htmlFor={`routing-window-${index}`}>مدة الاحتساب</label>
                <span className="routing-window">آخر <input id={`routing-window-${index}`} type="number" min={7} max={730} value={draft.windowDays} onChange={(event) => change(index, { windowDays: Number(event.target.value) })} /> يوماً</span>
              </div>
              <table className="routing-conditions">
                <thead><tr><th>الخاصية</th><th>القيمة</th><th>الأهمية</th></tr></thead>
                <tbody>
                  {routingKinds.map((spec) => {
                    const condition = draft.conditions.find((item) => item.kind === spec.kind);
                    return (
                      <tr key={spec.kind} className={condition ? "is-on" : ""}>
                        <td>
                          <label><input type="checkbox" checked={Boolean(condition)} onChange={(event) => toggleCondition(index, spec.kind, event.target.checked)} /> {spec.label}</label>
                        </td>
                        <td>
                          <input type="number" min={0} step={spec.whole ? 1 : 0.01} inputMode="decimal" aria-label={spec.label} disabled={!condition} value={draft.values[spec.kind]}
                            onChange={(event) => change(index, { values: { ...draft.values, [spec.kind]: event.target.value } })} />
                          <small>{spec.unit}</small>
                        </td>
                        <td>
                          <select aria-label={`أهمية ${spec.label}`} disabled={!condition} value={condition?.must === false ? "any" : "must"} onChange={(event) => setMust(index, spec.kind, event.target.value === "must")}>
                            <option value="must">ضرورية</option>
                            <option value="any">غير ضرورية (يكفي واحدة)</option>
                          </select>
                        </td>
                      </tr>
                    );
                  })}
                </tbody>
              </table>
              <p className="routing-summary">{describeRule(fromDraft(draft))}</p>
            </fieldset>
          ))}
          {canManage ? (
            <div className="routing-actions">
              <button type="button" className="ghost-button" disabled={pending || drafts.length >= maxRules} onClick={() => { setMessage(""); setDrafts((current) => [...current, toDraft(newRoutingRule(current.length))]); }}>إضافة قاعدة</button>
              <button className="primary-button" type="submit" disabled={pending || Boolean(problem)}>حفظ القواعد</button>
            </div>
          ) : <p className="routing-hint">تعديل القواعد لمن يدير الزبائن.</p>}
          {canManage && problem ? <p className="form-error">{problem}</p> : null}
          {error ? <p className="form-error">{error}</p> : null}
          {message ? <p className="update-result is-ok" role="status">{message}</p> : null}
        </form>
      ) : null}
      {error && !loaded ? <p className="form-error">{error}</p> : null}
      {pending ? <Waiting variant="overlay" label="جاري الحفظ…" /> : null}
    </section>
  );
}
