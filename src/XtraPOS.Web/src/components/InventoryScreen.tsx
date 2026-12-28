import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type FormEvent } from "react";
import { createInventoryClient, errorStatus, type InventoryBranch, type InventoryConfiguration, type InventoryItem, type InventoryLookup, type InventorySession, type InventoryType } from "../api/inventory";
import { inventoryClientFor } from "../offline/offlineInventory";
import { createBranchLocationClient, currentPosition, formatDistance, stocktakeLocationWarning, type BranchLocation, type StocktakeLocationWarning } from "../api/branchLocations";
import { createInventoryReviewClient } from "../api/inventoryReview";
import { createShortageClient } from "../api/shortages";
import { usesDesktopCustomerKeyboard } from "../customers/newCustomerForm";
import {
  defaultPages,
  filterItems,
  itemAfterSave,
  formatDifference,
  formatQuantity,
  hasPermission,
  INVENTORY_TYPES,
  inventoryMenu,
  inventoryTypeLabel,
  parseCountInput,
  stepQuantity,
  togglePage,
  type CountTab,
} from "../inventory/inventoryRules";
import type { DeviceSession } from "../types/setup";
import { FullKeyboard } from "./FullKeyboard";
import { CountQuantityField } from "./CountQuantityField";
import { Pager, usePaging } from "./Pager";
import { distinctBy } from "../distinct";
import { ScanButton } from "./ScanButton";
import { InventoryReportPanel, ItemProcessingPanel, type BackHandler } from "./InventoryReviewPanels";
import {
  AuditRequestsPanel,
  DefineInventoryPanel,
  EfficiencyPanel,
  FollowUpPanel,
  ShortageProcessingPanel,
  ShortageReportPanel,
} from "./ShortagePanels";
import { KeyboardToggle, useFullKeyboardVisible } from "./keyboardVisibility";
import { SECRET_ITEMS_CHANGED, SecretItemsPanel } from "./SecretItems";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import { isMobileDevice } from "../centralHost/mobile";
import { FINALIZE_FAILED_EVENT, runFinalizeJob, saveFinalizeJob, storedFinalizeJobs, takeFinalizeFailures, type FinalizeFailure, type FinalizeJob } from "../inventory/finalizeQueue";
import { BEFORE_REFRESH, reloadPage, type BeforeRefreshDetail } from "../pwa/refreshPage";
import "./inventory.css";
import { inBackground } from "./waitingActivity";

/**
 * تسلسل النظام القديم (inventory.sharbelfashion.com) داخل هيدر VellPOS:
 * الفرع ← «تم اختيار الفرع» (متابعة) ← نوع الجرد ←
 *   المهمة: «تم اختيار نوع الجرد» (متابعة / جديد / تغيير الفرع)؛
 *   الدوري: «اختيار الصفحات» وتحتها متابعة / جديد / تغيير الفرع؛
 *   اليدوي: جرد يدوي، أو الجرد المخصص ← «اختيار اسم الجرد» مع حالة كل فرع.
 */
type Step = "menu" | "branch" | "branchConfirmed" | "type" | "typeCard" | "pages" | "manual" | "custom" | "count" | "done"
  | "report" | "items" | "define" | "defineCustom" | "secretDefine" | "shortages" | "followUp" | "audit" | "efficiency" | "shortageReport";

/** بطاقات تفتح لوحة كاملة، وعنوان كل لوحة. */
const PANEL_TITLES: Partial<Record<Step, string>> = {
  report: "تقرير الجرد",
  items: "معالجة الأصناف",
  define: "تحديد جرد",
  defineCustom: "تحديد جرد",
  secretDefine: "تحديد جرد الأصناف السرية",
  shortages: "معالجة النواقص",
  followUp: "متابعة النواقص",
  audit: "التدقيق",
  efficiency: "تقرير الكفاءة",
  shortageReport: "تقرير معالجة النواقص",
};

interface Confirmation {
  title: string;
  message: string;
  accept: string;
  onAccept: () => void;
}

/** الموبايل: شكل وسلوك تطبيق الجرد القديم (inventory.sharbelfashion.com، XtraPOS-Inventory-Web) مع قواعد المالك. */
export interface CountHandle {
  hasUnsaved: () => boolean;
  saveAll: () => void;
  discard: () => void;
  flush: () => Promise<void>;
}

type LeaveIntent = "back" | "home" | "refresh";

/** حالة الجرد المخصص في كل فرع مخصص له: «الفروع: نابلس (مكتمل)، ...». */
function CustomBranches({ custom }: { custom: NonNullable<InventoryConfiguration["customInventories"]>[number] }) {
  if (!custom.branches?.length) return null;
  return (
    <span className="inventory-custom-branches">
      الفروع: {distinctBy(custom.branches, (entry) => entry.branchName)
        .map((entry) => `${entry.branchName} (${entry.completed ? "مكتمل" : "غير مكتمل"})`).join("، ")}
    </span>
  );
}

