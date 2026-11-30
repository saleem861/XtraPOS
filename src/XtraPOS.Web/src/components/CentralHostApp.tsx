import { UserRound } from "lucide-react";
import QRCode from "qrcode";
import { useEffect, useState, type FormEvent } from "react";
import {
  clearFollowerDevice,
  currentFollower,
  followerLogin,
  followerLogout,
  followerMe,
  getCentralHostStatus,
  readFollowerDevice,
  registerFollower,
  saveCentralHostSetup,
  saveFollowerDevice,
  startPairing,
  type CentralHostStatus,
  type Pairing,
} from "../api/centralHost";
import { SetupClientError } from "../api/client";
import { isMobileDevice, mobilePlatform, normalizeAddress } from "../centralHost/mobile";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { BranchCardPicker } from "./BranchCardPicker";
import { FollowerStartScreen } from "./FollowerStartScreen";
import { GlobalWaiting } from "./GlobalWaiting";
import { InventoryScreen } from "./InventoryScreen";
import { ScreenHeader } from "./ScreenHeader";
import { StatusScreen } from "./StatusScreen";

type View =
  | { kind: "loading" }
  | { kind: "error"; message: string }
  | { kind: "setup"; admin: boolean }
  | { kind: "landing" }
  | { kind: "follower" }
  | { kind: "pair" }
  | { kind: "choose"; pairing: Pairing }
  | { kind: "login"; session: DeviceSession }
  | { kind: "home"; session: DeviceSession; user: CurrentUser; inventory: boolean };

function errorText(error: unknown, fallback: string): string {
  return error instanceof SetupClientError || error instanceof Error ? error.message || fallback : fallback;
}

/**
 * الملاحظة 21 (30 نوفمبر 2026): واجهة خادم المركز.
 * - أول مرة: «إعداد XtraPOS مركزي» (عنوان خادم SQL واسم قاعدة المركز وحسابها والعنوان العام)، برمز الإعداد.
 * - الموبايل: جهاز تابع ← يتبع إدارة مركزية ← دخول مدير ← الفرع الأصيل ← رقم نقطة جديد واسم جديد ← دخول الموظف.
 * - بعد الدخول: الجرد والنواقص على بيانات الفرع في المركز مباشرة، بلا نسخ على الموبايل.
 */
