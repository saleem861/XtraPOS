import { useEffect, useRef, useState, type FormEvent } from "react";
import { closeCustomerDisplay } from "../customerDisplay/customerDisplay";
import type { DeviceSession } from "../types/setup";
import { isPhoneUi, mobilePlatform } from "../centralHost/mobile";
import { CloudLoginLink } from "./CloudNotice";
import { EmployeeNumberField } from "./EmployeeNumberField";
import { FullKeyboard, writeFocused } from "./FullKeyboard";
import { InstallAppButton } from "./InstallAppButton";
import { KeyboardToggle, useFullKeyboardVisible } from "./keyboardVisibility";
import { PosPadCard } from "./PosNumberPad";
import { ScreenHeader } from "./ScreenHeader";
import { inBackground } from "./waitingActivity";

interface LoginScreenProps {
  session: DeviceSession;
  pending: boolean;
  error: string;
  onSubmit: (username: string, password: string) => void;
}

export function LoginScreen({ session, pending, error, onSubmit }: LoginScreenProps) {
  const [username, setUsername] = useState("");
  const [password, setPassword] = useState("");
  const formRef = useRef<HTMLFormElement>(null);
  const passwordRef = useRef<HTMLInputElement>(null);
  // آخر خانة كان المؤشر فيها: إليها تكتب لوحتا الشاشة إن لم تكن خانة محددة.
  const lastField = useRef<HTMLInputElement | null>(null);
  const wide = useWideLogin();
  const [keyboardOpen] = useFullKeyboardVisible();
  const [updateMessage, setUpdateMessageState] = useState<{ text: string; ok: boolean } | null>(null);
  const setUpdateMessage = (text: string, ok = false) => setUpdateMessageState(text ? { text, ok } : null);
  const [updating, setUpdating] = useState(false);
  const [updateRequest, setUpdateRequest] = useState<string | null>(null);
  const [updateStage, setUpdateStage] = useState("");
  const [updateStep, setUpdateStep] = useState(0);
  const ringShare = updateStep / UPDATE_STAGES.length;

  // The separate updater task reports each stage in its status file; the screen follows it.
  useEffect(() => {
    if (!updating || !updateRequest) return;
    const started = Date.now();
    let done = false;
    let picked = false;
    // برنامج التحديث ينزّل النسخة الجديدة وحده في الخلفية: يلتقط الطلب بعد أن ينتهي منها.
    let preparing = false;
    const finish = (message: string, ok = false) => {
      done = true;
      setUpdating(false);
      setUpdateRequest(null);
      setUpdateMessage(message, ok);
    };
    const timer = window.setInterval(() => {
      if (done) return;
      const elapsed = Math.floor((Date.now() - started) / 1000);
      if (elapsed >= UPDATER_SECONDS) {
        finish("لم يكتمل التحديث خلال 15 دقيقة. راجع سجل برنامج التحديث على الجهاز.");
        return;
      }
      // برنامج التحديث يعمل كل دقيقة؛ إن لم يلتقط الطلب خلال دقيقتين فهو لا يعمل على هذا الجهاز.
      if (!picked && !preparing && elapsed >= PICKUP_SECONDS) {
        finish("برنامج التحديث لا يعمل على هذا الجهاز. نزّل برنامج الإعداد من موقع الإعداد وشغّله مرة واحدة ليعيد تثبيته، ثم أعد المحاولة.");
        return;
      }
      void inBackground(() => fetch("/api/local-update/status", { cache: "no-store" }))
        .then(async (response) => {
          if (!response.ok || done) return;
          const body = await response.json() as UpdateStatusResponse;
          const status = body.status;
          preparing = Boolean(status && status.requestId.startsWith("auto-") && status.state === "Running" && Date.now() - Date.parse(status.at) < PREPARING_MS);
          if (preparing) {
            setUpdateStage(updateStageText("Downloading", status?.to ?? ""));
            return;
          }
          if (!status || status.requestId !== updateRequest) {
            setUpdateStage(body.updaterAlive ? "بانتظار برنامج التحديث" : "بانتظار برنامج التحديث (يبدأ خلال دقيقة)");
            return;
          }
          picked = true;
          if (status.state === "Succeeded") {
            done = true;
            setUpdateStep(UPDATE_STAGES.length);
            setUpdateStage("تم التحديث، جاري فتح النسخة الجديدة");
            closeCustomerDisplay(true);
            window.location.reload();
            return;
          }
          if (status.state === "UpToDate") {
            finish(`التطبيق محدّث إلى آخر نسخة (${status.to || body.installed}).`, true);
            return;
          }
          if (status.state === "Failed") {
            finish(`فشل التحديث وبقيت النسخة السابقة تعمل. السبب: ${status.detail || "غير معروف"}`);
            return;
          }
          const step = UPDATE_STAGES.indexOf(status.stage) + 1;
          if (step > 0) setUpdateStep(step);
          setUpdateStage(updateStageText(status.stage, status.to));
        })
        .catch(() => {
          // الخدمة متوقفة أثناء استبدال الملفات.
        });
    }, 2000);
    return () => window.clearInterval(timer);
  }, [updating, updateRequest]);

  async function updateApp() {
    if (updating) return;
    // الجهاز التابع يعمل من الموقع مباشرة: التحديث = إعادة تحميل أحدث نسخة من الموقع.
    if (session.follower) {
      closeCustomerDisplay(true);
      window.location.reload();
      return;
    }
    setUpdateMessage("");
    setUpdateStage("");
    setUpdateStep(0);
    setUpdateRequest(null);
    setUpdating(true);
    closeCustomerDisplay();
    setUpdateStage("جاري طلب التحديث");
    try {
      const response = await fetch("/api/local-update", { method: "POST" });
      const body = await response.json().catch(() => ({})) as { message?: string; mode?: string; requestId?: string; updaterAlive?: boolean };
      if (!response.ok || body.mode !== "updater" || !body.requestId) {
        setUpdating(false);
        setUpdateMessage(body.message ?? "تعذر تحديث التطبيق.");
        return;
      }
      setUpdateStage(body.updaterAlive === false ? "بانتظار برنامج التحديث (يبدأ خلال دقيقة)" : "بانتظار برنامج التحديث");
      setUpdateRequest(body.requestId);
    } catch {
      setUpdating(false);
      setUpdateMessage("تعذر الاتصال بخدمة التطبيق على هذا الجهاز.");
    }
  }

  function handleSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (pending) {
      return;
    }

    onSubmit(username, password);
  }

  function focusField() {
    const fields = [...(formRef.current?.querySelectorAll("input") ?? [])];
    if (fields.includes(document.activeElement as HTMLInputElement)) return;
    (lastField.current ?? fields[0])?.focus();
  }

  /** «إدخال» في لوحتي الشاشة: من رقم الموظف إلى كلمة المرور، ومنها إلى الدخول. */
  function enterFromKeys() {
    if (document.activeElement !== passwordRef.current) passwordRef.current?.focus();
    else if (password) formRef.current?.requestSubmit();
  }

  function pressPad(key: string) {
    if (key === "Enter") enterFromKeys();
    else if (key === "Del") writeFocused("", true, true);
    else if (key === "BS") writeFocused("", true);
    else writeFocused(key);
  }

  const info = (
    <>
      <header className="card-header">
        <p>{session.businessName}</p>
      </header>
      <dl className="details compact-details">
        <div>
          <dt>اسم المنشأة</dt>
          <dd>{session.businessName}</dd>
        </div>
        <div>
          <dt>اسم الفرع</dt>
          <dd>{session.branchName}</dd>
        </div>
        <div>
          <dt>اسم الجهاز / الكاونتر</dt>
          <dd>
            {session.deviceName}
            {session.stationName ? ` — ${session.stationName}` : ""}
          </dd>
        </div>
      </dl>
    </>
  );

  const card = (
    <section className="card login-card" data-idle-screen={pending || updating ? undefined : "login"}>
      <ScreenHeader title="تسجيل الدخول" context={session.branchName} />
      {/* الخطأ مكان العنوان في الشاشة العريضة: لا تزيح البطاقة لوحة الأحرف تحتها. */}
      {!wide ? info : error ? <p className="form-error login-title" role="alert">{error}</p> : <h2 className="login-title">أدخل رقمك وكلمة المرور</h2>}
      {updateMessage ? (
        <p className={updateMessage.ok ? "update-result is-ok" : "update-result is-error"} role="status" aria-live="polite">{updateMessage.text}</p>
      ) : null}
      {/* id/name + autocomplete let the browser and password managers remember and suggest the employee number. */}
      <form
        className="form"
        name="login"
        method="post"
        ref={formRef}
        onSubmit={handleSubmit}
        onFocus={(event) => { if (event.target instanceof HTMLInputElement) lastField.current = event.target; }}
      >
        <EmployeeNumberField
          id="login-username"
          label="رقم الموظف"
          session={session}
          value={username}
          onChange={setUsername}
          onPicked={() => passwordRef.current?.focus()}
          disabled={pending}
          inputMode={wide && keyboardOpen ? "none" : undefined}
        />
        <label className="field" htmlFor="login-password">
          <span>كلمة المرور</span>
          <input
            id="login-password"
            ref={passwordRef}
            name="password"
            type="password"
            inputMode={wide && keyboardOpen ? "none" : undefined}
            value={password}
            onChange={(event) => setPassword(event.target.value)}
            autoComplete="current-password"
            disabled={pending}
          />
        </label>
        {error && !wide ? <p className="form-error">{error}</p> : null}
        <button className="primary-button" type="submit" disabled={pending}>
          {pending ? "جاري الدخول" : "تسجيل الدخول"}
        </button>
        <button className="ghost-button" type="button" disabled={updating} onClick={() => void updateApp()}>
          تحديث التطبيق
        </button>
        {/* تابليت أندرويد: التطبيق المثبّت يحفظ بياناته ولا يمسحها المتصفح. */}
        {session.follower ? <CloudLoginLink session={session} /> : null}
        {session.follower && mobilePlatform() ? <InstallAppButton /> : null}
      </form>
      {updating ? (
        <div className="update-timer" role="status" aria-live="polite">
          <div
            className="update-ring"
            style={{ background: `conic-gradient(var(--teal) ${ringShare * 360}deg, #e6eef0 0deg)` }}
          >
            <span className="is-steps">{updateStep} من {UPDATE_STAGES.length}</span>
          </div>
          <p>{updateStage || "جاري تحديث التطبيق"}</p>
        </div>
      ) : null}
    </section>
  );

  if (!wide) return card;
  return (
    <div className="login-desk">
      <aside className="login-side" onPointerDownCapture={focusField}>
        <div className="login-place">{info}</div>
        <div className="pos-sidebar pos-pro login-pad"><PosPadCard onKey={pressPad} /></div>
      </aside>
      <div className="login-main">
        <div className="login-center">{card}</div>
        <KeyboardToggle lettersOnly />
        {keyboardOpen ? <div className="login-letters" onPointerDownCapture={focusField}><FullKeyboard withPad={false} onEnter={enterFromKeys} /></div> : null}
      </div>
    </div>
  );
}