export function InventoryScreen({ session, permissions, onBack, userName, phone: phoneProp }: {
  session: DeviceSession;
  permissions: readonly string[];
  onBack: () => void;
  /** الموبايل: «مرحباً {الاسم}» كما في التطبيق القديم. */
  userName?: string;
  /** للاختبار. الافتراض: أندرويد أو iOS. */
  phone?: boolean;
}) {
  const phone = useMemo(() => phoneProp ?? isMobileDevice(), [phoneProp]);
  const countHandle = useRef<CountHandle | null>(null);
  const [exitPrompt, setExitPrompt] = useState<LeaveIntent | null>(null);
  const [branch, setBranch] = useState<InventoryBranch | null>(null);
  const [branches, setBranches] = useState<InventoryBranch[] | null>(null);
  const [branchNotice, setBranchNotice] = useState("");
  const [centralMode, setCentralMode] = useState(false);
  const [countPending, setCountPending] = useState(0);
  // «تحديد المواقع»: الجهاز في فرع آخر أو بعيد عن فرع الجرد المختار (تحذير لا يمنع).
  const [wrongBranch, setWrongBranch] = useState<StocktakeLocationWarning | null>(null);
  const locationCheck = useRef(0);
  const branchLocations = useRef<BranchLocation[] | null>(null);
  const baseClient = useMemo(() => inventoryClientFor(session), [session]);

  const client = useMemo(() => inventoryClientFor(session, branch?.branchId ?? ""), [session, branch]);
  const reviewClient = useMemo(() => createInventoryReviewClient(session), [session]);
  const shortageClient = useMemo(() => createShortageClient(session), [session]);
  const panelBack = useRef<BackHandler | null>(null);
  const registerBack = useCallback((handler: BackHandler | null) => { panelBack.current = handler; }, []);
  const canReview = hasPermission(permissions, "Inventory.Review");
  const [step, setStep] = useState<Step>("menu");
  const [type, setType] = useState<InventoryType | null>(null);
  const [customId, setCustomId] = useState("");
  const [config, setConfig] = useState<InventoryConfiguration | null>(null);
  const [pages, setPages] = useState<number[]>([]);
  const [openSession, setOpenSession] = useState<InventorySession | null>(null);
  const [checkingOpen, setCheckingOpen] = useState(false);
  const [active, setActive] = useState<InventorySession | null>(null);
  const [finished, setFinished] = useState<{ session: InventorySession; posted: number; remote?: boolean; queued?: boolean } | null>(null);
  const [message, setMessage] = useState("");
  // تثبيت بقي على الجهاز (أُغلقت الشاشة أو انقطع المركز): يُكمَل الآن. ورفضٌ نهائي في الخلفية يظهر هنا.
  useEffect(() => {
    for (const job of storedFinalizeJobs()) {
      const jobClient = inventoryClientFor(session, job.branchId);
      void runFinalizeJob(job, (next) => jobClient.finalize(next.sessionId, next.counts));
    }
    const show = (failures: FinalizeFailure[]) => {
      if (failures.length > 0) setMessage(`لم يُثبَّت جرد على المركز: ${failures.map((failure) => failure.message).join(" · ")} افتح الجرد من «متابعة» وأكمله.`);
    };
    show(takeFinalizeFailures());
    const onFailed = () => show(takeFinalizeFailures());
    window.addEventListener(FINALIZE_FAILED_EVENT, onFailed);
    return () => window.removeEventListener(FINALIZE_FAILED_EVENT, onFailed);
  }, [session]);
  const [busy, setBusy] = useState("");
  const [confirmation, setConfirmation] = useState<Confirmation | null>(null);
  const customInventories = useMemo(() => distinctBy(config?.customInventories, (custom) => custom.name), [config]);
  // «الأصناف السرية» جرد يومي: بطاقتها في «اختر نوع الجرد» مباشرة، لا داخل الجرد المخصص (المالك 23 ديسمبر 2026).
  const secretInventory = customInventories.find((custom) => custom.secret);
  const namedInventories = customInventories.filter((custom) => !custom.secret);
  const canFollowUp = hasPermission(permissions, "Shortages.FollowUp");
  const [openTasks, setOpenTasks] = useState<number | null>(null);

  // كما في النظام القديم: «متابعة النواقص (N)» بعدد المهام المفتوحة، يُحدَّث كلما عادت القائمة.
  useEffect(() => {
    if (step !== "menu" || !canFollowUp) return;
    let cancelled = false;
    void shortageClient.openTaskCount()
      .then((count) => { if (!cancelled) setOpenTasks(count); })
      .catch(() => { if (!cancelled) setOpenTasks(null); });
    return () => { cancelled = true; };
  }, [step, canFollowUp, shortageClient]);

  useEffect(() => {
    let cancelled = false;
    // إعدادات الجرد تُقرأ بصمت: الشاشة تعمل قبل وصولها.
    void inBackground(() => client.configuration())
      .then((value) => { if (!cancelled) setConfig(value); })
      .catch((error: Error) => { if (!cancelled) setMessage(error.message); });
    return () => { cancelled = true; };
  }, [client]);

  // الجرد المخصص يُحفظ على المركز أثناء «تحديد جرد». إعادة القراءة عند فتح اليدوي تُظهره فوراً،
  // بما فيه جرد عُيّن لصف آخر من نفس اسم الفرع (مثل Labtop المكرر).
  useEffect(() => {
    if (step !== "type" && step !== "manual" && step !== "custom") return;
    let cancelled = false;
    const read = () => client.configuration();
    void (step === "type" ? inBackground(read) : read())
      .then((value) => { if (!cancelled) setConfig(value); })
      .catch((error: Error) => { if (!cancelled) setMessage(error.message); });
    return () => { cancelled = true; };
  }, [client, step]);

  /** الفروع للجرد: فرع الجهاز أولاً، ثم فروع المركز. بلا مركز يبقى فرع الجهاز وحده. */
  function openBranches() {
    setMessage("");
    setStep("branch");
    const fallback: InventoryBranch[] = [{ branchId: session.branchId, branchName: session.branchName, current: true, lastPushAt: null, stale: false }];
    void baseClient.branches()
      .then((value) => {
        const list = distinctBy(value?.branches?.length ? value.branches : fallback, (entry) => entry.branchName);
        setBranches(list);
        setCentralMode(Boolean(value?.central));
        setBranchNotice(value?.notice ?? "");
      })
      .catch(() => { setBranches(fallback); setBranchNotice("تعذر تحميل الفروع. يظهر فرع هذا الجهاز فقط."); });
  }

  function back() {
    setMessage("");
    if (step === "menu" || step === "done") { onBack(); return; }
    if (step === "defineCustom" || step === "secretDefine") {
      if (panelBack.current?.()) return;
      panelBack.current = null;
      setStep("define");
      return;
    }
    if (PANEL_TITLES[step]) {
      if (panelBack.current?.()) return;
      setStep("menu");
      return;
    }
    if (step === "branch") { setStep("menu"); return; }
    if (step === "branchConfirmed") { setStep("branch"); return; }
    if (step === "type") { setStep("branch"); setCustomId(""); return; }
    if (step === "typeCard" || step === "pages") { setOpenSession(null); setStep("type"); return; }
    if (step === "manual") { setStep("type"); return; }
    if (step === "custom") { setStep("manual"); return; }
    if (step === "count" && phone) { leaveCount("back"); return; }
    if (step === "count") {
      if (countPending > 0) {
        setMessage(`انتظر حتى يُحفظ كل العدّ على المركز (بقي ${countPending}).`);
        return;
      }
      setConfirmation({
        title: "حفظ وخروج",
        message: "هل تريد حفظ الجرد والخروج؟ يمكنك متابعة الجرد لاحقًا من حيث توقفت.",
        accept: "حفظ وخروج",
        onAccept: () => { setActive(null); setStep("type"); },
      });
    }
  }

  /** الموبايل: الخطوة التي يعود إليها الجرد عند الخروج (بطاقة النوع، أو الصفحات، أو خيارات اليدوي). */
  function afterCountStep(): Step {
    if (type === "Periodic") return "pages";
    if (type === "Important") return "typeCard";
    if (type === "Custom" && secretInventory?.customInventoryId === customId) return "type";
    return "manual";
  }

  function finishLeave(intent: LeaveIntent) {
    if (intent === "refresh") { reloadPage(); return; }
    setActive(null);
    setMessage("");
    if (intent === "home") { setStep("menu"); setType(null); setOpenSession(null); return; }
    setStep(afterCountStep());
  }

  /**
   * الموبايل كما في التطبيق القديم: الخروج من العدّ مباشرة، إلا إن بقيت كميات مكتوبة لم تُحفظ:
   * «العمل غير محفوظ» (حفظ / إهمال / إلغاء).
   */
  function leaveCount(intent: LeaveIntent) {
    if (countHandle.current?.hasUnsaved()) { setExitPrompt(intent); return; }
    if (countPending > 0) {
      setMessage(`انتظر حتى يُحفظ كل العدّ على المركز (بقي ${countPending}).`);
      return;
    }
    finishLeave(intent);
  }

  async function resolveExit(choice: "save" | "discard" | "cancel") {
    const intent = exitPrompt;
    setExitPrompt(null);
    if (!intent || choice === "cancel") return;
    const handle = countHandle.current;
    if (choice === "discard") { handle?.discard(); finishLeave(intent); return; }
    handle?.saveAll();
    // التحديث لا ينتظر المركز طويلاً: ما لم يصله محفوظ على الجهاز ويُرسل عند العودة للجرد.
    if (intent === "refresh") {
      setBusy("جاري حفظ العدّ...");
      await Promise.race([handle?.flush().catch(() => undefined), new Promise((resolve) => window.setTimeout(resolve, 5000))]);
      setBusy("");
      finishLeave(intent);
      return;
    }
    setBusy("جاري حفظ العدّ...");
    try {
      await handle?.flush();
    } finally {
      setBusy("");
    }
    finishLeave(intent);
  }

  // «تحديث» في الهيدر: الكميات المكتوبة ولم تُحفظ يُسأل عنها كالخروج، والمحفوظة لا تضيع.
  useEffect(() => {
    if (step !== "count") return undefined;
    const beforeRefresh = (event: Event) => {
      (event as CustomEvent<BeforeRefreshDetail>).detail.checked = true;
      if (!countHandle.current?.hasUnsaved()) return;
      event.preventDefault();
      setExitPrompt("refresh");
    };
    window.addEventListener(BEFORE_REFRESH, beforeRefresh);
    return () => window.removeEventListener(BEFORE_REFRESH, beforeRefresh);
  }, [step]);

  /**
   * الموبايل: «الرئيسية» تعود دائماً إلى القائمة الرئيسية الأولى من أي شاشة (المالك 4 ديسمبر)،
   * لا خطوة واحدة داخل الشاشة كما يفعل «رجوع». العدّ وحده يسأل أولاً إن بقي عمل غير محفوظ.
   */
  function home() {
    setMessage("");
    if (step === "count") { leaveCount("home"); return; }
    panelBack.current = null;
    setType(null);
    setOpenSession(null);
    setStep("menu");
  }

  /** كما في النظام القديم: اختيار الفرع يفتح بطاقة «تم اختيار الفرع» وفيها «متابعة». */
  function chooseBranch(chosen: InventoryBranch) {
    setMessage("");
    if (branch?.branchId !== chosen.branchId) setConfig(null);
    setBranch(chosen);
    setStep("branchConfirmed");
    void checkLocation(chosen.branchId);
  }

  /**
   * طلب المالك (17 ديسمبر 2026): من يجرد فرعاً وهو موجود جغرافياً في فرع آخر يرى تحذيراً باسم الفرع الذي هو فيه.
   * و(21 ديسمبر 2026): من يجرد فرعاً محفوظ موقعه وهو بعيد عنه (أكثر من 150 م) يرى تحذيراً بالمسافة.
   * بلا إذن موقع، أو موقع غير دقيق، أو بلا مواقع محفوظة: لا تحذير ولا تأخير.
   */
  async function checkLocation(chosenId: string) {
    const ticket = ++locationCheck.current;
    setWrongBranch(null);
    try {
      const position = await currentPosition();
      if (!position || ticket !== locationCheck.current) return;
      if (!branchLocations.current) {
        branchLocations.current = (await createBranchLocationClient(session).list()).branches ?? [];
      }
      if (ticket !== locationCheck.current) return;
      setWrongBranch(stocktakeLocationWarning(position, chosenId, branchLocations.current));
    } catch {
      // التحذير مساعدة فقط: فشل قراءة المواقع لا يوقف الجرد.
    }
  }

  /** المهمة: بطاقة النوع (متابعة / جديد). الدوري: الصفحات وتحتها متابعة / جديد. اليدوي: يدوي أو مخصص ويفتح. */
  function chooseType(next: InventoryType) {
    setType(next);
    setCustomId("");
    setMessage("");
    setOpenSession(null);
    if (next === "Periodic") {
      setPages(defaultPages(config?.defaultPage ?? null));
      setStep("pages");
      return;
    }
    setPages([]);
    if (next === "Manual") {
      setStep("manual");
      return;
    }
    setStep("typeCard");
  }

  // جرد اليوم غير المثبت لهذا النوع (وهذه الصفحات)، ليُفعَّل «متابعة».
  useEffect(() => {
    if (!type || (step !== "typeCard" && step !== "pages")) return;
    if (step === "pages" && pages.length === 0) { setOpenSession(null); return; }
    let cancelled = false;
    setCheckingOpen(true);
    void client.findOpen(type, step === "pages" ? pages : [], "")
      .then((result) => { if (!cancelled) setOpenSession(result.session ?? null); })
      .catch((error: Error) => { if (!cancelled) setMessage(error.message); })
      .finally(() => { if (!cancelled) setCheckingOpen(false); });
    return () => { cancelled = true; };
  }, [client, step, type, pages]);

  function chooseCustom(id: string) {
    setType("Custom");
    setCustomId(id);
    setMessage("");
    void start("Custom", [], false, id);
  }

  async function start(next: InventoryType, chosen: number[], replaceOpen: boolean, custom = customId) {
    setBusy("جاري بدء الجرد...");
    setMessage("");
    try {
      const result = await client.start(next, chosen, replaceOpen, next === "Custom" ? custom : "");
      setActive(result.session);
      setOpenSession(null);
      setStep("count");
    } catch (error) {
      setMessage((error as Error).message);
    } finally {
      setBusy("");
    }
  }

  function confirmNew() {
    if (!type) return;
    if (type === "Periodic" && pages.length === 0) { setMessage("يرجى اختيار صفحة واحدة على الأقل"); return; }
    if (!openSession) { void start(type, pages, false); return; }
    const label = type === "Important" ? "جرد أصناف مهمة" : type === "Periodic" ? "جرد دوري" : type === "Custom" ? "جرد مخصص" : "جرد يدوي";
    setConfirmation({
      title: "جرد جديد",
      message: `يوجد ${label} سابق غير مثبت${type === "Periodic" ? " لهذه الصفحات" : ""}. بدء جرد جديد سيؤدي إلى مسح بيانات الجرد غير المثبتة السابقة. هل تريد المتابعة؟`,
      accept: "بدء جرد جديد",
      onAccept: () => { void start(type, pages, true); },
    });
  }

  /** «متابعة» و«جديد» و«تغيير الفرع» كما في النظام القديم: تحت بطاقة النوع، وتحت الصفحات في الدوري. */
  function resumeActions() {
    return (
      <div className="inventory-resume">
        <button
          type="button"
          className="primary-button"
          disabled={Boolean(busy) || checkingOpen || !openSession}
          onClick={() => { if (type) void start(type, pages, false); }}
        >متابعة</button>
        {phone ? (
          !checkingOpen && !openSession ? <small className="inventory-hint">لا يوجد جرد مفتوح اليوم</small> : null
        ) : (
          <small className="inventory-hint">
            {checkingOpen
              ? "جاري التحقق من وجود جرد مفتوح..."
              : openSession
                ? `جرد مفتوح اليوم: تم جرد ${openSession.countedItems} من ${openSession.totalItems || openSession.countedItems} صنف`
                : "لا يوجد جرد مفتوح اليوم"}
          </small>
        )}
        <button type="button" className="primary-button inventory-new" disabled={Boolean(busy) || checkingOpen} onClick={confirmNew}>جديد</button>
        <button type="button" className="link-button" onClick={() => { setOpenSession(null); setStep("branch"); }}>تغيير الفرع</button>
      </div>
    );
  }

  /** الموبايل: العنوان على الخلفية الكحلية كما في التطبيق القديم. */
  function phoneHeading(): { top?: string; title: string } | null {
    const branchName = branch?.branchName ?? session.branchName;
    if (step === "menu") return { top: userName ? `مرحباً ${userName}` : undefined, title: "القائمة الرئيسية" };
    if (step === "branch") return { top: userName ? `مرحباً ${userName}` : undefined, title: "اختر الفرع" };
    if (step === "type") return { top: branchName, title: "اختر نوع الجرد" };
    if (step === "manual") return { top: branchName, title: "الجرد اليدوي" };
    if (step === "custom") return { title: "اختيار اسم الجرد" };
    if (step === "pages") return { title: "اختيار الصفحات" };
    return null;
  }

  const title = step === "menu" ? "الجرد"
    : step === "done" ? "تم تثبيت الجرد"
      : PANEL_TITLES[step] ?? (type ? inventoryTypeLabel(type) : "الجرد");

  return (
    <section
      className={["new-customer sales-review inventory-screen", phone ? "is-phone" : "", phone && PANEL_TITLES[step] ? "is-phone-light" : ""].filter(Boolean).join(" ")}
      dir="rtl"
      aria-label="الجرد"
    >
      <ScreenHeader title={title} context={branch && step !== "menu" && !PANEL_TITLES[step] ? branch.branchName : session.branchName} onBack={phone && step !== "menu" ? undefined : back} />
      <div className="inventory-body">
        {phone && step !== "menu" ? (
          <nav className="inv-phone-nav" aria-label="تنقل الجرد">
            <button type="button" disabled={Boolean(busy)} onClick={home}>الرئيسية</button>
            <button type="button" disabled={Boolean(busy)} onClick={back}>رجوع</button>
          </nav>
        ) : null}
        {message ? <p className="form-error inventory-message" role="alert">{message}</p> : null}
        {phone && phoneHeading() ? (
          <header className="inv-phone-heading">
            {phoneHeading()!.top ? <strong>{phoneHeading()!.top}</strong> : null}
            <span>{phoneHeading()!.title}</span>
          </header>
        ) : null}
        {step === "menu" ? (
          <div className="inventory-menu">
            {phone ? null : <p className="inventory-hint">الفرع: {session.branchName}</p>}
            {inventoryMenu(permissions).map((card) => (
              <button
                key={card.id}
                type="button"
                className="inventory-card"
                disabled={!card.available}
                onClick={() => {
                  setMessage("");
                  if (card.id === "count") openBranches();
                  else if (card.id in PANEL_TITLES) setStep(card.id as Step);
                }}
              >
                <strong>{card.id === "followUp" && openTasks !== null ? `${card.label} (${openTasks})` : card.label}</strong>
                {card.available ? null : <small>قريباً</small>}
              </button>
            ))}
          </div>
        ) : null}

        {step === "branch" ? (
          <div className="inventory-menu">
            {phone ? null : <p className="inventory-hint">اختر الفرع</p>}
            {branchNotice ? <p className="inventory-hint is-warning">{branchNotice}</p> : null}
            {branches === null ? <Waiting compact label="جاري تحميل الفروع..." /> : branches.map((entry) => {
              const selected = branch?.branchId === entry.branchId;
              return (
                <button
                  key={entry.branchId}
                  type="button"
                  className={selected ? "inventory-card is-selected" : "inventory-card"}
                  aria-pressed={selected}
                  disabled={Boolean(busy)}
                  onClick={() => chooseBranch(entry)}
                >
                  <strong>{entry.branchName}</strong>
                  {phone ? null : <small>{entry.current ? "فرع هذا الجهاز" : "على المركز"}</small>}
                </button>
              );
            })}
          </div>
        ) : null}

        {step === "branchConfirmed" && branch ? (
          <div className="inventory-confirm-card" role="group" aria-label="تم اختيار الفرع">
            {phone && userName ? <strong className="inv-phone-welcome">مرحباً {userName}</strong> : null}
            <small>تم اختيار الفرع</small>
            <strong>{branch.branchName}</strong>
            {centralMode && !phone ? <small className="inventory-hint">الجرد يجري على المركز، ويُثبَّت الفارق عليه أولاً، ويأخذه الفرع في أول مزامنة.</small> : null}
{wrongBranch && branch ? <LocationWarning warning={wrongBranch} branchName={branch.branchName} /> : null}
            <button type="button" className="primary-button" onClick={() => { setMessage(""); setStep("type"); }}>{wrongBranch ? "متابعة رغم ذلك" : "متابعة"}</button>
            {wrongBranch ? <button type="button" className="ghost-button" onClick={() => { setMessage(""); setWrongBranch(null); locationCheck.current += 1; setStep("branch"); }}>تغيير الفرع</button> : null}
          </div>
        ) : null}

        {step === "type" ? (
          <div className="inventory-menu">
            {phone ? null : <p className="inventory-hint">الفرع: {branch?.branchName ?? session.branchName} · اختر نوع الجرد</p>}
            {wrongBranch && branch ? <LocationWarning warning={wrongBranch} branchName={branch.branchName} /> : null}
            {secretInventory ? (
              <button type="button" className="inventory-card is-secret" disabled={Boolean(busy)} onClick={() => chooseCustom(secretInventory.customInventoryId)}>
                <strong>جرد الأصناف السرية</strong>
                <small>جرد يومي · {secretInventory.items} صنف</small>
                <CustomBranches custom={secretInventory} />
              </button>
            ) : null}
            {INVENTORY_TYPES.map((option) => (
              <button key={option.value} type="button" className="inventory-card" disabled={Boolean(busy)} onClick={() => chooseType(option.value)}>
                <strong>{option.label}</strong>
                {option.value === "Important" && config && !phone ? <small>{config.importantItems} صنف</small> : null}
              </button>
            ))}
          </div>
        ) : null}

        {step === "manual" ? (
          <div className="inventory-menu">
            {phone ? null : <p className="inventory-hint">خيارات الجرد اليدوي</p>}
            <button type="button" className="inventory-card" disabled={Boolean(busy)} onClick={() => { setType("Manual"); void start("Manual", [], false, ""); }}>
              <strong>جرد يدوي</strong>
              {phone ? null : <small>أدخل الأصناف بنفسك</small>}
            </button>
            <button type="button" className="inventory-card" disabled={Boolean(busy)} onClick={() => { setMessage(""); setStep("custom"); }}>
              <strong>الجرد المخصص</strong>
              {phone ? null : <small>{namedInventories.length} جرد محدد لهذا الفرع</small>}
            </button>
          </div>
        ) : null}

        {step === "custom" ? (
          <div className="inventory-menu">
            {phone && namedInventories.length > 0 ? null : <p className="inventory-hint">{namedInventories.length > 0 ? "اختر اسم الجرد" : "لا يوجد جرد مخصص لهذا الفرع. يُحدَّد من «تحديد جرد»."}</p>}
            {namedInventories.map((custom) => (
              <button key={custom.customInventoryId} type="button" className="inventory-card" disabled={Boolean(busy)} onClick={() => chooseCustom(custom.customInventoryId)}>
                <strong>{custom.name}</strong>
                <small>{custom.items} صنف</small>
                <CustomBranches custom={custom} />
              </button>
            ))}
          </div>
        ) : null}

        {step === "pages" && config ? (
          <div className="inventory-pages">
            {phone ? (
              <p className="inventory-hint">{config.defaultPage || pages.length > 0 ? "يمكن اختيار صفحة واحدة أو أكثر." : "لا توجد صفحة جرد افتراضية لهذه الفترة"}</p>
            ) : (
              <p className="inventory-hint">
                اختيار الصفحات. {config.defaultPage ? "صفحة اليوم محددة مسبقاً ويمكن تغييرها." : "لا توجد صفحة محددة لهذا اليوم."} يمكن اختيار صفحة واحدة أو أكثر.
              </p>
            )}
            <div className="inventory-page-grid">
              {config.pageItems.map((entry) => (
                <button
                  key={entry.page}
                  type="button"
                  className={pages.includes(entry.page) ? "inventory-page is-selected" : "inventory-page"}
                  aria-pressed={pages.includes(entry.page)}
                  onClick={() => setPages((current) => togglePage(current, entry.page))}
                >
                  <strong>{pages.includes(entry.page) ? "✓ " : ""}الصفحة {entry.page}</strong>
                  {phone ? null : <small>{entry.items} صنف</small>}
                </button>
              ))}
            </div>
            {resumeActions()}
          </div>
        ) : null}

        {step === "typeCard" && type ? (
          <div className="inventory-confirm-card" role="group" aria-label="تم اختيار نوع الجرد">
            <small>تم اختيار نوع الجرد</small>
            <strong>{inventoryTypeLabel(type)}</strong>
            <small>الفرع:</small>
            <strong>{branch?.branchName ?? session.branchName}</strong>
            {resumeActions()}
          </div>
        ) : null}

        {step === "count" && active ? (
          <CountingPanel
            client={client}
            session={active}
            canReview={canReview}
            phone={phone}
            branchName={branch?.branchName ?? session.branchName}
            handleRef={countHandle}
            onSession={setActive}
            onPendingChange={setCountPending}
            onMessage={setMessage}
            onConfirm={setConfirmation}
            onSaveAndExit={() => back()}
            onFinished={(result) => {
              setConfirmation(null);
              setFinished(result);
              setActive(null);
              setStep("done");
              // جرد الأصناف السرية: يتحدث الإنذار فوراً، ثم بعد دقيقة حين يصل جرد الفرع المحلي إلى المركز.
              if (customInventories.some((custom) => custom.secret && custom.customInventoryId === customId)) {
                window.dispatchEvent(new Event(SECRET_ITEMS_CHANGED));
                window.setTimeout(() => window.dispatchEvent(new Event(SECRET_ITEMS_CHANGED)), 75000);
              }
            }}
          />
        ) : null}

        {step === "report" ? (
          <InventoryReportPanel
            client={reviewClient}
            onMessage={setMessage}
            onBusy={setBusy}
            onConfirm={setConfirmation}
            onRegisterBack={registerBack}
          />
        ) : null}

        {step === "items" ? (
          <ItemProcessingPanel
            client={reviewClient}
            shortageClient={shortageClient}
            onRegisterBack={registerBack}
            canClassify={hasPermission(permissions, "Inventory.Classify")}
            canCorrect={hasPermission(permissions, "Inventory.CorrectQuantity")}
            onMessage={setMessage}
            onBusy={setBusy}
            onConfirm={setConfirmation}
          />
        ) : null}

        {step === "define" ? (
          <div className="inventory-menu" aria-label="تحديد جرد">
            {/* المالك 19 ديسمبر 2026: بطاقتان، «تحديد الجرد» كالمعتاد، و«تحديد جرد الأصناف السرية». */}
            <button type="button" className="inventory-card" onClick={() => { setMessage(""); setStep("defineCustom"); }}>
              <strong>تحديد الجرد</strong>
              {phone ? null : <small>جرد مخصص: فروع وأصناف</small>}
            </button>
            <button type="button" className="inventory-card is-secret" onClick={() => { setMessage(""); setStep("secretDefine"); }}>
              <strong>تحديد جرد الأصناف السرية</strong>
              <small>جرد يومي وكمية قصوى لكل صنف</small>
            </button>
          </div>
        ) : null}

        {step === "defineCustom" ? (
          <DefineInventoryPanel client={shortageClient} onMessage={setMessage} onBusy={setBusy} onConfirm={setConfirmation} onRegisterBack={registerBack} />
        ) : null}

        {step === "secretDefine" ? (
          <SecretItemsPanel session={session} shortageClient={shortageClient} onMessage={setMessage} onBusy={setBusy} />
        ) : null}

        {step === "shortages" ? (
          <ShortageProcessingPanel client={shortageClient} canClassify={hasPermission(permissions, "Inventory.Classify")} onMessage={setMessage} onBusy={setBusy} onConfirm={setConfirmation} onRegisterBack={registerBack} />
        ) : null}

        {step === "followUp" ? (
          <FollowUpPanel
            client={shortageClient}
            canApprove={hasPermission(permissions, "Shortages.Approve")}
            onMessage={setMessage}
            onBusy={setBusy}
            onConfirm={setConfirmation}
          />
        ) : null}

        {step === "audit" ? (
          <AuditRequestsPanel client={shortageClient} onMessage={setMessage} onBusy={setBusy} onConfirm={setConfirmation} onRegisterBack={registerBack} />
        ) : null}

        {step === "efficiency" ? (
          <EfficiencyPanel client={shortageClient} onMessage={setMessage} onBusy={setBusy} onConfirm={setConfirmation} />
        ) : null}

        {step === "shortageReport" ? (
          <ShortageReportPanel client={shortageClient} onMessage={setMessage} onBusy={setBusy} onConfirm={setConfirmation} />
        ) : null}

        {step === "done" && finished ? (
          <div className="inventory-done">
            <strong>{finished.queued ? "تم التثبيت — تُرحَّل الفروق في الخلفية" : finished.remote ? `تم تثبيت جرد ${branch?.branchName ?? "الفرع"} على المركز.` : "تم تثبيت الجرد وتحديث المخزون بنجاح."}</strong>
            <dl>
              <div><dt>إجمالي الأصناف</dt><dd>{finished.session.totalItems}</dd></div>
              <div><dt>تم جردها</dt><dd>{finished.session.countedItems}</dd></div>
              <div><dt>غير مجرودة</dt><dd>{finished.session.uncountedItems}</dd></div>
              <div><dt>{finished.queued ? "الترحيل" : finished.remote ? "ثُبّتت على المركز" : "تم ترحيلها"}</dt><dd>{finished.queued ? "في الخلفية" : finished.posted}</dd></div>
            </dl>
            <p className="inventory-hint">
              {finished.queued
                ? "أُغلق الجرد. الفروق تُرحَّل إلى المركز في الخلفية، ويأخذها الفرع في أول مزامنة بإضافتها إلى رصيده الحالي."
                : finished.remote
                ? "ثُبّت كل فارق على المركز أولاً، ويأخذه الفرع في أول مزامنة بإضافته إلى رصيده الحالي، فلا يضيع بيع حدث أثناء الجرد. الأصناف غير المجرودة لم تُغيَّر."
                : "تم تحديث كميات الأصناف المجرودة فقط. الأصناف غير المجرودة لم تُغيَّر كمياتها."}
            </p>
            {phone ? (
              <button type="button" className="primary-button" onClick={() => { setFinished(null); setStep(afterCountStep()); }}>عودة</button>
            ) : (
              <>
                <button type="button" className="primary-button" onClick={() => { setFinished(null); setStep("type"); }}>جرد آخر</button>
                <button type="button" className="ghost-button" onClick={onBack}>العودة إلى البيع</button>
              </>
            )}
          </div>
        ) : null}
      </div>

      {busy ? <div className="drawer-wait"><Waiting compact label={busy} /></div> : null}
      {confirmation ? (
        <div className="inventory-dialog" role="dialog" aria-modal="true" aria-label={confirmation.title}>
          <div className="inventory-dialog-card">
            <strong>{confirmation.title}</strong>
            <p>{confirmation.message}</p>
            <div className="inventory-dialog-actions">
              <button type="button" className="primary-button" onMouseDown={(event) => event.preventDefault()} onClick={(event) => { event.preventDefault(); event.stopPropagation(); const action = confirmation.onAccept; setConfirmation(null); window.setTimeout(action, 0); }}>{confirmation.accept}</button>
              <button type="button" className="ghost-button" onMouseDown={(event) => event.preventDefault()} onClick={() => setConfirmation(null)}>إلغاء</button>
            </div>
          </div>
        </div>
      ) : null}
      {exitPrompt ? (
        <div className="inventory-dialog" role="dialog" aria-modal="true" aria-label="العمل غير محفوظ">
          <div className="inventory-dialog-card">
            <strong>العمل غير محفوظ</strong>
            <p>يوجد عمل غير محفوظ. ماذا تريد أن تفعل قبل المغادرة؟</p>
            <div className="inventory-dialog-actions inv-phone-exit-actions">
              <button type="button" className="primary-button" onClick={() => void resolveExit("save")}>حفظ</button>
              <button type="button" className="danger-button" onClick={() => void resolveExit("discard")}>إهمال</button>
              <button type="button" className="ghost-button" onClick={() => void resolveExit("cancel")}>إلغاء</button>
            </div>
          </div>
        </div>
      ) : null}
    </section>
  );
}