export function CentralHostApp({ onNavigate = (url: string) => window.location.assign(url) }: { onNavigate?: (url: string) => void } = {}) {
  const [view, setView] = useState<View>({ kind: "loading" });
  const [status, setStatus] = useState<CentralHostStatus | null>(null);

  useEffect(() => {
    void refresh();
  }, []);

  async function refresh() {
    setView({ kind: "loading" });
    try {
      const next = await getCentralHostStatus();
      setStatus(next);
      if (!next.configured) {
        setView({ kind: "setup", admin: false });
        return;
      }
      const stored = readFollowerDevice();
      if (!stored) {
        setView(isMobileDevice() ? { kind: "follower" } : { kind: "landing" });
        return;
      }
      const device = await currentFollower(stored);
      if (!device) {
        clearFollowerDevice();
        setView({ kind: "follower" });
        return;
      }
      const session = { ...device, deviceToken: stored.deviceToken };
      saveFollowerDevice(session);
      const user = await followerMe(session);
      setView(user ? { kind: "home", session, user, inventory: true } : { kind: "login", session });
    } catch (error) {
      setView({ kind: "error", message: errorText(error, "تعذر الاتصال بخادم المركز.") });
    }
  }

  async function logout(session: DeviceSession) {
    await followerLogout(session);
    setView({ kind: "login", session });
  }

  const user = view.kind === "home" ? view.user : null;
  return (
    <div className="app central-host-app">
      <header className="topbar">
        <div className="brand">
          <span className="brand-ar">إكسترا</span>
          <span className="brand-en">XtraPOS</span>
          <span className="release-serial">{import.meta.env.VITE_RELEASE_SERIAL || "dev"}</span>
        </div>
        {user ? (
          <>
            <span className="topbar-rule" aria-hidden="true" />
            <div className="topbar-identity">
              <span className="topbar-avatar" aria-hidden="true"><UserRound /></span>
              <span className="topbar-who">
                <strong>{user.displayName}</strong>
                <small>{user.branchName} - {user.deviceName}</small>
              </span>
            </div>
          </>
        ) : null}
        <h1 className="topbar-title">
          <span id="app-title-slot" />
          <span className="topbar-title-fallback">المركز</span>
        </h1>
        <div className="topbar-actions">
          <div id="app-back-slot" />
          {view.kind === "home" ? (
            <button className="topbar-logout" type="button" onClick={() => void logout(view.session)}>تسجيل خروج</button>
          ) : null}
        </div>
      </header>
      <GlobalWaiting />
      <main className="workspace">
        {view.kind === "loading" ? <StatusScreen title="XtraPOS" message="جاري الاتصال بالمركز" /> : null}
        {view.kind === "error" ? (
          <StatusScreen title="XtraPOS" message={view.message} actionLabel="إعادة المحاولة" onAction={() => void refresh()} />
        ) : null}
        {view.kind === "setup" ? (
          <CentralHostSetupScreen
            admin={view.admin}
            status={status}
            onCancel={status?.configured ? () => setView({ kind: "landing" }) : undefined}
            onSaved={() => void refresh()}
          />
        ) : null}
        {view.kind === "landing" ? (
          <CentralHostLanding
            status={status}
            onReconfigure={() => setView({ kind: "setup", admin: true })}
            onFollower={() => setView({ kind: "follower" })}
          />
        ) : null}
        {view.kind === "follower" ? (
          <FollowerStartScreen
            centralOrigin={status?.publicOrigin ?? window.location.origin}
            onSameCentral={() => setView({ kind: "pair" })}
            onNavigate={onNavigate}
          />
        ) : null}
        {view.kind === "pair" ? (
          <PairScreen onBack={() => setView({ kind: "follower" })} onPaired={(pairing) => setView({ kind: "choose", pairing })} />
        ) : null}
        {view.kind === "choose" ? (
          <ChooseBranchScreen
            pairing={view.pairing}
            onBack={() => setView({ kind: "pair" })}
            onRegistered={(session) => {
              saveFollowerDevice(session);
              setView({ kind: "login", session });
            }}
          />
        ) : null}
        {view.kind === "login" ? (
          <FollowerLoginScreen
            session={view.session}
            onSignedIn={(signedIn) => setView({ kind: "home", session: view.session, user: signedIn, inventory: true })}
          />
        ) : null}
        {view.kind === "home" ? (
          view.inventory ? (
            <InventoryScreen
              session={view.session}
              permissions={view.user.permissions}
              onBack={() => setView({ ...view, inventory: false })}
            />
          ) : (
            <section className="card">
              <ScreenHeader title="الرئيسية" />
              <header className="card-header">
                <p>{view.session.branchName} — {view.session.stationName} (نقطة رقم {view.session.stationNumber})</p>
              </header>
              <div className="wizard-actions">
                <button className="primary-button" type="button" onClick={() => setView({ ...view, inventory: true })}>الجرد والنواقص</button>
                <button className="ghost-button" type="button" onClick={() => void logout(view.session)}>تسجيل خروج</button>
              </div>
            </section>
          )
        ) : null}
      </main>
    </div>
  );
}

