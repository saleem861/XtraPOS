import { useEffect, useRef, useState, type FormEvent } from "react";
import { registerFollower, saveFollowerDevice } from "../api/centralHost";
import {
  checkStaffEntry,
  clearStaffEntry,
  StaffEntryExpiredError,
  staffEntryPending,
  staffLogin,
  startStaffEntry,
  type StaffCompany,
  type StaffEntry,
} from "../api/staffEntry";
import { mobilePlatform } from "../centralHost/mobile";
import { saveSignedIn } from "../offline/offlineLogin";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { BranchCardPicker } from "./BranchCardPicker";
import { ScreenHeader } from "./ScreenHeader";

type Step =
  | { kind: "phone" }
  | { kind: "message"; entry: StaffEntry }
  | { kind: "company"; entry: StaffEntry; companies: StaffCompany[] }
  | { kind: "branch"; entry: StaffEntry; company: StaffCompany }
  | { kind: "working" }
  | { kind: "retry"; entry: StaffEntry; session: DeviceSession }
  | { kind: "password"; entry: StaffEntry; session: DeviceSession };

const checkEveryMs = 2500;

const refused = {
  Mismatch: "الرسالة وصلت من رقم غير الذي كتبته. اكتب رقم الواتساب الموجود على هذا الهاتف.",
  Unknown: "هذا الرقم غير مسجل لموظف. اطلب من المدير إضافته في «إدارة المستخدمين»، ثم أعد المحاولة.",
};

/**
 * دخول الموظف برقم موبايله (المالك 26 ديسمبر 2026): يكتب رقمه، يرسل رسالة واتساب جاهزة، فيُربط الهاتف بشركته وفرعه
 * ويدخل بدوره وصلاحياته. بلا رقم ترخيص ولا رمز شركة. هاتف مربوط (session) يدخل مباشرة بعد الرسالة.
 */