/** سطر حفظ ينتظر دوره في الطابور: الكمية، وحالة الصنف قبل الحفظ (للتراجع إن رفضه الخادم). */
interface PendingSave {
  itemId: string;
  itemNumber: string;
  quantity: number;
  previous: InventoryItem | null;
  attempts: number;
}

/** الحفظ الذي لم يصل المركز يُحفظ على الجهاز، فلا يضيع إن أُعيد تحميل الصفحة، ويُرسل عند العودة للجرد. */
const PENDING_KEY = (sessionId: string) => `xtrapos.inventory.pending.${sessionId}`;
const BATCH_LIMIT = 100;

function readStoredPending(sessionId: string): PendingSave[] {
  try {
    const raw = window.localStorage.getItem(PENDING_KEY(sessionId));
    const parsed = raw ? (JSON.parse(raw) as PendingSave[]) : [];
    return Array.isArray(parsed) ? parsed.filter((job) => typeof job?.itemId === "string" && typeof job?.quantity === "number") : [];
  } catch {
    return [];
  }
}

function storePending(sessionId: string, jobs: PendingSave[]) {
  try {
    if (jobs.length === 0) window.localStorage.removeItem(PENDING_KEY(sessionId));
    else window.localStorage.setItem(PENDING_KEY(sessionId), JSON.stringify(jobs.map((job) => ({ ...job, attempts: 0 }))));
  } catch {
    // التخزين غير متاح: يبقى الطابور في الذاكرة فقط.
  }
}

