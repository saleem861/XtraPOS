import { leaveOnLogout } from "./attendance/autoPunch";
import { Home, LogOut, UserRound } from "lucide-react";
import { CentralLinkBadge } from "./components/CentralLinkBadge";
import { FollowerConnectionBadge } from "./offline/FollowerConnectionBadge";
import { installOfflineGuard, OnlineRequiredHost } from "./offline/onlineRequired";
import { useFollowerOffline } from "./offline/useFollowerOffline";
import { RECONNECT_LOGIN_MESSAGE, useFollowerReconnect } from "./offline/useFollowerReconnect";
import { isOnline, reportUnreachable } from "./offline/connection";
import {
  confirmUserOnline,
  forgetOfflineLogin,
  offlineLogin,
  offlineLoginMessage,
  rememberOnlineLogin,
  saveSignedIn,
  signedInOffline,
} from "./offline/offlineLogin";
import { IncomingCashBadge } from "./components/IncomingCashBadge";
import { SecretItemsAlarm } from "./components/SecretItems";
import { ComplaintsBadge } from "./components/CustomerFeedback";
import { useEffect, useRef, useState } from "react";
import {
  claimLocalDeviceRegistration,
  createBranch,
  createFirstAdmin,
  getCurrentDevice,
  getCurrentUser,
  getSetupStatus,
  changePassword,
  login,
  logout,
  sendHeartbeat,
  DeviceStoppedError,
  SetupClientError,
} from "./api/client";
import { AdminSetupScreen } from "./components/AdminSetupScreen";
import { BrandHandoff, hasSetupHandoff, markSetupHandoff } from "./components/BrandHandoff";
import { HomeScreen } from "./components/HomeScreen";
import { PunchNowSheet } from "./components/PunchNowSheet";
import { CloudAccountButton } from "./components/CloudAccount";
import { CloudNoticeBar, isAdmin } from "./components/CloudNotice";
import { LoginScreen } from "./components/LoginScreen";
import { PasswordChangeScreen } from "./components/PasswordChangeScreen";
import { SetupChoiceScreen } from "./components/SetupChoiceScreen";
import { SetupLicenseDone } from "./components/SetupLicenseDone";
import { SetupProgressScreen } from "./components/SetupProgressScreen";
import { SetupWizard } from "./components/SetupWizard";
import { StatusScreen } from "./components/StatusScreen";
import { StoppedDeviceScreen } from "./components/StoppedDeviceScreen";
import { UnregisteredDeviceScreen } from "./components/UnregisteredDeviceScreen";
import { asDeviceSession } from "./storage/deviceSession";
import { clearPersistedDevice, loadPersistedDevice, savePersistedDevice } from "./storage/deviceConfig";
import { registerSecondaryDevice } from "./setup/secondaryDevice";
import {
  emptyBranchSetup,
  SETUP_STEPS,
  type BranchSetupInput,
  type AdminSetupInput,
  type CurrentUser,
  type DeviceSession,
  type SetupStepId,
  type SetupStepState,
  type SetupLicenseOutcome,
  type SetupStreamEvent,
} from "./types/setup";
import { clearSetupProgress, readSetupProgress } from "./setup/setupProgress";
import { localAppOriginMatches, localPosAfterSetup, probeLocalAgentStatus, type LocalBranchConfiguration } from "./setup/branchAgentLocal";
import { visibleSteps } from "./setup/wizardFlow";
import { GlobalWaiting } from "./components/GlobalWaiting";
import { CentralHostApp } from "./components/CentralHostApp";
import { FollowerBranchSetup } from "./components/FollowerBranchSetup";
import {
  clearFollowerDevice,
  clearLinkTicketFromUrl,
  currentFollower,
  linkTicketFromUrl,
  orUnreachable,
  readFollowerDevice,
  saveFollowerDevice,
  createCounterDatabase,
  type CounterDatabaseInput,
} from "./api/centralHost";
import { isMobileDevice, isPhoneUi } from "./centralHost/mobile";
import { returnToPosScreen } from "./customerDisplay/posWindowPlacement";