const WIDE_LOGIN = "(min-width: 900px) and (min-height: 540px)";

/** الحاسوب والتابلت بالعرض: لوحة الأرقام ثابتة يميناً ولوحة الأحرف تظهر وتختفي (المالك 2 يناير 2027). الهاتف له لوحته. */
function useWideLogin() {
  const [wide, setWide] = useState(() => typeof window.matchMedia === "function" && window.matchMedia(WIDE_LOGIN).matches);
  useEffect(() => {
    if (typeof window.matchMedia !== "function") return;
    const media = window.matchMedia(WIDE_LOGIN);
    const update = () => setWide(media.matches);
    update();
    media.addEventListener?.("change", update);
    return () => media.removeEventListener?.("change", update);
  }, []);
  return wide && !isPhoneUi();
}

// The updater may take up to 5 minutes on a slow line; the screen shows stages, not this limit.
// التنزيل وحده قد يأخذ حتى 10 دقائق على إنترنت بطيء (مهلة برنامج التحديث 600 ثانية)، ثم التثبيت.
const UPDATER_SECONDS = 900;
// The updater task starts every minute; a request not picked up in two minutes means it is not running.
const PICKUP_SECONDS = 120;
/** أطول تنزيل في الخلفية: مهلة برنامج التحديث 10 دقائق. */
const PREPARING_MS = 11 * 60_000;
const UPDATE_STAGES = ["Checking", "Downloading", "Backup", "Stopping", "Copying", "Starting"];

interface UpdateStatusResponse {
  installed: string;
  updaterAlive: boolean;
  status: { requestId: string; state: string; stage: string; detail: string; from: string; to: string; at: string } | null;
}

export function updateStageText(stage: string, to: string) {
  if (stage === "Checking") return "جاري البحث عن آخر نسخة";
  if (stage === "Downloading") return to ? `جاري تنزيل النسخة ${to}` : "جاري تنزيل آخر نسخة";
  if (stage === "Backup") return "جاري حفظ نسخة احتياطية";
  if (stage === "Stopping") return "جاري إيقاف الخدمة";
  if (stage === "Copying") return "جاري نسخ الملفات";
  if (stage === "Starting") return "جاري تشغيل الخدمة";
  if (stage === "RollingBack") return "فشل التحديث، جاري إرجاع النسخة السابقة";
  return "جاري تحديث التطبيق";
}
