import { Database, KeyRound, Server, Wifi } from "lucide-react";
import { useEffect, useRef, useState, type FormEvent } from "react";
import {
  findCentralManually,
  findCompany,
  registerFollower,
  returnToPoint,
  type PreviousPoint,
  startPairing,
  type CounterDatabaseInput,
  startPairingByLink,
  type Pairing,
} from "../api/centralHost";
import { SetupClientError } from "../api/client";
import type { DeviceSession } from "../types/setup";
import { BranchCardPicker } from "./BranchCardPicker";
import { PreviousPointPicker, previousPoints } from "./PreviousPointPicker";
import { ScreenHeader } from "./ScreenHeader";
import { NewLocalBranchDatabase } from "./SetupWizard";
import { branchDatabaseNameReady } from "../setup/connectionContext";

type Step = "source" | "code" | "manual" | "admin" | "previous" | "branch" | "mode" | "database" | "link";

function errorText(error: unknown, fallback: string): string {
  return error instanceof SetupClientError || error instanceof Error ? error.message || fallback : fallback;
}

/** رقم نقطة صحيح موجب، وإلا null. */
export function parsePointNumber(value: string): number | null {
  const text = value.trim();
  if (!/^\d{1,6}$/.test(text)) return null;
  const number = Number(text);
  return number > 0 ? number : null;
}

/** اسم مقترح لقاعدة الكاونتر على هذا الحاسوب (حروف لاتينية وأرقام فقط). */
export function counterDatabaseName(pointNumber: number | null): string {
  return `XtraPOS_Point${pointNumber ?? ""}`;
}

/**
 * «فرع تابع» (المالك 12 ديسمبر 2026): حاسوب إضافي لفرع موجود.
 * رمز الترخيص (أو رمز الشركة) أو إدخال المركز يدوياً ← اسم وكلمة مرور المدير ← كل الفروع بلا تكرار ←
 * الفرع واسم ورقم النقطة الجديدة ← الربط. الشركة المركزية: يعمل الحاسوب على قاعدة المركز مباشرة
 * باسم الفرع المختار واسم ورقم النقطة الجديدة، ويتوقف بانقطاع الإنترنت.
 * بعد اختيار الفرع (المالك 14 ديسمبر 2026): «إنشاء قاعدة بيانات خاصة (جهاز مبيعات وفوترة)» ← قاعدة فرع محلية
 * على هذا الحاسوب كنقطة مبيعات جديدة (كاونتر جديد) للفرع، أو «ربط بقاعدة البيانات» كما كان.
 */