function CentralHostSetupScreen({ admin, status, onCancel, onSaved }: {
  admin: boolean;
  status: CentralHostStatus | null;
  onCancel?: () => void;
  onSaved: () => void;
}) {
  const [token, setToken] = useState("");
  const [adminUsername, setAdminUsername] = useState("");
  const [adminPassword, setAdminPassword] = useState("");
  const [server, setServer] = useState("");
  const [port, setPort] = useState("");
  const [databaseName, setDatabaseName] = useState(status?.databaseName ?? "XtraPOS_Central");
  const [username, setUsername] = useState("");
  const [password, setPassword] = useState("");
  const [publicOrigin, setPublicOrigin] = useState(status?.publicOrigin ?? window.location.origin);
  const [pending, setPending] = useState(false);
  const [error, setError] = useState("");

  async function submit(event: FormEvent) {
    event.preventDefault();
    const origin = normalizeAddress(publicOrigin);
    if (!origin) {
      setError("عنوان المركز يجب أن يبدأ بـ https://، مثل https://pos.sharbelfashion.com");
      return;
    }
    const portNumber = port.trim() ? Number(port) : null;
    if (portNumber !== null && (!Number.isInteger(portNumber) || portNumber <= 0 || portNumber > 65535)) {
      setError("المنفذ غير صالح.");
      return;
    }
    setPending(true);
    setError("");
    try {
      await saveCentralHostSetup({
        setupToken: admin ? undefined : token.trim(),
        adminUsername: admin ? adminUsername.trim() : undefined,
        adminPassword: admin ? adminPassword : undefined,
        server: server.trim(),
        port: portNumber,
        databaseName: databaseName.trim(),
        username: username.trim(),
        password,
        publicOrigin: origin,
      });
      onSaved();
    } catch (failure) {
      setError(errorText(failure, "تعذر حفظ إعداد المركز."));
      setPending(false);
    }
  }

  return (
    <section className="card">
      <ScreenHeader title={admin ? "تغيير إعداد قاعدة المركز" : "إعداد XtraPOS مركزي"} onBack={onCancel} />
      <header className="card-header">
        <p>
          {admin
            ? "أدخل بيانات مدير المركز، ثم عنوان قاعدة المركز الجديد."
            : "أول إعداد لهذا الخادم: عنوان خادم قاعدة البيانات واسم قاعدة المركز وحسابها، والعنوان الذي يفتحه الموبايل."}
        </p>
      </header>
      <form className="form" onSubmit={(event) => void submit(event)}>
        {admin ? (
          <>
            <label className="field"><span>مدير المركز</span><input value={adminUsername} onChange={(event) => setAdminUsername(event.target.value)} autoComplete="username" disabled={pending} /></label>
            <label className="field"><span>كلمة مرور المدير</span><input type="password" value={adminPassword} onChange={(event) => setAdminPassword(event.target.value)} autoComplete="current-password" disabled={pending} /></label>
          </>
        ) : (
          <label className="field">
            <span>رمز الإعداد (يطبعه سكربت التفعيل على الخادم)</span>
            <input value={token} onChange={(event) => setToken(event.target.value)} autoComplete="off" dir="ltr" disabled={pending} />
          </label>
        )}
        <label className="field"><span>عنوان خادم قاعدة البيانات</span><input value={server} onChange={(event) => setServer(event.target.value)} placeholder="69.30.235.148" dir="ltr" disabled={pending} /></label>
        <label className="field"><span>المنفذ</span><input value={port} onChange={(event) => setPort(event.target.value)} inputMode="numeric" placeholder="1433" dir="ltr" disabled={pending} /></label>
        <label className="field"><span>اسم قاعدة المركز</span><input value={databaseName} onChange={(event) => setDatabaseName(event.target.value)} dir="ltr" disabled={pending} /></label>
        <label className="field"><span>مستخدم قاعدة البيانات</span><input value={username} onChange={(event) => setUsername(event.target.value)} autoComplete="off" dir="ltr" disabled={pending} /></label>
        <label className="field"><span>كلمة مرور قاعدة البيانات</span><input type="password" value={password} onChange={(event) => setPassword(event.target.value)} autoComplete="new-password" disabled={pending} /></label>
        <label className="field"><span>عنوان المركز للموبايل</span><input value={publicOrigin} onChange={(event) => setPublicOrigin(event.target.value)} dir="ltr" disabled={pending} /></label>
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <div className="wizard-actions">
          <button className="primary-button" type="submit" disabled={pending}>{pending ? "جاري الاختبار والحفظ..." : "اختبار الاتصال وحفظ"}</button>
        </div>
      </form>
    </section>
  );
}

function CentralHostLanding({ status, onReconfigure, onFollower }: {
  status: CentralHostStatus | null;
  onReconfigure: () => void;
  onFollower: () => void;
}) {
  const origin = status?.publicOrigin ?? window.location.origin;
  const [qr, setQr] = useState("");
  useEffect(() => {
    let cancelled = false;
    void QRCode.toDataURL(`${origin}/`, { margin: 1, width: 220 })
      .then((value) => { if (!cancelled) setQr(value); })
      .catch(() => undefined);
    return () => { cancelled = true; };
  }, [origin]);

  return (
    <section className="card">
      <ScreenHeader title="خادم المركز" />
      <header className="card-header">
        <p>الخادم يعمل على قاعدة المركز. افتح هذا العنوان من الموبايل لإعداده جهازاً تابعاً.</p>
      </header>
      <ul className="review-list">
        <li>عنوان المركز: <span dir="ltr">{origin}</span></li>
        {status?.databaseName ? <li>قاعدة المركز: <span dir="ltr">{status.databaseName}</span></li> : null}
      </ul>
      {qr ? <img className="central-host-qr" src={qr} alt={`رمز QR لعنوان المركز ${origin}`} width={220} height={220} /> : null}
      <div className="wizard-actions">
        <button className="primary-button" type="button" onClick={onFollower}>إعداد هذا الجهاز كجهاز تابع</button>
        <button className="ghost-button" type="button" onClick={onReconfigure}>تغيير إعداد قاعدة المركز</button>
      </div>
    </section>
  );
}

