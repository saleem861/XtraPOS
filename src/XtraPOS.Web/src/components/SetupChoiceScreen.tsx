import { Building2, CreditCard, MonitorSmartphone, Network, Store } from "lucide-react";
import { markCustomerPhone } from "../membership/customerApp";
import { useEffect, useState } from "react";
import { cloudStartUrl, cloudStatus } from "../api/cloud";
import type { LocalBranchConfiguration } from "../setup/branchAgentLocal";
import { ScreenHeader } from "./ScreenHeader";

type SetupChoice = "independent" | "point" | "central";

interface SetupChoiceScreenProps {
  configuredBranch?: LocalBranchConfiguration | null;
  localAppUrl?: string | null;
  onOpenLocalApp?: (url: string) => void;
  onRefresh?: () => void;
  onIndependent: () => void;
  onPoint: () => void;
  onCentral: () => void;
  /** Android وiOS: «جهاز تابع» وحده مفعّل، والباقي يُعدّ من حاسوب. */
  followerOnly?: boolean;
}

const choices: Array<{ id: SetupChoice; title: string; text: string; icon: typeof Building2 }> = [
  { id: "independent", title: "فرع مستقل", text: "منشأة وفرع وكاونتر وقاعدة خاصة وحساب مدير.", icon: Building2 },
  { id: "point", title: "فرع تابع", text: "حاسوب إضافي لفرع موجود، باسم ورقم نقطة جديدين، بعد دخول المدير.", icon: MonitorSmartphone },
  { id: "central", title: "إدارة مركزية", text: "إعداد الإدارة المركزية دون استبدال قاعدة موجودة.", icon: Network },
];

export function SetupChoiceScreen({
  configuredBranch = null,
  localAppUrl = null,
  onOpenLocalApp,
  onRefresh,
  onIndependent,
  onPoint,
  onCentral,
  followerOnly = false,
}: SetupChoiceScreenProps) {
  const [selected, setSelected] = useState<SetupChoice | "">("");
  const [showChoices, setShowChoices] = useState(false);
  const [cloudSignup, setCloudSignup] = useState(false);

  // محل جديد: على الموقع العام فقط. برنامج الفرع لا يعرف هذا العنوان فيبقى الزر مخفياً.
  useEffect(() => {
    let alive = true;
    void cloudStatus().then((status) => { if (alive) setCloudSignup(status.available && status.newShops); }).catch(() => undefined);
    return () => { alive = false; };
  }, []);

  function start() {
    if (selected === "independent") onIndependent();
    if (selected === "point") onPoint();
    if (selected === "central") onCentral();
  }

  if (configuredBranch && !showChoices) {
    const businessLabel = configuredBranch.businessDisplayName?.trim() || configuredBranch.businessName.trim();
    const branchLabel = [configuredBranch.branchName.trim(), configuredBranch.branchCode?.trim()].filter(Boolean).join(" — ");
    const stationLabel = [
      configuredBranch.stationName?.trim(),
      configuredBranch.stationNumber ? `رقم ${configuredBranch.stationNumber}` : "",
    ]
      .filter(Boolean)
      .join(" — ");

    return (
      <section className="card">
        <ScreenHeader title="حالة هذا الجهاز" />
        <header className="card-header">
          <p>تم إعداد هذا الجهاز مسبقًا</p>
        </header>
        <p className="form-notice">هذا الجهاز مرتبط بفرع محلي ومُعدّ للعمل، ولا يلزم إعادة الإعداد الأول.</p>
        <ul className="review-list">
          {businessLabel ? <li>المنشأة: {businessLabel}</li> : null}
          {branchLabel ? <li>الفرع: {branchLabel}</li> : null}
          <li>قاعدة البيانات: {configuredBranch.databaseName}</li>
          <li>الخادم: {configuredBranch.server}</li>
          {stationLabel ? <li>نقطة البيع: {stationLabel}</li> : null}
          {configuredBranch.deviceName?.trim() ? <li>الجهاز: {configuredBranch.deviceName}</li> : null}
        </ul>
        <div className="wizard-actions">
          {localAppUrl && onOpenLocalApp ? (
            <button className="primary-button" type="button" onClick={() => onOpenLocalApp(localAppUrl)}>
              فتح التطبيق الرئيسي
            </button>
          ) : null}
          {onRefresh ? (
            <button className={localAppUrl && onOpenLocalApp ? "ghost-button" : "primary-button"} type="button" onClick={onRefresh}>
              تحديث الحالة
            </button>
          ) : null}
          <button className="ghost-button" type="button" onClick={() => setShowChoices(true)}>
            إعداد فرع أو جهاز آخر
          </button>
        </div>
      </section>
    );
  }

  return (
    <section className="setup-welcome">
      <div className="setup-welcome-copy">
        <p className="setup-mark">VellPOS</p>
        <h1>مرحبًا بك في VellPOS</h1>
        <p>اختر طريقة إعداد هذا الجهاز للبدء</p>
      </div>
      {configuredBranch ? (
        <div className="form-notice">
          <span>تم إعداد فرع محلي على هذا الجهاز مسبقًا ({configuredBranch.branchName} — {configuredBranch.databaseName}).</span>{" "}
          <button className="ghost-button" type="button" onClick={() => setShowChoices(false)}>
            عرض تفاصيل الجهاز المُعد
          </button>
        </div>
      ) : null}
      {cloudSignup ? (
        <a className="primary-button setup-cloud-start" href={cloudStartUrl}>
          <Store aria-hidden="true" />
          افتح محلك الآن برسالة واتساب
        </a>
      ) : null}
      <div className="setup-choice-grid">
        {choices.map((choice) => {
          const Icon = choice.icon;
          const disabled = followerOnly && choice.id !== "point";
          const title = followerOnly && choice.id === "point" ? "جهاز تابع" : choice.title;
          const text = followerOnly
            ? choice.id === "point" ? "يأخذ رقم نقطة جديداً واسماً جديداً، ويعمل على بيانات فرعه دون نسخ." : "يُعدّ من حاسوب."
            : choice.text;
          return (
            <button
              key={choice.id}
              className={selected === choice.id ? "setup-choice-card is-selected" : "setup-choice-card"}
              type="button"
              disabled={disabled}
              aria-disabled={disabled}
              onClick={() => setSelected(choice.id)}
            >
              <Icon aria-hidden="true" />
              <strong>{title}</strong>
              <span>{text}</span>
            </button>
          );
        })}
      </div>
      <button className="primary-button" type="button" disabled={selected === ""} onClick={start}>البدء بالإعداد</button>
      {/* زبون ثبّت الأيقونة فبدأت من هنا: يفتح بطاقة عضويته، ويحفظ الهاتف ذلك فتفتح البطاقة مباشرة بعدها. */}
      <button
        className="ghost-button setup-customer-card"
        type="button"
        onClick={() => {
          markCustomerPhone();
          window.location.assign("/membership/card");
        }}
      >
        <CreditCard aria-hidden="true" />
        أنا زبون: افتح بطاقة عضويتي
      </button>
    </section>
  );
}