function upsertItem(items: InventoryItem[], next: InventoryItem) {
  return items.some((item) => item.itemId === next.itemId)
    ? items.map((item) => (item.itemId === next.itemId ? next : item))
    : [...items, next];
}

function CountingPanel({ client, session, canReview, phone = false, branchName = "", handleRef, onSession, onPendingChange, onMessage, onConfirm, onSaveAndExit, onFinished }: {
  client: ReturnType<typeof createInventoryClient>;
  session: InventorySession;
  canReview: boolean;
  /** الموبايل: شكل وسلوك التطبيق القديم. */
  phone?: boolean;
  branchName?: string;
  handleRef?: { current: CountHandle | null };
  onSession: (session: InventorySession) => void;
  onPendingChange: (count: number) => void;
  onMessage: (message: string) => void;
  onConfirm: (confirmation: Confirmation) => void;
  onSaveAndExit: () => void;
  onFinished: (result: { session: InventorySession; posted: number; remote?: boolean; queued?: boolean }) => void;
}) {
  const manual = session.inventoryType === "Manual";
  const [items, setItems] = useState<InventoryItem[]>([]);
  const [loading, setLoading] = useState(true);
  const [tab, setTab] = useState<CountTab>("current");
  const [query, setQuery] = useState("");
  const [drafts, setDrafts] = useState<Record<string, string>>({});
  const [editing, setEditing] = useState<string | null>(null);
  const [lastSaved, setLastSaved] = useState<{ itemId: string; label: string } | null>(null);
  const [manualItem, setManualItem] = useState<InventoryLookup | null>(null);
  const [finalizing, setFinalizing] = useState(false);
  /** ملاحظة المالك: الحفظ في الخلفية. الصنف ينتقل فوراً، والطلبات تُرسل بالترتيب وتُعاد عند انقطاع المركز. */
  const queue = useRef<PendingSave[]>([]);
  const draining = useRef(false);
  const alive = useRef(true);
  const drainTask = useRef<Promise<void>>(Promise.resolve());
  const pace = useRef<"retry" | "now">("retry");
  const hurry = useRef<(() => void) | null>(null);
  const sealed = useRef(false);
  const [pending, setPending] = useState<ReadonlyMap<string, number>>(() => new Map());
  const [retrying, setRetrying] = useState(false);
  const desktop = usesDesktopCustomerKeyboard();
  const [keyboardOpen] = useFullKeyboardVisible();

  useEffect(() => {
    alive.current = true;
    return () => { alive.current = false; };
  }, []);

  const pendingCount = useMemo(() => [...pending.values()].reduce((sum, count) => sum + count, 0), [pending]);
  useEffect(() => { onPendingChange(pendingCount); }, [pendingCount, onPendingChange]);
  useEffect(() => () => onPendingChange(0), [onPendingChange]);

  const load = useCallback(async () => {
    setLoading(true);
    try {
      const result = await client.items(session.sessionId);
      // عدّ لم يصل المركز في المرة السابقة (أُعيد تحميل الصفحة): يظهر محفوظاً ويُرسل الآن.
      const stored = queue.current.length === 0 ? readStoredPending(session.sessionId) : [];
      let loaded = result.items;
      for (const job of stored) {
        const base = loaded.find((item) => item.itemId === job.itemId) ?? job.previous;
        if (!base) continue;
        loaded = upsertItem(loaded, { ...base, isCounted: true, countedQuantity: job.quantity });
      }
      setItems(loaded);
      if (stored.length > 0) {
        queue.current.push(...stored.map((job) => ({ ...job, attempts: 0 })));
        setPending(() => {
          const next = new Map<string, number>();
          for (const job of queue.current) next.set(job.itemId, (next.get(job.itemId) ?? 0) + 1);
          return next;
        });
        void drain();
      }
      onSession(result.session);
    } catch (error) {
      onMessage((error as Error).message);
    } finally {
      setLoading(false);
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [client, session.sessionId]);

  useEffect(() => { void load(); }, [load]);

  // ملاحظة المالك: بعد الحفظ ينتقل الصنف إلى «تم الجرد» ولا يبقى في «لم يتم الجرد».
  // الموبايل اليدوي كما في القديم: رقم الصنف فوق، وتحته «تم جرده» فقط.
  const listTab: CountTab = phone && manual ? "counted" : tab;
  const listQuery = manual && (phone || tab === "current") ? "" : query;
  const visible = useMemo(() => filterItems(items, listTab, listQuery), [items, listTab, listQuery]);
  const paging = usePaging(visible, `${listTab}|${listQuery}`);
  /** الموبايل: الصنف التالي بعد الحفظ يظهر ويُميَّز، ولوحة الجهاز لا تُفتح إلا بالنقر على المربع. */
  const [nextId, setNextId] = useState<string | null>(null);
  /** الموبايل: البطاقة التالية تأخذ مكان البطاقة المحفوظة على الشاشة، فلا تقفز القائمة إلى أعلى. */
  const keepPlace = useRef<{ itemId: string; top: number } | null>(null);
  useLayoutEffect(() => {
    const place = keepPlace.current;
    keepPlace.current = null;
    if (!place) return;
    const card = document.querySelector<HTMLElement>(`[data-count-card='${place.itemId}']`);
    const list = card?.closest<HTMLElement>(".inv-phone-list");
    if (card && list) list.scrollTop += card.getBoundingClientRect().top - place.top;
  }, [items]);

  // الموبايل: «تم حفظ العد» داخل البطاقة 1.8 ثانية.
  useEffect(() => {
    if (!phone || !lastSaved) return undefined;
    const timer = window.setTimeout(() => setLastSaved(null), 1800);
    return () => window.clearTimeout(timer);
  }, [phone, lastSaved]);

  // الموبايل كما في القديم: رقم صنف كامل في البحث ينقل إلى تبويبه، والمعدود يُفتح للتعديل.
  useEffect(() => {
    if (!phone || manual) return;
    const code = query.trim().toLowerCase();
    if (!code) return;
    const exact = items.find((item) => item.itemNumber.trim().toLowerCase() === code);
    if (!exact) return;
    setTab(exact.isCounted ? "counted" : "current");
    if (exact.isCounted && editing !== exact.itemId) {
      setEditing(exact.itemId);
      setDrafts((current) => ({ ...current, [exact.itemId]: formatQuantity(exact.countedQuantity) }));
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [phone, manual, query, items]);

  /** عمل لم يُحفظ: كمية مكتوبة لصنف لم يُجرد، أو تعديل غيّر الكمية. */
  function unsavedIds(): string[] {
    return Object.entries(drafts)
      .filter(([itemId, value]) => {
        if (!value.trim()) return false;
        const item = items.find((entry) => entry.itemId === itemId);
        if (!item) return manualItem?.itemId === itemId;
        if (!item.isCounted) return true;
        return editing === itemId && value.trim() !== formatQuantity(item.countedQuantity);
      })
      .map(([itemId]) => itemId);
  }

  useEffect(() => {
    if (!handleRef) return undefined;
    handleRef.current = {
      hasUnsaved: () => unsavedIds().length > 0,
      saveAll: () => { for (const itemId of unsavedIds()) save(itemId, true); },
      discard: () => { setDrafts({}); setEditing(null); setManualItem(null); },
      flush: () => drain(),
    };
    return () => { handleRef.current = null; };
  });

  function markPending(itemId: string, delta: number) {
    setPending((current) => {
      const next = new Map(current);
      const count = (next.get(itemId) ?? 0) + delta;
      if (count > 0) next.set(itemId, count);
      else next.delete(itemId);
      return next;
    });
  }

  function pause(ms: number) {
    return new Promise<void>((resolve) => {
      const timer = window.setTimeout(resolve, ms);
      hurry.current = () => { window.clearTimeout(timer); resolve(); };
    }).finally(() => { hurry.current = null; });
  }

  /**
   * يرسل كل ما في الطابور دفعة واحدة (حتى 100 صنف) بطلب واحد، ثم ما تجمّع بعدها.
   * انقطاع أو مهلة أو خطأ في المركز (5xx): يُعاد تلقائياً. صنف رفضه الخادم: يرجع كما كان مع رسالة.
   */
  async function drain() {
    if (draining.current) return drainTask.current;
    const task = runDrain();
    drainTask.current = task;
    return task;
  }

  async function runDrain() {
    draining.current = true;
    let attempts = 0;
    try {
      while (alive.current && !sealed.current && queue.current.length > 0) {
        const batch = queue.current.slice(0, BATCH_LIMIT);
        const latest = new Map<string, number>();
        for (const job of batch) latest.set(job.itemId, job.quantity);
        try {
          const result = await client.countBatch(
            session.sessionId,
            [...latest.entries()].map(([itemId, quantity]) => ({ itemId, quantity })),
          );
          if (sealed.current) return;
          queue.current.splice(0, batch.length);
          storePending(session.sessionId, queue.current);
          attempts = 0;
          setRetrying(false);
          const stillQueued = new Set(queue.current.map((job) => job.itemId));
          const saved = result.items.filter((item) => !stillQueued.has(item.itemId));
          const rejected = new Map(result.rejected.map((entry) => [entry.itemId, entry.message]));
          setItems((current) => {
            let next = current;
            for (const item of saved) next = upsertItem(next, item);
            for (const job of batch) {
              if (!rejected.has(job.itemId) || stillQueued.has(job.itemId)) continue;
              next = job.previous ? upsertItem(next, job.previous) : next.filter((item) => item.itemId !== job.itemId);
            }
            return next;
          });
          if (rejected.size > 0) {
            const numbers = batch.filter((job) => rejected.has(job.itemId)).map((job) => job.itemNumber);
            onMessage(`لم يُحفظ عدّ ${[...new Set(numbers)].join("، ")}: ${[...rejected.values()][0]}`);
          }
          onSession(result.session);
          for (const job of batch) markPending(job.itemId, -1);
        } catch (error) {
          if (sealed.current) return;
          const status = errorStatus(error);
          if (status !== undefined && status >= 400 && status < 500 && status !== 408 && status !== 429) {
            // الدفعة كلها مرفوضة (الجرد أُغلق مثلاً): لا تُعاد، وترجع الأصناف كما كانت.
            queue.current.splice(0, batch.length);
            storePending(session.sessionId, queue.current);
            const stillQueued = new Set(queue.current.map((job) => job.itemId));
            setItems((current) => batch.reduce(
              (next, job) => stillQueued.has(job.itemId)
                ? next
                : job.previous ? upsertItem(next, job.previous) : next.filter((item) => item.itemId !== job.itemId),
              current,
            ));
            for (const job of batch) markPending(job.itemId, -1);
            onMessage(`لم يُحفظ العدّ: ${(error as Error).message}`);
            continue;
          }
          const hurryNow = () => pace.current === "now";
          if (hurryNow()) return;
          attempts += 1;
          setRetrying(true);
          await pause(Math.min(15000, 1000 * 2 ** Math.min(attempts, 4)));
          if (hurryNow()) return;
        }
      }
    } finally {
      draining.current = false;
    }
  }

  function save(itemId: string, quiet = false) {
    // الكمية الافتراضية صفر (باهت): الحفظ بلا كتابة يحفظ صفراً.
    const typed = (drafts[itemId] ?? "").trim();
    const quantity = parseCountInput(typed === "" ? "0" : typed);
    if (quantity === null) {
      onMessage("أدخل كمية صحيحة. الصفر مسموح والسالبة غير مسموحة.");
      return;
    }

    const previous = items.find((item) => item.itemId === itemId) ?? null;
    const base: InventoryItem | null = previous ?? (manualItem?.itemId === itemId
      ? {
        sessionItemId: "", itemId, itemNumber: manualItem.itemNumber, itemName: manualItem.itemName, isCounted: false,
        countedQuantity: null, countedAt: null, countedByName: null, posted: false, expectedQuantity: null, difference: null,
        quantityAfterPosting: null,
      }
      : null);
    if (!base) return;

    onMessage("");
    const optimistic: InventoryItem = {
      ...base,
      isCounted: true,
      countedQuantity: quantity,
      countedAt: new Date().toISOString(),
      difference: base.expectedQuantity === null ? null : quantity - base.expectedQuantity,
    };
    setItems((current) => upsertItem(current, optimistic));
    setDrafts((current) => { const next = { ...current }; delete next[itemId]; return next; });
    setEditing(null);
    setLastSaved({ itemId, label: base.itemName || base.itemNumber });
    if (manual) setManualItem(null);

    queue.current.push({ itemId, itemNumber: base.itemNumber, quantity, previous, attempts: 0 });
    storePending(session.sessionId, queue.current);
    markPending(itemId, 1);
    void drain();

    if (phone) {
      // كما في القديم: البحث المطابق لهذا الصنف يُمسح. والصنف التالي يظهر ويُميَّز بلا تركيز.
      if (query.trim().toLowerCase() === base.itemNumber.trim().toLowerCase()) setQuery("");
      if (!quiet && !manual && tab === "current") {
        const next = itemAfterSave(visible, itemId);
        setNextId(next?.itemId ?? null);
        const saved = document.querySelector<HTMLElement>(`[data-count-card='${itemId}']`);
        keepPlace.current = next && saved ? { itemId: next.itemId, top: saved.getBoundingClientRect().top } : null;
      }
      return;
    }

    // الصنف التالي في «لم يتم الجرد» يأخذ التركيز مباشرة.
    if (!manual && tab === "current") {
      const next = itemAfterSave(visible, itemId);
      if (next) window.setTimeout(() => document.querySelector<HTMLInputElement>(`[data-count-item='${next.itemId}']`)?.focus(), 0);
    }
  }

  async function lookup(event: FormEvent) {
    event.preventDefault();
    await lookupCode(query.trim());
  }

  /** بحث بالرقم المكتوب أو المقروء بالكاميرا. */
  async function lookupCode(code: string) {
    if (!code) return;
    onMessage("");
    try {
      const found = await client.lookup(session.sessionId, code);
      // الحالة المحلية أحدث من الخادم ما دام في الطابور حفظ لم يصل بعد.
      const local = items.find((entry) => entry.itemId === found.itemId);
      const isCounted = local?.isCounted ?? found.isCounted;
      const countedQuantity = local?.isCounted ? local.countedQuantity : found.countedQuantity;
      if (manual && phone && isCounted) {
        // كما في القديم: صنف معدود سابقاً يُفتح للتعديل في «تم جرده».
        setManualItem(null);
        setEditing(found.itemId);
        setDrafts((current) => ({ ...current, [found.itemId]: formatQuantity(countedQuantity) }));
        setQuery("");
        window.setTimeout(() => {
          const card = document.querySelector<HTMLElement>(`[data-count-card='${found.itemId}']`);
          if (card && typeof card.scrollIntoView === "function") card.scrollIntoView({ block: "center", behavior: "smooth" });
        }, 0);
        return;
      }
      if (manual) {
        setManualItem(found);
        setTab("current");
        setDrafts((current) => ({ ...current, [found.itemId]: countedQuantity === null ? "" : String(countedQuantity) }));
        if (isCounted) onMessage("تم جرد هذا الصنف سابقًا، ويمكنك تعديل الكمية.");
        setQuery("");
      } else {
        setTab(isCounted ? "counted" : "current");
        setQuery(found.itemNumber);
        if (isCounted) {
          setEditing(found.itemId);
          setDrafts((current) => ({ ...current, [found.itemId]: formatQuantity(countedQuantity) }));
        }
      }
      if (!phone) window.setTimeout(() => document.querySelector<HTMLInputElement>(`[data-count-item='${found.itemId}']`)?.focus(), 0);
    } catch (error) {
      onMessage((error as Error).message);
    }
  }

  function finalize() {
    if (finalizing) return;
    onConfirm({
      title: phone ? "تثبيت" : "تثبيت الجرد",
      message: phone ? "هل تريد تثبيت الجرد؟" : "سيتم إغلاق الجرد وكتابة كل فروق الكمية على المركز الآن. لا يُثبَّت جرد ناقص. هل تريد المتابعة؟",
      accept: "تثبيت",
      onAccept: () => { void acceptFinalize(); },
    });
  }

  /**
   * التثبيت الفوري (المالك 30 نوفمبر): الملخص يظهر فوراً من عدّ الجهاز، والتثبيت يُرسل في الخلفية
   * (inventory/finalizeQueue) مع ما بقي على الجهاز، بعد انتهاء حفظ كان في الطريق. الطلب محفوظ على الجهاز
   * ويُعاد حتى ينجح، والمركز يغلق الجرد فوراً ويكتب الفروق بعامل خلفي. لا يُثبَّت جرد ناقص: الزر لا يُفعَّل قبل عدّ الكل،
   * والخادم يرفض جرداً ناقصاً ويظهر الرفض عند فتح الجرد.
   */
  function acceptFinalize() {
    if (finalizing) return;
    setFinalizing(true);
    onMessage("");
    sealed.current = true;
    // طلب حفظ في الطريق يكمل وحده (بلا انتظار بين المحاولات)، والتثبيت ينتظره ثم يُرسل.
    const inFlight = draining.current ? drainTask.current : Promise.resolve();
    pace.current = "now";
    hurry.current?.();
    const pending = queue.current.splice(0);
    storePending(session.sessionId, []);
    setPending(new Map());
    const latest = new Map<string, number>();
    for (const job of pending) latest.set(job.itemId, job.quantity);
    const job: FinalizeJob = {
      sessionId: session.sessionId,
      branchId: client.branchId,
      counts: [...latest.entries()].map(([itemId, quantity]) => ({ itemId, quantity })),
      createdAt: new Date().toISOString(),
    };
    saveFinalizeJob(job);
    const total = items.length;
    const countedNow = items.filter((item) => item.isCounted).length;
    onFinished({
      session: { ...session, countedItems: countedNow, uncountedItems: Math.max(0, total - countedNow), totalItems: total },
      posted: 0,
      remote: true,
      queued: true,
    });
    void runFinalizeJob(job, (next) => client.finalize(next.sessionId, next.counts), inFlight);
  }

  function editor(itemId: string, label: string) {
    const value = drafts[itemId] ?? "";
    return (
      <div className="inventory-qty">
        <button type="button" aria-label="إنقاص الكمية" onClick={() => setDrafts((current) => ({ ...current, [itemId]: stepQuantity(current[itemId] ?? "", -1) }))}>−</button>
        <CountQuantityField
          data-count-item={itemId}
          label={`الكمية الفعلية ${label}`}
          title={label}
          value={value}
          onChange={(next) => setDrafts((current) => ({ ...current, [itemId]: next }))}
          onEnter={() => save(itemId)}
        />
        <button type="button" aria-label="زيادة الكمية" onClick={() => setDrafts((current) => ({ ...current, [itemId]: stepQuantity(current[itemId] ?? "", 1) }))}>+</button>
        <button type="button" className="primary-button" onClick={() => save(itemId)}>حفظ</button>
      </div>
    );
  }

  /**
   * قاعدة المالك: «تثبيت الجرد» يُفعَّل فور عدّ كل الأصناف على الجهاز.
   * وصول الحفظ للمركز والترحيل يجريان في الخلفية، ولا يُثبَّت جرد ناقص.
   */
  const counted = items.filter((item) => item.isCounted).length;
  const total = manual ? counted : session.totalItems;
  const remaining = manual ? 0 : Math.max(total - counted, 0);
  const allCounted = manual
    ? counted > 0 && !manualItem
    : total > 0 && remaining === 0;

  const progress = manual
    ? `تم جرد ${counted} صنف`
    : `تم جرد ${counted} من ${total} صنف`;

  if (phone) {
    const percent = !manual && total > 0 ? Math.round((counted / total) * 100) : 0;
    const typeLine = session.pages.length > 0
      ? `${session.inventoryTypeLabel} — ${session.pages.map((page) => `صفحة ${page}`).join("، ")}`
      : session.inventoryTypeLabel;
    const stepper = (itemId: string, label: string) => (
      <div className="inv-phone-stepper">
        <button type="button" aria-label="إنقاص الكمية" onClick={() => setDrafts((current) => ({ ...current, [itemId]: stepQuantity(current[itemId] ?? "", -1) }))}>−</button>
        <CountQuantityField
          data-count-item={itemId}
          label={`الكمية الفعلية ${label}`}
          title={label}
          value={drafts[itemId] ?? ""}
          onChange={(next) => setDrafts((current) => ({ ...current, [itemId]: next }))}
          onEnter={() => save(itemId)}
          onFocus={(event) => event.currentTarget.select()}
        />
        <button type="button" aria-label="زيادة الكمية" onClick={() => setDrafts((current) => ({ ...current, [itemId]: stepQuantity(current[itemId] ?? "", 1) }))}>+</button>
      </div>
    );
    return (
      <div className="inventory-count inv-phone-count">
        <header className="inv-phone-head">
          <strong>{branchName} — {typeLine}</strong>
          <span>{manual ? progress : `${progress} · ${percent}%`}</span>
        </header>

        <div className="inventory-list inv-phone-list">
          <form className="inv-phone-search" onSubmit={(event) => void lookup(event)}>
            <div className="inv-phone-search-field">
              <input
                value={query}
                onChange={(event) => setQuery(event.target.value)}
                placeholder={manual ? "رقم الصنف" : "بحث باسم الصنف أو رقم الصنف"}
                aria-label="بحث"
                enterKeyHint="search"
                autoComplete="off"
              />
              {query || manual ? <button type="button" aria-label="مسح البحث" onClick={() => { setQuery(""); if (manual) setManualItem(null); }}>×</button> : null}
              <ScanButton onScan={(code) => { setQuery(code); void lookupCode(code); }} />
            </div>
          </form>

          {manual ? (
            <>
              {manualItem ? (
                <div className="inv-phone-entry">
                  <strong>{manualItem.itemName || "صنف بدون اسم"}</strong>
                  {manualItem.convertedFromPackage ? <small>تم تحويل {manualItem.scannedItemNumber} إلى وحدة الجرد الأساسية.</small> : null}
                  <span className="inv-card-label">الكمية الفعلية:</span>
                  {stepper(manualItem.itemId, manualItem.itemName)}
                  <button type="button" className="inv-card-save" onClick={() => save(manualItem.itemId)}>حفظ</button>
                </div>
              ) : null}
              <h3 className="inv-phone-section">تم جرده</h3>
            </>
          ) : (
            <div className="inv-phone-tabs" role="tablist">
              <button type="button" role="tab" aria-selected={tab === "current"} className={tab === "current" ? "is-active" : undefined} onClick={() => setTab("current")}>الجرد الحالي</button>
              <button type="button" role="tab" aria-selected={tab === "counted"} className={tab === "counted" ? "is-active" : undefined} onClick={() => setTab("counted")}>تم الجرد</button>
            </div>
          )}

          {retrying && pendingCount > 0 ? (
            <p className="inventory-hint is-warning" role="status">تعذر الوصول للمركز. سيُعاد حفظ {pendingCount} صنف تلقائياً، لا تغلق الشاشة.</p>
          ) : null}

          {loading ? <Waiting compact label="جاري تحميل الأصناف..." /> : null}
          {!loading ? paging.visible.map((item) => {
            const editingThis = item.isCounted && editing === item.itemId;
            return (
              <article
                key={item.itemId}
                data-count-card={item.itemId}
                className={["inv-card", nextId === item.itemId && !item.isCounted ? "is-next" : ""].filter(Boolean).join(" ")}
                aria-label={item.isCounted ? `${item.itemNumber} تم حفظ العد` : undefined}
              >
                <span className="inv-card-number">{item.itemNumber}</span>
                <strong className="inv-card-name">{item.itemName || "صنف بدون اسم"}</strong>
                {item.isCounted && !editingThis ? (
                  <>
                    {lastSaved?.itemId === item.itemId ? <span className="inv-card-success">تم حفظ العد</span> : null}
                    <span className="inv-card-line">المعدود: {formatQuantity(item.countedQuantity)}</span>
                    {canReview ? <span className="inv-card-line">المفترض: {formatQuantity(item.expectedQuantity)}</span> : null}
                    {canReview ? <span className="inv-card-line">الفارق: {formatDifference(item.difference)}</span> : null}
                    <button type="button" className="inv-card-edit" onClick={() => { setEditing(item.itemId); setDrafts((current) => ({ ...current, [item.itemId]: formatQuantity(item.countedQuantity) })); }}>تعديل</button>
                  </>
                ) : (
                  <>
                    {item.isCounted ? null : <span className="inv-card-label">المعدود</span>}
                    {stepper(item.itemId, item.itemName ?? item.itemNumber)}
                    <button type="button" className="inv-card-save" onClick={() => save(item.itemId)}>حفظ</button>
                    {editingThis ? <button type="button" className="inv-card-cancel" onClick={() => setEditing(null)}>إلغاء</button> : null}
                  </>
                )}
              </article>
            );
          }) : null}
          {!loading && visible.length === 0 ? (
            <p className="inv-phone-empty">{listTab === "counted" ? "لم يتم جرد أي صنف بعد." : "لا توجد أصناف مطابقة للبحث في الجرد الحالي."}</p>
          ) : null}
          {!loading ? <Pager {...paging} /> : null}
        </div>

        <footer className="inv-phone-bar">
          {!allCounted ? (
            <small>{manual ? "احفظ عدّ الأصناف المضافة لتفعيل «تثبيت»." : `احفظ عدّ كل الأصناف لتفعيل «تثبيت» (بقي ${remaining}).`}</small>
          ) : null}
          <div className="inv-phone-bar-actions">
            <button type="button" className="inv-phone-exit" disabled={finalizing || pendingCount > 0} onClick={onSaveAndExit}>حفظ وخروج</button>
            <button type="button" className="inv-phone-commit" disabled={finalizing || !allCounted} onClick={finalize}>
              {finalizing ? "جاري التثبيت..." : "تثبيت"}
            </button>
          </div>
        </footer>
      </div>
    );
  }

  return (
    <div className="inventory-count">
      <header className="inventory-count-head">
        <div>
          <strong>{session.inventoryTypeLabel}</strong>
          {session.pages.length > 0 ? <span>الصفحات: {session.pages.join("، ")}</span> : null}
        </div>
        <span className="inventory-progress">{progress}</span>
      </header>

      <form className="inventory-search" onSubmit={(event) => void lookup(event)}>
        <input
          value={query}
          onChange={(event) => setQuery(event.target.value)}
          placeholder={manual ? "رقم الصنف / باركود" : "بحث باسم الصنف أو رقم الصنف"}
          aria-label="بحث"
        />
        {query ? <button type="button" className="ghost-button" aria-label="مسح البحث" onClick={() => setQuery("")}>×</button> : null}
        <button type="submit" className="ghost-button">{manual ? "إضافة" : "بحث"}</button>
      </form>

      <div className="inventory-tabs" role="tablist">
        <button type="button" role="tab" aria-selected={tab === "current"} className={tab === "current" ? "is-active" : undefined} onClick={() => setTab("current")}>
          {manual ? "الجرد الحالي" : `لم يتم الجرد (${remaining})`}
        </button>
        <button type="button" role="tab" aria-selected={tab === "counted"} className={tab === "counted" ? "is-active" : undefined} onClick={() => setTab("counted")}>
          تم الجرد ({counted})
        </button>
      </div>

      {lastSaved ? (
        <p className="inventory-hint inventory-last-saved" role="status">
          تم حفظ عدّ «{lastSaved.label}»{pending.has(lastSaved.itemId) ? " · يُرسل للمركز..." : ""}
        </p>
      ) : null}
      {pendingCount > 0 ? (
        <p className={retrying ? "inventory-hint is-warning" : "inventory-hint"} role="status">
          {retrying
            ? `تعذر الوصول للمركز. سيُعاد حفظ ${pendingCount} صنف تلقائياً، لا تغلق الشاشة.`
            : `جاري إرسال ${pendingCount} صنف للمركز...`}
        </p>
      ) : null}

      <div className="inventory-list">
        {loading ? <Waiting compact label="جاري تحميل الأصناف..." /> : null}
        {!loading && manual && tab === "current" ? (
          manualItem ? (
            <article className="inventory-row">
              <div className="inventory-row-name">
                <span className="inventory-number">{manualItem.itemNumber}</span>
                <strong>{manualItem.itemName}</strong>
                {manualItem.convertedFromPackage ? <small>تم تحويل {manualItem.scannedItemNumber} إلى وحدة الجرد الأساسية.</small> : null}
              </div>
              {editor(manualItem.itemId, manualItem.itemName)}
            </article>
          ) : <p className="inventory-hint">اكتب رقم الصنف أو امسح الباركود ثم اضغط «إضافة».</p>
        ) : null}
        {!loading && !(manual && tab === "current") ? paging.visible.map((item) => (
          <article
            key={item.itemId}
            className={["inventory-row", item.isCounted ? "is-selected" : "", lastSaved?.itemId === item.itemId ? "is-saved" : ""].filter(Boolean).join(" ")}
            aria-label={item.isCounted ? `${item.itemNumber} تم حفظ العد` : undefined}
          >
            <div className="inventory-row-name">
              <span className="inventory-number">{item.itemNumber}</span>
              <strong>{item.itemName || "صنف بدون اسم"}</strong>
            </div>
            {item.isCounted && editing !== item.itemId ? (
              <div className="inventory-counted">
                {pending.has(item.itemId)
                  ? <span className="inventory-saved is-pending">يُرسل للمركز...</span>
                  : lastSaved?.itemId === item.itemId ? <span className="inventory-saved">تم حفظ العد</span> : null}
                <span>المعدود: {formatQuantity(item.countedQuantity)}</span>
                {canReview ? <span>المفترض: {formatQuantity(item.expectedQuantity)}</span> : null}
                {canReview ? <span>الفارق: {formatDifference(item.difference)}</span> : null}
                <button type="button" className="ghost-button" onClick={() => { setEditing(item.itemId); setDrafts((current) => ({ ...current, [item.itemId]: formatQuantity(item.countedQuantity) })); }}>تعديل</button>
              </div>
            ) : (
              <>
                {editor(item.itemId, item.itemName ?? item.itemNumber)}
                {editing === item.itemId ? <button type="button" className="ghost-button" onClick={() => setEditing(null)}>إلغاء</button> : null}
              </>
            )}
          </article>
        )) : null}
        {!loading && !(manual && tab === "current") && visible.length === 0 ? (
          <p className="inventory-hint">{tab === "counted" ? "لم يتم جرد أي صنف بعد." : "لا توجد أصناف مطابقة للبحث في الجرد الحالي."}</p>
        ) : null}
        {!loading && !(manual && tab === "current") ? <Pager {...paging} /> : null}
      </div>

      <footer className="inventory-actions">
        {!allCounted ? (
          <small className="inventory-hint">
            {manual ? "احفظ عدّ الأصناف المضافة لتفعيل «تثبيت الجرد»." : `احفظ عدّ كل الأصناف لتفعيل «تثبيت الجرد» (بقي ${remaining}).`}
          </small>
        ) : null}
        <button type="button" className="ghost-button" disabled={finalizing || pendingCount > 0} onClick={onSaveAndExit}>حفظ وخروج</button>
        <button type="button" className="primary-button" disabled={finalizing || !allCounted} onClick={finalize}>
          {finalizing ? "جاري التثبيت..." : "تثبيت الجرد"}
        </button>
      </footer>
      {desktop ? <KeyboardToggle /> : null}
      {desktop && keyboardOpen ? <FullKeyboard onEnter={() => (document.activeElement as HTMLElement | null)?.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", bubbles: true }))} /> : null}
    </div>
  );
}

/** نص تحذير الموقع قبل الجرد: داخل فرع آخر، أو بعيد عن الفرع المختار. */
function LocationWarning({ warning, branchName }: { warning: StocktakeLocationWarning; branchName: string }) {
  return (
    <div className="inventory-wrong-branch" role="alert">
      <strong>{warning.kind === "otherBranch" ? `أنت موجود في ${warning.branch.branchName}` : `أنت بعيد عن ${branchName} نحو ${formatDistance(warning.meters)}`}</strong>
      {warning.kind === "otherBranch" ? `اخترت جرد ${branchName}. ` : null}تحقق من مكانك قبل البدء بعملية الجرد.
    </div>
  );
}
