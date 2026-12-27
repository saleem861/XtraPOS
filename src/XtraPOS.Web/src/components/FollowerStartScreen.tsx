import { MessageCircle, Network, Store } from "lucide-react";
import { useState, type FormEvent } from "react";
import { normalizeAddress } from "../centralHost/mobile";
import { ScreenHeader } from "./ScreenHeader";

type Step = "ask" | "central" | "branch";

/**
 * الملاحظة 21: بداية إعداد الموبايل «جهاز تابع».
 * - يتبع إدارة مركزية: عنوان المركز ← (على خادم المركز) دخول مدير ← الفرع الأصيل ← رقم واسم جديدان.
 * - لا يتبع: عنوان الفرع على الشبكة ← رقم واسم جديدان، وكل العمليات على قاعدة الفرع.
 */
export function FollowerStartScreen({
  centralOrigin = null,
  onSameCentral,
  onNavigate,
  onCentralSettings,
  onStaffPhone,
}: {
  /** عنوان المركز المعروف (حين تكون الصفحة نفسها على خادم المركز). */
  centralOrigin?: string | null;
  /** العنوان المدخل هو هذا الخادم: يكمل الإعداد هنا. */
  onSameCentral?: () => void;
  onNavigate: (url: string) => void;
  /** على موقع المركز: معلومات الموقع وتغيير إعداد قاعدة المركز (للمدير). */
  onCentralSettings?: () => void;
  /** موبايل على الموقع: موظف يدخل برسالة واتساب من رقمه المسجل، بلا رمز شركة ولا مدير. */
  onStaffPhone?: () => void;
}) {
  const [step, setStep] = useState<Step>("ask");
  const [address, setAddress] = useState("");
  const [error, setError] = useState("");

  function choose(next: Step) {
    setError("");
    setAddress(next === "central" ? centralOrigin ?? "" : "");
    setStep(next);
  }

  function submit(event: FormEvent) {
    event.preventDefault();
    const origin = normalizeAddress(address, step === "branch");
    if (!origin) {
      setError(step === "central"
        ? "اكتب عنوان المركز كاملاً، مثل https://app.vellpos.com"
        : "اكتب عنوان الفرع على الشبكة، مثل https://192.168.0.10:47336");
      return;
    }
    if (step === "central" && onSameCentral && origin === window.location.origin.toLowerCase()) {
      onSameCentral();
      return;
    }
    onNavigate(`${origin}/`);
  }

  if (step === "ask") {
    return (
      <section className="card follower-start">
        <ScreenHeader title="جهاز تابع" />
        <header className="card-header">
          <p>سيُعدّ هذا الجهاز جهازاً تابعاً يأخذ رقم نقطة جديداً واسماً جديداً، دون نسخ أي بيانات إليه.</p>
        </header>
        {onStaffPhone ? (
          <div className="setup-choice-grid">
            <button className="setup-choice-card" type="button" onClick={onStaffPhone}>
              <MessageCircle aria-hidden="true" />
              <strong>أنا موظف: الدخول برسالة واتساب</strong>
              <span>ترسل رسالة جاهزة من رقمك المسجل في نظام الشركة، بلا رقم ترخيص ولا رمز شركة.</span>
            </button>
          </div>
        ) : null}
        <p className="follower-question">هل يتبع إدارة مركزية؟</p>
        <div className="setup-choice-grid">
          <button className="setup-choice-card" type="button" onClick={() => choose("central")}>
            <Network aria-hidden="true" />
            <strong>نعم، يتبع إدارة مركزية</strong>
            <span>يعمل على بيانات فرعه في المركز مباشرة، والمركز أولاً.</span>
          </button>
          <button className="setup-choice-card" type="button" onClick={() => choose("branch")}>
            <Store aria-hidden="true" />
            <strong>لا يتبع</strong>
            <span>يعمل على قاعدة الفرع عبر شبكة المحل.</span>
          </button>
        </div>
        {onCentralSettings ? (
          <div className="wizard-actions">
            <button className="ghost-button" type="button" onClick={onCentralSettings}>إعدادات الموقع</button>
          </div>
        ) : null}
      </section>
    );
  }

  return (
    <section className="card follower-start">
      <ScreenHeader title={step === "central" ? "عنوان المركز" : "عنوان الفرع"} onBack={() => choose("ask")} />
      <form className="form" onSubmit={submit}>
        <label className="field">
          <span>{step === "central" ? "عنوان المركز" : "عنوان الفرع على الشبكة"}</span>
          <input
            value={address}
            onChange={(event) => { setAddress(event.target.value); setError(""); }}
            inputMode="url"
            autoCapitalize="off"
            autoCorrect="off"
            spellCheck={false}
            placeholder={step === "central" ? "https://app.vellpos.com" : "https://192.168.0.10:47336"}
            dir="ltr"
          />
        </label>
        {step === "branch" ? (
          <p className="form-notice">الموبايل والفرع على نفس شبكة المحل. خدمة الفرع يجب أن تكون مفتوحة على الشبكة.</p>
        ) : null}
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <div className="wizard-actions">
          <button className="primary-button" type="submit">متابعة</button>
          <button className="ghost-button" type="button" onClick={() => choose("ask")}>رجوع</button>
        </div>
      </form>
    </section>
  );
}