type Phase =
  | { kind: "loading" }
  | { kind: "centralHost" }
  | { kind: "phone" }
  | { kind: "followerSetup"; linkTicket?: string }
  | { kind: "offline" }
  | { kind: "error"; message: string }
  | { kind: "stopped"; message: string }
  | { kind: "choice"; configuredBranch?: LocalBranchConfiguration | null; localAppUrl?: string | null }
  | { kind: "wizard" }
  | {
      kind: "progress";
      steps: Record<SetupStepId, SetupStepState>;
      error: string;
      running: boolean;
      existingBranch: { name: string; code: string } | null;
      remoteCompleted?: string;
    }
  | { kind: "handoff" }
  | { kind: "licenseDone"; event: SetupStreamEvent; license: SetupLicenseOutcome }
  | { kind: "unregistered"; intent?: "join" | "independent" | "central" }
  | { kind: "adminSetup"; session: DeviceSession; pending: boolean; error: string }
  | { kind: "login"; session: DeviceSession; pending: boolean; error: string }
  | { kind: "passwordChange"; session: DeviceSession; user: CurrentUser; pending: boolean; error: string }
  | { kind: "home"; session: DeviceSession; user: CurrentUser; pending: boolean };

function branchIdentity(device: unknown): { name: string; code: string } {
  if (!device || typeof device !== "object") {
    return { name: "", code: "" };
  }

  const record = device as Record<string, unknown>;
  return {
    name: typeof record.branchName === "string" ? record.branchName.trim() : "",
    code: typeof record.branchCode === "string" ? record.branchCode.trim() : "",
  };
}

function signedInPhase(session: DeviceSession, user: CurrentUser | null): Phase {
  if (!user) {
    return { kind: "login", session, pending: false, error: "" };
  }

  return user.mustChangePassword
    ? { kind: "passwordChange", session, user, pending: false, error: "" }
    : { kind: "home", session, user, pending: false };
}

function pendingSteps(): Record<SetupStepId, SetupStepState> {
  return Object.fromEntries(SETUP_STEPS.map((step) => [step.id, "pending"])) as Record<
    SetupStepId,
    SetupStepState
  >;
}

function markActiveAsError(steps: Record<SetupStepId, SetupStepState>): Record<SetupStepId, SetupStepState> {
  const next = { ...steps };
  for (const step of SETUP_STEPS) {
    if (next[step.id] === "active") {
      next[step.id] = "error";
    }
  }
  return next;
}

function readOnboardingAuthorization() {
  const prefix = "#onboard=";
  if (!window.location.hash.startsWith(prefix) || window.location.hash.length < prefix.length + 32) {
    return "";
  }

  const token = decodeURIComponent(window.location.hash.slice(prefix.length));
  window.history.replaceState(null, "", window.location.pathname + window.location.search);
  return token;
}

function isSetupForced(): boolean {
  return new URLSearchParams(window.location.search).get("setup") === "1";
}

function defaultNavigate(url: string) {
  window.location.replace(url);
}

const OFFLINE_AUTO_RETRIES = 40;

