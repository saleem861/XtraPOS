import { useEffect, useMemo, useState } from "react";
import { cardBackgrounds, createMembershipCardDesignClient, previewFace, type CardDesign, type CardDesignView } from "../api/membershipCardDesign";
import type { DeviceSession } from "../types/setup";
import { formatDateTime } from "../dateFormat";
import { MembershipCardFace } from "./MembershipCardFace";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import "./membershipCardDesign.css";

const empty: CardDesign = { title: null, subtitle: null, address: null, background: null, showTier: true, colorByTier: true, defaultTierText: null };

/**
 * «تصميم بطاقة العضوية» (الإعدادات، المدير والمشرف): عنوان البطاقة (اسم الشركة)، السطر الثاني، العنوان،
 * لون الخلفية، وتصنيف الزبون. المعاينة حيّة، والتصميم يسري على كل بطاقة تُنشأ بعد الحفظ.
 */
export function MembershipCardDesignScreen({ session, onBack }: { session: DeviceSession; onBack: () => void }) {
  const client = useMemo(() => createMembershipCardDesignClient(session), [session]);
  const [view, setView] = useState<CardDesignView | null>(null);
  const [design, setDesign] = useState<CardDesign>(empty);
  const [pending, setPending] = useState(false);
  const [error, setError] = useState("");
  const [message, setMessage] = useState("");

  useEffect(() => {
    let stop = false;
    void client.read()
      .then((result) => {
        if (stop) return;
        setView(result);
        setDesign({ ...empty, ...result.design });
      })
      .catch((caught: unknown) => { if (!stop) setError(caught instanceof Error ? caught.message : "تعذر قراءة تصميم البطاقة."); });
    return () => { stop = true; };
  }, [client]);

  function change(patch: Partial<CardDesign>) {
    setMessage("");
    setDesign((current) => ({ ...current, ...patch }));
  }

  async function save() {
    setPending(true);
    setError("");
    setMessage("");
    try {
      const saved = await client.save(design);
      setView(saved);
      setDesign({ ...empty, ...saved.design });
      setMessage("تم حفظ التصميم. يسري على كل بطاقة تُنشأ من الآن.");
    } catch (caught) {
      setError(caught instanceof Error ? caught.message : "تعذر حفظ تصميم البطاقة.");
    } finally {
      setPending(false);
    }
  }

  const face = view ? previewFace(design, view) : null;
  return (
    <section className="card settings-screen card-design" style={{ position: "relative" }}>
      <ScreenHeader title="تصميم بطاقة العضوية" onBack={onBack} />
      {!view && !error ? <Waiting label="جاري قراءة التصميم…" /> : null}
      {view && face ? (
        <form className="card-design-form" onSubmit={(event) => { event.preventDefault(); void save(); }}>
          <div className="card-design-fields">
            <p className="card-design-hint">
              هذه البطاقة التي تظهر للزبون على هاتفه بعد مسح رمز «بطاقة عضوية» على شاشة الزبون، ويثبّتها على شاشته الرئيسية ويفتحها بالبصمة.
              ما تتركه فارغاً يأخذ القيمة الافتراضية.
            </p>
            <label>
              <span>عنوان البطاقة (اسم الشركة)</span>
              <input aria-label="عنوان البطاقة" maxLength={40} placeholder={view.shopName || "اسم الشركة"} value={design.title ?? ""} onChange={(event) => change({ title: event.target.value })} />
            </label>
            <label>
              <span>السطر الثاني</span>
              <input aria-label="السطر الثاني" maxLength={40} placeholder={view.defaults.subtitle} value={design.subtitle ?? ""} onChange={(event) => change({ subtitle: event.target.value })} />
            </label>
            <label>
              <span>العنوان أو الهاتف (أسفل البطاقة)</span>
              <input aria-label="العنوان أو الهاتف" maxLength={120} placeholder="مثال: الخليل - شارع السلام · 0599000000" value={design.address ?? ""} onChange={(event) => change({ address: event.target.value })} />
            </label>
            <fieldset className="card-design-colors">
              <legend>لون البطاقة</legend>
              <div>
                {cardBackgrounds.map((color) => (
                  <button key={color} type="button" className={face.background.toUpperCase() === color ? "is-on" : ""} style={{ background: color }} aria-label={`اللون ${color}`} aria-pressed={face.background.toUpperCase() === color} onClick={() => change({ background: color })} />
                ))}
                <label className="card-design-custom">
                  <span>لون آخر</span>
                  <input type="color" aria-label="لون آخر" value={face.background} onChange={(event) => change({ background: event.target.value.toUpperCase() })} />
                </label>
              </div>
            </fieldset>
            <label className="card-design-check">
              <input type="checkbox" checked={design.showTier} onChange={(event) => change({ showTier: event.target.checked })} />
              <span>
                <strong>إظهار تصنيف الزبون على البطاقة</strong>
                <small>يظهر نوع الزبون (مثل ذهبي أو فضي) حين تُنشأ البطاقة لزبون مسجل.</small>
              </span>
            </label>
            <label className="card-design-check">
              <input type="checkbox" checked={design.colorByTier !== false} onChange={(event) => change({ colorByTier: event.target.checked })} />
              <span>
                <strong>لون البطاقة حسب تصنيف الزبون</strong>
                <small>ذهبي وفضي وبرونزي والمميز والجملة ومستهلك لكل منها لونه. السعر العادي ومن لا تصنيف له يأخذ لون الخلفية أعلاه.</small>
              </span>
            </label>
            {design.showTier ? (
              <label>
                <span>التصنيف لمن لم يُسجَّل بعد</span>
                <input aria-label="التصنيف لمن لم يسجل بعد" maxLength={30} placeholder={view.defaults.tier} value={design.defaultTierText ?? ""} onChange={(event) => change({ defaultTierText: event.target.value })} />
              </label>
            ) : null}
            <div className="card-design-actions">
              <button type="button" className="ghost-button" disabled={pending} onClick={() => change({ ...empty })}>القيم الافتراضية</button>
              <button className="primary-button" type="submit" disabled={pending}>حفظ التصميم</button>
            </div>
            {view.updatedAt ? <p className="card-design-hint">آخر حفظ: {formatDateTime(view.updatedAt)}{view.updatedByName ? ` · ${view.updatedByName}` : ""}</p> : null}
            {error ? <p className="form-error">{error}</p> : null}
            {message ? <p className="update-result is-ok" role="status">{message}</p> : null}
          </div>
          <aside className="card-design-preview" aria-label="معاينة البطاقة">
            <strong>المعاينة</strong>
            <MembershipCardFace card={face} sampleBarcode />
            <p className="card-design-hint">الاسم والباركود مثال. لكل زبون باركود خاص به يبدأ بـ 9944، فيعرف البرنامج عند مسحه أنه زبون لا صنف.</p>
          </aside>
        </form>
      ) : null}
      {error && !view ? <p className="form-error">{error}</p> : null}
      {pending ? <Waiting variant="overlay" label="جاري الحفظ…" /> : null}
    </section>
  );
}