function PairScreen({ onBack, onPaired }: { onBack: () => void; onPaired: (pairing: Pairing) => void }) {
  const [username, setUsername] = useState("");
  const [password, setPassword] = useState("");
  const [pending, setPending] = useState(false);
  const [error, setError] = useState("");

  async function submit(event: FormEvent) {
    event.preventDefault();
    setPending(true);
    setError("");
    try {
      onPaired(await startPairing(username.trim(), password));
    } catch (failure) {
      setError(errorText(failure, "تعذر دخول المدير."));
      setPending(false);
    }
  }

  return (
    <section className="card">
      <ScreenHeader title="ربط الجهاز بالمركز" onBack={onBack} />
      <header className="card-header"><p>يدخل مدير المركز ليختار الفرع الأصيل لهذا الجهاز.</p></header>
      <form className="form" onSubmit={(event) => void submit(event)}>
        <label className="field"><span>مدير المركز</span><input value={username} onChange={(event) => setUsername(event.target.value)} autoComplete="username" autoCapitalize="off" disabled={pending} /></label>
        <label className="field"><span>كلمة المرور</span><input type="password" value={password} onChange={(event) => setPassword(event.target.value)} autoComplete="current-password" disabled={pending} /></label>
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <div className="wizard-actions">
          <button className="primary-button" type="submit" disabled={pending || !username.trim() || !password}>{pending ? "جاري الدخول..." : "متابعة"}</button>
        </div>
      </form>
    </section>
  );
}

function ChooseBranchScreen({ pairing, onBack, onRegistered }: {
  pairing: Pairing;
  onBack: () => void;
  onRegistered: (session: DeviceSession) => void;
}) {
  const [branchId, setBranchId] = useState(pairing.branches.length === 1 ? pairing.branches[0].branchId : "");
  const [name, setName] = useState(`موبايل ${pairing.nextPosNumber}`);
  const [pending, setPending] = useState(false);
  const [error, setError] = useState("");

  async function submit(event: FormEvent) {
    event.preventDefault();
    if (!branchId) {
      setError("اختر الفرع الأصيل.");
      return;
    }
    setPending(true);
    setError("");
    try {
      onRegistered(await registerFollower(pairing.pairingToken, branchId, name.trim(), mobilePlatform() ?? "other"));
    } catch (failure) {
      setError(errorText(failure, "تعذر ربط هذا الجهاز."));
      setPending(false);
    }
  }

  return (
    <section className="card">
      <ScreenHeader title="الفرع الأصيل" onBack={onBack} />
      <form className="form" onSubmit={(event) => void submit(event)}>
        <BranchCardPicker
          label="الفرع الأصيل"
          branches={pairing.branches.map((branch) => ({ branchId: branch.branchId, branchName: branch.branchName, note: branch.businessName }))}
          selected={branchId ? [branchId] : []}
          onToggle={(id) => { setBranchId(id); setError(""); }}
        />
        <p className="form-notice">رقم النقطة الجديد: {pairing.nextPosNumber} (يُثبَّت عند الحفظ، ولا يتكرر مع أي نقطة بيع).</p>
        <label className="field"><span>اسم هذا الجهاز</span><input value={name} onChange={(event) => setName(event.target.value)} maxLength={150} disabled={pending} /></label>
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <div className="wizard-actions">
          <button className="primary-button" type="submit" disabled={pending}>{pending ? "جاري الربط..." : "إنهاء الإعداد"}</button>
        </div>
      </form>
    </section>
  );
}

function FollowerLoginScreen({ session, onSignedIn }: { session: DeviceSession; onSignedIn: (user: CurrentUser) => void }) {
  const [username, setUsername] = useState("");
  const [password, setPassword] = useState("");
  const [pending, setPending] = useState(false);
  const [error, setError] = useState("");

  async function submit(event: FormEvent) {
    event.preventDefault();
    setPending(true);
    setError("");
    try {
      onSignedIn(await followerLogin(session, username.trim(), password));
    } catch (failure) {
      setError(errorText(failure, "تعذر تسجيل الدخول."));
      setPending(false);
    }
  }

  return (
    <section className="card">
      <ScreenHeader title="تسجيل الدخول" />
      <header className="card-header">
        <p>{session.branchName} — {session.stationName} (نقطة رقم {session.stationNumber})</p>
      </header>
      <form className="form" onSubmit={(event) => void submit(event)}>
        <label className="field"><span>اسم المستخدم</span><input value={username} onChange={(event) => setUsername(event.target.value)} autoComplete="username" autoCapitalize="off" disabled={pending} /></label>
        <label className="field"><span>كلمة المرور</span><input type="password" value={password} onChange={(event) => setPassword(event.target.value)} autoComplete="current-password" disabled={pending} /></label>
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <div className="wizard-actions">
          <button className="primary-button" type="submit" disabled={pending || !username.trim() || !password}>{pending ? "جاري الدخول..." : "دخول"}</button>
        </div>
      </form>
    </section>
  );
}
