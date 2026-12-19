import { useEffect, useMemo, useState } from "react";
import {
  createMembershipRoutingClient,
  customerTypeLabel,
  describeRule,
  endOfNextMonth,
  explainRule,
  localDay,
  periodState,
  newRoutingRule,
  routingKinds,
  routingProblem,
  type RoutingCondition,
  type RoutingPreview,
  type RoutingKind,
  type RoutingRule,
} from "../api/membershipRouting";
import type { DeviceSession } from "../types/setup";
import { createCustomerClient } from "../api/customers";
import { formatDateTime } from "../dateFormat";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import "./membershipRouting.css";

type Draft = RoutingRule & { values: Record<string, string>; pickedTypes: string[] };
type PriceType = { priceCode: string; priceName: string };

function toDraft(rule: RoutingRule): Draft {
  const values: Record<string, string> = Object.fromEntries(routingKinds.map((spec) => [spec.kind, ""]));
  let pickedTypes: string[] = [];
  for (const condition of rule.conditions) {
    if (condition.kind === "CustomerType") pickedTypes = condition.types ?? [];
    else values[condition.kind] = String(condition.value);
  }
  return { ...rule, activeFrom: rule.activeFrom ?? null, activeTo: rule.activeTo ?? null, values, pickedTypes };
}

function fromDraft(draft: Draft): RoutingRule {
  const conditions: RoutingCondition[] = draft.conditions.map((condition) => (condition.kind === "CustomerType"
    ? { kind: condition.kind, value: 0, must: condition.must, types: draft.pickedTypes }
    : { kind: condition.kind, value: Number(draft.values[condition.kind]), must: condition.must }));
  return {
    name: draft.name, enabled: draft.enabled, membership: draft.membership, mode: draft.mode, windowDays: Number(draft.windowDays), conditions,
    activeFrom: draft.activeFrom || null, activeTo: draft.activeTo || null,
  };
}

