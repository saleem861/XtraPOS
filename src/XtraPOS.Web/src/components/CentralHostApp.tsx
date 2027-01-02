import { leaveOnLogout } from "../attendance/autoPunch";
import { Home, Keyboard, LogOut, UserRound } from "lucide-react";
import QRCode from "qrcode";
import { useEffect, useRef, useState, type FormEvent } from "react";
import {
  CentralUnreachableError,
  clearFollowerDevice,
  currentFollower,
  dismissFingerprint,
  enableFingerprint,
  findCompany,
  fingerprintDismissed,
  fingerprintLogin,
  fingerprintOwner,
  fingerprintSupported,
  followerLogin,
  followerLogout,
  followerMe,
  getCentralHostStatus,
  clearLinkTicketFromUrl,
  joinCodeFromUrl,
  linkTicketFromUrl,
  offlineFingerprintLogin,
  orUnreachable,
  readFollowerDevice,
  registerFollower,
  restoreFollowerDevice,
  returnToPoint,
  saveCentralHostSetup,
  saveFollowerDevice,
  startPairing,
  startPairingByLink,
  type CentralHostStatus,
  type Pairing,
  type PreviousPoint,
} from "../api/centralHost";
import { DeviceStoppedError, SetupClientError } from "../api/client";
import { cloudEntrySent, cloudStartUrl } from "../api/cloud";
import { staffEntryFromUrl, staffEntryPending } from "../api/staffEntry";
import { isMobileDevice, isPhoneUi, mobilePlatform, normalizeAddress } from "../centralHost/mobile";
import { isOnline, reportUnreachable } from "../offline/connection";
import { FollowerOfflineStrip } from "../offline/FollowerOfflineStrip";
import {
  confirmUserOnline,
  forgetOfflineLogin,
  offlineLogin,
  offlineLoginMessage,
  rememberOnlineLogin,
  saveSignedIn,
  signedInOffline,
} from "../offline/offlineLogin";
import { OnlineRequiredHost } from "../offline/onlineRequired";
import { useFollowerOffline } from "../offline/useFollowerOffline";
import { RECONNECT_LOGIN_MESSAGE, useFollowerReconnect } from "../offline/useFollowerReconnect";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { CloudAccountButton } from "./CloudAccount";
import { CloudLoginLink, CloudNoticeBar, isAdmin } from "./CloudNotice";
import { BranchCardPicker } from "./BranchCardPicker";
import { EmployeeNumberField } from "./EmployeeNumberField";
import { FollowerStartScreen } from "./FollowerStartScreen";
import { GlobalWaiting } from "./GlobalWaiting";
import { HomeScreen } from "./HomeScreen";
import { PunchNowSheet } from "./PunchNowSheet";
import { IncomingCashBadge } from "./IncomingCashBadge";
import { SecretItemsAlarm } from "./SecretItems";
import { ComplaintsBadge } from "./CustomerFeedback";
import { InstallAppButton } from "./InstallAppButton";
import { InventoryScreen } from "./InventoryScreen";
import { PosScreen } from "./PosScreen";
import { RefreshButton } from "./RefreshButton";
import { PreviousPointPicker, previousPoints } from "./PreviousPointPicker";
import { ScreenHeader } from "./ScreenHeader";
import { SetupChoiceScreen } from "./SetupChoiceScreen";
import { prepareAppleInstall, takeInstalledLink } from "../pwa/iosInstall";
import { StaffPhoneEntryScreen } from "./StaffPhoneEntryScreen";
import { StatusScreen } from "./StatusScreen";
import { StoppedDeviceScreen } from "./StoppedDeviceScreen";

type View =
  | { kind: "loading" }
  | { kind: "error"; message: string }
  | { kind: "stopped"; message: string }
  | { kind: "setup"; admin: boolean }
  | { kind: "landing" }
  | { kind: "choice" }
  | { kind: "follower" }
  | { kind: "pair" }
  | { kind: "staff"; session: DeviceSession | null }
  | { kind: "choose"; pairing: Pairing }
  | { kind: "login"; session: DeviceSession; notice?: string }
  | { kind: "fingerprint"; session: DeviceSession; user: CurrentUser }
  | { kind: "home"; session: DeviceSession; user: CurrentUser; inventory: boolean; pos?: boolean };