export function StaffPhoneEntryScreen({ session, onBack, onSignedIn, navigate = (url: string) => window.location.assign(url) }: {
  session: DeviceSession | null;
  onBack: () => void;
  onSignedIn: (session: DeviceSession, user: CurrentUser) => void;
  navigate?: (url: string) => void;
}) {
  const [step, setStep] = useState<Step>(() => {
    const entry = staffEntryPending();
    return entry ? { kind: "message", entry } : { kind: "phone" };
  });
  const [phone, setPhone] = useState("");
  const [password, setPassword] = useState("");
  const [pending, setPending] = useState(false);
  const [error, setError] = useState("");
  // الجهاز الذي رُبط في هذا الدخول: إعادة المحاولة لا تربطه مرة ثانية.
  const linked = useRef(session);

  function restart(message = "") {
    clearStaffEntry();
    setPending(false);
    setPassword("");
    setError(message);
    setStep({ kind: "phone" });
  }

  function fail(failure: unknown, back: Step) {
    const message = failure instanceof Error && failure.message ? failure.message : "تعذر الدخول. أعد المحاولة.";
    if (failure instanceof StaffEntryExpiredError) {
      restart(message);
      return;
    }
    setError(message);
    setPending(false);
    setStep(back);
  }

  async function start(event: FormEvent) {
    event.preventDefault();
    setPending(true);
    setError("");
    try {
      const entry = await startStaffEntry(phone.trim());
      setPending(false);
      setStep({ kind: "message", entry });
      // المتصفح يفتح واتساب وحده بعد اللمس بثوانٍ فقط؛ بعدها يبقى الزر.
      if (navigator.userActivation?.isActive) navigate(entry.link);
    } catch (failure) {
      fail(failure, { kind: "phone" });
    }
  }

  async function login(device: DeviceSession, entry: StaffEntry, typed?: string) {
    const user = await staffLogin(device, entry.id, typed);
    if (!user) {
      setPending(false);
      setStep({ kind: "password", entry, session: device });
      return;
    }
    clearStaffEntry();
    await saveSignedIn(device.deviceId, user.userId).catch(() => undefined);
    onSignedIn(device, user);
  }

  /** هاتف مربوط وصلت رسالته. الرفض أو تعذر الاتصال يعرض السبب وزر إعادة المحاولة. */
  async function enter(device: DeviceSession, entry: StaffEntry) {
    setError("");
    setStep({ kind: "working" });
    try {
      await login(device, entry);
    } catch (failure) {
      fail(failure, { kind: "retry", entry, session: device });
    }
  }

  async function join(entry: StaffEntry, company: StaffCompany, branchId: string) {
    setError("");
    setStep({ kind: "working" });
    try {
      if (!linked.current) {
        const registered = await registerFollower(company.pairingToken, branchId, `موبايل ${company.nextPosNumber}`, mobilePlatform() ?? "desktop", company.joinCode);
        linked.current = { ...registered, follower: true };
        saveFollowerDevice(linked.current);
      }
    } catch (failure) {
      fail(failure, { kind: "branch", entry, company });
      return;
    }
    await enter(linked.current, entry);
  }

  function openCompany(entry: StaffEntry, company: StaffCompany) {
    if (company.branches.length === 1) void join(entry, company, company.branches[0].branchId);
    else setStep({ kind: "branch", entry, company });
  }

  const waiting = step.kind === "message" ? step.entry : null;
  useEffect(() => {
    if (!waiting) return;
    const entry = waiting;
    let stop = false;
    let busy = false;
    async function ask() {
      if (busy || stop || document.hidden) return;
      busy = true;
      try {
        const answer = await checkStaffEntry(entry.id, linked.current !== null);
        if (stop) return;
        if (answer.status === "Mismatch" || answer.status === "Unknown") restart(refused[answer.status]);
        else if (answer.status === "NoNumber") setError("وصلت الرسالة دون رقمك، لأن واتساب يخفيه. أرسلها من واتساب يظهر رقمه.");
        else if (answer.status === "Ready") {
          setError("");
          if (linked.current) void enter(linked.current, entry);
          else if (answer.companies.length === 1) openCompany(entry, answer.companies[0]);
          else setStep({ kind: "company", entry, companies: answer.companies });
        } else setError("");
      } catch (failure) {
        // تعذر السؤال يُعاد وحده.
        if (!stop) fail(failure, { kind: "message", entry });
      } finally {
        busy = false;
      }
    }
    const timer = window.setInterval(() => void ask(), checkEveryMs);
    const onVisible = () => void ask();
    document.addEventListener("visibilitychange", onVisible);
    void ask();
    return () => {
      stop = true;
      window.clearInterval(timer);
      document.removeEventListener("visibilitychange", onVisible);
    };
  }, [waiting?.id]);

  const problem = error ? <p className="form-error" role="alert">{error}</p> : null;

  if (step.kind === "working") {
    return <section className="card"><ScreenHeader title="دخول الموظف" /><p className="form-notice" role="status">جاري الدخول...</p></section>;
  }

  if (step.kind === "retry") {
    return (
      <section className="card">
        <ScreenHeader title="دخول الموظف" onBack={() => { restart(); onBack(); }} />
        {problem}
        <div className="wizard-actions">
          <button className="primary-button" type="button" onClick={() => void enter(step.session, step.entry)}>إعادة المحاولة</button>
          <button className="ghost-button" type="button" onClick={() => restart()}>رقم آخر</button>
        </div>
      </section>
    );
  }

  if (step.kind === "message") {
    return (
      <section className="card">
        <ScreenHeader title="أرسل رسالة واتساب" onBack={() => restart()} />
        <header className="card-header"><p>الرسالة جاهزة. افتح واتساب، اضغط إرسال كما هي، ثم ارجع إلى هنا فتدخل وحدك.</p></header>
        {problem}
        <div className="wizard-actions">
          <a className="primary-button" href={step.entry.link}>فتح واتساب</a>
          <button className="ghost-button" type="button" onClick={() => restart()}>تغيير الرقم</button>
        </div>
        <p className="form-notice" role="status">بانتظار وصول الرسالة...</p>
      </section>
    );
  }

  if (step.kind === "company") {
    return (
      <section className="card">
        <ScreenHeader title="اختر الشركة" onBack={() => restart()} />
        <div className="wizard-actions">
          {step.companies.map((company) => (
            <button key={company.joinCode} className="ghost-button" type="button" onClick={() => openCompany(step.entry, company)}>{company.companyName}</button>
          ))}
        </div>
      </section>
    );
  }

  if (step.kind === "branch") {
    return (
      <section className="card">
        <ScreenHeader title="اختر فرعك" onBack={() => restart()} />
        <header className="card-header"><p className="follower-company">{step.company.companyName}</p></header>
        {problem}
        <BranchCardPicker
          label="الفرع"
          branches={step.company.branches.map((branch) => ({ branchId: branch.branchId, branchName: branch.branchName, note: branch.businessName }))}
          selected={[]}
          onToggle={(branchId) => void join(step.entry, step.company, branchId)}
        />
      </section>
    );
  }

  if (step.kind === "password") {
    return (
      <section className="card">
        <ScreenHeader title="كلمة المرور" onBack={() => restart()} />
        <header className="card-header"><p>حسابك مدير النظام، فاكتب كلمة مرورك أيضاً.</p></header>
        <form
          className="form"
          onSubmit={(event) => {
            event.preventDefault();
            setPending(true);
            setError("");
            void login(step.session, step.entry, password).catch((failure) => fail(failure, step));
          }}
        >
          <label className="field"><span>كلمة المرور</span><input type="password" value={password} onChange={(event) => setPassword(event.target.value)} autoComplete="current-password" disabled={pending} /></label>
          {problem}
          <div className="wizard-actions">
            <button className="primary-button" type="submit" disabled={pending || !password}>{pending ? "جاري الدخول..." : "دخول"}</button>
          </div>
        </form>
      </section>
    );
  }

  return (
    <section className="card">
      <ScreenHeader title="دخول الموظف" onBack={onBack} />
      <header className="card-header"><p>اكتب رقم موبايلك المسجل عند المدير، ثم أرسل رسالة واتساب الجاهزة منه.</p></header>
      <form className="form" onSubmit={(event) => void start(event)}>
        <label className="field">
          <span>رقم الموبايل</span>
          <input type="tel" dir="ltr" inputMode="tel" value={phone} placeholder="0591234567" onChange={(event) => { setPhone(event.target.value); setError(""); }} autoComplete="tel" disabled={pending} />
        </label>
        {problem}
        <div className="wizard-actions">
          <button className="primary-button" type="submit" disabled={pending || phone.replace(/\D/g, "").length < 9}>{pending ? "لحظة..." : "متابعة إلى واتساب"}</button>
        </div>
      </form>
    </section>
  );
}