const periodText = { open: "مفتوحة دائماً", active: "فعّالة الآن", upcoming: "لم تبدأ بعد", ended: "انتهت" } as const;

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
  const [priceTypes, setPriceTypes] = useState<PriceType[]>([]);
  const [excluded, setExcluded] = useState<string[]>([]);
  const [allMembers, setAllMembers] = useState(true);
  // قرار المالك 19 ديسمبر 2026: الشاشة بطاقتان، «المسار القديم» (القواعد) و«التقيد بالتحقق» (متابعة البيع بالخصم).
  const [section, setSection] = useState<"menu" | "rules" | "strict">("menu");
  const [continueWithDiscount, setContinueWithDiscount] = useState(true);
  const [preview, setPreview] = useState<RoutingPreview | null>(null);
  const [previewing, setPreviewing] = useState(false);
  const [previewError, setPreviewError] = useState("");
  const [filter, setFilter] = useState("");
  const [excludedChanged, setExcludedChanged] = useState(false);
  const typeNames = useMemo(() => Object.fromEntries(priceTypes.map((type) => [type.priceCode, type.priceName])), [priceTypes]);
  const today = localDay();

  useEffect(() => {
    let stop = false;
    void createCustomerClient(session).priceTypes()
      .then((types) => { if (!stop) setPriceTypes(types); })
      .catch(() => undefined);
    return () => { stop = true; };
  }, [session]);

  useEffect(() => {
    let stop = false;
    void client.rules()
      .then((result) => {
        if (stop) return;
        setCanManage(result.canManage);
        setMaxRules(result.maxRules || 5);
        setDrafts(result.rules.map(toDraft));
        setExcluded(result.excluded ?? []);
        setAllMembers(result.allMembers ?? true);
        setContinueWithDiscount(result.continueWithDiscount ?? true);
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
      ? [...draft.conditions, { kind, value: kind === "CustomerType" ? 0 : Number(draft.values[kind]) || 0, must: true }]
      : draft.conditions.filter((condition) => condition.kind !== kind);
    change(index, { conditions });
  }

  function setMust(index: number, kind: RoutingKind, must: boolean) {
    change(index, { conditions: drafts[index].conditions.map((condition) => (condition.kind === kind ? { ...condition, must } : condition)) });
  }

  function toggleType(index: number, code: string) {
    const picked = drafts[index].pickedTypes;
    change(index, { pickedTypes: picked.includes(code) ? picked.filter((item) => item !== code) : [...picked, code] });
  }

  function mustSelect(index: number, kind: RoutingKind, label: string, condition: RoutingCondition | undefined) {
    return (
      <select aria-label={`أهمية ${label}`} disabled={!condition} value={condition?.must === false ? "any" : "must"} onChange={(event) => setMust(index, kind, event.target.value === "must")}>
        <option value="must">ضرورية</option>
        <option value="any">غير ضرورية (يكفي واحدة)</option>
      </select>
    );
  }

  async function showCustomers() {
    if (problem) {
      setPreviewError(problem);
      return;
    }
    setPreviewing(true);
    setPreviewError("");
    try {
      setPreview(await client.preview(rules, excluded, allMembers));
    } catch (caught) {
      setPreviewError(caught instanceof Error ? caught.message : "تعذر استعراض الزبائن.");
    } finally {
      setPreviewing(false);
    }
  }

  function setExcludedFor(customerId: string, on: boolean) {
    setMessage("");
    setExcludedChanged(true);
    setExcluded((current) => (on ? [...current.filter((id) => id !== customerId), customerId] : current.filter((id) => id !== customerId)));
    setPreview((current) => current && ({ ...current, customers: current.customers.map((row) => (row.customerId === customerId ? { ...row, excluded: on } : row)) }));
  }

  const shownCustomers = useMemo(() => {
    const rows = preview?.customers ?? [];
    const text = filter.trim();
    return text ? rows.filter((row) => row.name.includes(text) || (row.customerNumber ?? "").includes(text)) : rows;
  }, [preview, filter]);

  async function save() {
    if (problem) {
      setError(problem);
      return;
    }
    setPending(true);
    setError("");
    setMessage("");
    try {
      const result = await client.save(rules, excluded, allMembers, continueWithDiscount);
      setMessage(result.message);
      setExcludedChanged(false);
      const fresh = await client.rules();
      setDrafts(fresh.rules.map(toDraft));
      setExcluded(fresh.excluded ?? []);
      setAllMembers(fresh.allMembers ?? true);
      setContinueWithDiscount(fresh.continueWithDiscount ?? true);
      setUpdated({ at: fresh.updatedAt, by: fresh.updatedByName, isDefault: fresh.isDefault });
    } catch (caught) {
      setError(caught instanceof Error ? caught.message : "تعذر حفظ القواعد.");
    } finally {
      setPending(false);
    }
  }

  return (
    <section className="card settings-screen routing-settings" style={{ position: "relative" }}>
      <ScreenHeader
        title={section === "rules" ? "توجيه التحقق · المسار القديم" : section === "strict" ? "توجيه التحقق · التقيد بالتحقق" : "توجيه التحقق"}
        onBack={section === "menu" ? onBack : () => { setError(""); setMessage(""); setSection("menu"); }}
      />
      {!loaded && !error ? <Waiting label="جاري قراءة القواعد…" /> : null}
      {loaded && section === "menu" ? (
        <div className="routing-menu">
          <button type="button" className="routing-menu-card" onClick={() => setSection("rules")}>
            <strong>المسار القديم</strong>
            <small>قواعد تطلب من البائع التحقق من عضوية الزبون أو إضافة عضوية له، والمستثنون منها.</small>
          </button>
          <button type="button" className="routing-menu-card" onClick={() => setSection("strict")}>
            <strong>التقيد بالتحقق</strong>
            <small>{continueWithDiscount ? "متابعة البيع بالخصم مفعّلة: الزبون يأخذ خصمه ولو لم يتحقق." : "متابعة البيع بالخصم ملغاة: لا خصم إلا بعد التحقق ببطاقة العضوية."}</small>
          </button>
        </div>
      ) : null}
      {loaded && section === "strict" ? (
        <form className="routing-form" onSubmit={(event) => { event.preventDefault(); void save(); }}>
          <p className="routing-hint">
            حين لا يستطيع الزبون التحقق ببطاقة عضويته (لا إنترنت عنده أو عند الكاشير، أو لم يفعّل بطاقته بعد)، هل يتابع البائع البيع بخصم الزبون؟
          </p>
          <label className={`routing-all-members${continueWithDiscount ? " is-on" : ""}`}>
            <input type="checkbox" checked={continueWithDiscount} disabled={locked} onChange={(event) => { setMessage(""); setContinueWithDiscount(event.target.checked); }} />
            <span>
              <b>متابعة البيع بالخصم</b>
              <small>مفعّل: الزبون المُدخل رقمه يأخذ خصمه ولو لم يتحقق. ملغى: يُباع له بالسعر العادي حتى يتحقق ببطاقته (مسح رمز بطاقته، أو OTP، أو مسحه رمز شاشة الزبون وبصمته).</small>
            </span>
          </label>
          {error ? <p className="routing-error" role="alert">{error}</p> : null}
          {message ? <p className="routing-message" role="status">{message}</p> : null}
          {canManage ? <div className="routing-actions"><button type="submit" className="primary-button" disabled={pending}>{pending ? "جاري الحفظ…" : "حفظ"}</button></div> : null}
        </form>
      ) : null}
      {loaded && section === "rules" ? (
        <form className="routing-form" onSubmit={(event) => { event.preventDefault(); void save(); }}>
          <p className="routing-hint">
            حين يُدخل البائع رقم زبون تنطبق عليه قاعدة، تظهر له شاشة: <b>يجب التحقق</b> من عضوية الزبون إن كانت له عضوية، أو <b>يجب إضافة عضوية</b> إن لم تكن.
            الخاصية <b>الضرورية</b> يجب أن تنطبق، والخصائص <b>غير الضرورية</b> يكفي أن تنطبق واحدة منها. قاعدة بلا خصائص تنطبق على كل من تختارهم. «نوع الزبون» يحصر القاعدة في أنواع تختارها (مثل ذهبي أو محل تجاري)، و«فترة التفعيل» تجعل القاعدة تعمل بين تاريخين فقط.
          </p>
          <p className="routing-hint">
            في التحقق <b>الإجباري</b> لا يتم البيع قبل التحقق، فإن رفض الزبون يضغط البائع «الزبون رفض» فينزل التسعير درجة دون إبلاغ الزبون
            (مستهلك كبير ← ذهبي ← فضي ← برونزي ← عادي، وتنزل نسبة خصم الوزن كذلك). في <b>الاختياري</b> يستطيع البائع التخطي.
          </p>
          <label className={`routing-all-members${allMembers ? " is-on" : ""}`}>
            <input type="checkbox" checked={allMembers} disabled={locked} onChange={(event) => { setMessage(""); setAllMembers(event.target.checked); }} />
            <span>
              <b>كل من لهم بطاقة عضوية: إشارة «يجب مسح البطاقة»</b>
              <small>إذا أدخل البائع رقم زبون له بطاقة تظهر له إشارة بوجوب مسح بطاقته. مع «متابعة البيع بالخصم» مفعّلة يتابع البائع البيع بخصم الزبون كاملاً؛ ومع إلغائها لا خصم حتى يثبت الزبون ببطاقته. إن ظهرت بطاقة غير بطاقته يُسعَّر أقل بدرجة.</small>
            </span>
          </label>
          {updated.isDefault ? <p className="routing-hint">لا قواعد محفوظة بعد.</p> : (
            <p className="routing-hint">آخر تعديل: {updated.by ?? "—"} {updated.at ? formatDateTime(updated.at) : ""}</p>
          )}
          {drafts.length === 0 ? <p className="routing-empty">لا توجد قواعد. أضف قاعدة لتبدأ.</p> : null}
          <div className="routing-rules">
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
              <div className="routing-row">
                <span className="routing-label">فترة التفعيل</span>
                <div className="routing-period">
                  <label>من <input type="date" aria-label="من تاريخ" value={draft.activeFrom ?? ""} onChange={(event) => change(index, { activeFrom: event.target.value || null })} /></label>
                  <label>حتى <input type="date" aria-label="حتى تاريخ" value={draft.activeTo ?? ""} min={draft.activeFrom ?? undefined} onChange={(event) => change(index, { activeTo: event.target.value || null })} /></label>
                  <button type="button" className="routing-chip" onClick={() => change(index, { activeFrom: today, activeTo: endOfNextMonth() })}>من اليوم حتى نهاية الشهر القادم</button>
                  {draft.activeFrom || draft.activeTo ? (
                    <button type="button" className="routing-chip" onClick={() => change(index, { activeFrom: null, activeTo: null })}>بلا فترة</button>
                  ) : null}
                  <span className={`routing-period-state is-${periodState(fromDraft(draft), today)}`}>{periodText[periodState(fromDraft(draft), today)]}</span>
                </div>
              </div>
              <div className="routing-conditions" role="list" aria-label="الخصائص">
                <div className="routing-condition routing-condition-head" aria-hidden="true"><span>الخاصية</span><span>القيمة</span><span>الأهمية</span></div>
                {(() => {
                  const condition = draft.conditions.find((item) => item.kind === "CustomerType");
                  return (
                    <div role="listitem" className={`routing-condition${condition ? " is-on" : ""}`}>
                      <label className="routing-condition-name"><input type="checkbox" checked={Boolean(condition)} onChange={(event) => toggleCondition(index, "CustomerType", event.target.checked)} /> {customerTypeLabel}</label>
                      <div className="routing-types" role="group" aria-label="أنواع الزبائن">
                        {priceTypes.length === 0 ? <small>جاري قراءة الأنواع…</small> : priceTypes.map((type) => (
                          <button key={type.priceCode} type="button" disabled={!condition} aria-pressed={draft.pickedTypes.includes(type.priceCode)}
                            className={`routing-chip${draft.pickedTypes.includes(type.priceCode) ? " is-on" : ""}`} onClick={() => toggleType(index, type.priceCode)}>{type.priceName}</button>
                        ))}
                      </div>
                      {mustSelect(index, "CustomerType", customerTypeLabel, condition)}
                    </div>
                  );
                })()}
                {routingKinds.map((spec) => {
                  const condition = draft.conditions.find((item) => item.kind === spec.kind);
                  return (
                    <div role="listitem" key={spec.kind} className={`routing-condition${condition ? " is-on" : ""}`}>
                      <label className="routing-condition-name"><input type="checkbox" checked={Boolean(condition)} onChange={(event) => toggleCondition(index, spec.kind, event.target.checked)} /> {spec.label}</label>
                      <div className="routing-value">
                        <input type="number" min={0} step={spec.whole ? 1 : 0.01} inputMode="decimal" aria-label={spec.label} disabled={!condition} value={draft.values[spec.kind]}
                          onChange={(event) => change(index, { values: { ...draft.values, [spec.kind]: event.target.value } })} />
                        <small>{spec.unit}</small>
                      </div>
                      {mustSelect(index, spec.kind, spec.label, condition)}
                    </div>
                  );
                })}
              </div>
              {(() => {
                const rule = fromDraft(draft);
                const explained = explainRule(rule, typeNames);
                return (
                  <div className="routing-summary">
                    <b>{describeRule(rule, typeNames)}</b>
                    <small>{explained.meaning}</small>
                    <small className="routing-example">{explained.example}</small>
                  </div>
                );
              })()}
            </fieldset>
          ))}
          </div>
          {canManage && (drafts.length > 0 || allMembers) ? (
            <section className="routing-preview" aria-label="الزبائن الذين تشملهم القواعد">
              <div className="routing-preview-head">
                <button type="button" className="ghost-button" disabled={previewing} onClick={() => void showCustomers()}>
                  {preview ? "تحديث قائمة الزبائن" : "استعراض الزبائن"}
                </button>
                {preview ? (
                  <span>
                    تشمل القواعد <b>{preview.total.toLocaleString("en-US")}</b> زبوناً
                    {excluded.length ? <> · المستثنون <b>{excluded.length}</b></> : null}
                    {preview.total > preview.customers.length ? ` · يُعرض أعلى ${preview.limit} زبون مشتريات` : ""}
                  </span>
                ) : <span className="routing-hint">يعرض كل الزبائن الذين تشملهم القواعد كما هي الآن، وأمام كل زبون زر «استثناء».</span>}
              </div>
              {previewing ? <Waiting label="جاري حساب الزبائن…" /> : null}
              {previewError ? <p className="form-error">{previewError}</p> : null}
              {excludedChanged ? <p className="routing-hint"><b>اضغط «حفظ القواعد»</b> ليثبت الاستثناء.</p> : null}
              {preview && !previewing ? (
                <>
                  <input className="routing-preview-filter" type="search" placeholder="بحث بالاسم أو الرقم" aria-label="بحث في الزبائن" value={filter} onChange={(event) => setFilter(event.target.value)} />
                  {shownCustomers.length === 0 ? <p className="routing-empty">لا يوجد زبائن تشملهم القواعد.</p> : (
                    <div className="routing-preview-list" role="list">
                      {shownCustomers.map((row) => (
                        <div key={row.customerId} role="listitem" className={`routing-preview-row${row.excluded ? " is-excluded" : ""}`}>
                          <span className="routing-preview-number">{row.customerNumber ?? "—"}</span>
                          <span className="routing-preview-name">{row.name}</span>
                          <span className="routing-preview-info">
                            {row.priceName ?? ""}{row.priceName ? " · " : ""}{row.action === "Enroll" ? "إضافة عضوية" : "تحقق"}{row.required ? " إجباري" : " اختياري"}
                            {row.invoices ? ` · ${row.invoices} فاتورة بـ ${Math.round(row.total).toLocaleString("en-US")} ₪` : ""}
                            {row.ruleName ? ` · ${row.ruleName}` : ""}
                          </span>
                          {row.excluded
                            ? <button type="button" className="routing-chip" onClick={() => setExcludedFor(row.customerId, false)}>إلغاء الاستثناء</button>
                            : <button type="button" className="routing-exclude" onClick={() => setExcludedFor(row.customerId, true)}>استثناء</button>}
                        </div>
                      ))}
                    </div>
                  )}
                </>
              ) : null}
            </section>
          ) : null}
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