export function FollowerBranchSetup({
  linkTicket,
  onCancel,
  onRegistered,
  onOwnDatabase,
}: {
  /** QR ربط جهاز من صفحة البائع: يتخطى الرمز والمدير، ويبدأ من اختيار الفرع. */
  linkTicket?: string;
  onCancel: () => void;
  onRegistered: (session: DeviceSession) => void;
  /** «إنشاء قاعدة بيانات خاصة»: الإعداد يجري على خدمة VellPOS في هذا الحاسوب، ويتابعه التطبيق بشاشة التقدم. */
  onOwnDatabase?: (input: CounterDatabaseInput, joinCode: string) => void;
}) {
  const [step, setStep] = useState<Step>(linkTicket ? "link" : "source");
  const [code, setCode] = useState("");
  const [server, setServer] = useState("");
  const [port, setPort] = useState("");
  const [databaseName, setDatabaseName] = useState("XtraPOS_Central");
  const [sqlUser, setSqlUser] = useState("");
  const [sqlPassword, setSqlPassword] = useState("");
  const [company, setCompany] = useState("");
  const [joinCode, setJoinCode] = useState("");
  const [username, setUsername] = useState("");
  const [password, setPassword] = useState("");
  const [pairing, setPairing] = useState<Pairing | null>(null);
  const [branchId, setBranchId] = useState("");
  const [pointNumber, setPointNumber] = useState("");
  const [pointName, setPointName] = useState("");
  const [pending, setPending] = useState(false);
  const [error, setError] = useState("");
  const [counterDb, setCounterDb] = useState("");
  const [agentId, setAgentId] = useState("");
  const [agentInstance, setAgentInstance] = useState("");

  const linkStarted = useRef(false);
  useEffect(() => {
    if (!linkTicket || linkStarted.current) return;
    linkStarted.current = true;
    void (async () => {
      setPending(true);
      try {
        const paired = await startPairingByLink(linkTicket);
        setCompany(paired.companyName ?? "");
        setJoinCode(linkTicket);
        choosePairing(paired);
      } catch (failure) {
        setError(errorText(failure, "تعذر فتح رمز QR."));
      } finally {
        setPending(false);
      }
    })();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [linkTicket]);

  function choosePairing(paired: Pairing) {
    setPairing(paired);
    setBranchId(paired.branches.length === 1 ? paired.branches[0].branchId : "");
    setPointNumber(String(paired.nextPosNumber));
    setPointName(`كاونتر ${paired.nextPosNumber}`);
    go(previousPoints(paired.previous, true).length > 0 ? "previous" : "branch");
  }

  function goBackTo(point: PreviousPoint) {
    if (!pairing) return;
    void run(async () => {
      const session = await returnToPoint(pairing.pairingToken, point, "windows", joinCode);
      onRegistered({ ...session, follower: true });
    }, "تعذر الرجوع إلى هذه النقطة.");
  }

  function go(next: Step) {
    setError("");
    setStep(next);
  }

  async function run(work: () => Promise<void>, fallback: string) {
    setPending(true);
    setError("");
    try {
      await work();
    } catch (failure) {
      setError(errorText(failure, fallback));
    } finally {
      setPending(false);
    }
  }

  function submitCode(event: FormEvent) {
    event.preventDefault();
    void run(async () => {
      const entered = code.trim();
      const found = await findCompany(entered);
      setCompany(found.companyName);
      setJoinCode(entered);
      go("admin");
    }, "تعذر التحقق من الرمز.");
  }

  function submitManual(event: FormEvent) {
    event.preventDefault();
    const portNumber = port.trim() ? Number(port.trim()) : undefined;
    if (portNumber !== undefined && (!Number.isInteger(portNumber) || portNumber <= 0 || portNumber > 65535)) {
      setError("المنفذ غير صحيح.");
      return;
    }
    void run(async () => {
      const found = await findCentralManually({
        server: server.trim(),
        port: portNumber,
        databaseName: databaseName.trim(),
        username: sqlUser.trim(),
        password: sqlPassword,
      });
      setCompany(found.companyName);
      setJoinCode(found.joinCode);
      go("admin");
    }, "تعذر التحقق من المركز.");
  }

  function submitAdmin(event: FormEvent) {
    event.preventDefault();
    void run(async () => {
      const paired = await startPairing(username.trim(), password, joinCode);
      setPassword("");
      choosePairing(paired);
    }, "تعذر دخول المدير.");
  }

  function submitBranch(event: FormEvent) {
    event.preventDefault();
    if (!pairing) return;
    if (!branchId) {
      setError("اختر الفرع.");
      return;
    }
    const number = parsePointNumber(pointNumber);
    if (number === null) {
      setError("رقم النقطة يجب أن يكون عدداً صحيحاً موجباً.");
      return;
    }
    if (!pointName.trim()) {
      setError("اكتب اسم النقطة.");
      return;
    }
    if (!counterDb) setCounterDb(counterDatabaseName(number));
    if (onOwnDatabase) go("mode");
    else linkCentral(number);
  }

  /** «ربط بقاعدة البيانات»: كما كان، الحاسوب يعمل على قاعدة المركز مباشرة. */
  function linkCentral(number = parsePointNumber(pointNumber)) {
    if (!pairing || number === null) return;
    void run(async () => {
      const session = await registerFollower(pairing.pairingToken, branchId, pointName.trim(), "windows", joinCode, number);
      onRegistered({ ...session, follower: true });
    }, "تعذر ربط هذا الحاسوب.");
  }

  function createOwnDatabase() {
    const number = parsePointNumber(pointNumber);
    if (!pairing || number === null || !onOwnDatabase) return;
    if (!agentId.trim() || !agentInstance.trim()) {
      setError("اختر خادم SQL على هذا الحاسوب.");
      return;
    }
    if (!branchDatabaseNameReady(counterDb)) {
      setError("اسم قاعدة البيانات غير صالح (حروف لاتينية وأرقام وشرطة سفلية).");
      return;
    }
    onOwnDatabase(
      {
        pairingToken: pairing.pairingToken,
        branchId,
        posNumber: number,
        posName: pointName.trim(),
        branchAgentId: agentId,
        branchInstance: agentInstance,
        branchDatabaseName: counterDb.trim(),
      },
      joinCode,
    );
  }

  const errorLine = error ? <p className="form-error" role="alert">{error}</p> : null;

  if (step === "link") {
    return (
      <section className="card">
        <ScreenHeader title="ربط الجهاز برمز QR" onBack={onCancel} />
        <header className="card-header">
          <p>{pending ? "جاري فتح رمز QR..." : "تعذر فتح رمز QR. اطلب رمزاً جديداً من صفحة البائع، أو اربط الجهاز برمز الشركة."}</p>
        </header>
        {errorLine}
        {!pending ? (
          <div className="wizard-actions">
            <button className="primary-button" type="button" onClick={() => go("source")}>ربط برمز الشركة</button>
          </div>
        ) : null}
      </section>
    );
  }

  if (step === "source") {
    return (
      <section className="card follower-start">
        <ScreenHeader title="فرع تابع" onBack={onCancel} />
        <header className="card-header">
          <p>يُربط هذا الحاسوب بفرع موجود باسم ورقم نقطة جديدين. اختر طريقة الوصول إلى مركز الشركة.</p>
        </header>
        <div className="setup-choice-grid">
          <button className="setup-choice-card" type="button" onClick={() => go("code")}>
            <KeyRound aria-hidden="true" />
            <strong>رمز الترخيص</strong>
            <span>رمز الشركة (XJ-…) أو رمز الترخيص (XL-…) الذي فُعّلت به.</span>
          </button>
          <button className="setup-choice-card" type="button" onClick={() => go("manual")}>
            <Server aria-hidden="true" />
            <strong>إدخال المركز يدوياً</strong>
            <span>عنوان خادم قاعدة المركز واسمها وحساب SQL.</span>
          </button>
        </div>
      </section>
    );
  }

  if (step === "code") {
    return (
      <section className="card">
        <ScreenHeader title="رمز الترخيص" onBack={() => go("source")} />
        <form className="form" onSubmit={submitCode}>
          <label className="field">
            <span>رمز الترخيص أو رمز الشركة</span>
            <input
              dir="ltr"
              value={code}
              placeholder="XJ-XXXX-XXXX"
              onChange={(event) => setCode(event.target.value.toUpperCase().replace(/[^A-Z0-9-]/g, "").slice(0, 20))}
              autoComplete="off"
              spellCheck={false}
              disabled={pending}
            />
          </label>
          <p className="form-notice">رمز الشركة تجده على حاسوب الشركة في الإعدادات ← ترخيص VellPOS.</p>
          {errorLine}
          <div className="wizard-actions">
            <button className="primary-button" type="submit" disabled={pending || code.replace(/[^A-Z0-9]/g, "").length < 8}>
              {pending ? "جاري التحقق..." : "متابعة"}
            </button>
          </div>
        </form>
      </section>
    );
  }

  if (step === "manual") {
    return (
      <section className="card">
        <ScreenHeader title="إدخال المركز يدوياً" onBack={() => go("source")} />
        <form className="form" onSubmit={submitManual}>
          <label className="field"><span>عنوان خادم المركز</span><input dir="ltr" value={server} onChange={(event) => setServer(event.target.value)} placeholder="69.30.235.148" autoComplete="off" spellCheck={false} disabled={pending} /></label>
          <label className="field"><span>المنفذ</span><input dir="ltr" inputMode="numeric" value={port} onChange={(event) => setPort(event.target.value.replace(/\D/g, "").slice(0, 5))} placeholder="1433" disabled={pending} /></label>
          <label className="field"><span>اسم قاعدة المركز</span><input dir="ltr" value={databaseName} onChange={(event) => setDatabaseName(event.target.value)} autoComplete="off" spellCheck={false} disabled={pending} /></label>
          <label className="field"><span>حساب SQL</span><input dir="ltr" value={sqlUser} onChange={(event) => setSqlUser(event.target.value)} autoComplete="off" spellCheck={false} disabled={pending} /></label>
          <label className="field"><span>كلمة مرور SQL</span><input type="password" value={sqlPassword} onChange={(event) => setSqlPassword(event.target.value)} autoComplete="off" disabled={pending} /></label>
          {errorLine}
          <div className="wizard-actions">
            <button className="primary-button" type="submit" disabled={pending || !server.trim() || !databaseName.trim() || !sqlUser.trim() || !sqlPassword}>
              {pending ? "جاري الاتصال..." : "متابعة"}
            </button>
          </div>
        </form>
      </section>
    );
  }

  if (step === "admin") {
    return (
      <section className="card">
        <ScreenHeader title="حساب المدير" onBack={() => go("source")} />
        <header className="card-header">
          {company ? <p className="follower-company">{company}</p> : null}
          <p>أدخل اسم وكلمة مرور مدير المركز.</p>
        </header>
        <form className="form" onSubmit={submitAdmin}>
          <label className="field"><span>اسم المدير</span><input value={username} onChange={(event) => setUsername(event.target.value)} autoComplete="username" autoCapitalize="off" disabled={pending} /></label>
          <label className="field"><span>كلمة المرور</span><input type="password" value={password} onChange={(event) => setPassword(event.target.value)} autoComplete="current-password" disabled={pending} /></label>
          {errorLine}
          <div className="wizard-actions">
            <button className="primary-button" type="submit" disabled={pending || !username.trim() || !password}>{pending ? "جاري الدخول..." : "متابعة"}</button>
          </div>
        </form>
      </section>
    );
  }

  if (step === "previous") {
    return (
      <section className="card">
        <ScreenHeader title="نقطة هذا الحاسوب" onBack={linkTicket ? onCancel : () => go("admin")} />
        {company ? <header className="card-header"><p className="follower-company">{company}</p></header> : null}
        {errorLine}
        <PreviousPointPicker points={previousPoints(pairing?.previous, true)} pending={pending} onPick={goBackTo} onNew={() => go("branch")} />
      </section>
    );
  }

  if (step === "mode") {
    return (
      <section className="card follower-start">
        <ScreenHeader title="نوع الربط" onBack={() => go("branch")} />
        <header className="card-header">
          {company ? <p className="follower-company">{company}</p> : null}
          <p>{pointName.trim()} · رقم {pointNumber}</p>
        </header>
        <div className="setup-choice-grid">
          <button className="setup-choice-card" type="button" disabled={pending} onClick={() => go("database")}>
            <Database aria-hidden="true" />
            <strong>إنشاء قاعدة بيانات خاصة (جهاز مبيعات وفوترة)</strong>
            <span>قاعدة على هذا الحاسوب، ويُعتمد نقطة مبيعات جديدة للفرع (كاونتر جديد): مبيعات وجارور وآجل وطباعة، ويعمل دون إنترنت ويزامن مع المركز.</span>
          </button>
          <button className="setup-choice-card" type="button" disabled={pending} onClick={() => linkCentral()}>
            <Wifi aria-hidden="true" />
            <strong>ربط بقاعدة البيانات</strong>
            <span>بلا قاعدة على هذا الحاسوب: يعمل على قاعدة المركز مباشرة ويحتاج الإنترنت دائماً.</span>
          </button>
        </div>
        {pending ? <p className="form-notice">جاري الربط...</p> : null}
        {errorLine}
      </section>
    );
  }

  if (step === "database") {
    return (
      <section className="card">
        <ScreenHeader title="قاعدة بيانات خاصة" onBack={() => go("mode")} />
        <header className="card-header">
          {company ? <p className="follower-company">{company}</p> : null}
          <p>{pointName.trim()} · رقم {pointNumber}: تُنشأ قاعدة فرع على خادم SQL في هذا الحاسوب، وتأخذ بيانات الفرع من المركز.</p>
        </header>
        <div className="form">
          <NewLocalBranchDatabase
            databaseName={counterDb}
            agentId={agentId}
            branchInstance={agentInstance}
            preview={false}
            pending={pending}
            onDatabase={(value) => { setCounterDb(value); setError(""); }}
            onAgent={(id, instance) => { setAgentId(id); setAgentInstance(instance); }}
            onMessage={setError}
            onSimulate={() => undefined}
            onConfirm={createOwnDatabase}
            confirmLabel="إنشاء القاعدة والربط"
          />
          {errorLine}
        </div>
      </section>
    );
  }

  return (
    <section className="card">
      <ScreenHeader title="اختيار الفرع" onBack={previousPoints(pairing?.previous, true).length > 0 ? () => go("previous") : linkTicket ? onCancel : () => go("admin")} />
      <header className="card-header">
        {company ? <p className="follower-company">{company}</p> : null}
        <p>{onOwnDatabase
          ? "اختر الفرع واسم ورقم النقطة الجديدة، ثم نوع الربط."
          : "يعمل هذا الحاسوب على قاعدة المركز مباشرة باسم الفرع المختار واسم ورقم النقطة الجديدة، ويحتاج الإنترنت دائماً."}</p>
      </header>
      <form className="form" onSubmit={submitBranch}>
        <BranchCardPicker
          label="الفرع"
          branches={(pairing?.branches ?? []).map((branch) => ({ branchId: branch.branchId, branchName: branch.branchName, note: branch.businessName }))}
          selected={branchId ? [branchId] : []}
          onToggle={(id) => { setBranchId(id); setError(""); }}
        />
        <label className="field"><span>رقم النقطة</span><input dir="ltr" inputMode="numeric" value={pointNumber} onChange={(event) => { setPointNumber(event.target.value.replace(/\D/g, "").slice(0, 6)); setError(""); }} disabled={pending} /></label>
        <label className="field"><span>اسم النقطة</span><input value={pointName} onChange={(event) => { setPointName(event.target.value); setError(""); }} maxLength={150} disabled={pending} /></label>
        {errorLine}
        <div className="wizard-actions">
          <button className="primary-button" type="submit" disabled={pending}>{pending ? "جاري الربط..." : onOwnDatabase ? "متابعة" : "ربط الحاسوب"}</button>
        </div>
      </form>
    </section>
  );
}