export default function App({ onNavigate = defaultNavigate }: { onNavigate?: (url: string) => void } = {}) {
  // شاشة الزبون نافذة ثانية من نفس التطبيق على الشاشة الثانية، فقد يفتح Chrome التطبيق لاحقاً عليها.
  // عند فتح التطبيق تعود النافذة الرئيسية إلى شاشة نقطة البيع التي فُتحت منها شاشة الزبون آخر مرة.
  useEffect(() => {
    returnToPosScreen();
  }, []);

  useEffect(() => {
    function onKey(event: KeyboardEvent) {
      if (event.key !== "Enter" || event.shiftKey || event.altKey || event.ctrlKey || event.metaKey) return;
      const target = event.target;
      if (!(target instanceof HTMLInputElement || target instanceof HTMLSelectElement)) return;
      if (target.type === "button" || target.type === "submit" || target.type === "checkbox") return;
      if (target.closest(".pos-screen") && !target.closest(".debt-screen")) return;
      // شاشات ترتّب Enter بنفسها (فاتورة الشراء: رقم الصنف ← الكمية ← التكلفة ← رقم الصنف).
      if (target.closest("[data-own-enter]")) return;
      const root = target.closest("form, section, .card") ?? document.body;
      const fields = [...root.querySelectorAll<HTMLElement>("input, select, textarea")].filter((field) => {
        if (field instanceof HTMLInputElement && (field.type === "hidden" || field.type === "button" || field.type === "submit")) return false;
        return !field.hasAttribute("disabled") && field.tabIndex !== -1;
      });
      const index = fields.indexOf(target);
      const next = fields[index + 1];
      if (!next) return;
      event.preventDefault();
      next.focus();
    }
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, []);

  const [phase, setPhase] = useState<Phase>({ kind: "loading" });
  const [draft, setDraft] = useState<BranchSetupInput>(emptyBranchSetup);
  const [wizardIndex, setWizardIndex] = useState(0);
  const setupAuthorization = useRef("");
  const onboardingAuthorization = useRef(readOnboardingAuthorization());
  const organizationReady = useRef(false);
  const runId = useRef(0);
  const counterSetup = useRef(false);
  const offlineAttempts = useRef(0);

  // برنامج الفرع قد يكون ما زال يبدأ (بعد تشغيل الجهاز أو بلا إنترنت): يُعاد الاتصال تلقائياً
  // كل 3 ثوانٍ لمدة دقيقتين قبل إظهار زر «إعادة المحاولة».
  useEffect(() => {
    if (phase.kind !== "offline") {
      if (phase.kind !== "loading") offlineAttempts.current = 0;
      return;
    }
    if (offlineAttempts.current >= OFFLINE_AUTO_RETRIES) return;
    const timer = window.setTimeout(() => {
      offlineAttempts.current += 1;
      void refresh();
    }, 3000);
    return () => window.clearTimeout(timer);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [phase]);

  // جهاز تابع: مراقبة الطلبات تبدأ قبل أول طلب، فلا يبقى طلب معلّق على شبكة ضعيفة يحبس ما بعده.
  useEffect(() => (readFollowerDevice() ? installOfflineGuard() : undefined), []);

  useEffect(() => {
    void refresh();
  }, []);

  async function refresh() {
    if (hasSetupHandoff() && !isSetupForced()) {
      setPhase({ kind: "handoff" });
      return;
    }
    setPhase({ kind: "loading" });
    try {
      let status: Awaited<ReturnType<typeof getSetupStatus>>;
      try {
        const starting = getSetupStatus();
        // جهاز تابع على شبكة ضعيفة: لا ينتظر الموقع طويلاً.
        status = await (readFollowerDevice() ? orUnreachable(starting) : starting);
      } catch (error) {
        // الجهاز التابع بلا اتصال (21 ديسمبر 2026): يفتح من المحفوظ على الجهاز بدل شاشة «تعذر الاتصال».
        const storedFollower = readFollowerDevice();
        if (storedFollower) {
          // الهاتف له واجهته، وهي تفتح من المحفوظ بنفسها.
          if (isMobileDevice()) {
            reportUnreachable();
            setPhase({ kind: "phone" });
            return;
          }
          await openFollowerOffline(storedFollower);
          return;
        }
        throw error;
      }
      // الملاحظة 21: هذه الصفحة على خادم المركز (يعمل على قاعدة المركز مباشرة، للموبايل الجهاز التابع).
      if (status.status === "CentralHost") {
        setPhase({ kind: "centralHost" });
        return;
      }
      // Android وiOS: الموبايل جهاز تابع فقط، يعمل على المركز مباشرة من نفس الموقع.
      if (isMobileDevice()) {
        setPhase({ kind: "phone" });
        return;
      }
      // «فرع تابع» على حاسوب أو تابليت (قرار المالك 13 ديسمبر 2026): تطبيق الفرع كاملاً بكل شاشاته،
      // وكل بياناته من المركز مباشرة باسم الفرع المربوط ورقم واسم النقطة التابعة.
      const follower = readFollowerDevice();
      const linkTicket = linkTicketFromUrl();
      if (linkTicket) clearLinkTicketFromUrl();
      if (follower) {
        await openFollower(follower);
        return;
      }
      // QR ربط جهاز من صفحة البائع (طلب المالك 14 ديسمبر 2026): اختيار الفرع والنقطة فقط، بلا رموز ولا مدير.
      if (linkTicket) {
        setPhase({ kind: "followerSetup", linkTicket });
        return;
      }
      const storedEarly = status.status === "DatabaseUnavailable" ? await loadPersistedDevice() : null;
      if (status.status === "DatabaseUnavailable" && storedEarly?.kind === "ready") {
        setPhase({ kind: "offline" });
        return;
      }
      if (status.status === "Error" || status.status === "ConfigurationError" || status.status === "DatabaseUnavailable") {
        setPhase({
          kind: "error",
          message: status.message || "تعذر التحقق من الإعداد.",
        });
        return;
      }

      if (status.status === "Configuring") {
        setPhase({ kind: "error", message: "الإعداد قيد التنفيذ. أعد المحاولة بعد قليل." });
        return;
      }

      const stored = await loadPersistedDevice();
      if (stored.kind === "unreadable") {
        setPhase({ kind: "error", message: "تعذر قراءة إعداد هذا الجهاز. أعد المحاولة، أو استخدم إعادة التهيئة لإعادة التسجيل دون حذف بيانات الفرع." });
        return;
      }

      const ready = status.status === "Configured" || status.status === "ConfiguredButAdminMissing";
      organizationReady.current = ready;
      if (status.status === "NotConfigured") {
        const saved = readSetupProgress();
        if (saved) {
          const steps = visibleSteps(saved.draft);
          const index = Math.max(0, steps.indexOf(saved.step));
          setDraft(saved.draft);
          setWizardIndex(index);
          setPhase({ kind: "wizard" });
          return;
        }
        const localAgent = await probeLocalAgentStatus();
        if (!isSetupForced()
          && localAgent?.configuredBranch
          && localAgent.localAppUrl
          && !localAppOriginMatches(localAgent.localAppUrl)) {
          onNavigate(localAgent.localAppUrl);
          return;
        }
        setPhase({
          kind: "choice",
          configuredBranch: localAgent?.configuredBranch ?? null,
          localAppUrl: localAgent?.localAppUrl ?? null,
        });
        return;
      }

      if (stored.kind === "none") {
        if (ready) {
          const claimed = await claimLocalDeviceRegistration();
          if (claimed) {
            await savePersistedDevice(claimed);
            setPhase({ kind: "login", session: claimed, pending: false, error: "" });
            return;
          }
        }
        setPhase(ready ? { kind: "unregistered", intent: "join" } : { kind: "choice" });
        return;
      }

      const session = stored.session;
      let current: DeviceSession | null;
      try {
        const lookup = await getCurrentDevice(session);
        if (lookup === "revoked") {
          await clearPersistedDevice();
          setPhase({ kind: "choice" });
          return;
        }
        if (lookup === "offline") {
          setPhase({ kind: "offline" });
          return;
        }
        current = lookup;
      } catch {
        setPhase({ kind: "offline" });
        return;
      }

      if (!current) {
        await clearPersistedDevice();
        setPhase({ kind: "choice" });
        return;
      }

      await savePersistedDevice(current);
      void sendHeartbeat(current);

      if (status.status === "ConfiguredButAdminMissing") {
        setPhase({ kind: "adminSetup", session: current, pending: false, error: "" });
        return;
      }

      const user = await getCurrentUser(current);
      setPhase(signedInPhase(current, user));
    } catch {
      setPhase({ kind: "offline" });
    }
  }

  async function openFollower(stored: DeviceSession) {
    let device: DeviceSession | null;
    let user: CurrentUser | null;
    try {
      device = await orUnreachable(currentFollower({ ...stored, follower: true }));
      if (!device) {
        clearFollowerDevice();
        setPhase({ kind: "choice" });
        return;
      }
      user = await orUnreachable(getCurrentUser({ ...device, deviceToken: stored.deviceToken, follower: true }));
    } catch (error) {
      if (error instanceof DeviceStoppedError) {
        await saveSignedIn(stored.deviceId, null).catch(() => undefined);
        setPhase({ kind: "stopped", message: error.message });
        return;
      }
      await openFollowerOffline(stored);
      return;
    }
    const session: DeviceSession = { ...device, deviceToken: stored.deviceToken, follower: true };
    saveFollowerDevice(session);
    if (user) {
      await confirmUserOnline(session.deviceId, user);
      await saveSignedIn(session.deviceId, user.userId);
    } else {
      await saveSignedIn(session.deviceId, null);
    }
    setPhase(signedInPhase(session, user));
  }

  /** الجهاز التابع دون اتصال: يكمل بالمستخدم الداخل إن كان محفوظاً، وإلا شاشة الدخول (دخول دون اتصال). */
  async function openFollowerOffline(stored: DeviceSession) {
    reportUnreachable();
    const session: DeviceSession = { ...stored, follower: true };
    const user = await signedInOffline(session.deviceId).catch(() => null);
    setPhase(user ? { kind: "home", session, user, pending: false } : { kind: "login", session, pending: false, error: "" });
  }

  async function startSetup(input: BranchSetupInput) {
    const id = ++runId.current;
    counterSetup.current = false;
    setDraft(input);
    if (input.deviceRole === "CentralOnly") {
      setPhase({
        kind: "error",
        message: "تم تجهيز إعداد الإدارة المركزية. لم يتم تعديل قاعدة الفرع الحالية ولم يُستورد كتالوج.",
      });
      return;
    }
    if (input.deviceRole === "Secondary") {
      try {
        const session = await registerSecondaryDevice(input);
        savePersistedDevice(session);
        setPhase({
          kind: "error",
          message: "تم ربط هذا الجهاز بخادم الفرع. لا تُخزَّن بيانات SQL على هذا الجهاز.",
        });
      } catch (error) {
        const message = error instanceof SetupClientError ? error.message : "تعذر ربط هذا الجهاز.";
        setPhase({ kind: "error", message });
      }
      return;
    }
    setPhase({ kind: "progress", steps: pendingSteps(), error: "", running: true, existingBranch: null, remoteCompleted: "" });

    try {
      await createBranch(input, (event) => {
        if (runId.current !== id) {
          return;
        }
        applySetupEvent(event);
      }, setupAuthorization.current);
    } catch (error) {
      if (runId.current !== id) {
        return;
      }

      const message = error instanceof SetupClientError ? error.message : "تعذر إكمال الإعداد.";
      if (message.includes("الإعداد الأول اكتمل")) {
        organizationReady.current = true;
        setPhase({ kind: "unregistered", intent: "join" });
        return;
      }

      setPhase((current) =>
        current.kind === "progress"
          ? { ...current, running: false, error: message, steps: markActiveAsError(current.steps), existingBranch: null }
          : current,
      );
    }
  }

  /** «فرع تابع» ← «إنشاء قاعدة بيانات خاصة»: نفس شاشة تقدم الإعداد، والإعداد على خدمة VellPOS في هذا الحاسوب. */
  async function startCounterSetup(input: CounterDatabaseInput, joinCode: string) {
    const id = ++runId.current;
    counterSetup.current = true;
    setPhase({ kind: "progress", steps: pendingSteps(), error: "", running: true, existingBranch: null, remoteCompleted: "" });
    try {
      await createCounterDatabase(input, joinCode || undefined, (event) => {
        if (runId.current !== id) {
          return;
        }
        applySetupEvent(event);
      });
    } catch (error) {
      if (runId.current !== id) {
        return;
      }
      const message = error instanceof SetupClientError ? error.message : "تعذر إنشاء قاعدة هذا الحاسوب.";
      setPhase((current) =>
        current.kind === "progress"
          ? { ...current, running: false, error: message, steps: markActiveAsError(current.steps), existingBranch: null }
          : current,
      );
    }
  }

  async function openLocalPos(event: SetupStreamEvent) {
    markSetupHandoff();
    const localAgent = await probeLocalAgentStatus(1500);
    const target = localPosAfterSetup(localAgent?.localAppUrl);
    if (target) {
      onNavigate(target);
      return;
    }

    const session = asDeviceSession(event.device) ?? await claimLocalDeviceRegistration();
    if (session) {
      try {
        await savePersistedDevice(session);
      } catch {
        // The handoff screen can still claim the session for this tab.
      }
    }

    setDraft((current) => ({ ...current, password: "", confirmPassword: "" }));
    setPhase({ kind: "handoff" });
  }

  function applySetupEvent(event: SetupStreamEvent) {
      if (event.type === "completed") {
        if (event.remoteAgent) {
          clearSetupProgress();
          if (event.license?.state === "activated" || event.license?.state === "failed") {
            // شركة جديدة بالترخيص: رمز الشركة + QR قبل الانتقال لنقطة البيع، فلا تضيع رسالة التفعيل.
            setPhase({ kind: "licenseDone", event, license: event.license });
            return;
          }
          void openLocalPos(event);
          return;
        }
      if (event.alreadyConfigured) {
        setPhase((current) =>
          current.kind === "progress"
            ? {
                ...current,
                running: false,
                error: "",
                existingBranch: branchIdentity(event.device),
              }
            : current,
        );
        return;
      }

      const session = asDeviceSession(event.device);
      if (!session) {
        setPhase((current) =>
          current.kind === "progress"
            ? {
                ...current,
                running: false,
                error: "تعذر حفظ تسجيل الجهاز على هذا الجهاز.",
                steps: markActiveAsError(current.steps),
              }
            : current,
        );
        return;
      }

      try {
        savePersistedDevice(session);
      } catch {
        setPhase((current) =>
          current.kind === "progress"
            ? {
                ...current,
                running: false,
                error: "تم الإعداد، لكن تعذر حفظ تسجيل هذا الجهاز محلياً.",
                steps: current.steps,
              }
            : current,
        );
        return;
      }

      setDraft((current) => ({ ...current, password: "", confirmPassword: "" }));
      markSetupHandoff();
      setPhase({ kind: "handoff" });
      return;
    }

    setPhase((current) => {
      if (current.kind !== "progress") {
        return current;
      }

      if (event.type === "failed") {
        return {
          ...current,
          running: false,
          error: event.message || "تعذر إكمال الإعداد. يمكنك المحاولة مرة أخرى.",
          steps: markActiveAsError(current.steps),
          existingBranch: null,
        };
      }

      if (event.type === "progress" && event.step && event.state) {
        return {
          ...current,
          steps: {
            ...current.steps,
            [event.step]: event.state === "succeeded" ? "done" : "active",
          },
        };
      }

      return current;
    });
  }

  async function submitAdmin(input: AdminSetupInput) {
    if (phase.kind !== "adminSetup" || phase.pending) {
      return;
    }

    const session = phase.session;
    setPhase({ kind: "adminSetup", session, pending: true, error: "" });
    try {
      await createFirstAdmin(session, input, setupAuthorization.current);
      setPhase({ kind: "login", session, pending: false, error: "" });
    } catch (error) {
      const message = error instanceof SetupClientError ? error.message : "تعذر إنشاء حساب مدير النظام.";
      setPhase({ kind: "adminSetup", session, pending: false, error: message });
    }
  }

  async function submitLogin(username: string, password: string) {
    if (phase.kind !== "login" || phase.pending) {
      return;
    }

    const session = phase.session;
    setPhase({ kind: "login", session, pending: true, error: "" });
    try {
      const user = await login(session, username, password);
      if (session.follower) {
        // بصمة الدخول دون اتصال لهذا المستخدم على هذا الجهاز، والمستخدم الداخل حالياً.
        await rememberOnlineLogin(session.deviceId, username, password, user).catch(() => undefined);
        await saveSignedIn(session.deviceId, user.userId).catch(() => undefined);
      }
      setPhase(signedInPhase(session, user));
    } catch (error) {
      if (session.follower && (!(error instanceof SetupClientError) || !isOnline())) {
        // لا اتصال بالمركز: الدخول بالبصمة المحفوظة على هذا الجهاز.
        reportUnreachable();
        const result = await offlineLogin(session.deviceId, username, password).catch(() => ({ outcome: "unknown" as const }));
        if (result.outcome === "ok") {
          await saveSignedIn(session.deviceId, result.user.userId).catch(() => undefined);
          setPhase({ kind: "home", session, user: result.user, pending: false });
          return;
        }
        setPhase({ kind: "login", session, pending: false, error: offlineLoginMessage(result) });
        return;
      }
      if (session.follower) {
        // المركز رفض الدخول: لا دخول دون اتصال بهذا الاسم حتى يدخل متصلاً من جديد.
        await forgetOfflineLogin(session.deviceId, username).catch(() => undefined);
      }
      if (error instanceof DeviceStoppedError) {
        setPhase({ kind: "stopped", message: error.message });
        return;
      }
      const message = error instanceof SetupClientError ? error.message : "تعذر تسجيل الدخول.";
      setPhase({ kind: "login", session, pending: false, error: message });
    }
  }

  async function submitPasswordChange(currentPassword: string, newPassword: string, confirmPassword: string) {
    if (phase.kind !== "passwordChange" || phase.pending) {
      return;
    }

    const session = phase.session;
    setPhase({ ...phase, pending: true, error: "" });
    try {
      const user = await changePassword(session, currentPassword, newPassword, confirmPassword);
      setPhase(signedInPhase(session, user));
    } catch (error) {
      const message = error instanceof SetupClientError ? error.message : "تعذر تغيير كلمة المرور.";
      setPhase({ kind: "passwordChange", session, user: phase.user, pending: false, error: message });
    }
  }

  async function submitLogout() {
    if ((phase.kind !== "home" && phase.kind !== "passwordChange") || phase.pending) {
      return;
    }

    const session = phase.session;
    setPhase({ ...phase, pending: true });
    await leaveOnLogout(session);
    if (session.follower) await saveSignedIn(session.deviceId, null).catch(() => undefined);
    try {
      await logout(session);
    } catch {
      // The login screen is still the safe destination if the request fails.
    }
    setPhase({ kind: "login", session, pending: false, error: "" });
  }

  // الجهاز التابع: العمل دون اتصال (المحفوظ، الطابور، الإشارة، نافذة «تحتاج اتصالاً»).
  const phaseSession = phase.kind === "login" || phase.kind === "home" || phase.kind === "passwordChange" ? phase.session : null;
  const followerSession = phaseSession?.follower ? phaseSession : null;
  const followerSyncAt = useFollowerOffline(followerSession, phase.kind === "home");
  const homeFollower = phase.kind === "home" && followerSession ? followerSession : null;
  useFollowerReconnect(homeFollower, getCurrentUser, (session) =>
    setPhase({ kind: "login", session, pending: false, error: RECONNECT_LOGIN_MESSAGE }));

  if (phase.kind === "centralHost") {
    return <CentralHostApp onNavigate={onNavigate} />;
  }

  if (phase.kind === "phone") {
    return <CentralHostApp phone onNavigate={onNavigate} />;
  }

  const title = phase.kind === "login" || phase.kind === "home" ? "نقاط البيع" : "الإعداد";
  const authenticated = phase.kind === "home" || phase.kind === "passwordChange";
  const sessionUser = authenticated ? phase.user : null;

  return (
    <div className="app">
      <header className="topbar">
        <div className="brand">
          <span className="brand-ar">
            VellPOS
            <svg className="brand-wave" viewBox="0 0 86 10" aria-hidden="true">
              <path d="M2 7 C 16 1, 28 1, 42 6 S 70 11, 84 3" />
            </svg>
          </span>
          <span className="release-serial">{import.meta.env.VITE_RELEASE_SERIAL || "dev"}</span>
        </div>
        {sessionUser ? (
          <>
            <span className="topbar-rule" aria-hidden="true" />
            <div className="topbar-identity">
              <span className="topbar-avatar" aria-hidden="true"><UserRound /></span>
              <span className="topbar-who">
                <strong>{sessionUser.displayName}</strong>
                <small>{sessionUser.businessDisplayName || sessionUser.businessName} - {sessionUser.branchName}</small>
              </span>
            </div>
            <span className="topbar-rule" aria-hidden="true" />
          </>
        ) : null}
        <h1 className="topbar-title">
          <span id="app-title-slot" />
          <span className="topbar-title-fallback">{title}</span>
        </h1>
        {authenticated ? (
          <>
            <span className="topbar-rule" aria-hidden="true" />
            {followerSession ? <FollowerConnectionBadge lastSyncAt={followerSyncAt} /> : <CentralLinkBadge />}
            {phase.kind === "home" && !isPhoneUi() ? <SecretItemsAlarm session={phase.session} /> : null}
            {phase.kind === "home" && !isPhoneUi() ? <ComplaintsBadge session={phase.session} /> : null}
            {phase.kind === "home" ? <IncomingCashBadge session={phase.session} /> : null}
            <div className="topbar-actions">
              {followerSession && phase.kind === "home" && isAdmin(phase.user) ? <CloudAccountButton session={followerSession} /> : null}
              <button className="topbar-pill topbar-home" type="button" aria-label="الرئيسية" onClick={() => window.dispatchEvent(new Event("xtrapos-home"))}><Home aria-hidden="true" /><span>الرئيسية</span></button>
              <div id="app-back-slot" />
              <button className="topbar-logout" type="button" aria-label="تسجيل خروج" onClick={() => void submitLogout()} disabled={phase.pending}><LogOut aria-hidden="true" /><span>تسجيل خروج</span></button>
            </div>
          </>
        ) : <div id="app-back-slot" />}
      </header>
      <GlobalWaiting />
      {followerSession && phase.kind === "home" && isAdmin(phase.user) ? <CloudNoticeBar session={followerSession} /> : null}
      {followerSession ? <OnlineRequiredHost /> : null}
      <main className="workspace">
        {phase.kind === "loading" ? <StatusScreen title="VellPOS" message="جاري التحقق من الإعداد" /> : null}
        {phase.kind === "handoff" ? (
          <BrandHandoff
            onReady={(session) => setPhase({ kind: "login", session, pending: false, error: "" })}
            onGiveUp={() => void refresh()}
          />
        ) : null}
        {phase.kind === "licenseDone" ? (
          <SetupLicenseDone
            license={phase.license}
            siteOrigin={window.location.origin}
            onContinue={() => void openLocalPos(phase.event)}
          />
        ) : null}
        {phase.kind === "offline" && offlineAttempts.current < OFFLINE_AUTO_RETRIES ? (
          <StatusScreen title="VellPOS" message="جاري تشغيل البرنامج على هذا الجهاز…" />
        ) : null}
        {phase.kind === "offline" && offlineAttempts.current >= OFFLINE_AUTO_RETRIES ? (
          <StatusScreen
            title="VellPOS"
            message="تعذر الاتصال ببرنامج الفرع على هذا الجهاز. تأكد أن خدمة VellPOS تعمل ثم أعد المحاولة."
            actionLabel="إعادة المحاولة"
            onAction={() => { offlineAttempts.current = 0; void refresh(); }}
          />
        ) : null}
        {phase.kind === "error" ? (
          <StatusScreen
            title="VellPOS"
            message={phase.message}
            actionLabel="إعادة المحاولة"
            onAction={() => void refresh()}
          />
        ) : null}
        {phase.kind === "stopped" ? <StoppedDeviceScreen message={phase.message} onRetry={() => void refresh()} /> : null}
        {phase.kind === "choice" ? (
          <SetupChoiceScreen
            configuredBranch={phase.configuredBranch}
            localAppUrl={phase.localAppUrl}
            onOpenLocalApp={(url) => onNavigate(url)}
            onRefresh={() => void refresh()}
            onIndependent={() => {
              if (organizationReady.current) {
                setPhase({ kind: "unregistered", intent: "join" });
                return;
              }

              setDraft({ ...emptyBranchSetup, deviceRole: "MainBranch", roleLocked: true });
              setWizardIndex(0);
              setPhase({ kind: "wizard" });
            }}
            onPoint={() => setPhase({ kind: "followerSetup" })}
            onCentral={() => setPhase({ kind: "unregistered", intent: "central" })}
          />
        ) : null}
        {phase.kind === "followerSetup" ? (
          <FollowerBranchSetup
            linkTicket={phase.linkTicket}
            onCancel={() => void refresh()}
            onRegistered={(session) => {
              saveFollowerDevice(session);
              void openFollower(session).catch(() => setPhase({ kind: "offline" }));
            }}
            onOwnDatabase={(input, joinCode) => void startCounterSetup(input, joinCode)}
          />
        ) : null}
        {phase.kind === "wizard" ? (
          <SetupWizard
            value={draft}
            initialIndex={wizardIndex}
            onChange={setDraft}
            onCancel={() => {
              clearSetupProgress();
              void refresh();
            }}
            onSubmit={(input) => void startSetup(input)}
          />
        ) : null}
        {phase.kind === "progress" ? (
          <SetupProgressScreen
            steps={phase.steps}
            error={phase.error}
            running={phase.running}
            existingBranch={phase.existingBranch}
            remoteCompleted={phase.remoteCompleted}
            onRetry={() => {
              // كاونتر بقاعدة خاصة: رمز الربط استُعمل، فإعادة المحاولة تبدأ من ربط الحاسوب من جديد.
              if (counterSetup.current) {
                counterSetup.current = false;
                setPhase({ kind: "followerSetup" });
                return;
              }
              void startSetup(draft);
            }}
            onEdit={() => {
              if (counterSetup.current) {
                counterSetup.current = false;
                setPhase({ kind: "followerSetup" });
                return;
              }
              setPhase({ kind: "wizard" });
            }}
            onRefresh={() => void refresh()}
            onRelink={() => setPhase({ kind: "unregistered", intent: "join" })}
          />
        ) : null}
        {phase.kind === "unregistered" ? (
          <UnregisteredDeviceScreen
            intent={phase.intent}
            onboardingAuthorization={onboardingAuthorization.current}
            onCancel={() => void refresh()}
            onRecovered={(session) => {
              savePersistedDevice(session);
              void refresh();
            }}
          />
        ) : null}
        {phase.kind === "adminSetup" ? (
          <AdminSetupScreen
            session={phase.session}
            pending={phase.pending}
            error={phase.error}
            onSubmit={(input) => void submitAdmin(input)}
          />
        ) : null}
        {phase.kind === "login" ? (
          <LoginScreen
            session={phase.session}
            pending={phase.pending}
            error={phase.error}
            onSubmit={(username, password) => void submitLogin(username, password)}
          />
        ) : null}
        {phase.kind === "passwordChange" ? (
          <PasswordChangeScreen
            pending={phase.pending}
            error={phase.error}
            onSubmit={(currentPassword, newPassword, confirmPassword) =>
              void submitPasswordChange(currentPassword, newPassword, confirmPassword)}
          />
        ) : null}
        {phase.kind === "home" ? <PunchNowSheet session={phase.session} userId={phase.user.userId} /> : null}
        {phase.kind === "home" ? (
          <HomeScreen
            session={phase.session}
            user={phase.user}
            pending={phase.pending}
            onLogout={() => void submitLogout()}
            onReset={(freshSetup) => {
              if (freshSetup) {
                organizationReady.current = false;
                setDraft(emptyBranchSetup);
                setPhase({ kind: "choice" });
                return;
              }

              void refresh();
            }}
          />
        ) : null}
      </main>
    </div>
  );
}