/**
 * «فرع تابع» على حاسوب (12 ديسمبر 2026): يبيع على قاعدة المركز مباشرة، فيفتح على شاشة البيع.
 * الموبايل يبقى للجرد والنواقص.
 */
export function followerSells(publicSite: boolean, mobile: boolean = isMobileDevice()): boolean {
  // البيع على المركز يمر عبر الموقع العام (app.vellpos.com) وحده.
  return publicSite && !mobile;
}

function errorText(error: unknown, fallback: string): string {
  return error instanceof SetupClientError || error instanceof Error ? error.message || fallback : fallback;
}

/**
 * الملاحظة 21 (30 نوفمبر 2026): واجهة خادم المركز.
 * - أول مرة: «إعداد VellPOS مركزي» (عنوان خادم SQL واسم قاعدة المركز وحسابها والعنوان العام)، برمز الإعداد.
 * - الموبايل: جهاز تابع ← يتبع إدارة مركزية ← دخول مدير ← الفرع الأصيل ← رقم نقطة جديد واسم جديد ← دخول الموظف.
 * - بعد الدخول: الجرد والنواقص على بيانات الفرع في المركز مباشرة، بلا نسخ على الموبايل.
 */
export function CentralHostApp({
  onNavigate = (url: string) => window.location.assign(url),
  phone = false,
  mobile = isPhoneUi(),
}: {
  onNavigate?: (url: string) => void;
  /** موبايل على الموقع العام (app.vellpos.com): شاشة الإعداد بزر «جهاز تابع» وحده. */
  phone?: boolean;
  /**
   * موبايل صغير الشاشة (طلب المالك 13 ديسمبر 2026): بعد الدخول الشاشة الرئيسية للفرع،
   * وأولها بطاقة «الجرد» التي تفتح تطبيق الجرد المصمم للموبايل.
   */
  mobile?: boolean;
} = {}) {
  const [view, setView] = useState<View>({ kind: "loading" });
  const sells = followerSells(phone);
  const phoneHome = mobile && !sells;
  const homeView = (session: DeviceSession, user: CurrentUser): View =>
    ({ kind: "home", session, user, inventory: !sells && !phoneHome, pos: sells });
  const [status, setStatus] = useState<CentralHostStatus | null>(null);
  const staffPhone = Boolean(status?.staffEntry) && mobilePlatform() !== null;

  useEffect(() => {
    void refresh();
  }, []);

  // العمل دون اتصال كالحاسوب التابع (21 ديسمبر 2026): المحفوظ، والطابور، والرفع في الخلفية، ونافذة «تحتاج اتصالاً».
  const followerSession = view.kind === "login" || view.kind === "fingerprint" || view.kind === "home" ? view.session : null;
  const signedIn = view.kind === "home" || view.kind === "fingerprint";
  const lastSyncAt = useFollowerOffline(followerSession, signedIn);
  useFollowerReconnect(view.kind === "home" ? view.session : null, followerMe, (session) =>
    setView({ kind: "login", session, notice: RECONNECT_LOGIN_MESSAGE }));

  /** دون اتصال: يكمل بالموظف الداخل إن كان محفوظاً، وإلا شاشة الدخول (دخول دون اتصال). */
  async function openOffline(stored: DeviceSession) {
    reportUnreachable();
    const session: DeviceSession = { ...stored, follower: true };
    const user = await signedInOffline(session.deviceId).catch(() => null);
    setView(user ? homeView(session, user) : { kind: "login", session });
  }

  /** أُرسلت رسالة «حساب آخر أو شركة أخرى» ثم أُغلق التطبيق: يعود إلى قائمة الشركات لا إلى شاشة الدخول. */
  function resumeCloudEntry(): boolean {
    if (!phone || mobilePlatform() === null || !cloudEntrySent()) return false;
    onNavigate(cloudStartUrl);
    return true;
  }

  async function refresh() {
    setView({ kind: "loading" });
    const linked = readFollowerDevice();
    // جهاز مربوط على شبكة ضعيفة لا ينتظر المركز طويلاً، ثم يفتح من المحفوظ. إن عرف التطبيق أن الموقع لا يرد فأقصر.
    const limit = <T,>(work: Promise<T>) => (linked ? orUnreachable(work, isOnline() ? undefined : 2000) : work);
    try {
      const next = await limit(getCentralHostStatus());
      setStatus(next);
      if (!next.configured) {
        setView(phone
          ? { kind: "error", message: "الموقع لم يُربط بالإدارة المركزية بعد. أكمل إعداد الموقع من حاسوب أولاً." }
          : { kind: "setup", admin: false });
        return;
      }
      // أيقونة iPhone المثبتة: تخزينها منفصل عن Safari، فتأخذ ربط الجهاز من رمز التثبيت عند أول فتح.
      await takeInstalledLink(Boolean(readFollowerDevice()), saveFollowerDevice);
      // ضاع الربط من تخزين المتصفح: يعود الجهاز لنقطته نفسها بلا إعداد.
      if (!readFollowerDevice()) {
        const restored = await restoreFollowerDevice();
        if (restored?.deviceId) saveFollowerDevice({ ...restored, follower: true });
      }
      const stored = readFollowerDevice();
      const linkTicket = linkTicketFromUrl();
      if (linkTicket) clearLinkTicketFromUrl();
      if (!stored) {
        // QR ربط جهاز من صفحة البائع (‎/?link=‎): بلا رمز شركة ولا مدير، اختيار الفرع فقط.
        if (next.companyJoin && linkTicket) {
          setView({ kind: "choose", pairing: await startPairingByLink(linkTicket) });
          return;
        }
        // دخول الموظف برسالة واتساب: من تطبيق VELLPOS (‎/?staff=1‎)، أو عودة من واتساب بعد إرسال الرسالة.
        if (phone && mobilePlatform() !== null && (staffEntryFromUrl() || staffEntryPending())) {
          setView({ kind: "staff", session: null });
          return;
        }
        if (resumeCloudEntry()) return;
        // رابط QR من حاسوب الشركة (‎/?join=‎): مباشرة إلى ربط الجهاز برمز الشركة.
        if (next.companyJoin && joinCodeFromUrl()) {
          setView({ kind: "pair" });
          return;
        }
        // الموبايل: شاشة الإعداد بزر «جهاز تابع» وحده. خادم المركز: أي جهاز غير مربوط يبدأ جهازاً تابعاً.
        setView(phone ? { kind: "choice" } : { kind: "follower" });
        return;
      }
      const device = await limit(currentFollower({ ...stored, follower: true }));
      if (!device) {
        clearFollowerDevice();
        setView(phone ? { kind: "choice" } : { kind: "follower" });
        return;
      }
      const session = { ...device, deviceToken: stored.deviceToken, follower: true };
      saveFollowerDevice(session);
      void prepareAppleInstall(session);
      const user = await limit(followerMe(session));
      if (user) await confirmUserOnline(session.deviceId, user).catch(() => undefined);
      await saveSignedIn(session.deviceId, user?.userId ?? null).catch(() => undefined);
      if (!user && !staffEntryPending() && resumeCloudEntry()) return;
      setView(user ? homeView(session, user) : { kind: next.staffEntry && staffEntryPending() ? "staff" : "login", session });
    } catch (error) {
      if (linked && error instanceof CentralUnreachableError) {
        await openOffline(linked);
        return;
      }
      if (error instanceof DeviceStoppedError) {
        if (linked) await saveSignedIn(linked.deviceId, null).catch(() => undefined);
        setView({ kind: "stopped", message: error.message });
        return;
      }
      setView({ kind: "error", message: errorText(error, "تعذر الاتصال بخادم المركز.") });
    }
  }

  /** كما في التطبيق القديم: بعد الدخول بكلمة المرور (أو برسالة واتساب) يُعرض تفعيل البصمة مرة، إن دعمها الجهاز. */
  function offerFingerprint(session: DeviceSession, signedInUser: CurrentUser) {
    const home = () => setView(homeView(session, signedInUser));
    if (fingerprintOwner(session.deviceId) || fingerprintDismissed(session.deviceId)) { home(); return; }
    void fingerprintSupported().then((supported) => {
      if (supported) setView({ kind: "fingerprint", session, user: signedInUser });
      else home();
    });
  }

  async function logout(session: DeviceSession) {
    await leaveOnLogout(session);
    await saveSignedIn(session.deviceId, null).catch(() => undefined);
    if (isOnline()) await orUnreachable(followerLogout(session)).catch(() => undefined);
    setView({ kind: "login", session });
  }

  const user = view.kind === "home" ? view.user : null;
  return (
    <div className={`app central-host-app${view.kind === "home" && (view.pos || phoneHome || (view.inventory && sells)) ? " central-host-full" : ""}`}>
      <header className="topbar">
        <div className="brand">
          <span className="brand-ar">VellPOS</span>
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
          {view.kind === "home" && isAdmin(view.user) ? <CloudAccountButton session={view.session} /> : null}
          {/* على الهاتف يبقى الهيدر كما كان: الإنذار والشكاوى أعلى الشاشة الرئيسية بدلاً منه. */}
          {view.kind === "home" && !mobile ? <SecretItemsAlarm session={view.session} /> : null}
          {view.kind === "home" && !mobile ? <ComplaintsBadge session={view.session} /> : null}
          {view.kind === "home" ? <IncomingCashBadge session={view.session} /> : null}
          {view.kind === "home" && phoneHome ? <RefreshButton /> : null}
          {view.kind === "home" && phoneHome ? (
            <button
              className="topbar-pill topbar-home"
              type="button"
              aria-label="الرئيسية"
              onClick={() => {
                setView({ ...view, inventory: false, pos: false });
                window.dispatchEvent(new Event("xtrapos-home"));
              }}
            >
              <Home aria-hidden="true" /><span>الرئيسية</span>
            </button>
          ) : null}
          <div id="app-back-slot" />
          {view.kind === "home" ? (
            <button className="topbar-logout" type="button" aria-label="تسجيل خروج" onClick={() => void logout(view.session)}><LogOut aria-hidden="true" /><span>تسجيل خروج</span></button>
          ) : null}
        </div>
      </header>
      {followerSession ? <FollowerOfflineStrip lastSyncAt={lastSyncAt} signedIn={signedIn} /> : null}
      <GlobalWaiting />
      {view.kind === "home" && isAdmin(view.user) ? <CloudNoticeBar session={view.session} /> : null}
      {followerSession ? <OnlineRequiredHost /> : null}
      <main className="workspace">
        {view.kind === "loading" ? <StatusScreen title="VellPOS" message="جاري الاتصال بالمركز" /> : null}
        {view.kind === "error" ? (
          <StatusScreen title="VellPOS" message={view.message} actionLabel="إعادة المحاولة" onAction={() => void refresh()} />
        ) : null}
        {view.kind === "stopped" ? <StoppedDeviceScreen message={view.message} onRetry={() => void refresh()} /> : null}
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
        {view.kind === "choice" ? (
          <SetupChoiceScreen
            followerOnly
            onIndependent={() => undefined}
            onCentral={() => undefined}
            onPoint={() => setView({ kind: "follower" })}
          />
        ) : null}
        {view.kind === "follower" ? (
          <FollowerStartScreen
            centralOrigin={status?.publicOrigin ?? window.location.origin}
            onSameCentral={() => setView({ kind: "pair" })}
            onNavigate={onNavigate}
            onStaffPhone={staffPhone ? () => setView({ kind: "staff", session: null }) : undefined}
            onCentralSettings={phone ? undefined : () => setView({ kind: "landing" })}
          />
        ) : null}
        {view.kind === "pair" ? (
          <PairScreen
            companyJoin={Boolean(status?.companyJoin)}
            onStaffPhone={staffPhone ? () => setView({ kind: "staff", session: null }) : undefined}
            onBack={() => setView({ kind: "follower" })}
            onPaired={(pairing) => setView({ kind: "choose", pairing })}
          />
        ) : null}
        {view.kind === "staff" ? (
          <StaffPhoneEntryScreen
            session={view.session}
            onBack={() => {
              if (view.session) setView({ kind: "login", session: view.session });
              else if (staffEntryFromUrl()) onNavigate("/");
              else setView({ kind: "follower" });
            }}
            onSignedIn={(session, signedIn) => {
              void prepareAppleInstall(session);
              offerFingerprint(session, signedIn);
            }}
          />
        ) : null}
        {view.kind === "choose" ? (
          <ChooseBranchScreen
            pairing={view.pairing}
            onBack={() => setView({ kind: "pair" })}
            onRegistered={(registered) => {
              const session = { ...registered, follower: true };
              saveFollowerDevice(session);
              setView({ kind: "login", session });
              void prepareAppleInstall(session);
            }}
          />
        ) : null}
        {view.kind === "login" ? (
          <FollowerLoginScreen
            session={view.session}
            notice={view.notice}
            onStopped={(message) => setView({ kind: "stopped", message })}
            onStaffPhone={staffPhone ? () => setView({ kind: "staff", session: view.session }) : undefined}
            onSignedIn={(signedIn, withPassword) => {
              if (withPassword) offerFingerprint(view.session, signedIn);
              else setView(homeView(view.session, signedIn));
            }}
          />
        ) : null}
        {view.kind === "fingerprint" ? (
          <EnableFingerprintScreen
            session={view.session}
            user={view.user}
            onDone={() => setView(homeView(view.session, view.user))}
          />
        ) : null}
        {view.kind === "home" ? <PunchNowSheet session={view.session} userId={view.user.userId} /> : null}
        {view.kind === "home" ? (
          view.pos ? (
            <PosScreen
              session={view.session}
              user={view.user}
              onBack={() => setView({ ...view, pos: false, inventory: false })}
            />
          ) : view.inventory ? (
            <InventoryScreen
              session={view.session}
              permissions={view.user.permissions}
              userName={view.user.displayName}
              onBack={() => setView({ ...view, inventory: false })}
            />
          ) : phoneHome ? (
            <HomeScreen
              session={view.session}
              user={view.user}
              pending={false}
              onLogout={() => void logout(view.session)}
              onReset={() => void refresh()}
              onInventory={() => setView({ ...view, inventory: true })}
            />
          ) : (
            <section className="card">
              <ScreenHeader title="الرئيسية" />
              <header className="card-header">
                <p>{view.session.branchName} — {view.session.stationName} (نقطة رقم {view.session.stationNumber})</p>
              </header>
              <div className="wizard-actions">
                {sells ? (
                  <button className="primary-button" type="button" onClick={() => setView({ ...view, pos: true, inventory: false })}>البيع</button>
                ) : null}
                <button className={sells ? "ghost-button" : "primary-button"} type="button" onClick={() => setView({ ...view, inventory: true })}>الجرد والنواقص</button>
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
  const [pending, setPending] = useState(false);
  const [error, setError] = useState("");

  async function submit(event: FormEvent) {
    event.preventDefault();
    // عنوان الموقع ثابت: هو العنوان المفتوح الآن.
    const origin = normalizeAddress(window.location.origin);
    if (!origin) {
      setError("افتح الإعداد من عنوان الموقع الآمن https://app.vellpos.com");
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
      <ScreenHeader title={admin ? "تغيير إعداد قاعدة المركز" : "إعداد VellPOS مركزي"} onBack={onCancel} />
      <header className="card-header">
        <p>
          {admin
            ? "أدخل بيانات مدير المركز، ثم عنوان قاعدة المركز الجديد."
            : "أول إعداد للموقع: عنوان خادم قاعدة المركز واسمها، وحساب الدخول إليها."}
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
        <label className="field"><span>عنوان خادم قاعدة البيانات</span><input value={server} onChange={(event) => setServer(event.target.value)} placeholder="عنوان الخادم" dir="ltr" disabled={pending} /></label>
        <label className="field"><span>المنفذ</span><input value={port} onChange={(event) => setPort(event.target.value)} inputMode="numeric" placeholder="1433" dir="ltr" disabled={pending} /></label>
        <label className="field"><span>اسم قاعدة المركز</span><input value={databaseName} onChange={(event) => setDatabaseName(event.target.value)} dir="ltr" disabled={pending} /></label>
        <label className="field"><span>مستخدم قاعدة البيانات</span><input value={username} onChange={(event) => setUsername(event.target.value)} autoComplete="off" dir="ltr" disabled={pending} /></label>
        <label className="field"><span>كلمة مرور قاعدة البيانات</span><input type="password" value={password} onChange={(event) => setPassword(event.target.value)} autoComplete="new-password" disabled={pending} /></label>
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
        <p>الموقع يعمل على قاعدة المركز. افتح هذا العنوان من أي حاسوب أو موبايل لإعداده جهازاً تابعاً.</p>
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

function PairScreen({ companyJoin, onBack, onPaired, onStaffPhone }: {
  companyJoin: boolean;
  onBack: () => void;
  onPaired: (pairing: Pairing) => void;
  onStaffPhone?: () => void;
}) {
  const [joinCode, setJoinCode] = useState(() => joinCodeFromUrl());
  const [company, setCompany] = useState("");
  const [username, setUsername] = useState("");
  const [password, setPassword] = useState("");
  const [pending, setPending] = useState(false);
  const [error, setError] = useState("");

  async function checkCompany(event: FormEvent) {
    event.preventDefault();
    setPending(true);
    setError("");
    try {
      const found = await findCompany(joinCode.trim());
      setCompany(found.companyName);
    } catch (failure) {
      setError(errorText(failure, "تعذر التحقق من رمز الشركة."));
    } finally {
      setPending(false);
    }
  }

  async function submit(event: FormEvent) {
    event.preventDefault();
    setPending(true);
    setError("");
    try {
      onPaired(await startPairing(username.trim(), password, companyJoin ? joinCode.trim() : undefined));
    } catch (failure) {
      setError(errorText(failure, "تعذر دخول المدير."));
      setPending(false);
    }
  }

  // الموقع العام: رمز الشركة أولاً (أو QR من حاسوب الشركة)، فيعرف الموقع مركزها.
  if (companyJoin && !company) {
    return (
      <section className="card">
        <ScreenHeader title="رمز الشركة" onBack={onBack} />
        <header className="card-header"><p>اكتب رمز الشركة كما يظهر على حاسوبها (الإعدادات ← ترخيص VellPOS)، أو امسح QR من هناك.</p></header>
        <form className="form" onSubmit={(event) => void checkCompany(event)}>
          <label className="field">
            <span>رمز الشركة</span>
            <input
              dir="ltr"
              value={joinCode}
              placeholder="XJ-XXXX-XXXX"
              onChange={(event) => setJoinCode(event.target.value.toUpperCase().replace(/[^A-Z0-9-]/g, "").slice(0, 20))}
              autoComplete="off"
              autoCapitalize="characters"
              spellCheck={false}
              disabled={pending}
            />
          </label>
          {error ? <p className="form-error" role="alert">{error}</p> : null}
          <div className="wizard-actions">
            <button className="primary-button" type="submit" disabled={pending || joinCode.replace(/[^A-Z0-9]/g, "").length < 8}>
              {pending ? "جاري التحقق..." : "متابعة"}
            </button>
          </div>
          {onStaffPhone ? <button className="ghost-button" type="button" disabled={pending} onClick={onStaffPhone}>ما عندي رمز: الدخول برسالة واتساب</button> : null}
        </form>
      </section>
    );
  }

  return (
    <section className="card">
      <ScreenHeader title="ربط الجهاز بالمركز" onBack={companyJoin ? () => { setCompany(""); setError(""); } : onBack} />
      <header className="card-header">
        {company ? <p className="follower-company">{company}</p> : null}
        <p>يدخل مدير المركز ليختار الفرع الأصيل لهذا الجهاز.</p>
      </header>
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
  const previous = previousPoints(pairing.previous, !mobilePlatform());
  const [fresh, setFresh] = useState(previous.length === 0);
  const [name, setName] = useState(`${mobilePlatform() ? "موبايل" : "حاسوب"} ${pairing.nextPosNumber}`);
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
      onRegistered(await registerFollower(pairing.pairingToken, branchId, name.trim(), mobilePlatform() ?? "desktop", pairing.joinCode));
    } catch (failure) {
      setError(errorText(failure, "تعذر ربط هذا الجهاز."));
      setPending(false);
    }
  }

  async function goBackTo(point: PreviousPoint) {
    setPending(true);
    setError("");
    try {
      onRegistered(await returnToPoint(pairing.pairingToken, point, mobilePlatform() ?? "desktop", pairing.joinCode));
    } catch (failure) {
      setError(errorText(failure, "تعذر الرجوع إلى هذه النقطة."));
      setPending(false);
    }
  }

  if (!fresh) {
    return (
      <section className="card">
        <ScreenHeader title="نقطة هذا الجهاز" onBack={onBack} />
        {pairing.companyName ? <header className="card-header"><p className="follower-company">{pairing.companyName}</p></header> : null}
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <PreviousPointPicker points={previous} pending={pending} onPick={(point) => void goBackTo(point)} onNew={() => { setError(""); setFresh(true); }} />
      </section>
    );
  }

  return (
    <section className="card">
      <ScreenHeader title="الفرع الأصيل" onBack={previous.length ? () => setFresh(false) : onBack} />
      {pairing.companyName ? <header className="card-header"><p className="follower-company">{pairing.companyName}</p></header> : null}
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

const LOGIN_LETTERS_KEY = "xtrapos.loginLetters";

function readLoginLetters(): boolean {
  try { return localStorage.getItem(LOGIN_LETTERS_KEY) === "1"; } catch { return false; }
}

function saveLoginLetters(next: boolean) {
  try { localStorage.setItem(LOGIN_LETTERS_KEY, next ? "1" : "0"); } catch { /* بلا تخزين: الاختيار لهذه المرة فقط. */ }
}

function FollowerLoginScreen({ session, notice = "", onStopped, onStaffPhone, onSignedIn }: { session: DeviceSession; notice?: string; onStopped: (message: string) => void; onStaffPhone?: () => void; onSignedIn: (user: CurrentUser, withPassword: boolean) => void }) {
  const [username, setUsername] = useState("");
  const [password, setPassword] = useState("");
  const passwordRef = useRef<HTMLInputElement>(null);
  // لوحة الهاتف: أرقام أولاً، وزر يبدّلها إلى الأحرف ويُحفظ على الجهاز (المالك 2 يناير 2027).
  const [letters, setLetters] = useState(readLoginLetters);
  const lastField = useRef<HTMLInputElement | null>(null);
  const phoneKeys = isPhoneUi() ? (letters ? "text" : "numeric") : undefined;
  const [pending, setPending] = useState(false);
  const [error, setError] = useState(notice);
  const [fingerprint, setFingerprint] = useState<string | null>(null);

  useEffect(() => {
    const owner = fingerprintOwner(session.deviceId);
    if (!owner) return;
    let active = true;
    void fingerprintSupported().then((supported) => { if (active && supported) setFingerprint(owner); });
    return () => { active = false; };
  }, [session.deviceId]);

  function toggleLetters() {
    const next = !letters;
    setLetters(next);
    saveLoginLetters(next);
    const field = lastField.current ?? document.querySelector<HTMLInputElement>("#employee-login-username");
    if (!field) return;
    // الهاتف يغيّر نوع لوحته عند إعادة التركيز فقط.
    field.inputMode = next ? "text" : "numeric";
    field.blur();
    requestAnimationFrame(() => field.focus());
  }

  async function loginWithFingerprint() {
    setPending(true);
    setError("");
    try {
      let user: CurrentUser | null = null;
      if (isOnline()) {
        try {
          user = await fingerprintLogin(session);
        } catch (failure) {
          if (!(failure instanceof CentralUnreachableError)) throw failure;
          reportUnreachable();
        }
      }
      user ??= await offlineFingerprintLogin(session);
      if (!user) {
        setError("لا اتصال بالمركز، ولم تُستعمل البصمة على هذا الجهاز وهو متصل خلال آخر 7 أيام. اتصل بالإنترنت ثم ادخل.");
        setPending(false);
        return;
      }
      await saveSignedIn(session.deviceId, user.userId).catch(() => undefined);
      onSignedIn(user, false);
    } catch (failure) {
      if (failure instanceof DeviceStoppedError) { onStopped(failure.message); return; }
      setError(errorText(failure, "تعذر الدخول بالبصمة."));
      if (!fingerprintOwner(session.deviceId)) setFingerprint(null);
      setPending(false);
    }
  }

  async function submit(event: FormEvent) {
    event.preventDefault();
    setPending(true);
    setError("");
    try {
      const user = await orUnreachable(followerLogin(session, username.trim(), password), 15_000);
      await rememberOnlineLogin(session.deviceId, username, password, user).catch(() => undefined);
      await saveSignedIn(session.deviceId, user.userId).catch(() => undefined);
      onSignedIn(user, true);
    } catch (failure) {
      if (failure instanceof CentralUnreachableError) {
        reportUnreachable();
        const result = await offlineLogin(session.deviceId, username, password).catch(() => ({ outcome: "unknown" as const }));
        if (result.outcome === "ok") {
          await saveSignedIn(session.deviceId, result.user.userId).catch(() => undefined);
          // «false»: تفعيل البصمة يحتاج المركز، فلا يُعرض الآن.
          onSignedIn(result.user, false);
          return;
        }
        setError(offlineLoginMessage(result));
        setPending(false);
        return;
      }
      // المركز رفض الدخول: لا دخول دون اتصال بهذا الاسم حتى يدخل متصلاً من جديد.
      await forgetOfflineLogin(session.deviceId, username).catch(() => undefined);
      if (failure instanceof DeviceStoppedError) { onStopped(failure.message); return; }
      setError(errorText(failure, "تعذر تسجيل الدخول."));
      setPending(false);
    }
  }

  return (
    <section className="card follower-login" data-idle-screen={pending ? undefined : "login"}>
      <ScreenHeader title="تسجيل الدخول" />
      <header className="card-header login-place">
        <strong>{session.businessName}</strong>
        <p>{session.branchName} — {session.stationName} (نقطة رقم {session.stationNumber})</p>
      </header>
      <form className="form" onSubmit={(event) => void submit(event)} onFocus={(event) => { if (event.target instanceof HTMLInputElement) lastField.current = event.target; }}>
        <EmployeeNumberField
          id="employee-login-username"
          label="اسم المستخدم"
          session={session}
          value={username}
          onChange={setUsername}
          onPicked={() => passwordRef.current?.focus()}
          disabled={pending}
          inputMode={phoneKeys}
        />
        <label className="field"><span>كلمة المرور</span><input id="employee-login-password" ref={passwordRef} name="password" type="password" inputMode={phoneKeys} value={password} onChange={(event) => setPassword(event.target.value)} autoComplete="current-password" disabled={pending} /></label>
        {phoneKeys ? (
          <button className="login-keys-toggle" type="button" aria-pressed={letters} onMouseDown={(event) => event.preventDefault()} onClick={toggleLetters}>
            <Keyboard aria-hidden="true" />{letters ? "إظهار لوحة الأرقام" : "إظهار لوحة الأحرف"}
          </button>
        ) : null}
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <div className="wizard-actions">
          <button className="primary-button" type="submit" disabled={pending || !username.trim() || !password}>{pending ? "جاري الدخول..." : "دخول"}</button>
        </div>
        {fingerprint ? (
          <button className="ghost-button fingerprint-login" type="button" disabled={pending} onClick={() => void loginWithFingerprint()}>
            الدخول بالبصمة ({fingerprint})
          </button>
        ) : null}
        {onStaffPhone ? <button className="ghost-button" type="button" disabled={pending} onClick={onStaffPhone}>الدخول برسالة واتساب</button> : null}
        <CloudLoginLink session={session} otherOnly={Boolean(onStaffPhone)} />
        <InstallAppButton />
      </form>
    </section>
  );
}

/** كما في التطبيق القديم: «تفعيل الدخول بالبصمة» بعد الدخول بكلمة المرور، مرة لكل جهاز. */
function EnableFingerprintScreen({ session, user, onDone }: { session: DeviceSession; user: CurrentUser; onDone: () => void }) {
  const [pending, setPending] = useState(false);
  const [error, setError] = useState("");

  async function enable() {
    setPending(true);
    setError("");
    try {
      await enableFingerprint(session, user);
      onDone();
    } catch (failure) {
      setError(errorText(failure, "تعذر تفعيل الدخول بالبصمة."));
      setPending(false);
    }
  }

  return (
    <section className="card">
      <ScreenHeader title="الدخول بالبصمة" />
      <header className="card-header">
        <p>فعّل الدخول بالبصمة أو الوجه على هذا الموبايل، فتدخل بعدها بلا كلمة مرور.</p>
      </header>
      <div className="form">
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <button className="primary-button" type="button" disabled={pending} onClick={() => void enable()}>{pending ? "جاري التفعيل..." : "تفعيل الدخول بالبصمة"}</button>
        <button className="ghost-button" type="button" disabled={pending} onClick={() => { dismissFingerprint(session.deviceId); onDone(); }}>ليس الآن</button>
      </div>
    </section>
  );
}
