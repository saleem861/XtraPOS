import { useCallback, useEffect, useMemo, useRef, useState, type FormEvent, type MutableRefObject } from "react";
import { createPortal } from "react-dom";
import type { InventoryType } from "../api/inventory";
import { newRequestId } from "../api/inventoryReview";
import {
  isPurchaseRow,
  type AuditRequest,
  type CustomInventory,
  type EfficiencyRow,
  type FollowUpTab,
  type FollowUpView,
  type ItemBranchState,
  type ItemClassification,
  type RunItemBranch,
  type AuditCandidate,
  type ProcessingReport,
  type RunHeader,
  type PurchaseRow,
  type RunItem,
  type ShortageClient,
  type ShortageDecisionBody,
  type ShortageOptions,
  type ShortageScopeSummary,
  type Supplier,
  type SupplyRequest,
  type TaskQuantityBranch,
  type TaskRow,
  type UserOption,
} from "../api/shortages";
import {
  correctionDifference,
  customShortageRefusal,
  mergeCustomBranchesByName,
  formatDate,
  formatDateTime,
  formatDifference,
  formatQuantity,
  normalizeDigits,
  parseCountInput,
  parseOptionalQuantity,
  stepQuantity,
  SHORTAGE_TYPES,
  togglePage,
} from "../inventory/inventoryRules";
import { buildFollowUpPrintHtml, buildSupplyRequestPrintHtml, openPrintHtml, PRINT_FAILURE } from "../inventory/followUpPrint";
import type { BackHandler, PanelConfirmation } from "./InventoryReviewPanels";
import { Waiting } from "./Waiting";
import { distinctBy } from "../distinct";
import { hebronToday, shiftDate } from "../cart/heldDraftFilters";
import { Pager, usePaging } from "./Pager";
import { BranchCardPicker } from "./BranchCardPicker";
import { CountQuantityField } from "./CountQuantityField";
import { DateInput } from "./DateInput";
import { ScanButton, ScanWrap } from "./ScanButton";

/** مرجع ثابت لقائمة فارغة. */
const EMPTY: never[] = [];

interface PanelProps {
  client: ShortageClient;
  onMessage: (message: string) => void;
  onBusy: (label: string) => void;
  onConfirm: (confirmation: PanelConfirmation) => void;
}

/** تشغيل طلب مع مؤشر الانتظار ورسالة الخطأ الموحّدة. */
function useAction(onMessage: (message: string) => void, onBusy: (label: string) => void) {
  return useCallback(async <T,>(label: string, action: () => Promise<T>): Promise<T | undefined> => {
    onBusy(label);
    onMessage("");
    try {
      return await action();
    } catch (error) {
      onMessage((error as Error).message);
      return undefined;
    } finally {
      onBusy("");
    }
  }, [onMessage, onBusy]);
}

function DateRange({ from, to, onChange, onSubmit }: { from: string; to: string; onChange: (from: string, to: string) => void; onSubmit: () => void }) {
  return (
    <form className="inventory-filter" onSubmit={(event) => { event.preventDefault(); onSubmit(); }}>
      <label>من تاريخ<DateInput value={from} onChange={(event) => onChange(event.target.value, to)} /></label>
      <label>إلى تاريخ<DateInput value={to} onChange={(event) => onChange(from, event.target.value)} /></label>
      <button type="submit" className="primary-button">عرض</button>
    </form>
  );
}

// ======================================================================
// معالجة النواقص
// ======================================================================

export function ShortageProcessingPanel({ client, canClassify = false, onMessage, onBusy, onConfirm, onRegisterBack }: PanelProps & { canClassify?: boolean; onRegisterBack: (handler: BackHandler | null) => void }) {
  const run = useAction(onMessage, onBusy);
  const [options, setOptions] = useState<ShortageOptions | null>(null);
  const [runId, setRunId] = useState("");
  const [summary, setSummary] = useState<ShortageScopeSummary | null>(null);
  const [finished, setFinished] = useState<{ tasks: number; items: number } | null>(null);
  const setupBack = useRef<(() => boolean) | null>(null);

  const loadOptions = useCallback(async () => {
    const value = await run("جاري تحميل الفروع...", () => client.options());
    if (value) {
      setOptions({
        ...value,
        branches: distinctBy(value.branches, (branch) => branch.branchName),
        users: distinctBy(value.users, (user) => user.displayName),
        customInventories: distinctBy(value.customInventories, (custom) => custom.name),
      });
    }
  }, [client, run]);

  useEffect(() => { void loadOptions(); }, [loadOptions]);

  useEffect(() => {
    onRegisterBack(() => {
      if (runId) { setRunId(""); void loadOptions(); return true; }
      if (finished) { setFinished(null); return true; }
      return setupBack.current?.() ?? false;
    });
    return () => onRegisterBack(null);
  }, [runId, finished, loadOptions, onRegisterBack]);

  if (finished) {
    return (
      <div className="inventory-done">
        <strong>تم التثبيت النهائي.</strong>
        <p>تمت معالجة {finished.items} صنف، وأُنشئت {finished.tasks} مهمة في «متابعة النواقص».</p>
        <button type="button" className="primary-button" onClick={() => { setFinished(null); void loadOptions(); }}>معالجة جديدة</button>
      </div>
    );
  }

  if (runId) {
    return (
      <RunView
        client={client}
        runId={runId}
        summary={summary}
        canClassify={canClassify}
        onMessage={onMessage}
        onBusy={onBusy}
        onConfirm={onConfirm}
        onFinished={(result) => { setRunId(""); setFinished(result); }}
        onDiscarded={() => { setRunId(""); void loadOptions(); }}
      />
    );
  }

  if (!options) return <Waiting compact label="جاري التحميل..." />;
  return (
    <ShortageSetup
      client={client}
      options={options}
      backRef={setupBack}
      onConfirm={onConfirm}
      onMessage={onMessage}
      onResume={(id) => { setSummary(null); setRunId(id); }}
      onStart={async (request) => {
        const result = await run("جاري حساب الكميات المطلوبة...", () => client.start(request));
        setSummary(result?.resumed ? null : result?.summary ?? null);
        if (result?.draft) setRunId(result.draft.runId);
      }}
    />
  );
}

type SetupStep = "branches" | "type" | "pages" | "manual" | "custom" | "employees" | "days" | "resume";

/**
 * «معالجة النواقص» بتسلسل النظام القديم:
 * اختيار الفروع ← نوع معالجة النواقص ← (الدوري: اختيار الصفحات / اليدوي: جرد يدوي أو الجرد المخصص)
 * ← عدد أيام التوفير (− N +) ← «تثبيت ومتابعة» ← (معالجة مفتوحة: متابعة أو جديد).
 */
function ShortageSetup({ client, options, backRef, onConfirm, onMessage, onResume, onStart }: {
  client: ShortageClient;
  options: ShortageOptions;
  backRef: MutableRefObject<(() => boolean) | null>;
  onConfirm: (confirmation: PanelConfirmation) => void;
  onMessage: (message: string) => void;
  onResume: (runId: string) => void;
  onStart: (request: Parameters<ShortageClient["start"]>[0]) => Promise<void>;
}) {
  const [step, setStep] = useState<SetupStep>("branches");
  const [trail, setTrail] = useState<SetupStep[]>([]);
  const [type, setType] = useState<InventoryType>("Important");
  const [branchIds, setBranchIds] = useState<string[]>([]);
  // كما في النظام القديم: صفحات اليوم محددة مسبقاً ويمكن تغييرها.
  const [pages, setPages] = useState<number[]>(() => options.todayPages ?? []);
  const [days, setDays] = useState(7);
  const [customId, setCustomId] = useState("");
  // ملاحظة المالك: الافتراضي البارحة إلى اليوم، والموظفون فقط من نفّذ جرداً يدوياً في الفترة.
  const [manualFrom, setManualFrom] = useState(() => shiftDate(hebronToday(), -1));
  const [manualTo, setManualTo] = useState(() => hebronToday());
  const [userIds, setUserIds] = useState<string[]>([]);
  const [counters, setCounters] = useState<UserOption[] | null>(null);

  function go(next: SetupStep) {
    onMessage("");
    setTrail((current) => [...current, step]);
    setStep(next);
  }

  useEffect(() => {
    backRef.current = () => {
      if (trail.length === 0) return false;
      setStep(trail[trail.length - 1]);
      setTrail((current) => current.slice(0, -1));
      return true;
    };
    return () => { backRef.current = null; };
  }, [backRef, trail]);

  useEffect(() => {
    if (step !== "employees") return undefined;
    if (!manualFrom || !manualTo) { setCounters([]); return undefined; }
    let stop = false;
    setCounters(null);
    void client.manualCounters(manualFrom, manualTo, branchIds)
      .then((value) => {
        if (stop) return;
        const users = distinctBy(value.users, (user) => user.displayName);
        setCounters(users);
        setUserIds((current) => current.filter((id) => users.some((user) => user.userId === id)));
      })
      .catch((error: Error) => { if (!stop) { setCounters([]); onMessage(error.message); } });
    return () => { stop = true; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [step, manualFrom, manualTo, branchIds.join(","), client]);

  function submit(replaceDraft: boolean) {
    if (days < 1 || days > 365) { onMessage("أيام التوفير يجب أن تكون من 1 إلى 365."); return; }
    void onStart({
      shortageType: type,
      branchIds,
      pages: type === "Periodic" ? pages : [],
      supplyDays: days,
      customInventoryId: type === "Custom" ? customId || null : null,
      manualFrom: type === "Manual" ? manualFrom || null : null,
      manualTo: type === "Manual" ? manualTo || null : null,
      userIds: type === "Manual" ? userIds : [],
      replaceDraft,
    });
  }

  function chooseType(next: InventoryType) {
    setType(next);
    if (next === "Periodic") go("pages");
    else if (next === "Manual") go("manual");
    else go("days");
  }

  return (
    <div className="inventory-report">
      {step === "branches" ? (
        <section className="inventory-section" aria-label="اختيار الفروع">
          <strong>اختيار الفروع</strong>
          <small className="inventory-hint">يمكن اختيار أكثر من فرع لمعالجة النواقص.</small>
          <BranchCardPicker
            branches={options.branches.map((branch) => ({ ...branch, note: branch.current ? "فرع هذا الجهاز" : undefined }))}
            selected={branchIds}
            onToggle={(id) => setBranchIds((current) => current.includes(id) ? current.filter((entry) => entry !== id) : [...current, id])}
            onAll={(all) => setBranchIds(all ? options.branches.map((branch) => branch.branchId) : [])}
          />
          <button
            type="button"
            className="primary-button"
            onClick={() => { if (branchIds.length === 0) { onMessage("يرجى اختيار فرع واحد على الأقل"); return; } go("type"); }}
          >متابعة</button>
        </section>
      ) : null}

      {step === "type" ? (
        <div className="inventory-menu" aria-label="نوع معالجة النواقص">
          <strong>نوع معالجة النواقص</strong>
          <p className="inventory-hint">اختر نوع الأصناف التي تريد حساب نواقصها.</p>
          {SHORTAGE_TYPES.filter((option) => option.value !== "Custom").map((option) => (
            <button key={option.value} type="button" className="inventory-card" onClick={() => chooseType(option.value)}>
              <strong>{option.label}</strong>
            </button>
          ))}
          {/* المالك 19 ديسمبر 2026: «جرد الأصناف السرية» بجانب الدوري والمهمة والمخصص، ويُعالج كبقية الأصناف.
              يُجرد يومياً، فلا يُشترط اكتماله في كل الفروع المختارة كالجرد المخصص. */}
          {options.customInventories.filter((custom) => custom.secret).map((custom) => (
            <button
              key={custom.customInventoryId}
              type="button"
              className="inventory-card is-secret"
              onClick={() => { setType("Custom"); setCustomId(custom.customInventoryId); go("days"); }}
            >
              <strong>جرد الأصناف السرية</strong>
              <small>{custom.items} صنف</small>
            </button>
          ))}
        </div>
      ) : null}

      {step === "pages" ? (
        <section className="inventory-section" aria-label="اختيار الصفحات">
          <strong>اختيار الصفحات</strong>
          <small className="inventory-hint">صفحات اليوم محددة مسبقاً ويمكن تغييرها يدوياً. يمكن اختيار أكثر من صفحة.</small>
          <div className="inventory-page-grid">
            {Array.from({ length: options.pageCount }, (_, index) => index + 1).map((page) => (
              <button
                key={page}
                type="button"
                className={pages.includes(page) ? "inventory-page is-selected" : "inventory-page"}
                aria-pressed={pages.includes(page)}
                onClick={() => setPages((current) => togglePage(current, page))}
              >
                {pages.includes(page) ? "✓ " : ""}الصفحة {page}
              </button>
            ))}
          </div>
          <button
            type="button"
            className="primary-button"
            onClick={() => { if (pages.length === 0) { onMessage("يرجى اختيار صفحة واحدة على الأقل"); return; } go("days"); }}
          >متابعة</button>
        </section>
      ) : null}

      {step === "manual" ? (
        <div className="inventory-menu" aria-label="الجرد اليدوي">
          <strong>الجرد اليدوي</strong>
          <button type="button" className="inventory-card" onClick={() => { setType("Manual"); go("employees"); }}>
            <strong>جرد يدوي</strong>
            <small>آخر عدّ مكتمل في الفترة للموظفين المختارين</small>
          </button>
          <button type="button" className="inventory-card" onClick={() => { setType("Custom"); go("custom"); }}>
            <strong>الجرد المخصص</strong>
            <small>{options.customInventories.filter((custom) => !custom.secret).length} جرد</small>
          </button>
        </div>
      ) : null}

      {step === "custom" ? (
        <div className="inventory-menu" aria-label="الجرد المخصص">
          <p className="inventory-hint">{options.customInventories.some((custom) => !custom.secret) ? "اختيار اسم الجرد" : "لا يوجد جرد مخصص."}</p>
          {options.customInventories.filter((custom) => !custom.secret).map((custom) => (
            <button
              key={custom.customInventoryId}
              type="button"
              className={customId === custom.customInventoryId ? "inventory-card is-selected" : "inventory-card"}
              onClick={() => {
                const refusal = customShortageRefusal(branchIds, custom.branches ?? [], options.branches);
                if (refusal) { onMessage(refusal); return; }
                setCustomId(custom.customInventoryId);
                go("days");
              }}
            >
              <strong>{custom.name}</strong>
              <small>{custom.items} صنف</small>
              {custom.branches?.length ? (
                <span className="inventory-custom-branches">
                  الفروع: {mergeCustomBranchesByName(custom.branches).map((entry) => `${entry.branchName} (${entry.completed ? "مكتمل" : "غير مكتمل"})`).join("، ")}
                </span>
              ) : null}
            </button>
          ))}
        </div>
      ) : null}

      {step === "employees" ? (
        <section className="inventory-section" aria-label="الفترة والموظفون">
          <strong>الفترة والموظفون</strong>
          <label>من تاريخ<DateInput value={manualFrom} onChange={(event) => setManualFrom(event.target.value)} /></label>
          <label>إلى تاريخ<DateInput value={manualTo} onChange={(event) => setManualTo(event.target.value)} /></label>
          <div className="inventory-checklist">
            {counters === null ? <Waiting compact label="جاري تحميل الموظفين..." /> : null}
            {counters?.length === 0 ? <span className="inventory-hint">لا يوجد موظف نفّذ جرداً يدوياً في هذه الفترة.</span> : null}
            {(counters ?? []).map((user) => (
              <label key={user.userId} className={userIds.includes(user.userId) ? "inventory-pick is-selected" : "inventory-pick"}>
                <input
                  type="checkbox"
                  checked={userIds.includes(user.userId)}
                  onChange={() => setUserIds((current) => current.includes(user.userId) ? current.filter((id) => id !== user.userId) : [...current, user.userId])}
                />
                {user.displayName}
              </label>
            ))}
          </div>
          <small className="inventory-hint">تظهر فقط أسماء من نفّذ جرداً يدوياً في الفترة. بدون اختيار موظف = كلهم. الكمية = آخر عدّ مكتمل في الفترة.</small>
          <button type="button" className="primary-button" onClick={() => go("days")}>متابعة</button>
        </section>
      ) : null}

      {step === "days" ? (
        <section className="inventory-section inventory-days" aria-label="عدد أيام التوفير">
          <strong>عدد أيام التوفير</strong>
          <small className="inventory-hint">هذه القيمة تُستخدم فقط لهذا الحساب ولا تُحفظ في الإعدادات.</small>
          {/* المالك 4 ديسمبر: كل رقم يُعاير بـ −/+ بشكل خانة الكمية الموحّدة. */}
          <div className="shortage-qty">
            <div className="shortage-stepper">
              <button type="button" aria-label="إنقاص عدد الأيام" onClick={() => setDays((current) => Math.max(1, current - 1))}>−</button>
              <output aria-label="عدد أيام التوفير">{days}</output>
              <button type="button" aria-label="زيادة عدد الأيام" onClick={() => setDays((current) => Math.min(365, current + 1))}>+</button>
            </div>
          </div>
          {/* المالك 4 ديسمبر: زر التثبيت تحت العدّاد في الوسط وبعرض كامل. */}
          <div className="shortage-action-footer is-bare">
            <button type="button" className="shortage-action-accept" onClick={() => (options.draft ? go("resume") : submit(false))}>تثبيت ومتابعة</button>
          </div>
        </section>
      ) : null}

      {step === "resume" && options.draft ? (
        <div className="inventory-confirm-card" role="group" aria-label="معالجة النواقص">
          <strong>معالجة النواقص</strong>
          <small>اختر متابعة الحالة الحالية لهذا المسار، أو بدء معالجة جديدة.</small>
          <small className="inventory-hint">
            {options.draft.shortageTypeLabel} · {options.draft.supplyDays} يوم · عولج {options.draft.processedCount} من {options.draft.itemCount} · آخر حفظ {formatDateTime(options.draft.lastSavedAt)}
          </small>
          <div className="inventory-resume">
            <button type="button" className="primary-button" onClick={() => onResume(options.draft!.runId)}>متابعة</button>
            <button
              type="button"
              className="primary-button inventory-new"
              onClick={() => onConfirm({
                title: "بدء معالجة جديدة",
                message: "سيتم إلغاء الإجراءات السابقة الخاصة بهذا المسار وإعادة عرض جميع الأصناف من جديد. هل تريد المتابعة؟",
                accept: "تأكيد",
                onAccept: () => submit(true),
              })}
            >جديد</button>
          </div>
        </div>
      ) : null}
    </div>
  );
}

/** تبويبات شاشة المعالجة كما في النظام القديم. */
type RunFilter = "open" | "purchase" | "warehouse" | "supplied" | "balance" | "delete" | "all";


function inRunTab(item: RunItem, filter: RunFilter): boolean {
  switch (filter) {
    case "open": return !item.isProcessed;
    case "purchase": return (item.purchaseQuantity ?? 0) > 0;
    case "warehouse": return (item.warehouseQuantity ?? 0) > 0;
    case "supplied": return item.alreadySupplied;
    case "balance": return (item.balanceDecision ?? 0) > 0;
    case "delete": return item.deleteRequested;
    default: return true;
  }
}

/**
 * لماذا لم يظهر شيء (ملاحظة المالك 27 نوفمبر): النقص = سرعة البيع × أيام التوفير − رصيد المركز،
 * فالصنف الذي جُرد بلا مبيعات هدفه صفر ولا يظهر.
 */
function ScopeSummaryNote({ summary }: { summary: ShortageScopeSummary }) {
  const where = summary.branches.join("، ");
  if (summary.scopeItems === 0) {
    return <p className="inventory-hint is-warning" role="status">لا توجد أصناف في هذا النطاق لـ {where}. تحقق من نوع المعالجة (الأصناف المهمة، الصفحات، الجرد المخصص) أو من الفرع المختار.</p>;
  }
  return (
    <div className="inventory-hint is-warning" role="status">
      <p>في النطاق {summary.scopeItems} صنفاً لـ {where}، ولم يظهر منها نقص:</p>
      <ul>
        {summary.noSalesItems > 0 ? <li>{summary.noSalesItems} صنف بلا مبيعات على المركز (سرعة البيع صفر)، فالكمية المطلوبة لها صفر مهما كان رصيدها.</li> : null}
        {summary.coveredItems > 0 ? <li>{summary.coveredItems} صنف رصيده يغطي حاجة أيام التوفير.</li> : null}
      </ul>
      <p>الجرد يصحح الرصيد فقط؛ النقص يُحسب من سرعة البيع × أيام التوفير − الرصيد. اضغط «إظهار الكل» لرؤية هذه الأصناف.</p>
    </div>
  );
}

/** تبويبات النظام القديم: أيقونة وعدد فقط (ShortageWorkflowResults.CATEGORY_NAV). */
const LEGACY_TABS: { filter: RunFilter; icon: string; label: string; empty: string }[] = [
  { filter: "open", icon: "☰", label: "النواقص الحالية", empty: "" },
  { filter: "warehouse", icon: "⌂", label: "المخزن", empty: "لا توجد أصناف في قائمة المخزن." },
  { filter: "purchase", icon: "👤", label: "مسؤول الشراء", empty: "لا توجد أصناف في قائمة مسؤول الشراء." },
  { filter: "balance", icon: "⇄", label: "موازنة", empty: "لا توجد أصناف في قائمة الموازنة." },
  { filter: "delete", icon: "✕", label: "حذف", empty: "لا توجد أصناف في قائمة الحذف." },
  { filter: "supplied", icon: "✓", label: "تم التزويد", empty: "لا توجد أصناف في قائمة التزويد." },
];

const LEGACY_PAGE_SIZES = [5, 10, 15, 20, 25] as const;

function currentEmptyMessage(type: string): string {
  if (type === "Manual") return "لا توجد نواقص ضمن الجردات اليدوية المحددة.";
  if (type === "Important") return "لا توجد نواقص لهذه الأصناف في الفروع المحددة";
  return "لا توجد نواقص لهذه الصفحات في الفروع المحددة";
}

/**
 * شاشة أصناف معالجة النواقص مطابقة للنظام القديم (inventory.sharbelfashion.com، ShortageWorkflowResults):
 * العنوان، «عرض الكل»، بطاقة السياق، البحث، تبويبات الأيقونات، «عرض: N ▼»، البطاقات، التنقل، والشريط السفلي.
 */
function RunView({ client, runId, summary, canClassify, onMessage, onBusy, onConfirm, onFinished, onDiscarded }: PanelProps & {
  runId: string;
  canClassify: boolean;
  summary?: ShortageScopeSummary | null;
  onFinished: (result: { tasks: number; items: number }) => void;
  onDiscarded: () => void;
}) {
  const run = useAction(onMessage, onBusy);
  const [data, setData] = useState<{ run: RunHeader; items: RunItem[] } | null>(null);
  const [filter, setFilter] = useState<RunFilter>("open");
  const [query, setQuery] = useState("");
  const [showAll, setShowAll] = useState(false);
  const [pageSize, setPageSize] = useState<number>(25);
  const [page, setPage] = useState(1);
  const [pageSizeOpen, setPageSizeOpen] = useState(false);
  // المالك 5 ديسمبر: فلتر الموازنة «من/إلى» وفلتر المخزن «إلى» («الكل» = فارغ).
  const [routeFrom, setRouteFrom] = useState("");
  const [routeTo, setRouteTo] = useState("");

  const load = useCallback(async () => {
    const value = await run("جاري تحميل الأصناف...", () => client.run(runId));
    if (value) setData(value);
  }, [client, runId, run]);

  useEffect(() => { void load(); }, [load]);
  useEffect(() => { setPage(1); }, [filter, query, showAll, pageSize, routeFrom, routeTo]);
  useEffect(() => { setRouteFrom(""); setRouteTo(""); }, [filter]);

  const required = useMemo(() => (data?.items ?? []).filter((item) => item.isRequired !== false), [data]);
  const shown = showAll ? data?.items ?? [] : required;
  const visible = useMemo(() => {
    const text = normalizeDigits(query.trim()).toLowerCase();
    return shown.filter((item) =>
      inRunTab(item, filter)
      && (!text || item.itemNumber.toLowerCase().includes(text) || (item.itemName ?? "").toLowerCase().includes(text))
      && matchesRoute(item, filter, routeFrom, routeTo, data?.run.branches.map((branch) => branch.branchName ?? "") ?? []));
  }, [shown, filter, query, routeFrom, routeTo, data]);

  if (!data) return <Waiting compact label="جاري التحميل..." />;
  const header = data.run;
  const processed = required.filter((item) => item.isProcessed).length;
  const remaining = required.length - processed;
  const notRequired = data.items.length - required.length;
  const editable = header.status === "Draft" && header.mine;
  const totalPages = Math.max(1, Math.ceil(visible.length / pageSize));
  const current = Math.min(page, totalPages);
  const pageItems = visible.slice((current - 1) * pageSize, current * pageSize);
  const branchNames = header.branches.map((branch) => branch.branchName ?? "").filter(Boolean);
  const tab = LEGACY_TABS.find((entry) => entry.filter === filter) ?? LEGACY_TABS[0];
  const ready = remaining <= 0;

  function replace(itemId: string, change: Partial<RunItem>) {
    setData((value) => value ? { ...value, items: value.items.map((item) => item.itemId === itemId ? { ...item, ...change } : item) } : value);
  }

  return (
    <div className="legacy-shortage">
      <div className="ls-scroll">
        <h2 className="ls-title">النواقص المطلوبة</h2>
        {notRequired > 0 || showAll ? (
          <button type="button" className="ls-show-all" aria-pressed={showAll} onClick={() => setShowAll((value) => !value)}>
            {showAll ? "عرض النواقص فقط" : "عرض الكل"}
          </button>
        ) : null}
        {showAll ? <p className="ls-path">إجمالي أصناف المسار: {data.items.length} · غير مطلوب: {notRequired}</p> : null}
        <div className="ls-context">
          <p>النوع: {header.shortageTypeLabel}{header.customInventoryName ? `: ${header.customInventoryName}` : ""}</p>
          {header.shortageType === "Periodic" && header.pages.length > 0 ? <p>الصفحات: {header.pages.join("، ")}</p> : null}
          {header.shortageType === "Manual"
            ? <p>الفترة: {formatDate(header.manualFrom)} → {formatDate(header.manualTo)}</p>
            : <p>عدد أيام التوفير: {header.supplyDays}</p>}
          <p>الفروع: {branchNames.join("، ")}</p>
        </div>
        <div className="ls-search-row">
          <span className="ls-search">
            <input value={query} onChange={(event) => setQuery(event.target.value)} placeholder="بحث برقم الصنف أو الاسم أو الباركود" aria-label="بحث" />
            {query ? <button type="button" aria-label="مسح البحث" onClick={() => setQuery("")}>×</button> : null}
            <ScanButton onScan={setQuery} />
          </span>
        </div>
        <div className="ls-nav" role="tablist">
          {LEGACY_TABS.map((entry) => (
            <button
              key={entry.filter}
              type="button"
              role="tab"
              aria-label={entry.label}
              aria-selected={filter === entry.filter}
              className={filter === entry.filter ? "is-selected" : undefined}
              onClick={() => setFilter(entry.filter)}
            >
              <span className="ls-nav-icon">{entry.icon}</span>
              <span className="ls-nav-count">{shown.filter((item) => inRunTab(item, entry.filter)).length}</span>
            </button>
          ))}
        </div>
        {filter === "balance" || filter === "warehouse" ? (
          <RouteFilter branches={branchNames} showFrom={filter === "balance"} from={routeFrom} to={routeTo} onFrom={setRouteFrom} onTo={setRouteTo} />
        ) : null}
        <div className="ls-summary">
          <button type="button" className="ls-page-size" aria-label={`عرض: ${pageSize}`} onClick={() => setPageSizeOpen(true)}>عرض: {pageSize} ▼</button>
          <p>{visible.length > 0 ? `الصفحة ${current} من ${totalPages}` : "لا توجد أصناف"}</p>
        </div>
        {visible.length === 0 ? (
          <p className="ls-notice">{filter === "open" ? currentEmptyMessage(header.shortageType) : tab.empty}</p>
        ) : null}
        {filter === "open" && required.length === 0 && summary && !showAll ? <ScopeSummaryNote summary={summary} /> : null}
        {pageItems.map((item) => (
          <ShortageItemRow
            key={item.itemId}
            client={client}
            runId={runId}
            item={item}
            tab={filter}
            editable={editable}
            canClassify={canClassify}
            runBranchNames={branchNames}
            onSaved={(change) => replace(item.itemId, change)}
            onReload={() => void load()}
            onMessage={onMessage}
            onBusy={onBusy}
            onConfirm={onConfirm}
          />
        ))}
        {totalPages > 1 ? (
          <div className="ls-pager">
            <button type="button" disabled={current >= totalPages} onClick={() => setPage(current + 1)}>التالي</button>
            <span>{current} / {totalPages}</span>
            <button type="button" disabled={current <= 1} onClick={() => setPage(current - 1)}>السابق</button>
          </div>
        ) : null}
      </div>

      <div className="ls-sticky" role="group" aria-label="ملخص المعالجة">
        <p className="ls-progress">
          تمت معالجة {processed} من {required.length} — {ready ? "جاهز للتثبيت" : `متبقي ${remaining}`}
        </p>
        {remaining > 0 ? (
          <button type="button" className="ls-remaining" onClick={() => { setShowAll(false); setFilter("open"); }}>
            <span>متبقي {remaining} أصناف للمعالجة</span>
            <span className="ls-remaining-link">عرض الأصناف المتبقية</span>
          </button>
        ) : null}
        <div className="ls-session-actions">
          <button type="button" className="ls-save-exit" onClick={() => onDiscarded()}>حفظ وخروج</button>
          <button
            type="button"
            className="ls-save-exit is-finalize"
            disabled={!editable || !ready}
            onClick={() => onConfirm({
              title: "تثبيت المعالجة",
              message: "سيتم تثبيت المعالجة الحالية ولن يمكن تعديلها لاحقًا.",
              accept: "تثبيت",
              onAccept: () => {
                void run("جارٍ تثبيت المعالجة… يرجى الانتظار", () => client.finalize(runId)).then((value) => { if (value) onFinished(value); });
              },
            })}
          >
            تثبيت المعالجة
          </button>
        </div>
      </div>

      {pageSizeOpen ? createPortal(
        <div className="inventory-dialog" role="dialog" aria-modal="true" aria-label="عدد الأصناف في الصفحة" onClick={() => setPageSizeOpen(false)}>
          <div className="inventory-dialog-card ls-page-size-card" onClick={(event) => event.stopPropagation()}>
            <h2 className="shortage-action-title">عدد الأصناف في الصفحة</h2>
            {LEGACY_PAGE_SIZES.map((size) => (
              <button
                key={size}
                type="button"
                className={size === pageSize ? "is-selected" : undefined}
                onClick={() => { setPageSize(size); setPageSizeOpen(false); }}
              >{size}</button>
            ))}
          </div>
        </div>,
        document.body,
      ) : null}
    </div>
  );
}

/** فلتر «من: [الكل] إلى: [الكل]» (الموازنة) و«إلى: [الكل]» (المخزن) — المالك 5 ديسمبر. */
function RouteFilter({ branches, showFrom, from, to, onFrom, onTo }: {
  branches: string[];
  showFrom: boolean;
  from: string;
  to: string;
  onFrom: (value: string) => void;
  onTo: (value: string) => void;
}) {
  return (
    <div className="ls-route-filter">
      {showFrom ? (
        <label>من:
          <select value={from} onChange={(event) => onFrom(event.target.value)} aria-label="من الفرع">
            <option value="">الكل</option>
            {distinctBy(branches, (name) => name).map((name) => <option key={name} value={name}>{name}</option>)}
          </select>
        </label>
      ) : null}
      <label>إلى:
        <select value={to} onChange={(event) => onTo(event.target.value)} aria-label="إلى الفرع">
          <option value="">الكل</option>
          {distinctBy(branches, (name) => name).map((name) => <option key={name} value={name}>{name}</option>)}
        </select>
      </label>
    </div>
  );
}

/** هل يطابق الصنف فلتر «من/إلى»؟ الموازنة من ملاحظتها «من X إلى Y»؛ المخزن من توزيعه على الفروع. */
function matchesRoute(item: RunItem, tab: RunFilter, from: string, to: string, runBranches: string[]): boolean {
  if (tab === "balance") {
    if (!from && !to) return true;
    const route = balanceRoute(item.note);
    return !!route && (!from || route.from === from) && (!to || route.to === to);
  }
  if (tab === "warehouse") {
    if (!to) return true;
    if (item.note) return item.note.split("، ").some((part) => part.startsWith(`${to} `));
    return runBranches.length === 1 ? runBranches[0] === to : item.branches.some((branch) => branch.branchName === to && (branch.need ?? 0) > 0);
  }
  return true;
}

/** حساب الموازنة كما في النظام القديم (proposedBalanceTransfer): أكبر كمية بين فرع فائض وفرع محتاج. */
function proposedBalance(item: RunItem): { from: RunItemBranch; to: RunItemBranch; quantity: number } | null {
  let best: { from: RunItemBranch; to: RunItemBranch; quantity: number } | null = null;
  for (const from of item.branches) {
    if ((from.surplus ?? 0) <= 0) continue;
    for (const to of item.branches) {
      if (to.branchId === from.branchId || (to.need ?? 0) <= 0) continue;
      const quantity = Math.min(from.surplus ?? 0, to.need ?? 0);
      if (quantity > 0 && (!best || quantity > best.quantity)) best = { from, to, quantity };
    }
  }
  return best;
}

/** سطر أرقام الطلب تحت «المطلوب»: المطلوب ولم يصل ومدة التوريد (المعالجات الجديدة فقط). */
function ReorderLine({ item }: { item: RunItem }) {
  if (item.leadTimeDays === null || item.leadTimeDays === undefined) return null;
  const parts = [`مدة التوريد ${formatQuantity(item.leadTimeDays)} يوم`];
  if ((item.onOrderQuantity ?? 0) > 0) parts.unshift(`في الطريق ${formatQuantity(item.onOrderQuantity)}`);
  if ((item.safetyStock ?? 0) > 0) parts.push(`أمان ${formatQuantity(item.safetyStock)}`);
  if ((item.reorderPoint ?? 0) > 0) parts.push(`نقطة الطلب ${formatQuantity(item.reorderPoint)}`);
  return <p className="ls-reorder">{parts.join(" · ")}</p>;
}

/** سطور «المطلوب» في البطاقة (ShortageItemCountInfo في النظام القديم). */
function RequirementLines({ item }: { item: RunItem }) {
  return (
    <>
      <RequirementLinesCore item={item} />
      <ReorderLine item={item} />
    </>
  );
}

function RequirementLinesCore({ item }: { item: RunItem }) {
  const requiredQuantity = item.requiredQuantity ?? item.totalNeed ?? 0;
  const balance = item.balanceQuantity ?? 0;
  if (requiredQuantity > 0 && balance <= 0) {
    const rows = item.branches.filter((branch) => (branch.need ?? 0) > 0);
    const line = rows.length > 0
      ? `المطلوب: ${rows.map((branch) => `${branch.branchName ?? "فرع"} ${formatQuantity(branch.need)}`).join(" · ")}`
      : `إجمالي المطلوب: ${formatQuantity(requiredQuantity)}`;
    return <p className="ls-qty shortage-need">{line}</p>;
  }
  if (balance > 0) {
    const route = proposedBalance(item);
    // المالك 20 ديسمبر (طارق دعاس): مع حساب الطلب الجديد يجتمع الشراء والموازنة في صنف واحد كثيراً،
    // فيظهر الاثنان صراحةً حتى لا يُختار الشراء وحده وتضيع الموازنة.
    if (requiredQuantity > 0 && route) {
      return (
        <>
          <p className="ls-balance">المطلوب: موازنة {formatQuantity(balance)} من {route.from.branchName ?? "فرع"} إلى {route.to.branchName ?? "فرع"}</p>
          <p className="ls-qty shortage-need">وشراء أيضاً: {formatQuantity(requiredQuantity)}</p>
        </>
      );
    }
    const first = requiredQuantity > 0
      ? `المطلوب: ${formatQuantity(requiredQuantity)}`
      : route ? `المطلوب: موازنة من ${route.from.branchName ?? "فرع"} إلى ${route.to.branchName ?? "فرع"}` : "المطلوب: موازنة";
    return (
      <>
        <p className="ls-balance">{first}</p>
        <p className="ls-balance">موازنة مقترحة: {formatQuantity(balance)}</p>
      </>
    );
  }
  return (
    <>
      <p className="ls-qty shortage-need">المطلوب: {formatQuantity(requiredQuantity)}</p>
      {item.isRequired === false ? <p className="ls-not-required">غير مطلوب الحمدلله</p> : null}
    </>
  );
}

/** «من … إلى …» المحفوظة مع قرار الموازنة (الملاحظة تُحفظ «من X إلى Y»). */
function balanceRoute(note: string | null): { from: string; to: string } | null {
  const match = /^من (.+) إلى (.+)$/.exec(note ?? "");
  return match ? { from: match[1], to: match[2] } : null;
}

function knownQuantity(value: number | null | undefined): string {
  if (value === null || value === undefined) return "—";
  return formatQuantity(value);
}

function decisionSummary(item: RunItem): string | null {
  if (!item.isProcessed) return null;
  if ((item.purchaseQuantity ?? 0) > 0 && (item.balanceDecision ?? 0) > 0) {
    return `الكمية المطلوب شراؤها: ${formatQuantity(item.purchaseQuantity)} · الكمية المطلوب موازنتها: ${formatQuantity(item.balanceDecision)}${item.note ? ` · ${item.note}` : ""}`;
  }
  if ((item.purchaseQuantity ?? 0) > 0) return `الكمية المطلوب شراؤها: ${formatQuantity(item.purchaseQuantity)}`;
  if ((item.warehouseQuantity ?? 0) > 0) return `الإجمالي من المخزن: ${formatQuantity(item.warehouseQuantity)}${item.note ? ` (${item.note})` : ""}`;
  if ((item.balanceDecision ?? 0) > 0) return `الكمية المطلوب موازنتها: ${formatQuantity(item.balanceDecision)}${item.note ? ` · ${item.note}` : ""}`;
  if (item.deleteRequested) return `طلب حذف${item.substituteItemNumber ? ` · البديل ${item.substituteItemNumber}` : ""}`;
  if (item.alreadySupplied) return "كمية التزويد";
  return null;
}

type ShortageDialog = "warehouse" | "purchase" | "balance" | "delete" | "count" | "quantities" | "reclassify";

function ShortageItemRow({ client, runId, item, tab, editable, canClassify, runBranchNames, onSaved, onReload, onMessage, onBusy, onConfirm }: PanelProps & {
  runId: string;
  item: RunItem;
  tab: RunFilter;
  editable: boolean;
  canClassify: boolean;
  runBranchNames: string[];
  onSaved: (change: Partial<RunItem>) => void;
  onReload: () => void;
}) {
  const [dialog, setDialogState] = useState<ShortageDialog | null>(null);
  // المالك 4 ديسمبر: رسائل الخطأ أثناء فتح النافذة تظهر داخلها، لا خلفها في الشاشة.
  const [dialogNote, setDialogNote] = useState("");
  const say = useCallback((text: string) => { setDialogNote(text); onMessage(text); }, [onMessage]);
  const run = useAction(say, onBusy);
  const setDialog = (next: ShortageDialog | null) => { setDialogNote(""); setDialogState(next); };
  const summary = decisionSummary(item);
  const branchLine = runBranchNames.filter(Boolean).join("، ");

  async function commit(body: ShortageDecisionBody, done: string) {
    const saved = await run("جاري الحفظ...", () => client.decide(runId, item.itemId, body));
    if (!saved) return;
    onSaved(body.clear
      ? { isProcessed: false, purchaseQuantity: null, warehouseQuantity: null, balanceDecision: null, deleteRequested: false, alreadySupplied: false, note: null, substituteItemNumber: null }
      : {
          isProcessed: true,
          purchaseQuantity: body.purchaseQuantity,
          warehouseQuantity: body.warehouseQuantity,
          balanceDecision: body.balanceQuantity,
          deleteRequested: body.delete,
          alreadySupplied: body.alreadySupplied,
          note: body.note,
          substituteItemNumber: saved.substituteItemNumber ?? body.substituteItemNumber ?? null,
        });
    setDialog(null);
    onMessage(done);
  }

  return (
    // بطاقة النظام القديم: بيضاء، «غير مثبت» للقرار غير المثبت، والسطور حسب التبويب.
    <article className={item.isProcessed ? "ls-card shortage-row is-processed" : "ls-card shortage-row"}>
      {item.isProcessed && editable ? <span className="ls-pending">غير مثبت</span> : null}
      {tab === "balance" ? (
        <p className="ls-name">{item.itemNumber} · {item.itemName || "صنف بدون اسم"}</p>
      ) : (
        <>
          <p className="ls-name">{item.itemName || "صنف بدون اسم"}</p>
          <p className="ls-meta">الصنف: {item.itemNumber}</p>
        </>
      )}
      {runBranchNames.length <= 1 && branchLine ? <p className="ls-meta">الفرع: {branchLine}</p> : null}
      {tab === "balance" ? null : <RequirementLines item={item} />}
      {tab === "warehouse" && item.note ? <p className="ls-meta">{item.note}</p> : null}
      {tab === "warehouse" ? <p className="ls-qty">الإجمالي من المخزن: {formatQuantity(item.warehouseQuantity)}</p> : null}
      {tab === "purchase" ? <p className="ls-qty">الكمية المطلوب شراؤها: {formatQuantity(item.purchaseQuantity)}</p> : null}
      {tab === "supplied" ? <p className="ls-qty">كمية التزويد</p> : null}
      {tab === "balance" ? (
        <>
          <p className="ls-qty">موازنة: {formatQuantity(item.balanceDecision)}</p>
          {balanceRoute(item.note) ? <p className="ls-meta">من: {balanceRoute(item.note)?.from}</p> : null}
          {balanceRoute(item.note) ? <p className="ls-meta">إلى: {balanceRoute(item.note)?.to}</p> : null}
        </>
      ) : null}
      {tab === "delete" && item.substituteItemNumber ? <p className="ls-meta">الصنف البديل: {item.substituteItemNumber}</p> : null}
      {item.missingRate ? <p className="ls-warning">سرعة البيع غير محسوبة في فرع أو أكثر (حُسبت صفراً).</p> : null}
      {tab === "open" && summary ? <p className="ls-meta">{summary}{item.processedByName ? ` · ${item.processedByName}` : ""}</p> : null}
      <div className="ls-actions shortage-chips">
        {editable && !item.isProcessed ? (
          <>
            <button type="button" className="shortage-chip" onClick={() => setDialog("warehouse")}>المخزن</button>
            <button type="button" className="shortage-chip" onClick={() => setDialog("purchase")}>مسؤول الشراء</button>
            <button type="button" className="shortage-chip" onClick={() => setDialog("balance")}>موازنة</button>
            <button type="button" className="shortage-chip is-danger" onClick={() => setDialog("delete")}>حذف</button>
            {canClassify ? <button type="button" className="shortage-chip" onClick={() => setDialog("reclassify")}>تغيير التصنيف</button> : null}
          </>
        ) : null}
        <button type="button" className="shortage-chip" onClick={() => setDialog("count")}>الجرد</button>
        <button type="button" className="shortage-chip" onClick={() => setDialog("quantities")}>الكميات والمطلوب</button>
      </div>
      {editable && item.isProcessed ? (
        <div className="ls-actions">
          <button type="button" className="shortage-chip" onClick={() => void commit(
            { purchaseQuantity: null, warehouseQuantity: null, balanceQuantity: null, delete: false, alreadySupplied: false, note: null, clear: true },
            "أُعيد الصنف إلى النواقص.",
          )}>تراجع</button>
          {tab === "warehouse" ? <button type="button" className="shortage-chip" onClick={() => setDialog("warehouse")}>المخزن</button> : null}
          {tab === "purchase" || ((item.balanceDecision ?? 0) > 0 && (item.requiredQuantity ?? 0) > 0) ? <button type="button" className="shortage-chip" onClick={() => setDialog("purchase")}>{tab === "purchase" ? "مسؤول الشراء" : "إضافة شراء"}</button> : null}
          {(item.balanceDecision ?? 0) > 0 ? <button type="button" className="shortage-chip" onClick={() => setDialog("balance")}>تعديل الموازنة</button> : null}
          {(item.balanceDecision ?? 0) <= 0 && (item.purchaseQuantity ?? 0) > 0 && proposedBalance(item) ? <button type="button" className="shortage-chip" onClick={() => setDialog("balance")}>إضافة موازنة</button> : null}
        </div>
      ) : null}
      {dialog ? createPortal(
        <ShortageActionDialog
          kind={dialog}
          client={client}
          item={item}
          runId={editable ? runId : null}
          note={dialogNote}
          onClose={() => setDialog(null)}
          onCommit={(body, done) => void commit(body, done)}
          onRecalculated={onReload}
          onMessage={say}
          onBusy={onBusy}
          onConfirm={onConfirm}
        />,
        document.body,
      ) : null}
    </article>
  );
}

/**
 * نوافذ إجراءات الصنف بشكل التطبيق القديم (المالك 4 ديسمبر): بطاقة بيضاء، العنوان في الوسط،
 * «الصنف: N» رمادي لليمين، اسم الصنف عريض في الوسط، و«تثبيت» بعرض البطاقة و«إلغاء» نصاً تحته.
 */
function ShortageActionDialog({ kind, client, item, runId, note, onClose, onCommit, onRecalculated, onMessage, onBusy }: PanelProps & {
  kind: ShortageDialog;
  item: RunItem;
  runId: string | null;
  note: string;
  onClose: () => void;
  onCommit: (body: ShortageDecisionBody, done: string) => void;
  onRecalculated: () => void;
}) {
  const scroll = kind === "count" || kind === "quantities" || kind === "warehouse" || kind === "balance" || kind === "reclassify";
  return (
    <div className="inventory-dialog" role="dialog" aria-modal="true" aria-label={dialogTitle(kind)}>
      <div className={scroll ? "inventory-dialog-card shortage-action-card is-scroll" : "inventory-dialog-card shortage-action-card"}>
        <h2 className="shortage-action-title">{dialogTitle(kind)}</h2>
        {kind === "reclassify" ? null : <ItemHead item={item} numberFirst={kind === "count" || kind === "quantities"} />}
        {kind === "warehouse" ? <WarehouseFields client={client} item={item} onClose={onClose} onCommit={onCommit} onMessage={onMessage} /> : null}
        {kind === "purchase" ? <PurchaseFields item={item} onClose={onClose} onCommit={onCommit} onMessage={onMessage} /> : null}
        {kind === "balance" ? <BalanceFields item={item} onClose={onClose} onCommit={onCommit} onMessage={onMessage} /> : null}
        {kind === "delete" ? <DeleteFields item={item} onClose={onClose} onCommit={onCommit} /> : null}
        {kind === "reclassify" ? <ReclassifyFields client={client} item={item} onClose={onClose} onMessage={onMessage} onBusy={onBusy} /> : null}
        {kind === "count" ? <CountLines client={client} item={item} onMessage={onMessage} /> : null}
        {kind === "quantities" ? <QuantitiesLines client={client} item={item} runId={runId} onRecalculated={onRecalculated} onMessage={onMessage} onBusy={onBusy} /> : null}
        {note ? <p className="shortage-action-error" role="alert">{note}</p> : null}
        {kind === "count" || kind === "quantities" ? <DialogActions onCancel={onClose} cancel="إغلاق" /> : null}
      </div>
    </div>
  );
}

function dialogTitle(kind: ShortageDialog): string {
  switch (kind) {
    case "warehouse": return "المخزن";
    case "purchase": return "مسؤول الشراء";
    case "balance": return "موازنة";
    case "delete": return "تأكيد الحذف";
    case "count": return "الجرد";
    case "quantities": return "الكميات والمطلوب";
    case "reclassify": return "تغيير التصنيف";
  }
}

function ItemHead({ item, numberFirst }: { item: RunItem; numberFirst: boolean }) {
  const name = <p className="shortage-action-name">{item.itemName || "صنف بدون اسم"}</p>;
  const number = <p className="shortage-action-number">الصنف: {item.itemNumber}</p>;
  return numberFirst ? <>{number}{name}</> : <>{name}{number}</>;
}

/** «تثبيت» بعرض البطاقة (كحلي، أو أحمر للحذف) و«إلغاء»/«إغلاق» نصاً تحته. */
function DialogActions({ accept, onAccept, onCancel, cancel = "إلغاء", danger = false, disabled = false }: {
  accept?: string;
  onAccept?: () => void;
  disabled?: boolean;
  onCancel: () => void;
  cancel?: string;
  danger?: boolean;
}) {
  return (
    <div className="shortage-action-footer">
      {onAccept ? (
        <button type="button" className={danger ? "shortage-action-accept is-danger" : "shortage-action-accept"} disabled={disabled} onClick={onAccept}>{accept ?? "تثبيت"}</button>
      ) : null}
      <button type="button" className="shortage-action-cancel" onClick={onCancel}>{cancel}</button>
    </div>
  );
}

/**
 * خانة الكمية الموحّدة لكل إجراء فيه كمية (المالك 4 ديسمبر): تسمية زرقاء في الوسط،
 * ثم [−] مربع أزرق، خانة عريضة برقم كبير (محدَّد عند الفتح)، [+] مربع أزرق.
 */
function QuantityStepper({ label, ariaLabel, value, onChange, autoSelect = false, onEnter }: {
  label: string;
  ariaLabel?: string;
  value: string;
  onChange: (next: string) => void;
  autoSelect?: boolean;
  onEnter?: () => void;
}) {
  const input = useRef<HTMLInputElement>(null);
  useEffect(() => {
    if (!autoSelect) return;
    input.current?.focus();
    input.current?.select();
  }, [autoSelect]);
  return (
    <div className="shortage-qty">
      <span className="shortage-qty-label">{label}</span>
      <div className="shortage-stepper">
        <button type="button" aria-label="إنقاص" onClick={() => onChange(stepQuantity(value, -1))}>−</button>
        <input
          ref={input}
          inputMode="decimal"
          aria-label={ariaLabel ?? label}
          value={value}
          onFocus={(event) => event.currentTarget.select()}
          onChange={(event) => onChange(event.target.value)}
          onKeyDown={(event) => { if (event.key === "Enter") onEnter?.(); }}
        />
        <button type="button" aria-label="زيادة" onClick={() => onChange(stepQuantity(value, 1))}>+</button>
      </div>
    </div>
  );
}

function PurchaseFields({ item, onClose, onCommit, onMessage }: {
  item: RunItem;
  onClose: () => void;
  onCommit: (body: ShortageDecisionBody, done: string) => void;
  onMessage: (message: string) => void;
}) {
  const [qty, setQty] = useState(String(item.purchaseQuantity ?? item.requiredQuantity ?? 0));
  // المالك 20 ديسمبر: الشراء لا يُلغي الموازنة. موازنة محفوظة تبقى، والمقترحة تُضاف معه ما لم يُلغَ اختيارها.
  const savedBalance = (item.balanceDecision ?? 0) > 0 ? { quantity: item.balanceDecision ?? 0, note: item.note } : null;
  const route = proposedBalance(item);
  const suggested = savedBalance ?? (route && (item.balanceQuantity ?? 0) > 0
    ? { quantity: item.balanceQuantity ?? 0, note: `من ${route.from.branchName ?? "فرع"} إلى ${route.to.branchName ?? "فرع"}` }
    : null);
  const [withBalance, setWithBalance] = useState(suggested !== null);
  function accept() {
    const value = parseOptionalQuantity(qty);
    if (value === undefined || value === null) { onMessage("أدخل كمية صحيحة. الصفر مسموح."); return; }
    const balance = withBalance && suggested ? suggested : null;
    onCommit(
      { purchaseQuantity: value, warehouseQuantity: null, balanceQuantity: balance?.quantity ?? null, delete: false, alreadySupplied: false, note: balance?.note ?? null },
      balance ? "تم تعيين الشراء والموازنة (غير مثبت)." : "تم تعيين الكمية المطلوب شراؤها (غير مثبت).",
    );
  }
  return (
    <>
      <QuantityStepper label="الكمية المطلوب شراؤها" value={qty} onChange={setQty} autoSelect onEnter={accept} />
      {suggested ? (
        <label className="inventory-pick">
          <input type="checkbox" checked={withBalance} onChange={(event) => setWithBalance(event.target.checked)} />
          ومعه موازنة {formatQuantity(suggested.quantity)} {suggested.note ?? ""}
        </label>
      ) : null}
      <DialogActions accept="تثبيت" onAccept={accept} onCancel={onClose} />
    </>
  );
}

function WarehouseFields({ client, item, onClose, onCommit, onMessage }: {
  client: ShortageClient;
  item: RunItem;
  onClose: () => void;
  onCommit: (body: ShortageDecisionBody, done: string) => void;
  onMessage: (message: string) => void;
}) {
  const [live] = useLiveBranches(client, item.itemId, onMessage);
  const [amounts, setAmounts] = useState<Record<string, string>>(() => Object.fromEntries(item.branches.map((branch) => [branch.branchId, String(branch.need ?? 0)])));
  const total = item.branches.reduce((sum, branch) => sum + (parseCountInput(amounts[branch.branchId] ?? "") ?? 0), 0);
  function accept() {
    if (item.branches.some((branch) => parseOptionalQuantity(amounts[branch.branchId] ?? "") === undefined)) {
      onMessage("أدخل كميات صحيحة من المخزن.");
      return;
    }
    const note = item.branches.length > 1
      ? item.branches.map((branch) => `${branch.branchName ?? "فرع"} ${amounts[branch.branchId] ?? "0"}`).join("، ")
      : null;
    onCommit(
      { purchaseQuantity: null, warehouseQuantity: total, balanceQuantity: null, delete: false, alreadySupplied: false, note },
      "تم تعيين الكمية من المخزن (غير مثبت).",
    );
  }
  return (
    <>
      {item.branches.map((branch, index) => (
        <section key={branch.branchId} className="shortage-action-branch">
          <strong>{branch.branchName ?? "فرع"}</strong>
          <p>المطلوب: {formatQuantity(branch.need)}</p>
          <p>الكمية الحالية: {currentQuantityText(live, branch)}</p>
          <QuantityStepper
            label="الكمية من المخزن"
            ariaLabel={`الكمية من المخزن ${branch.branchName ?? ""}`}
            value={amounts[branch.branchId] ?? ""}
            onChange={(next) => setAmounts((current) => ({ ...current, [branch.branchId]: next }))}
            autoSelect={index === 0}
            onEnter={item.branches.length === 1 ? accept : undefined}
          />
        </section>
      ))}
      {item.branches.length > 1 ? <p className="shortage-action-total">الإجمالي من المخزن: {formatQuantity(total)}</p> : null}
      <DialogActions accept="تثبيت" onAccept={accept} onCancel={onClose} />
    </>
  );
}

function BalanceFields({ item, onClose, onCommit, onMessage }: {
  item: RunItem;
  onClose: () => void;
  onCommit: (body: ShortageDecisionBody, done: string) => void;
  onMessage: (message: string) => void;
}) {
  // النظام القديم (resolveBalanceDialogValues): المصدر والهدف والكمية المقترحة محددة افتراضياً،
  // وعند «تعديل الموازنة» تُستعاد القيم المحفوظة.
  const suggested = item.balanceQuantity ?? 0;
  const route = proposedBalance(item);
  const saved = balanceRoute(item.note);
  const idOf = (name: string | undefined) => item.branches.find((branch) => branch.branchName === name)?.branchId;
  const [fromId, setFromId] = useState(() => idOf(saved?.from) ?? route?.from.branchId ?? "");
  const [toId, setToId] = useState(() => idOf(saved?.to) ?? route?.to.branchId ?? "");
  const [qty, setQty] = useState(() => {
    const initial = (item.balanceDecision ?? 0) > 0 ? item.balanceDecision : suggested > 0 ? suggested : route?.quantity ?? 0;
    return String(initial ?? 0);
  });
  const from = item.branches.find((branch) => branch.branchId === fromId);
  const to = item.branches.find((branch) => branch.branchId === toId);
  const value = parseCountInput(qty.trim() === "" ? "0" : qty);
  // المالك 20 ديسمبر: الموازنة لا تُلغي الشراء. شراء محفوظ يبقى، والمطلوب شراؤه حسب الحساب يُضاف معها ما لم يُلغَ اختياره.
  const purchaseSuggested = (item.purchaseQuantity ?? 0) > 0 ? item.purchaseQuantity ?? null : (item.requiredQuantity ?? 0) > 0 ? item.requiredQuantity ?? null : null;
  const [withPurchase, setWithPurchase] = useState(purchaseSuggested !== null);
  function accept() {
    if (value === null) { onMessage("أدخل كمية الموازنة."); return; }
    if (!from || !to || from.branchId === to.branchId) { onMessage("اختر فرع المصدر وفرع الهدف."); return; }
    const purchase = withPurchase ? purchaseSuggested : null;
    onCommit(
      { purchaseQuantity: purchase, warehouseQuantity: null, balanceQuantity: value, delete: false, alreadySupplied: false, note: `من ${from.branchName ?? "فرع"} إلى ${to.branchName ?? "فرع"}` },
      purchase ? "تم تعليم الموازنة والشراء (غير مثبت)." : "تم تعليم الموازنة (غير مثبت).",
    );
  }
  return (
    <>
      {suggested <= 0 ? <p className="shortage-action-muted">لا توجد موازنة مقترحة حسب الحساب الحالي</p> : null}
      <p className="shortage-action-muted">من الفرع</p>
      <div className="shortage-branch-chips">
        {item.branches.map((branch) => (
          <button key={branch.branchId} type="button" className={fromId === branch.branchId ? "is-selected" : undefined} onClick={() => setFromId(branch.branchId)}>{branch.branchName ?? "فرع"}</button>
        ))}
      </div>
      <p className="shortage-action-muted">إلى الفرع</p>
      <div className="shortage-branch-chips">
        {item.branches.map((branch) => (
          <button key={branch.branchId} type="button" className={toId === branch.branchId ? "is-selected" : undefined} onClick={() => setToId(branch.branchId)}>{branch.branchName ?? "فرع"}</button>
        ))}
      </div>
      <p className="shortage-action-muted">الكمية الحالية للفرع المصدر: {from ? knownQuantity(from.currentQuantity ?? 0) : "—"}</p>
      <p className="shortage-action-muted">المتاح حسب الحساب من المصدر: {from ? formatQuantity(from.surplus) : "—"}</p>
      <p className="shortage-action-muted">احتياج الفرع الهدف حسب الحساب: {to ? formatQuantity(to.need) : "—"}</p>
      <QuantityStepper label="الكمية المطلوب موازنتها" ariaLabel="كمية الموازنة" value={qty} onChange={setQty} onEnter={accept} />
      {suggested > 0 && value !== null && value > suggested ? <p className="inventory-hint is-warning">الكمية المدخلة أكبر من الموازنة المقترحة حسب الحساب</p> : null}
      {purchaseSuggested !== null ? (
        <label className="inventory-pick">
          <input type="checkbox" checked={withPurchase} onChange={(event) => setWithPurchase(event.target.checked)} />
          ومعها شراء {formatQuantity(purchaseSuggested)}
        </label>
      ) : null}
      <DialogActions accept="تثبيت الموازنة" onAccept={accept} onCancel={onClose} />
    </>
  );
}

function DeleteFields({ item, onClose, onCommit }: {
  item: RunItem;
  onClose: () => void;
  onCommit: (body: ShortageDecisionBody, done: string) => void;
}) {
  const [substitute, setSubstitute] = useState(item.substituteItemNumber ?? "");
  return (
    <>
      <p className="shortage-action-muted">هل تريد نقل هذا الصنف إلى قائمة الحذف؟</p>
      <label className="shortage-action-field">الصنف البديل
        <ScanWrap onScan={setSubstitute}>
          <input value={substitute} maxLength={100} aria-label="الصنف البديل" placeholder="رقم الصنف" onChange={(event) => setSubstitute(event.target.value)} />
        </ScanWrap>
      </label>
      <DialogActions
        accept="حذف"
        danger
        onAccept={() => onCommit(
          { purchaseQuantity: null, warehouseQuantity: null, balanceQuantity: null, delete: true, alreadySupplied: false, note: null, substituteItemNumber: normalizeDigits(substitute.trim()) || null },
          "نُقل الصنف إلى قائمة الحذف.",
        )}
        onCancel={onClose}
      />
    </>
  );
}

/** خيارات «تغيير التصنيف» كما في التطبيق القديم: «مهم» ثم صفحة 1 إلى 12. */
const CLASSIFICATION_OPTIONS: { key: string; label: string; important: boolean; page: number | null }[] = [
  { key: "important", label: "مهم", important: true, page: null },
  ...Array.from({ length: 12 }, (_, index) => ({ key: `page${index + 1}`, label: `صفحة ${index + 1}`, important: false, page: index + 1 })),
];

function classificationKey(value: ItemClassification): string {
  if (value.isImportant) return "important";
  return value.inventoryPage ? `page${value.inventoryPage}` : "";
}

function classificationLabel(key: string): string {
  return CLASSIFICATION_OPTIONS.find((option) => option.key === key)?.label ?? "بلا تصنيف";
}

function ReclassifyFields({ client, item, onClose, onMessage, onBusy }: {
  client: ShortageClient;
  item: RunItem;
  onClose: () => void;
  onMessage: (message: string) => void;
  onBusy: (label: string) => void;
}) {
  const run = useAction(onMessage, onBusy);
  const [current, setCurrent] = useState<ItemClassification | null>(null);
  const [failed, setFailed] = useState(false);
  const [choice, setChoice] = useState("");
  useEffect(() => {
    let gone = false;
    client.classification(item.itemId).then((value) => {
      if (gone) return;
      setCurrent(value);
      setChoice(classificationKey(value));
    }).catch((error: Error) => {
      if (gone) return;
      setFailed(true);
      onMessage(error.message);
    });
    return () => { gone = true; };
  }, [client, item.itemId, onMessage]);

  const currentKey = current ? classificationKey(current) : "";
  const unchanged = current !== null && choice === currentKey;
  function accept() {
    const option = CLASSIFICATION_OPTIONS.find((entry) => entry.key === choice);
    if (!current || !option) { onMessage("اختر التصنيف الجديد."); return; }
    if (unchanged) { onMessage("لا يوجد تغيير"); return; }
    void run("جارٍ التنفيذ...", () => client.classify(current.itemId, option.important, option.page, current.supplyDays)).then((saved) => {
      if (!saved) return;
      onMessage(`تم تغيير التصنيف من ${classificationLabel(currentKey)} إلى ${option.label}`);
      onClose();
    });
  }
  return (
    <>
      <p className="shortage-action-strong">رقم الصنف: {item.itemNumber}</p>
      <p className="shortage-action-strong">اسم الصنف: {item.itemName || "صنف بدون اسم"}</p>
      <p className="shortage-action-strong">التصنيف الحالي: {current ? classificationLabel(currentKey) : failed ? "تعذر التحميل" : "جاري التحميل..."}</p>
      <p className="shortage-action-strong">التصنيف الجديد:</p>
      <div className="shortage-class-options" role="radiogroup" aria-label="التصنيف الجديد">
        {CLASSIFICATION_OPTIONS.map((option) => (
          <button
            key={option.key}
            type="button"
            role="radio"
            aria-checked={choice === option.key}
            className={choice === option.key ? "is-selected" : undefined}
            onClick={() => setChoice(option.key)}
          >{option.label}</button>
        ))}
      </div>
      {unchanged ? <p className="shortage-action-note">لا يوجد تغيير</p> : null}
      <DialogActions accept="تثبيت" onAccept={accept} disabled={!current} onCancel={onClose} />
    </>
  );
}

/** كميات الفروع الحية من المركز. لا تُدمج الأسماء المكررة هنا: كل سطر من المعالجة يجد صفه بنفسه. */
function useLiveBranches(client: ShortageClient, itemId: string, onMessage: (message: string) => void): [ItemBranchState[] | null, () => Promise<void>] {
  const [branches, setBranches] = useState<ItemBranchState[] | null>(null);
  const alive = useRef(true);
  const load = useCallback(async () => {
    try {
      const value = await client.itemBranches(itemId);
      if (alive.current) setBranches(value.branches);
    } catch (error) {
      if (alive.current) onMessage((error as Error).message);
    }
  }, [client, itemId, onMessage]);
  useEffect(() => {
    alive.current = true;
    void load();
    return () => { alive.current = false; };
  }, [load]);
  return [branches, load];
}

/**
 * صف الفرع الحي لسطر من المعالجة. قد يتكرر اسم الفرع على المركز (فرعان بنفس الاسم)، فكانت «الكمية الحالية»
 * تظهر «غير معروف» لأن الصف المحذوف بالتكرار هو صاحب الرصيد. الأولوية: الرصيد المعروف، ثم بيانات الجرد، ثم نفس المعرّف.
 */
function liveBranchFor(all: ItemBranchState[] | null, branch: { branchId: string; branchName: string | null }): ItemBranchState | undefined {
  if (!all) return undefined;
  const candidates = all.filter((entry) => entry.branchId === branch.branchId || (!!branch.branchName && entry.branchName === branch.branchName));
  const score = (entry: ItemBranchState) =>
    (entry.quantity !== null ? 4 : 0) + (entry.lastCountedQuantity !== null ? 2 : 0) + (entry.branchId === branch.branchId ? 1 : 0);
  return [...candidates].sort((a, b) => score(b) - score(a))[0];
}

function currentQuantityText(live: ItemBranchState[] | null, branch: RunItemBranch): string {
  if (live === null) return "جاري التحميل...";
  return knownQuantity(liveBranchFor(live, branch)?.quantity ?? branch.currentQuantity ?? 0);
}

function CountLines({ client, item, onMessage }: { client: ShortageClient; item: RunItem; onMessage: (message: string) => void }) {
  const [live] = useLiveBranches(client, item.itemId, onMessage);
  return (
    <>
      {item.branches.map((branch) => {
        const row = liveBranchFor(live, branch);
        const counted = row?.lastCountedQuantity;
        return (
          <section key={branch.branchId} className="shortage-action-branch is-start">
            <strong>{branch.branchName ?? "فرع"}</strong>
            <p>الكمية الحالية: {currentQuantityText(live, branch)}</p>
            {live === null ? null : <p>تم الجرد: {counted !== null && counted !== undefined ? "نعم" : "لا"}</p>}
            {counted !== null && counted !== undefined ? (
              <>
                <p>الكمية المعدودة: {formatQuantity(counted)}</p>
                <p>كمية النظام وقت الجرد: {knownQuantity(row?.systemQuantityAtCount)}</p>
                <p>التعديل: {row?.quantityBeforePosting != null && row.quantityAfterPosting != null ? formatDifference(row.quantityAfterPosting - row.quantityBeforePosting) : "غير معروف"}</p>
                <p>الكمية قبل التعديل: {knownQuantity(row?.quantityBeforePosting)}</p>
                <p>الكمية بعد التعديل: {knownQuantity(row?.quantityAfterPosting)}</p>
                <p>وقت الجرد: {formatDateTime(row?.lastCountedAt)}</p>
                <p>الموظف: {row?.lastCountedBy || "غير معروف"}</p>
              </>
            ) : live !== null ? <p>لا توجد بيانات جرد متاحة لهذا الفرع</p> : null}
          </section>
        );
      })}
    </>
  );
}

/**
 * «الكميات والمطلوب» (المالك 4 ديسمبر): فروع المسار المختار فقط، لكل فرع أرقام الحساب و«المطلوب» في صندوق،
 * و«تصحيح» يفتح خانة الكمية الموحّدة مع «تثبيت» و«إلغاء». التصحيح يُثبَّت على المركز بالفارق كما في «كمية صنف».
 */
function QuantitiesLines({ client, item, runId, onRecalculated, onMessage, onBusy }: {
  client: ShortageClient;
  item: RunItem;
  runId: string | null;
  onRecalculated: () => void;
  onMessage: (message: string) => void;
  onBusy: (label: string) => void;
}) {
  const run = useAction(onMessage, onBusy);
  const [live, reload] = useLiveBranches(client, item.itemId, onMessage);
  const [target, setTarget] = useState("");
  const [quantity, setQuantity] = useState("");
  const [requestId, setRequestId] = useState(() => newRequestId());

  // المالك 4 ديسمبر: تبدأ الخانة بالكمية الحالية للفرع، محددة فالكتابة تستبدلها.
  function open(branch: RunItemBranch) {
    const currentQuantity = liveBranchFor(live, branch)?.quantity ?? branch.currentQuantity ?? 0;
    setTarget((current) => (current === branch.branchId ? "" : branch.branchId));
    setQuantity(String(currentQuantity));
    setRequestId(newRequestId());
  }

  function correct(branch: RunItemBranch) {
    const value = parseCountInput(quantity.trim() === "" ? "0" : quantity);
    if (value === null) { onMessage("أدخل الكمية الصحيحة. الصفر مسموح والسالبة غير مسموحة."); return; }
    const row = liveBranchFor(live, branch);
    void run("جاري التصحيح...", async () => {
      const result = await client.correct(item.itemId, row?.branchId ?? branch.branchId, requestId, value, CORRECTION_REASON, row?.quantity ?? 0);
      // المالك 4 ديسمبر: يُعاد حساب المطلوب فوراً بالكمية الجديدة، ويُخفى الصنف إن أصبح غير مطلوب.
      const recalculated = runId ? await client.recalculate(runId, item.itemId, branch.branchId, value) : null;
      return { result, recalculated };
    }).then((done) => {
      if (!done) return;
      setTarget("");
      setQuantity("");
      setRequestId(newRequestId());
      onMessage(done.recalculated && !done.recalculated.isRequired
        ? "تم التصحيح. أصبح الصنف غير مطلوب فأُخفي من النواقص."
        : "تم التصحيح على المركز، ويأخذه الفرع في أول مزامنة.");
      void reload();
      if (done.recalculated) onRecalculated();
    });
  }

  return (
    <>
      {item.branches.map((branch) => {
        const row = liveBranchFor(live, branch);
        const name = branch.branchName ?? "فرع";
        const assumed = row?.quantity ?? 0;
        return (
          <section key={branch.branchId} className="shortage-action-branch is-start">
            <strong>{name}</strong>
            <div className="shortage-figure"><span>الكمية الحالية الآن</span><strong>{currentQuantityText(live, branch)}</strong></div>
            <div className="shortage-figure">
              <span>السرعة المستخدمة في الحساب</span>
              <strong>{branch.dailySalesRate === null ? "غير محسوبة" : `${formatQuantity(branch.dailySalesRate)} وحدة/يوم`}</strong>
            </div>
            {branch.safetyStock !== null && branch.safetyStock !== undefined ? (
              <div className="shortage-figure"><span>مخزون الأمان</span><strong>{formatQuantity(branch.safetyStock)}</strong></div>
            ) : null}
            <div className="shortage-figure"><span>الهدف حسب أيام التوفير</span><strong>{formatQuantity(branch.target)}</strong></div>
            <div className="shortage-figure is-boxed"><span>المطلوب حسب الحساب</span><strong>{formatQuantity(branch.need)}</strong></div>
            <div className="shortage-figure"><span>الفائض حسب الحساب</span><strong>{formatQuantity(branch.surplus)}</strong></div>
            <button type="button" className="shortage-chip shortage-correct" aria-label={`تصحيح ${name}`} onClick={() => open(branch)}>تصحيح</button>
            {target === branch.branchId ? (
              <div className="shortage-correct-panel">
                <strong>{name}</strong>
                <p>الصنف: {item.itemNumber}</p>
                <p>{item.itemName || "صنف بدون اسم"}</p>
                <p>الكمية الحالية: {currentQuantityText(live, branch)}</p>
                <QuantityStepper label="الكمية الصحيحة" ariaLabel={`الكمية الصحيحة ${name}`} value={quantity} onChange={(next) => { setQuantity(next); setRequestId(newRequestId()); }} autoSelect onEnter={() => correct(branch)} />
                <p className="shortage-action-muted" aria-label="فارق التصحيح">
                  المفترضة {knownQuantity(assumed)} · الفارق {formatDifference(correctionDifference(assumed, parseCountInput(quantity.trim() === "" ? "0" : quantity)))}
                </p>
                <DialogActions accept="تثبيت" onAccept={() => correct(branch)} onCancel={() => setTarget("")} />
              </div>
            ) : null}
          </section>
        );
      })}
    </>
  );
}

/** المالك 3 ديسمبر: لا حاجة لكتابة سبب التصحيح. الخادم يسجّل هذا السبب الثابت في سجل التصحيحات. */
const CORRECTION_REASON = "تصحيح كمية من الجرد";

/**
 * «كمية صنف» كما في النظام القديم: بطاقة لكل فرع فيها رصيده على المركز وزر «تصحيح»، ثم «إجمالي الكمية المتاحة» و«تحديث».
 * التصحيح يُثبَّت على المركز أولاً بالفارق (المفترضة = الرصيد الظاهر)، ويأخذه الفرع في أول مزامنة.
 */
export function BranchQuantities({ client, itemId, canCorrect, quiet = false, onMessage, onBusy, onConfirm }: PanelProps & { itemId: string; canCorrect: boolean; quiet?: boolean }) {
  const run = useAction(onMessage, onBusy);
  const [branches, setBranches] = useState<ItemBranchState[] | null>(null);
  const [target, setTarget] = useState("");
  const [quantity, setQuantity] = useState("");
  const [requestId, setRequestId] = useState(() => newRequestId());

  const load = useCallback(async () => {
    try {
      const value = quiet
        ? await client.itemBranches(itemId)
        : await run("جاري تحميل الكميات...", () => client.itemBranches(itemId));
      // قاعدة المالك: لا يتكرر اسم في أي قائمة. فرع هذا الجهاز أولاً، ثم أول صف بكمية معروفة.
      if (value) {
        const ordered = [...value.branches].sort((a, b) => Number(b.current) - Number(a.current) || Number(b.quantity !== null) - Number(a.quantity !== null));
        setBranches(distinctBy(ordered, (branch) => branch.branchName));
      }
    } catch (error) {
      onMessage((error as Error).message);
    }
  }, [client, itemId, onMessage, quiet, run]);

  useEffect(() => { void load(); }, [load]);

  function open(branchId: string) {
    const branch = branches?.find((entry) => entry.branchId === branchId);
    setTarget((current) => (current === branchId ? "" : branchId));
    setQuantity(branch?.quantity === null || branch?.quantity === undefined ? "" : String(branch.quantity));
    setRequestId(newRequestId());
  }

  function correct(branch: ItemBranchState) {
    const value = parseCountInput(quantity.trim() === "" ? "0" : quantity);
    if (value === null) { onMessage("أدخل الكمية الصحيحة. الصفر مسموح والسالبة غير مسموحة."); return; }
    // الكمية معروفة دوماً: رصيد لم يُعَدّ يُعامل صفراً.
    const assumed = branch.quantity ?? 0;
    const difference = correctionDifference(assumed, value) ?? 0;
    onConfirm({
      title: "تصحيح الكمية",
      message: `المفترضة ${formatQuantity(assumed)}، المعدودة ${formatQuantity(value)}، الفارق ${formatDifference(difference)}. يُثبَّت الفارق على المركز فوراً، ويأخذه ${branch.branchName} في أول مزامنة بإضافته إلى رصيده الحالي. هل تريد المتابعة؟`,
      accept: "تصحيح",
      onAccept: () => {
        void run("جاري التصحيح...", () => client.correct(itemId, branch.branchId, requestId, value, CORRECTION_REASON, assumed)).then((result) => {
          if (!result) return;
          setTarget("");
          setQuantity("");
          setRequestId(newRequestId());
          onMessage("");
          void load();
        });
      },
    });
  }

  if (!branches) return null;
  const total = branches.reduce((sum, branch) => sum + (branch.quantity ?? 0), 0);
  return (
    <div className="inventory-branch-quantities" aria-label="كميات الفروع">
      {branches.map((branch) => (
        <article key={branch.branchId} className={target === branch.branchId ? "inventory-branch-card is-selected" : "inventory-branch-card"}>
          <div className="inventory-branch-head">
            <span>{branch.branchName}{branch.current ? " (هذا الفرع)" : ""}</span>
            <strong>{formatQuantity(branch.quantity ?? 0)}</strong>
          </div>
          {branch.pendingCorrection !== null ? (
            <small className="inventory-hint">
              {branch.pendingDelta === null
                ? `قيد التنفيذ في الفرع (${formatQuantity(branch.pendingCorrection)})`
                : `قيد التنفيذ في الفرع: الفارق ${formatDifference(branch.pendingDelta)}`}
            </small>
          ) : null}
          {canCorrect ? (
            <button type="button" className="primary-button" aria-label={`تصحيح ${branch.branchName}`} onClick={() => open(branch.branchId)}>تصحيح</button>
          ) : null}
          {target === branch.branchId ? (
            <div className="inventory-decision">
              <label>الكمية الصحيحة<CountQuantityField label={`الكمية الصحيحة ${branch.branchName}`} saveOnConfirm={false} value={quantity} onFocus={(event) => event.currentTarget.select()} onChange={(next) => { setQuantity(next); setRequestId(newRequestId()); }} onEnter={() => correct(branch)} /></label>
              <p className="inventory-hint" aria-label="فارق التصحيح">
                المفترضة {formatQuantity(branch.quantity ?? 0)} · الفارق {formatDifference(correctionDifference(branch.quantity ?? 0, parseCountInput(quantity.trim() === "" ? "0" : quantity)))}
              </p>
              <DialogActions accept="تثبيت التصحيح" onAccept={() => correct(branch)} onCancel={() => setTarget("")} />
            </div>
          ) : null}
        </article>
      ))}
      <p className="inventory-total"><span>إجمالي الكمية المتاحة:</span> <strong>{formatQuantity(total)}</strong></p>
      <div className="inventory-dialog-actions">
        <button type="button" className="ghost-button" onClick={() => void load()}>تحديث</button>
      </div>
    </div>
  );
}

// ======================================================================
// متابعة النواقص
// ======================================================================

type FollowTab = FollowUpTab | "Requests" | "Suppliers";

/** «منذ» كما في النظام القديم: اليوم، أو عدد الأيام. */
function ageLabel(value: string | null | undefined): string {
  if (!value) return "—";
  const start = new Date(value);
  if (Number.isNaN(start.getTime())) return "—";
  const today = new Date();
  const days = Math.floor((Date.UTC(today.getFullYear(), today.getMonth(), today.getDate()) - Date.UTC(start.getFullYear(), start.getMonth(), start.getDate())) / 86_400_000);
  return days <= 0 ? "اليوم" : days === 1 ? "أمس" : `${days} يوم`;
}

function todayIso(): string {
  const now = new Date();
  return `${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, "0")}-${String(now.getDate()).padStart(2, "0")}`;
}

/** فروع توزيع المخزن من الملاحظة «فرع 5، فرع 3». */
function warehouseParts(note: string | null): { branch: string; quantity: string }[] {
  if (!note) return [];
  return note.split("، ").map((part) => {
    const index = part.lastIndexOf(" ");
    return index > 0 ? { branch: part.slice(0, index), quantity: part.slice(index + 1) } : { branch: part, quantity: "—" };
  });
}

const FOLLOW_TAB_TITLES: Record<FollowUpTab, string> = {
  Purchase: "مطلوب شراء",
  Warehouse: "المخزن",
  Balance: "مطلوب موازنة",
  Delete: "مطلوب حذف",
  Done: "تمت المعالجة",
};

function originalTypeLabel(type: string): string {
  return type === "Purchase" ? "مسؤول الشراء" : type === "Warehouse" ? "المخزن" : type === "Balance" ? "موازنة" : type === "Delete" ? "حذف" : type;
}

function doneResultLabel(row: TaskRow): string {
  if (row.status === "Cancelled") return "أُلغي";
  if (row.taskType === "Balance") return "تمت الموازنة";
  if (row.taskType === "Delete") return row.approvalStatus === "Rejected" ? "رُفض الحذف" : "اعتُمد الحذف";
  return "تم التزويد";
}

function deleteStatusLabel(row: TaskRow): string {
  return row.approvalStatus === "Approved" ? "اعتُمد الحذف" : row.approvalStatus === "Rejected" ? "رُفض الحذف" : "بانتظار موافقة المدير";
}

/** أعمدة وصفوف «طباعة PDF» لكل تبويب كما في pendingItemsPrint.ts القديم (المخزن: صف لكل فرع). */
function followUpPrintRows(tab: FollowUpTab, rows: (PurchaseRow | TaskRow)[]): { columns: string[]; rows: string[][] } {
  const name = (row: { itemName: string | null }) => row.itemName?.trim() || "—";
  if (tab === "Purchase") {
    return {
      columns: ["رقم الصنف", "اسم الصنف", "الكمية المطلوب شراؤها", "الموظف", "تاريخ الإحالة", "منذ", "الحالة"],
      rows: rows.filter(isPurchaseRow).map((row) => [
        row.itemNumber, name(row), formatQuantity(row.quantity), row.assignedByName || "—", formatDateTime(row.assignedAt), ageLabel(row.assignedAt),
        row.supplyRequestId ? `طلب تزويد #${row.requestNumber ?? "—"} لدى ${row.supplierName ?? "—"}` : "مطلوب شراء",
      ]),
    };
  }
  const tasks = rows.filter((row): row is TaskRow => !isPurchaseRow(row));
  if (tab === "Warehouse") {
    return {
      columns: ["رقم الصنف", "اسم الصنف", "الفرع", "الكمية", "الموظف", "تاريخ الإحالة", "منذ"],
      rows: tasks.flatMap((row) => {
        const parts = warehouseParts(row.note);
        const lines = parts.length > 0 ? parts : [{ branch: "—", quantity: formatQuantity(row.quantity) }];
        return lines.map((part) => [row.itemNumber, name(row), part.branch, part.quantity, row.assignedByName || "—", formatDateTime(row.assignedAt), ageLabel(row.assignedAt)]);
      }),
    };
  }
  if (tab === "Balance") {
    return {
      columns: ["رقم الصنف", "اسم الصنف", "من", "إلى", "الكمية المطلوب موازنتها", "الموظف", "تاريخ الإحالة"],
      rows: tasks.map((row) => {
        const route = balanceRoute(row.note);
        return [row.itemNumber, name(row), route?.from ?? "—", route?.to ?? "—", formatQuantity(row.quantity), row.assignedByName || "—", formatDateTime(row.assignedAt)];
      }),
    };
  }
  if (tab === "Delete") {
    return {
      columns: ["رقم الصنف", "اسم الصنف", "الحالة", "أحاله", "منذ", "البديل"],
      rows: tasks.map((row) => [
        row.itemNumber, name(row), deleteStatusLabel(row), row.assignedByName || "—", ageLabel(row.assignedAt),
        row.substituteItemNumber ? `${row.substituteItemNumber}${row.substituteItemName ? ` — ${row.substituteItemName}` : ""}` : "—",
      ]),
    };
  }
  return {
    columns: ["رقم الصنف", "اسم الصنف", "نوع المعالجة الأصلية", "النتيجة", "تاريخ الإحالة", "من قام بالإحالة", "تاريخ الإكمال", "من قام بالإكمال"],
    rows: tasks.map((row) => [
      row.itemNumber, name(row), originalTypeLabel(row.taskType), doneResultLabel(row), formatDateTime(row.assignedAt), row.assignedByName || "—",
      row.completedAt ? formatDateTime(row.completedAt) : "—", row.completedByName || "—",
    ]),
  };
}

/**
 * «متابعة النواقص» مطابقة للنظام القديم (PendingItemsScreen في inventory.sharbelfashion.com):
 * العنوان و«طباعة PDF»، «متابعة المعالجة / طلبات التزويد»، التاريخان و«اليوم»، البحث، التبويبات الملتصقة
 * بأعلى الشاشة عند التمرير، وبطاقات القديم بسطورها وأزرارها والزر الأحمر بعرض كامل.
 * زائد بطلب المالك (5 ديسمبر): فلتر «من/إلى» للموازنة و«إلى» للمخزن.
 */
export function FollowUpPanel({ client, canApprove, onMessage, onBusy, onConfirm }: PanelProps & { canApprove: boolean }) {
  const run = useAction(onMessage, onBusy);
  const [section, setSection] = useState<"processing" | "requests">("processing");
  const [tab, setTab] = useState<FollowTab>("Purchase");
  const [from, setFrom] = useState("");
  const [to, setTo] = useState("");
  const [search, setSearch] = useState("");
  const [routeFrom, setRouteFrom] = useState("");
  const [routeTo, setRouteTo] = useState("");
  const [view, setView] = useState<FollowUpView | null>(null);
  const [suppliers, setSuppliers] = useState<Supplier[]>([]);
  const [showSuppliers, setShowSuppliers] = useState(false);
  const [requests, setRequests] = useState<SupplyRequest[]>([]);
  const [requestStatus, setRequestStatus] = useState("Open");
  const [defaultSupplierId, setDefaultSupplierId] = useState("");
  const [printOpen, setPrintOpen] = useState(false);
  const [printError, setPrintError] = useState("");
  const loaded = useRef(false);

  const loadSuppliers = useCallback(async () => {
    const value = await run("جاري تحميل التجار...", () => client.suppliers());
    if (value) setSuppliers(distinctBy(value.suppliers, (supplier) => supplier.name));
  }, [client, run]);

  const loadRequests = useCallback(async (status: string) => {
    const value = await run("جاري تحميل طلبات التزويد...", () => client.supplyRequests(status));
    if (value) setRequests(value.requests);
  }, [client, run]);

  const load = useCallback(async (next: FollowTab, nextFrom: string, nextTo: string) => {
    const value = await run("جاري التحميل...", () => client.tasks(next as FollowUpTab, nextFrom, nextTo));
    if (value) {
      setView(value);
      if (!nextFrom) setFrom(value.from);
      if (!nextTo) setTo(value.to);
    }
  }, [client, run]);

  useEffect(() => { void load(tab, "", "").then(() => { loaded.current = true; }); void loadSuppliers(); }, []); // eslint-disable-line react-hooks/exhaustive-deps

  // القديم: تغيير التاريخ يعيد التحميل مباشرة (بلا زر «عرض»).
  function changeDates(nextFrom: string, nextTo: string) {
    setFrom(nextFrom);
    setTo(nextTo);
    if (loaded.current && nextFrom && nextTo) void load(tab, nextFrom, nextTo);
  }

  function choose(next: FollowTab) {
    setTab(next);
    setRouteFrom("");
    setRouteTo("");
    void load(next, from, to);
  }

  async function act(body: Parameters<ShortageClient["taskAction"]>[0]) {
    const done = await run("جاري التنفيذ...", () => client.taskAction(body));
    if (done) await load(tab, from, to);
  }

  const counts = view?.counts;
  const tabs: [FollowTab, string][] = [
    ["Purchase", `مطلوب شراء${counts ? ` (${counts.purchase})` : ""}`],
    ["Warehouse", `المخزن${counts ? ` (${counts.warehouse})` : ""}`],
    ["Balance", `مطلوب موازنة${counts ? ` (${counts.balance})` : ""}`],
    ["Delete", `مطلوب حذف${counts ? ` (${counts.delete})` : ""}`],
    ["Done", `تمت المعالجة${counts ? ` (${counts.done})` : ""}`],
  ];

  const text = normalizeDigits(search.trim()).toLowerCase();
  const rows = (view?.rows ?? EMPTY).filter((row) => {
    if (text && !row.itemNumber.toLowerCase().includes(text) && !(row.itemName ?? "").toLowerCase().includes(text)) return false;
    if (isPurchaseRow(row)) return true;
    if (tab === "Balance" && (routeFrom || routeTo)) {
      const route = balanceRoute(row.note);
      return !!route && (!routeFrom || route.from === routeFrom) && (!routeTo || route.to === routeTo);
    }
    if (tab === "Warehouse" && routeTo) return warehouseParts(row.note).some((part) => part.branch === routeTo);
    return true;
  });
  const rowsPaging = usePaging(rows, `${tab}|${from}|${to}|${search}|${routeFrom}|${routeTo}`);
  const printTab: FollowUpTab = tab === "Requests" || tab === "Suppliers" ? "Purchase" : tab;
  const printCount = printTab === "Warehouse" ? followUpPrintRows(printTab, rows).rows.length : rows.length;

  // كالقديم: «إنشاء PDF» يبني التقرير من كل أصناف التبويب ضمن الفلاتر (لا الصفحة الظاهرة فقط) ويفتحه في نافذة جديدة.
  function createPdf() {
    const table = followUpPrintRows(printTab, rows);
    const filters = [`من تاريخ: ${formatDate(from)}`, `إلى تاريخ: ${formatDate(to)}`];
    if (search.trim()) filters.push(`بحث: ${search.trim()}`);
    if (printTab === "Balance" && routeFrom) filters.push(`من: ${routeFrom}`);
    if ((printTab === "Balance" || printTab === "Warehouse") && routeTo) filters.push(`إلى: ${routeTo}`);
    const html = buildFollowUpPrintHtml({ tabTitle: FOLLOW_TAB_TITLES[printTab], ...table, filters, generatedAt: formatDateTime(new Date()) });
    if (openPrintHtml(html)) setPrintOpen(false);
    else setPrintError(PRINT_FAILURE);
  }
  const routeBranches = [...new Set((view?.rows ?? EMPTY).flatMap((row) => {
    if (isPurchaseRow(row)) return [];
    if (tab === "Balance") { const route = balanceRoute(row.note); return route ? [route.from, route.to] : []; }
    return warehouseParts(row.note).map((part) => part.branch);
  }))];

  return (
    <div className="legacy-shortage legacy-follow">
      <div className="lf-title-row">
        <h2 className="lf-title">متابعة النواقص</h2>
        {section === "processing" ? (
          <button type="button" className="lf-print" onClick={() => { setPrintError(""); setPrintOpen(true); }}>🖨 طباعة PDF</button>
        ) : null}
      </div>
      <div className="lf-tabs">
        <button type="button" className={section === "processing" ? "is-active" : undefined} aria-pressed={section === "processing"} onClick={() => setSection("processing")}>متابعة المعالجة</button>
        <button type="button" className={section === "requests" ? "is-active" : undefined} aria-pressed={section === "requests"} onClick={() => { setSection("requests"); void loadRequests(requestStatus); }}>طلبات التزويد</button>
      </div>

      {section === "requests" ? (
        <>
          <button type="button" className="lf-link" onClick={() => setShowSuppliers((value) => !value)}>{showSuppliers ? "طلبات التزويد" : "التجار"}</button>
          {showSuppliers ? (
            <SuppliersView suppliers={suppliers} onSave={async (supplier) => {
              const value = await run("جاري الحفظ...", () => client.saveSupplier(supplier));
              if (value) setSuppliers(distinctBy(value.suppliers, (entry) => entry.name));
            }} />
          ) : (
            <SupplyRequestsView
              requests={requests}
              suppliers={suppliers}
              status={requestStatus}
              onStatus={(status) => { setRequestStatus(status); void loadRequests(status); }}
              onAction={(requestId, action, supplierId) => {
                const label = action === "purchased" ? "تم الشراء" : action === "revert" ? "تراجع" : "إحالة لتاجر آخر";
                onConfirm({
                  title: label,
                  message: action === "revert" ? "ستعود الأصناف إلى «مطلوب شراء». هل تريد المتابعة؟" : `${label} لهذا الطلب؟`,
                  accept: label,
                  onAccept: () => { void run("جاري التنفيذ...", () => client.supplyAction(requestId, action, supplierId)).then(() => loadRequests(requestStatus)); },
                });
              }}
            />
          )}
        </>
      ) : (
        <>
          {tab === "Done" ? <p className="lf-caption">تاريخ الإكمال</p> : null}
          <div className="lf-dates">
            <label><span>من تاريخ</span><DateInput value={from} aria-label="من تاريخ" onChange={(event) => changeDates(event.target.value, to)} /></label>
            <label><span>إلى تاريخ</span><DateInput value={to} aria-label="إلى تاريخ" onChange={(event) => changeDates(from, event.target.value)} /></label>
            <button type="button" className="lf-today" onClick={() => changeDates(todayIso(), todayIso())}>اليوم</button>
          </div>
          <ScanWrap onScan={setSearch}>
            <input className="lf-search" value={search} onChange={(event) => setSearch(event.target.value)} placeholder="بحث برقم الصنف أو الاسم" aria-label="بحث برقم الصنف أو الاسم" />
          </ScanWrap>
          <div className="lf-tabs is-sticky" role="tablist">
            {tabs.map(([value, label]) => (
              <button key={value} type="button" role="tab" aria-selected={tab === value} className={tab === value ? "is-active" : undefined} onClick={() => choose(value)}>{label}</button>
            ))}
          </div>
          {tab === "Balance" || tab === "Warehouse" ? (
            <RouteFilter branches={routeBranches} showFrom={tab === "Balance"} from={routeFrom} to={routeTo} onFrom={setRouteFrom} onTo={setRouteTo} />
          ) : null}
          {view && rows.length === 0 ? <p className="lf-empty">لا توجد أصناف محالة ضمن الفترة المحددة.</p> : null}
          {rowsPaging.visible.map((row) => isPurchaseRow(row) ? (
            <LegacyPurchaseCard
              key={`${row.itemId}-${row.supplyRequestId ?? ""}`}
              client={client}
              row={row}
              suppliers={suppliers.filter((supplier) => supplier.isActive)}
              defaultSupplierId={defaultSupplierId}
              onDefaultSupplier={setDefaultSupplierId}
              onAct={act}
              onConfirm={onConfirm}
            />
          ) : (
            <LegacyTaskCard key={row.taskId} client={client} row={row} tab={tab} canApprove={canApprove} onAct={act} onConfirm={onConfirm} />
          ))}
          <Pager {...rowsPaging} />
        </>
      )}
      {printOpen ? createPortal(
        <div className="inventory-dialog" role="dialog" aria-modal="true" aria-label="🖨 طباعة PDF">
          <div className="inventory-dialog-card shortage-action-card">
            <h2 className="shortage-action-title">🖨 طباعة PDF</h2>
            <p className="lf-print-meta">اسم التبويب: {FOLLOW_TAB_TITLES[printTab]}</p>
            <p className="lf-print-meta">عدد الأصناف: {printCount}</p>
            {printError ? <p className="shortage-action-note" role="alert">{printError}</p> : null}
            <DialogActions accept="إنشاء PDF" onAccept={createPdf} onCancel={() => setPrintOpen(false)} />
          </div>
        </div>,
        document.body,
      ) : null}
    </div>
  );
}

function LegacyTaskCard({ client, row, tab, canApprove, onAct, onConfirm }: {
  client: ShortageClient;
  row: TaskRow;
  tab: FollowTab;
  canApprove: boolean;
  onAct: (body: Parameters<ShortageClient["taskAction"]>[0]) => Promise<void>;
  onConfirm: PanelProps["onConfirm"];
}) {
  const route = balanceRoute(row.note);
  const parts = warehouseParts(row.note);
  const [quantities, setQuantities] = useState(false);
  const undecided = row.approvalStatus !== "Approved" && row.approvalStatus !== "Rejected";
  return (
    <article className="lf-card">
      {tab === "Delete" ? (
        <>
          <p className="lf-line">رقم الصنف: {row.itemNumber}</p>
          <p className="lf-line">اسم الصنف: {row.itemName || "—"}</p>
          <p className="lf-line">منذ: {ageLabel(row.assignedAt)}</p>
          <p className="lf-line">أحاله: {row.assignedByName ?? "—"}</p>
          <p className="lf-line">الحالة: {deleteStatusLabel(row)}</p>
          {row.substituteItemNumber ? <p className="lf-line">البديل: {row.substituteItemNumber}{row.substituteItemName ? ` — ${row.substituteItemName}` : ""}</p> : null}
        </>
      ) : (
        <p className="lf-line">{row.itemNumber} · {row.itemName || "صنف بدون اسم"}</p>
      )}
      {tab === "Warehouse" ? (
        <>
          {parts.map((part) => <p key={part.branch} className="lf-line">{part.branch}{"\n"}مطلوب من المخزن: {part.quantity}</p>)}
          <p className="lf-line">الإجمالي من المخزن: {formatQuantity(row.quantity)}</p>
          <p className="lf-line">أحاله: {row.assignedByName ?? "—"}</p>
          <p className="lf-line">التاريخ: {formatDateTime(row.assignedAt)}</p>
          <p className="lf-line">منذ: {ageLabel(row.assignedAt)}</p>
        </>
      ) : null}
      {tab === "Balance" ? (
        <>
          <p className="lf-line">من:{"\n"}{route?.from ?? "—"}</p>
          <p className="lf-line">إلى:{"\n"}{route?.to ?? "—"}</p>
          <p className="lf-line">الكمية المطلوب موازنتها:{"\n"}{formatQuantity(row.quantity)}</p>
          <p className="lf-line">الموظف: {row.assignedByName ?? "—"}</p>
          <p className="lf-line">التاريخ: {formatDateTime(row.assignedAt)}</p>
          <p className="lf-line">منذ: {ageLabel(row.assignedAt)}</p>
        </>
      ) : null}
      {tab === "Done" ? (
        <>
          <p className="lf-line">نوع المعالجة الأصلية: {originalTypeLabel(row.taskType)}</p>
          <p className="lf-line">النتيجة: {doneResultLabel(row)}</p>
          <p className="lf-line">تاريخ الإحالة: {formatDateTime(row.assignedAt)}</p>
          <p className="lf-line">من قام بالإحالة: {row.assignedByName ?? "—"}</p>
          <p className="lf-line">تاريخ الإكمال: {row.completedAt ? formatDateTime(row.completedAt) : "—"}</p>
          <p className="lf-line">من قام بالإكمال: {row.completedByName ?? "—"}</p>
        </>
      ) : null}
      {tab === "Delete" || tab === "Warehouse" || tab === "Balance" ? (
        <div className="lf-actions">
          <button type="button" className="lf-button" onClick={() => setQuantities(true)}>الكميات والمطلوب</button>
          {tab === "Delete" && undecided ? (
            <button
              type="button"
              className="lf-button"
              onClick={() => onConfirm({
                title: "تراجع",
                message: "إرجاع الصنف إلى مسؤول الشراء؟",
                accept: "تأكيد",
                onAccept: () => { void onAct({ action: "undoDelete", taskId: row.taskId }); },
              })}
            >تراجع</button>
          ) : null}
          {tab === "Warehouse" || tab === "Balance" ? (
            <button
              type="button"
              className="lf-button"
              onClick={() => onConfirm({
                title: "مسؤول الشراء",
                message: "تحويل الكمية إلى مسؤول الشراء؟",
                accept: "تأكيد",
                onAccept: () => { void onAct({ action: "toPurchase", taskId: row.taskId }); },
              })}
            >مسؤول الشراء</button>
          ) : null}
        </div>
      ) : null}
      {quantities ? (
        <TaskQuantitiesDialog client={client} itemId={row.itemId} runId={row.runId ?? null} itemNumber={row.itemNumber} itemName={row.itemName} onClose={() => setQuantities(false)} />
      ) : null}
      {tab === "Delete" ? (
        canApprove && undecided ? (
          <div className="lf-actions">
            <button
              type="button"
              className="lf-button"
              onClick={() => onConfirm({
                title: "اعتماد الحذف",
                message: `سيُوقف الصنف ${row.itemNumber} في كل الفروع (لا يُمحى، ويُعاد تفعيله من شاشة الأصناف). هل تريد المتابعة؟`,
                accept: "اعتماد الحذف",
                onAccept: () => { void onAct({ action: "approveDelete", taskId: row.taskId }); },
              })}
            >اعتماد الحذف</button>
            <button type="button" className="lf-button" onClick={() => void onAct({ action: "rejectDelete", taskId: row.taskId })}>رفض</button>
          </div>
        ) : !canApprove ? <span className="inventory-badge">بانتظار موافقة المدير</span> : null
      ) : null}
      {tab === "Warehouse" || tab === "Balance" ? (
        <button
          type="button"
          className="lf-complete"
          onClick={() => onConfirm({
            title: tab === "Warehouse" ? "تم التزويد" : "تمت الموازنة",
            message: tab === "Warehouse" ? "تأكيد تزويد هذا الصنف من المخزن؟" : "تأكيد إتمام الموازنة لهذا الصنف؟",
            accept: "تأكيد",
            onAccept: () => { void onAct({ action: "done", taskId: row.taskId }); },
          })}
        >{tab === "Warehouse" ? "تم التزويد" : "تمت الموازنة"}</button>
      ) : null}
    </article>
  );
}

/** بطاقة «مطلوب شراء» كالقديم، والزر الأحمر «إحالة لتاجر» بعرض كامل يفتح نافذة التاجر (مع اقتراحات). */
function LegacyPurchaseCard({ client, row, suppliers, defaultSupplierId, onDefaultSupplier, onAct, onConfirm }: {
  client: ShortageClient;
  row: PurchaseRow;
  suppliers: Supplier[];
  defaultSupplierId: string;
  onDefaultSupplier: (supplierId: string) => void;
  onAct: (body: Parameters<ShortageClient["taskAction"]>[0]) => Promise<void>;
  onConfirm: PanelProps["onConfirm"];
}) {
  const [dialog, setDialog] = useState<"warehouse" | "refer" | "quantities" | null>(null);
  const [alternative, setAlternative] = useState(false);
  const open = !row.supplyRequestId;
  return (
    <article className="lf-card">
      <p className="lf-line">{row.itemNumber} · {row.itemName || "صنف بدون اسم"}</p>
      <p className="lf-line">الكمية المطلوب شراؤها: {formatQuantity(row.quantity)}</p>
      <p className="lf-line">الموظف: {row.assignedByName || "—"}</p>
      <p className="lf-line">التاريخ: {formatDateTime(row.assignedAt)}</p>
      <p className="lf-line">منذ: {ageLabel(row.assignedAt)}</p>
      {row.supplyRequestId ? <p className="lf-line">طلب تزويد #{row.requestNumber} لدى {row.supplierName}</p> : null}
      <div className="lf-actions">
        <button type="button" className="lf-button" onClick={() => setDialog("quantities")}>الكميات والمطلوب</button>
        {open ? <button type="button" className="lf-button" onClick={() => setDialog("warehouse")}>المخزن</button> : null}
        {open ? <button type="button" className="lf-button" aria-pressed={alternative} onClick={() => setAlternative((value) => !value)}>بديل</button> : null}
        {open ? (
          <button
            type="button"
            className="lf-button"
            onClick={() => onConfirm({
              title: "حذف",
              message: "هل تريد طلب حذف هذا الصنف وإرساله لموافقة الإدارة؟",
              accept: "تأكيد",
              onAccept: () => { void onAct({ action: "toDelete", itemId: row.itemId }); },
            })}
          >حذف</button>
        ) : null}
        <button
          type="button"
          className="lf-button"
          onClick={() => onConfirm({
            title: "تم الشراء",
            message: `تأكيد شراء ${row.itemName || row.itemNumber}؟`,
            accept: "تأكيد",
            onAccept: () => { void onAct({ action: "purchased", itemId: row.itemId, supplyRequestId: row.supplyRequestId }); },
          })}
        >تم الشراء</button>
      </div>
      {open && alternative ? <AlternativeBox client={client} row={row} onAct={onAct} onConfirm={onConfirm} /> : null}
      {open ? <button type="button" className="lf-complete" onClick={() => setDialog("refer")}>إحالة لتاجر</button> : null}
      {dialog === "quantities" ? (
        <TaskQuantitiesDialog client={client} itemId={row.itemId} runId={row.runId ?? null} itemNumber={row.itemNumber} itemName={row.itemName} onClose={() => setDialog(null)} />
      ) : dialog ? createPortal(
        <FollowPurchaseDialog
          kind={dialog}
          row={row}
          suppliers={suppliers}
          defaultSupplierId={defaultSupplierId}
          onDefaultSupplier={onDefaultSupplier}
          onClose={() => setDialog(null)}
          onAct={onAct}
        />,
        document.body,
      ) : null}
    </article>
  );
}

/** «بديل» كالقديم: رقم الصنف البديل، «تحقق» يعرض اسمه، و«اعتماد البديل» يرسله لموافقة الإدارة في «مطلوب حذف». */
function AlternativeBox({ client, row, onAct, onConfirm }: {
  client: ShortageClient;
  row: PurchaseRow;
  onAct: (body: Parameters<ShortageClient["taskAction"]>[0]) => Promise<void>;
  onConfirm: PanelProps["onConfirm"];
}) {
  const [number, setNumber] = useState("");
  const [found, setFound] = useState<{ itemNumber: string; itemName: string | null } | null>(null);
  const [note, setNote] = useState("");
  const [checking, setChecking] = useState(false);
  async function check() {
    const text = normalizeDigits(number.trim());
    if (!text) { setNote("يرجى إدخال رقم الصنف البديل."); return; }
    setChecking(true);
    try {
      const value = await client.checkSubstitute(row.itemId, text);
      setFound({ itemNumber: value.itemNumber, itemName: value.itemName });
      setNote("");
    } catch (error) {
      setFound(null);
      setNote((error as Error).message || "الصنف البديل غير موجود.");
    } finally {
      setChecking(false);
    }
  }
  return (
    <div className="lf-alt">
      <ScanWrap onScan={(code) => { setNumber(code); setFound(null); }} then="enter">
        <input
          value={number}
          inputMode="numeric"
          placeholder="رقم الصنف البديل"
          aria-label={`رقم الصنف البديل ${row.itemNumber}`}
          onChange={(event) => { setNumber(event.target.value); setFound(null); }}
          onKeyDown={(event) => { if (event.key === "Enter") void check(); }}
        />
      </ScanWrap>
      <button type="button" className="lf-button" disabled={checking} onClick={() => void check()}>تحقق</button>
      {found ? <p className="lf-alt-name">{found.itemName || found.itemNumber}</p> : null}
      {note ? <p className="lf-alt-note" role="alert">{note}</p> : null}
      <button
        type="button"
        className="lf-button"
        disabled={!found || checking}
        onClick={() => found && onConfirm({
          title: "بديل",
          message: "هل تريد اعتماد طلب البديل وإرساله لموافقة الإدارة؟",
          accept: "تأكيد",
          onAccept: () => { void onAct({ action: "toDelete", itemId: row.itemId, substituteItemNumber: found.itemNumber }); },
        })}
      >اعتماد البديل</button>
    </div>
  );
}

function dailySpeed(value: number | null): string {
  return value === null ? "—" : `${value.toFixed(2)} وحدة/يوم`;
}

/**
 * «الكميات والمطلوب» كالقديم (ShortageLiveQuantitiesPanel): لكل فرع الكمية الحالية الآن، والسرعة والهدف
 * والمطلوب والفائض حسب المعالجة التي أحالت الصنف.
 */
function TaskQuantitiesDialog({ client, itemId, runId, itemNumber, itemName, onClose }: {
  client: ShortageClient;
  itemId: string;
  runId: string | null;
  itemNumber: string;
  itemName: string | null;
  onClose: () => void;
}) {
  const [branches, setBranches] = useState<TaskQuantityBranch[] | null>(null);
  const [live, setLive] = useState<ItemBranchState[] | null>(null);
  const [error, setError] = useState(runId ? "" : "لا يوجد سياق حساب لهذا الصنف.");
  useEffect(() => {
    if (!runId) return undefined;
    let alive = true;
    client.taskQuantities(runId, itemId)
      .then((value) => { if (alive) setBranches(value.branches); })
      .catch((caught: unknown) => { if (alive) setError((caught as Error).message || "تعذر تحميل الكميات الحالية."); });
    client.itemBranches(itemId)
      .then((value) => { if (alive) setLive(value.branches); })
      .catch(() => { if (alive) setLive([]); });
    return () => { alive = false; };
  }, [client, itemId, runId]);
  return createPortal(
    <div className="inventory-dialog" role="dialog" aria-modal="true" aria-label="الكميات والمطلوب">
      <div className="inventory-dialog-card shortage-action-card lf-qty-card">
        <h2 className="shortage-action-title">الكميات والمطلوب</h2>
        <p className="shortage-action-number">{itemNumber}{itemName ? ` · ${itemName}` : ""}</p>
        {error ? <p className="shortage-action-note" role="alert">{error}</p> : null}
        {!error && branches === null ? <p className="lf-qty-loading">جاري التحميل...</p> : null}
        {!error && branches?.length === 0 ? <p className="lf-qty-loading">لا توجد فروع.</p> : null}
        {!error && branches && branches.length > 0 ? (
          <div className="lf-qty-list">
            {branches.map((branch) => (
              <section key={branch.branchId} className="lf-qty-branch">
                <h3>{branch.branchName || "فرع"}</h3>
                <span className="lf-qty-label">الكمية الحالية الآن</span>
                <span className="lf-qty-value">{live === null ? "جاري التحميل..." : knownQuantity(liveBranchFor(live, branch)?.quantity ?? branch.currentQuantity ?? 0)}</span>
                <span className="lf-qty-label">السرعة المستخدمة في الحساب</span>
                <span className="lf-qty-value">{dailySpeed(branch.dailySalesRate)}</span>
                <span className="lf-qty-label">الهدف حسب SupplyDays</span>
                <span className="lf-qty-value">{formatQuantity(branch.target)}</span>
                <div className="lf-qty-required">
                  <span>المطلوب حسب الحساب</span>
                  <strong>{formatQuantity(branch.need)}</strong>
                </div>
                <span className="lf-qty-label">الفائض حسب الحساب</span>
                <span className="lf-qty-value">{formatQuantity(branch.surplus)}</span>
              </section>
            ))}
          </div>
        ) : null}
        <DialogActions cancel="إغلاق" onCancel={onClose} />
      </div>
    </div>,
    document.body,
  );
}

function FollowPurchaseDialog({ kind, row, suppliers, defaultSupplierId, onDefaultSupplier, onClose, onAct }: {
  kind: "warehouse" | "refer";
  row: PurchaseRow;
  suppliers: Supplier[];
  defaultSupplierId: string;
  onDefaultSupplier: (supplierId: string) => void;
  onClose: () => void;
  onAct: (body: Parameters<ShortageClient["taskAction"]>[0]) => Promise<void>;
}) {
  const [quantity, setQuantity] = useState(String(row.quantity ?? 0));
  const [typed, setTyped] = useState<string | null>(null);
  const defaultName = suppliers.find((entry) => entry.supplierId === defaultSupplierId)?.name ?? "";
  const supplierText = typed ?? defaultName;
  const supplier = findSupplier(suppliers, supplierText);
  const title = kind === "warehouse" ? "المخزن" : "إحالة لتاجر";
  // الملاحظة داخل النافذة: رسالة الشاشة تكون خلف النافذة فيبدو الزر كأنه لا يستجيب.
  const [note, setNote] = useState("");
  const [sending, setSending] = useState(false);
  function accept() {
    if (sending) return;
    if (kind === "warehouse") {
      const value = parseCountInput(quantity);
      if (!value) { setNote("أدخل الكمية المحوّلة للمخزن."); return; }
      setSending(true);
      void onAct({ action: "toWarehouse", itemId: row.itemId, quantity: value }).then(onClose);
      return;
    }
    if (!supplier) {
      setNote(supplierText.trim() ? `لا يوجد تاجر فعّال باسم «${supplierText.trim()}». اختر من الاقتراحات أو أضفه من «طلبات التزويد ← التجار».` : "اكتب اسم التاجر واختره من الاقتراحات.");
      return;
    }
    setSending(true);
    void onAct({ action: "refer", itemId: row.itemId, supplierId: supplier.supplierId }).then(onClose);
  }
  return (
    <div className="inventory-dialog" role="dialog" aria-modal="true" aria-label={title}>
      <div className="inventory-dialog-card shortage-action-card">
        <h2 className="shortage-action-title">{title}</h2>
        <p className="shortage-action-name">{row.itemName || "صنف بدون اسم"}</p>
        <p className="shortage-action-number">الصنف: {row.itemNumber}</p>
        {kind === "warehouse" ? (
          <QuantityStepper label="الكمية من المخزن" ariaLabel={`للمخزن ${row.itemNumber}`} value={quantity} onChange={setQuantity} autoSelect onEnter={accept} />
        ) : (
          <div className="follow-block">
            <input
              list={`suppliers-${row.itemId}`}
              placeholder="اسم التاجر"
              aria-label={`التاجر ${row.itemNumber}`}
              value={supplierText}
              autoComplete="off"
              onKeyDown={(event) => { if (event.key === "Enter") { event.preventDefault(); accept(); } }}
              onChange={(event) => {
                setNote("");
                setTyped(event.target.value);
                const match = findSupplier(suppliers, event.target.value);
                if (match) onDefaultSupplier(match.supplierId);
              }}
            />
            <datalist id={`suppliers-${row.itemId}`}>
              {suggestSuppliers(suppliers, supplierText).map((entry) => <option key={entry.supplierId} value={entry.name} />)}
            </datalist>
            {supplier && supplierKey(supplier.name) !== supplierKey(supplierText) ? <p className="shortage-action-note">التاجر: {supplier.name}</p> : null}
          </div>
        )}
        {note ? <p className="shortage-action-note" role="alert">{note}</p> : null}
        <DialogActions accept={sending ? "جارٍ التثبيت…" : "تثبيت"} onAccept={accept} disabled={sending} onCancel={onClose} />
      </div>
    </div>
  );
}


function NameSearch({ value, onChange }: { value: string; onChange: (next: string) => void }) {
  return (
    <span className="inv-phone-search-field name-search">
      <input value={value} onChange={(event) => onChange(event.target.value)} placeholder="ابحث عن موظف" aria-label="ابحث عن موظف" />
      {value ? <button type="button" aria-label="مسح البحث" onClick={() => onChange("")}>×</button> : null}
    </span>
  );
}

function nameMatches(name: string | null | undefined, query: string): boolean {
  const key = supplierKey(query);
  return !key || supplierKey(name ?? "").includes(key);
}

/**
 * رسالة واتساب للمستلم: من طلب التدقيق ولمن، وعدد الأصناف، ورابط الموقع. المستلم يفتح النظام بحسابه
 * ويرد من «تقرير الكفاءة». (فتح الطلب من الرابط وحده بانتظار قرار المالك: صلاحية الرابط والدخول.)
 */
function auditWhatsAppLink(created: { requestId: string; employee: string; branch: string; recipient: string; items: AuditCandidate[] }): string {
  const origin = typeof window === "undefined" ? "" : window.location.origin;
  const text = [
    `طلب تدقيق من VellPOS لـ ${created.recipient}`,
    `مراجعة معالجة: ${created.employee} · الفرع: ${created.branch}`,
    `عدد الأصناف: ${created.items.length}`,
    `افتح VellPOS وسجّل الدخول ثم «تقرير الكفاءة» للرد خلال 7 أيام: ${origin}/?audit=${created.requestId}`,
  ].join("\n");
  return `https://wa.me/?text=${encodeURIComponent(text)}`;
}

/** مفتاح المقارنة: بلا مسافات أو أسطر أو رموز اتجاه/تطويل خفية (أسماء التجار المستوردة قد تحملها، والاقتراحات تحذف الأسطر). */
function supplierKey(text: string | null | undefined): string {
  return normalizeDigits(text ?? "")
    .replace(/[\s\u0640\u200b-\u200f\u202a-\u202e\u2066-\u2069\ufeff]+/g, "")
    .replace(/[أإآٱ]/g, "ا").replace(/ة/g, "ه").replace(/ى/g, "ي").toLowerCase();
}

/** التاجر المطابق للنص؛ وإن لم يطابق تماماً وكان اقتراح واحد فقط يبدأ به أو يحتويه فهو المقصود. */
function findSupplier(suppliers: Supplier[], text: string): Supplier | undefined {
  const key = supplierKey(text);
  if (!key) return undefined;
  const exact = suppliers.find((entry) => supplierKey(entry.name) === key);
  if (exact) return exact;
  const starts = suppliers.filter((entry) => supplierKey(entry.name).startsWith(key));
  if (starts.length === 1) return starts[0];
  const contains = suppliers.filter((entry) => supplierKey(entry.name).includes(key));
  return contains.length === 1 ? contains[0] : undefined;
}

/** أقرب الأسماء: ما يبدأ بالنص أولاً، ثم ما يحتويه، ثم الباقي؛ 8 اقتراحات. */
function suggestSuppliers(suppliers: Supplier[], text: string): Supplier[] {
  const key = supplierKey(text);
  if (!key) return suppliers.slice(0, 8);
  const rank = (entry: Supplier) => {
    const name = supplierKey(entry.name);
    return name.startsWith(key) ? 0 : name.includes(key) ? 1 : 2;
  };
  return suppliers.filter((entry) => rank(entry) < 2).sort((a, b) => rank(a) - rank(b) || a.name.localeCompare(b.name, "ar")).slice(0, 8);
}

function SupplyRequestsView({ requests, suppliers, status, onStatus, onAction }: {
  requests: SupplyRequest[];
  suppliers: Supplier[];
  status: string;
  onStatus: (status: string) => void;
  onAction: (requestId: string, action: "purchased" | "revert" | "reassign", supplierId?: string) => void;
}) {
  const [reassign, setReassign] = useState<Record<string, string>>({});
  const paging = usePaging(requests, status);
  return (
    <div className="inventory-list">
      <div className="inventory-filter">
        <label>الحالة
          <select value={status} onChange={(event) => onStatus(event.target.value)}>
            <option value="Open">مفتوحة</option>
            <option value="Purchased">تم الشراء</option>
            <option value="Reverted">متراجع عنها</option>
          </select>
        </label>
      </div>
      {requests.length === 0 ? <p className="inventory-hint">لا توجد طلبات تزويد.</p> : null}
      {paging.visible.map((request) => (
        <article key={request.requestId} className="inventory-row">
          <div className="inventory-row-name">
            <strong>طلب تزويد #{request.requestNumber} · {request.supplierName}</strong>
            <small>{formatDateTime(request.createdAt)} · {request.createdByName ?? "—"}{request.supplierPhone ? ` · ${request.supplierPhone}` : ""}</small>
            <ul className="inventory-history">
              {request.items.map((item) => <li key={item.itemId}>{item.itemNumber} {item.itemName ?? ""}: {formatQuantity(item.quantity)}</li>)}
            </ul>
          </div>
          <div className="inventory-decision">
            <button type="button" className="ghost-button" onClick={() => printSupplyRequest(request)}>طباعة PDF</button>
            {request.status === "Open" ? (
              <>
                <button type="button" className="primary-button" onClick={() => onAction(request.requestId, "purchased")}>تم الشراء</button>
                <button type="button" className="ghost-button" onClick={() => onAction(request.requestId, "revert")}>تراجع / إعادة لمسؤول الشراء</button>
                <select value={reassign[request.requestId] ?? ""} onChange={(event) => setReassign((current) => ({ ...current, [request.requestId]: event.target.value }))} aria-label="تاجر آخر">
                  <option value="">تاجر آخر</option>
                  {distinctBy(suppliers.filter((supplier) => supplier.isActive && supplier.supplierId !== request.supplierId), (supplier) => supplier.name).map((supplier) => (
                    <option key={supplier.supplierId} value={supplier.supplierId}>{supplier.name}</option>
                  ))}
                </select>
                <button
                  type="button"
                  className="ghost-button"
                  disabled={!reassign[request.requestId]}
                  onClick={() => onAction(request.requestId, "reassign", reassign[request.requestId])}
                >
                  إحالة
                </button>
              </>
            ) : <span className="inventory-badge">{request.status === "Purchased" ? "تم الشراء" : "متراجع عنه"}</span>}
          </div>
        </article>
      ))}
      <Pager {...paging} label="طلب" />
    </div>
  );
}

/** «طباعة PDF» لطلب التزويد كالقديم: «طلب تزويد بضاعة» في نافذة جديدة بزر «طباعة / حفظ PDF». */
function printSupplyRequest(request: SupplyRequest) {
  openPrintHtml(buildSupplyRequestPrintHtml({
    requestNumber: String(request.requestNumber),
    supplierName: request.supplierPhone ? `${request.supplierName} · ${request.supplierPhone}` : request.supplierName,
    referralTime: formatDateTime(request.createdAt),
    items: request.items.map((item) => ({ itemNumber: item.itemNumber, itemName: item.itemName, quantity: formatQuantity(item.quantity), amount: item.quantity ?? 0 })),
  }));
}

function SuppliersView({ suppliers, onSave }: { suppliers: Supplier[]; onSave: (supplier: Partial<Supplier> & { name: string }) => Promise<void> }) {
  const [editing, setEditing] = useState<Partial<Supplier> & { name: string }>({ name: "", phone: "", notes: "", isActive: true });
  return (
    <div className="inventory-list">
      <section className="inventory-section" aria-label="تاجر">
        <strong>{editing.supplierId ? "تعديل تاجر" : "تاجر جديد"}</strong>
        <label>الاسم<input value={editing.name} onChange={(event) => setEditing({ ...editing, name: event.target.value })} aria-label="اسم التاجر" /></label>
        <label>الهاتف<input value={editing.phone ?? ""} onChange={(event) => setEditing({ ...editing, phone: event.target.value })} aria-label="هاتف التاجر" /></label>
        <label>ملاحظات<input value={editing.notes ?? ""} onChange={(event) => setEditing({ ...editing, notes: event.target.value })} /></label>
        <label className="inventory-pick"><input type="checkbox" checked={editing.isActive ?? true} onChange={(event) => setEditing({ ...editing, isActive: event.target.checked })} />نشط</label>
        <button type="button" className="primary-button" onClick={() => void onSave(editing).then(() => setEditing({ name: "", phone: "", notes: "", isActive: true }))}>حفظ التاجر</button>
        {editing.supplierId ? <button type="button" className="ghost-button" onClick={() => setEditing({ name: "", phone: "", notes: "", isActive: true })}>جديد</button> : null}
      </section>
      {suppliers.map((supplier) => (
        <button key={supplier.supplierId} type="button" className="inventory-report-row" onClick={() => setEditing({ ...supplier })}>
          <strong>{supplier.name}</strong>
          <span>{supplier.phone ?? "—"}</span>
          {!supplier.isActive ? <span className="inventory-badge">موقوف</span> : null}
        </button>
      ))}
    </div>
  );
}

// ======================================================================
// تحديد جرد (الجرد المخصص)
// ======================================================================

type PickedItem = { itemId: string; itemNumber: string; itemName: string | null };
type DefineDraft = { id: string | null; name: string; isActive: boolean; branchIds: string[]; items: PickedItem[] };
const EMPTY_DRAFT: DefineDraft = { id: null, name: "", isActive: true, branchIds: [], items: [] };

/**
 * «تحديد جرد» بتسلسل النظام القديم: «اختيار الفروع» (تحديد الكل / إلغاء تحديد الكل، التالي) ←
 * «اختيار الأصناف» (اكتب اسم أو رقم الصنف أو اسم التاجر، بحث، مسح، تحديد الكل / إلغاء تحديد الكل، «تم تحديد N صنفاً»، صفحات، تثبيت) ←
 * «تثبيت الجرد» باسم الجرد. المحدد يبقى عبر عمليات البحث.
 * ملاحظة المالك: «الجرود المحددة» فيها «تفعيل/توقيف» و«حذف» (المستعمل يُوقف ويختفي، وغير المستعمل يُحذف).
 */
type DefineStep = "branches" | "items" | "name" | "list";

function daysLeftLabel(days: number | undefined): string {
  if (days === undefined) return "—";
  if (days <= 0) return "اليوم";
  if (days === 1) return "يوم واحد";
  if (days === 2) return "يومين";
  return days <= 10 ? `${days} أيام` : `${days} يوماً`;
}

export function DefineInventoryPanel({ client, onMessage, onBusy, onConfirm, onRegisterBack }: PanelProps & { onRegisterBack?: (handler: BackHandler | null) => void }) {
  const run = useAction(onMessage, onBusy);
  const [step, setStep] = useState<DefineStep>("branches");
  const [list, setList] = useState<CustomInventory[]>([]);
  const [branches, setBranches] = useState<{ branchId: string; branchName: string; current: boolean }[]>([]);
  const [editing, setEditing] = useState<DefineDraft>(EMPTY_DRAFT);
  const [query, setQuery] = useState("");
  const [searched, setSearched] = useState("");
  const [results, setResults] = useState<PickedItem[] | null>(null);
  const [truncated, setTruncated] = useState(false);
  const [notice, setNotice] = useState("");
  // المالك 15 ديسمبر 2026: «مورد خلال آخر [90] يوم» تحت خانة البحث؛ عند تفعيله تظهر فقط الأصناف الموردة خلال الفترة.
  const [recentOnly, setRecentOnly] = useState(false);
  const [recentDays, setRecentDays] = useState("90");
  const resultsPaging = usePaging(results ?? EMPTY, searched);
  const pickedPaging = usePaging(editing.items, editing.id ?? "");
  const listPaging = usePaging(list);
  const chosen = useMemo(() => new Set(editing.items.map((item) => item.itemId)), [editing.items]);

  function apply(value: { customInventories: CustomInventory[]; branches: { branchId: string; branchName: string; current: boolean }[] }) {
    setList(distinctBy(value.customInventories, (entry) => entry.name));
    setBranches(distinctBy(value.branches, (branch) => branch.branchName));
  }

  useEffect(() => {
    void run("جاري التحميل...", () => client.customInventories()).then((value) => { if (value) apply(value); });
  }, [client, run]);

  // «رجوع» في الهيدر يرجع خطوة داخل المعالج أولاً.
  useEffect(() => {
    if (!onRegisterBack) return;
    onRegisterBack(() => {
      if (step === "items") { setStep("branches"); return true; }
      if (step === "name") { setStep("items"); return true; }
      if (step === "list") { setStep("branches"); return true; }
      return false;
    });
    return () => onRegisterBack(null);
  }, [onRegisterBack, step]);

  function restart() {
    setEditing(EMPTY_DRAFT);
    setResults(null);
    setQuery("");
    setSearched("");
    setStep("branches");
  }

  async function search(event?: FormEvent, recent: { only: boolean; days: string } = { only: recentOnly, days: recentDays }) {
    event?.preventDefault();
    const text = normalizeDigits(query.trim());
    if (!text) { onMessage("اكتب اسم أو رقم الصنف أو اسم التاجر."); return; }
    const days = Number(normalizeDigits(recent.days.trim()));
    if (recent.only && !(Number.isInteger(days) && days > 0)) { onMessage("اكتب عدد الأيام (رقم أكبر من صفر)."); return; }
    // المالك 15 ديسمبر 2026: نفس الخانة تبحث باسم التاجر أيضاً (كل صنف ورّده، مرة واحدة).
    const value = await run("جاري البحث...", () => client.searchItems(text, true, recent.only ? days : undefined));
    if (!value) return;
    setSearched(text);
    setResults(distinctBy(value.items, (item) => item.itemNumber));
    setTruncated(value.truncated);
  }

  function toggle(item: PickedItem) {
    setEditing((current) => ({
      ...current,
      items: current.items.some((entry) => entry.itemId === item.itemId)
        ? current.items.filter((entry) => entry.itemId !== item.itemId)
        : [...current.items, item],
    }));
  }

  /** «تحديد الكل» و«إلغاء تحديد الكل» على كل نتائج البحث الحالية (كل الصفحات). */
  function selectAll(selected: boolean) {
    const found = results ?? [];
    setEditing((current) => {
      if (!selected) {
        const drop = new Set(found.map((item) => item.itemId));
        return { ...current, items: current.items.filter((entry) => !drop.has(entry.itemId)) };
      }
      const have = new Set(current.items.map((entry) => entry.itemId));
      return { ...current, items: [...current.items, ...found.filter((item) => !have.has(item.itemId))] };
    });
  }

  function toggleBranch(branchId: string) {
    setEditing((current) => ({
      ...current,
      branchIds: current.branchIds.includes(branchId) ? current.branchIds.filter((id) => id !== branchId) : [...current.branchIds, branchId],
    }));
  }

  function save() {
    if (!editing.name.trim()) { onMessage("يرجى إدخال اسم الجرد."); return; }
    if (editing.branchIds.length === 0) { onMessage("يرجى اختيار فرع واحد على الأقل."); return; }
    if (editing.items.length === 0) { onMessage("يرجى تحديد صنف واحد على الأقل."); return; }
    const draft: DefineDraft = {
      id: editing.id,
      name: editing.name.trim(),
      isActive: editing.isActive,
      branchIds: [...editing.branchIds],
      items: [...editing.items],
    };
    onMessage("");
    setNotice(`يُثبَّت «${draft.name}» الآن. يمكنك مغادرة هذه الشاشة.`);
    restart();
    void client.saveCustomInventory({
      customInventoryId: draft.id,
      name: draft.name,
      isActive: draft.isActive,
      branchIds: draft.branchIds,
      itemCodes: draft.items.map((item) => item.itemNumber),
    }).then((value) => {
      apply(value);
      setNotice(`تم تثبيت «${draft.name}». يظهر في «الجرد ← جرد يدوي ← الجرد المخصص» للفروع المختارة.`);
    }).catch((error: Error) => {
      setEditing(draft);
      setStep("name");
      setNotice("");
      onMessage(error.message);
    });
  }

  async function setActive(entry: CustomInventory, active: boolean) {
    const value = await run(active ? "جاري التفعيل..." : "جاري التوقيف...", () => client.setCustomInventoryActive(entry.customInventoryId, active));
    if (!value) return;
    apply(value);
    if (editing.id === entry.customInventoryId) setEditing((current) => ({ ...current, isActive: active }));
    setNotice(active ? `تم تفعيل «${entry.name}».` : `تم توقيف «${entry.name}». يختفي من «الجرد» في الفروع خلال دقيقة.`);
  }

  function remove(entry: CustomInventory) {
    onConfirm({
      title: "حذف الجرد المخصص",
      message: entry.used
        ? `«${entry.name}» استُعمل في جرد سابق، فسيُوقف ويختفي من القائمة وتبقى تقارير جلساته. هل تريد المتابعة؟`
        : `سيُحذف «${entry.name}» نهائياً. هل تريد المتابعة؟`,
      accept: "حذف",
      onAccept: () => {
        void run("جاري الحذف...", () => client.deleteCustomInventory(entry.customInventoryId)).then((value) => {
          if (!value) return;
          apply(value.view);
          if (editing.id === entry.customInventoryId) setEditing(EMPTY_DRAFT);
          setNotice(value.stopped ? `أُوقف «${entry.name}» وأُخفي، وبقيت تقارير جلساته.` : `حُذف «${entry.name}».`);
        });
      },
    });
  }

  const allFound = (results ?? []).length > 0 && (results ?? []).every((item) => chosen.has(item.itemId));

  return (
    <div className="inventory-report">
      {notice ? <p className="inventory-notice" role="status">{notice}</p> : null}

      {step === "branches" ? (
        <section className="inventory-section" aria-label="اختيار الفروع">
          <strong>{editing.id ? `تعديل «${editing.name}» · اختيار الفروع` : "اختيار الفروع"}</strong>
          <BranchCardPicker
            branches={branches.map((branch) => ({ ...branch, note: branch.current ? "فرع هذا الجهاز" : undefined }))}
            selected={editing.branchIds}
            onToggle={toggleBranch}
            onAll={(all) => setEditing((current) => ({ ...current, branchIds: all ? branches.map((branch) => branch.branchId) : [] }))}
          />
          <button
            type="button"
            className="primary-button"
            disabled={editing.branchIds.length === 0}
            onClick={() => { setNotice(""); setStep("items"); }}
          >التالي</button>
          <button type="button" className="link-button" onClick={() => { setNotice(""); setStep("list"); }}>الجرود المحددة ({list.length})</button>
        </section>
      ) : null}

      {step === "items" ? (
        <section className="inventory-section inventory-define-items" aria-label="اختيار الأصناف">
          <strong>اختيار الأصناف</strong>
          {/* المالك 27 نوفمبر: البحث وأزراره شريط في الأعلى، والقائمة بعرض الشاشة تحته، و«تثبيت» شريط ثابت في الأسفل. */}
          <div className="inventory-define-toolbar">
            {/* المالك 4 ديسمبر: لا زر «مسح»؛ × داخل الخانة كما في الجرد، و«بحث» تحتها بعرض كامل على الموبايل. */}
            <form className="inventory-search define-search" onSubmit={(event) => void search(event)}>
              <span className="inv-phone-search-field">
                <input value={query} onChange={(event) => setQuery(event.target.value)} placeholder="اكتب اسم أو رقم الصنف أو اسم التاجر" aria-label="اكتب اسم أو رقم الصنف أو اسم التاجر" />
                {query ? <button type="button" aria-label="مسح البحث" onClick={() => { setQuery(""); setResults(null); setSearched(""); }}>×</button> : null}
                <ScanButton onScan={setQuery} then="submit" />
              </span>
              <button type="submit" className="primary-button">بحث</button>
            </form>
            <div className="inventory-define-recent">
              <label>
                <input
                  type="checkbox"
                  checked={recentOnly}
                  onChange={(event) => {
                    const only = event.target.checked;
                    setRecentOnly(only);
                    if (searched) void search(undefined, { only, days: recentDays });
                  }}
                />
                مورد خلال آخر
              </label>
              <input
                className="inventory-define-days"
                inputMode="numeric"
                value={recentDays}
                onChange={(event) => setRecentDays(event.target.value)}
                aria-label="عدد أيام التوريد"
              />
              <span>يوم</span>
            </div>
            <div className="inventory-row-actions">
              <button type="button" className="ghost-button" disabled={!results?.length || allFound} onClick={() => selectAll(true)}>تحديد الكل</button>
              <button type="button" className="ghost-button" disabled={!results?.length} onClick={() => selectAll(false)}>إلغاء تحديد الكل</button>
            </div>
          </div>
          {results ? (
            <div className="inventory-list" aria-label="نتائج البحث">
              {results.length === 0 ? <p className="inventory-hint">لا توجد أصناف مطابقة لـ «{searched}».</p> : null}
              {truncated ? <small className="inventory-hint">تظهر أول {results.length} نتيجة. ضيّق البحث لرؤية المزيد.</small> : null}
              {resultsPaging.visible.map((item) => {
                const picked = chosen.has(item.itemId);
                return (
                  <label key={item.itemId} className={picked ? "inventory-select-row is-selected" : "inventory-select-row"}>
                    <input type="checkbox" checked={picked} onChange={() => toggle(item)} aria-label={`تحديد ${item.itemNumber}`} />
                    <span className="inventory-number">{item.itemNumber}</span>
                    <span>{item.itemName || "صنف بدون اسم"}</span>
                  </label>
                );
              })}
              <Pager {...resultsPaging} />
            </div>
          ) : <p className="inventory-hint">ابحث باسم الصنف أو رقمه أو باسم التاجر، ثم حدّد الأصناف.</p>}
          <div className="inventory-define-footer">
            <span className="inventory-hint" role="status">تم تحديد {editing.items.length} صنفاً</span>
            {editing.items.length > 0 ? (
              <details className="inventory-picked">
                <summary>الأصناف المحددة ({editing.items.length})</summary>
                <div className="inventory-list" aria-label="أصناف الجرد">
                  {pickedPaging.visible.map((item) => (
                    <div key={item.itemId} className="inventory-select-row is-selected">
                      <span className="inventory-number">{item.itemNumber}</span>
                      <span>{item.itemName || "صنف بدون اسم"}</span>
                      <button type="button" className="ghost-button" aria-label={`إزالة ${item.itemNumber}`} onClick={() => toggle(item)}>إزالة</button>
                    </div>
                  ))}
                  <Pager {...pickedPaging} />
                </div>
              </details>
            ) : null}
            <button
              type="button"
              className="primary-button"
              disabled={editing.items.length === 0}
              onClick={() => { setNotice(""); setStep("name"); }}
            >تثبيت</button>
          </div>
        </section>
      ) : null}

      {step === "name" ? (
        <section className="inventory-section" aria-label="تثبيت الجرد">
          <strong>تثبيت الجرد</strong>
          <label>
            اسم الجرد
            <input
              value={editing.name}
              onChange={(event) => setEditing({ ...editing, name: event.target.value })}
              placeholder="مثال: نكهات Lume"
              aria-label="اسم الجرد"
              autoFocus
            />
          </label>
          <p className="inventory-hint">{editing.branchIds.length} فرع · {editing.items.length} صنف</p>
          <div className="inventory-row-actions">
            <button type="button" className="primary-button" onClick={() => void save()}>تثبيت الجرد</button>
            <button type="button" className="ghost-button" onClick={() => setStep("items")}>رجوع</button>
          </div>
        </section>
      ) : null}

      {step === "list" ? (
        <section className="inventory-section" aria-label="الجرود المحددة">
          <strong>الجرود المحددة</strong>
          <table className="inventory-table" aria-label="الجرود المخصصة">
            <thead><tr><th>الاسم</th><th>الأصناف</th><th>الفروع</th><th>الحالة</th><th>يزول بعد</th><th>إجراءات</th></tr></thead>
            <tbody>
              {list.length === 0 ? <tr><td colSpan={6}>لا يوجد جرد مخصص بعد.</td></tr> : null}
              {listPaging.visible.map((entry) => (
                <tr key={entry.customInventoryId} className={editing.id === entry.customInventoryId ? "is-selected" : undefined}>
                  <td>
                    <button
                      type="button"
                      className="ghost-button"
                      onClick={() => {
                        setEditing({ id: entry.customInventoryId, name: entry.name, isActive: entry.isActive, branchIds: entry.branchIds, items: entry.items });
                        setResults(null);
                        setNotice("");
                        setStep("branches");
                      }}
                    >
                      {entry.name}
                    </button>
                  </td>
                  <td>{entry.items.length}</td>
                  <td>{entry.branchNames.join("، ")}</td>
                  <td>{entry.isActive ? "نشط" : <span className="inventory-badge">موقوف</span>}</td>
                  <td>{daysLeftLabel(entry.daysLeft)}</td>
                  <td>
                    <div className="inventory-row-actions">
                      <button type="button" className="ghost-button" onClick={() => void setActive(entry, !entry.isActive)}>{entry.isActive ? "توقيف" : "تفعيل"}</button>
                      <button type="button" className="ghost-button" onClick={() => remove(entry)}>حذف</button>
                    </div>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
          <Pager {...listPaging} label="جرد" />
          <p className="inventory-hint">كل جرد محدد يزول تلقائياً بعد 20 يوماً من إنشائه؛ المستعمل يُوقف ويختفي وتبقى تقارير جلساته.</p>
          <button type="button" className="primary-button" onClick={restart}>جرد مخصص جديد</button>
        </section>
      ) : null}
    </div>
  );
}

// ======================================================================
// التدقيق (طلبات تأكيد الاستلام)
// ======================================================================

const AUDIT_TYPE_LABELS: Record<string, string> = { Purchase: "مسؤول الشراء", Warehouse: "المخزن", Balance: "موازنة" };

type AuditStep = "date" | "employee" | "branch" | "recipient" | "items" | "requests";

/**
 * «التدقيق» كما في النظام القديم (قرار المالك): تدقيق على معالجة النواقص.
 * التاريخ ← الموظف الذي تتم مراجعة معالجته ← الفرع ← المستلم ← الأصناف المنجزة (من 1 إلى 10، وصنف على الأقل من كل نوع متاح)
 * ← «إنشاء طلب التدقيق والمتابعة». المستلم يجيب «هل استلمت هذا الصنف؟» بنعم أو لا من «تقرير الكفاءة».
 */
export function AuditRequestsPanel({ client, onMessage, onBusy, onConfirm, onRegisterBack }: PanelProps & { onRegisterBack?: (handler: BackHandler | null) => void }) {
  const run = useAction(onMessage, onBusy);
  const [step, setStep] = useState<AuditStep>("date");
  const [date, setDate] = useState(() => hebronToday());
  const [employees, setEmployees] = useState<{ name: string; items: AuditCandidate[] }[] | null>(null);
  const [employee, setEmployee] = useState("");
  const [branches, setBranches] = useState<{ branchId: string; branchName: string }[]>([]);
  const [branchId, setBranchId] = useState("");
  const [users, setUsers] = useState<UserOption[]>([]);
  const [recipient, setRecipient] = useState("");
  const [picked, setPicked] = useState<string[]>([]);
  const [created, setCreated] = useState<{ requestId: string; employee: string; branch: string; recipient: string; items: AuditCandidate[] } | null>(null);
  // المالك 4 ديسمبر: بحث عن موظف في قوائم الموظفين الطويلة.
  const [nameQuery, setNameQuery] = useState("");
  const [requests, setRequests] = useState<AuditRequest[]>([]);
  const [from, setFrom] = useState("");
  const [to, setTo] = useState("");
  const requestsPaging = usePaging(requests, `${from}|${to}`);
  // نفس الصنف ونفس نوع المعالجة يظهر مرة واحدة (كان 0559 يتكرر).
  const candidates = useMemo(
    () => distinctBy(employees?.find((entry) => entry.name === employee)?.items ?? [], (item) => `${item.taskType}|${item.itemId}`),
    [employees, employee],
  );
  useEffect(() => { setNameQuery(""); }, [step]);
  const types = useMemo(() => [...new Set(candidates.map((item) => item.taskType))], [candidates]);

  useEffect(() => {
    if (!onRegisterBack) return;
    const previous: Partial<Record<AuditStep, AuditStep>> = { employee: "date", branch: "employee", recipient: "branch", items: "recipient", requests: "date" };
    onRegisterBack(() => {
      const back = previous[step];
      if (!back) return false;
      setStep(back);
      return true;
    });
    return () => onRegisterBack(null);
  }, [onRegisterBack, step]);

  const loadRequests = useCallback(async () => {
    const value = await run("جاري التحميل...", () => client.audits(from, to));
    if (value) setRequests(value.requests);
  }, [client, run, from, to]);

  useEffect(() => {
    void run("جاري التحميل...", () => client.auditOptions("")).then((value) => { if (value) setBranches(distinctBy(value.branches, (branch) => branch.branchName)); });
  }, [client, run]);

  async function loadEmployees() {
    if (!date) { onMessage("يرجى اختيار التاريخ."); return; }
    const value = await run("جاري تحميل المعالجات...", () => client.auditCandidates(date));
    if (!value) return;
    setEmployees(distinctBy(value.employees, (entry) => entry.name));
    setEmployee("");
    setCreated(null);
    setStep("employee");
  }

  async function chooseBranch(id: string) {
    setBranchId(id);
    setRecipient("");
    const value = await run("جاري تحميل الموظفين...", () => client.auditOptions(id));
    if (!value) return;
    setUsers(distinctBy(value.users, (user) => user.displayName));
    setStep("recipient");
  }

  function toggle(taskId: string) {
    setPicked((current) => {
      if (current.includes(taskId)) return current.filter((id) => id !== taskId);
      if (current.length >= 10) { onMessage("لا يمكن اختيار أكثر من 10 أصناف."); return current; }
      return [...current, taskId];
    });
  }

  async function create() {
    const chosen = candidates.filter((item) => picked.includes(item.taskId));
    if (chosen.length === 0) { onMessage("يرجى اختيار صنف واحد على الأقل."); return; }
    if (types.some((type) => !chosen.some((item) => item.taskType === type))) {
      onMessage("يجب اختيار صنف واحد على الأقل من كل نوع معالجة متاح.");
      return;
    }
    const value = await run("جاري الإنشاء...", () => client.createTaskAudit({
      processedDate: date, processedByName: employee, branchId, recipientUserId: recipient, taskIds: chosen.map((item) => item.taskId),
    }));
    if (!value) return;
    setCreated({
      requestId: value.requestId,
      employee,
      branch: branches.find((branch) => branch.branchId === branchId)?.branchName ?? "",
      recipient: users.find((user) => user.userId === recipient)?.displayName ?? "",
      items: chosen,
    });
    setPicked([]);
    setStep("date");
  }

  return (
    <div className="inventory-report">
      {step === "date" ? (
        <section className="inventory-section" aria-label="تدقيق معالجة النواقص">
          <strong>تدقيق معالجة النواقص</strong>
          {created ? (
            // المالك 4 ديسمبر: سطر مختصر بدل كل التفاصيل.
            <div className="inventory-notice audit-created" role="status">
              <strong>تم إنشاء طلب التدقيق.</strong>
              <span>{created.recipient} · {created.items.length} صنف</span>
              <a className="shortage-action-accept whatsapp-share" href={auditWhatsAppLink(created)} target="_blank" rel="noreferrer">مشاركة واتساب</a>
            </div>
          ) : null}
          <label>التاريخ<DateInput value={date} onChange={(event) => setDate(event.target.value)} aria-label="التاريخ" /></label>
          <button type="button" className="primary-button" onClick={() => void loadEmployees()}>متابعة</button>
          <button type="button" className="link-button" onClick={() => { setStep("requests"); void loadRequests(); }}>طلبات التدقيق</button>
        </section>
      ) : null}

      {step === "employee" ? (
        <div className="inventory-menu" aria-label="الموظف">
          <p className="inventory-hint">الموظف الذي تتم مراجعة معالجته · {formatDate(date)}</p>
          {employees?.length === 0 ? <p className="inventory-hint">لا توجد أصناف منجزة قابلة للتدقيق في هذا اليوم.</p> : null}
          {(employees?.length ?? 0) > 6 ? <NameSearch value={nameQuery} onChange={setNameQuery} /> : null}
          {(employees ?? []).filter((entry) => nameMatches(entry.name, nameQuery)).map((entry) => (
            <button
              key={entry.name}
              type="button"
              className={employee === entry.name ? "inventory-card is-selected" : "inventory-card"}
              onClick={() => { setEmployee(entry.name); setPicked([]); setStep("branch"); }}
            >
              <strong>{entry.name}</strong>
              <small>{entry.items.length} صنف</small>
            </button>
          ))}
        </div>
      ) : null}

      {step === "branch" ? (
        <div className="inventory-menu" aria-label="الفرع">
          <p className="inventory-hint">الفرع المستلم</p>
          {branches.map((branch) => (
            <button
              key={branch.branchId}
              type="button"
              className={branchId === branch.branchId ? "inventory-card is-selected" : "inventory-card"}
              onClick={() => void chooseBranch(branch.branchId)}
            >
              <strong>{branch.branchName}</strong>
            </button>
          ))}
        </div>
      ) : null}

      {step === "recipient" ? (
        <div className="inventory-menu" aria-label="المستلم">
          <p className="inventory-hint">المستلم</p>
          {users.length === 0 ? <p className="inventory-hint">لا يوجد موظف لهذا الفرع.</p> : null}
          {users.length > 6 ? <NameSearch value={nameQuery} onChange={setNameQuery} /> : null}
          {users.filter((user) => nameMatches(user.displayName, nameQuery)).map((user) => (
            <button
              key={user.userId}
              type="button"
              className={recipient === user.userId ? "inventory-card is-selected" : "inventory-card"}
              onClick={() => { setRecipient(user.userId); setStep("items"); }}
            >
              <strong>{user.displayName}</strong>
            </button>
          ))}
        </div>
      ) : null}

      {step === "items" ? (
        <section className="inventory-section audit-items" aria-label="الأصناف">
          <strong>الأصناف</strong>
          <small className="inventory-hint">من صنف إلى 10 أصناف، وصنف واحد على الأقل من كل نوع معالجة متاح. تم اختيار {picked.length}.</small>
          {types.map((type) => (
            <div key={type} className="inventory-checklist">
              <strong>{AUDIT_TYPE_LABELS[type] ?? type}</strong>
              {candidates.filter((item) => item.taskType === type).map((item) => {
                const selected = picked.includes(item.taskId);
                return (
                  <label key={item.taskId} className={selected ? "inventory-select-row audit-item is-selected" : "inventory-select-row audit-item"}>
                    <input type="checkbox" checked={selected} onChange={() => toggle(item.taskId)} aria-label={`تحديد ${item.itemNumber}`} />
                    <span className="audit-item-text">
                      <span className="inventory-number">{item.itemNumber}</span>
                      <span>{item.itemName || "صنف بدون اسم"}</span>
                    </span>
                    <small className="audit-item-qty">{item.quantity !== null ? formatQuantity(item.quantity) : ""}</small>
                  </label>
                );
              })}
            </div>
          ))}
          {/* المالك 4 ديسمبر: الزر عائم أسفل الشاشة بعرض كامل، والقائمة تأخذ باقي الطول. */}
          <div className="audit-items-footer">
            <button type="button" className="shortage-action-accept" onClick={() => void create()}>إنشاء طلب التدقيق والمتابعة</button>
          </div>
        </section>
      ) : null}

      {step === "requests" ? (
        <>
          <DateRange from={from} to={to} onChange={(nextFrom, nextTo) => { setFrom(nextFrom); setTo(nextTo); }} onSubmit={() => void loadRequests()} />
          <div className="inventory-list">
            {requests.length === 0 ? <p className="inventory-hint">لا توجد طلبات تدقيق في هذه الفترة.</p> : null}
            {requestsPaging.visible.map((request) => (
              <AuditRequestView
                key={request.requestId}
                request={request}
                onCancel={request.status === "Pending" ? () => onConfirm({
                  title: "إلغاء طلب التدقيق",
                  message: "سيُلغى الطلب ولن يظهر للموظف. هل تريد المتابعة؟",
                  accept: "إلغاء الطلب",
                  onAccept: () => { void run("جاري الإلغاء...", () => client.cancelAudit(request.requestId)).then(() => loadRequests()); },
                }) : undefined}
              />
            ))}
            <Pager {...requestsPaging} label="طلب" />
          </div>
        </>
      ) : null}
    </div>
  );
}

function auditStatusLabel(request: AuditRequest): string {
  if (request.status === "Answered") return `تم الرد · ${request.score ?? 0} من 10`;
  if (request.status === "Cancelled") return "ملغى";
  return request.expired ? "انتهت صلاحيته" : "بانتظار الرد";
}

function AuditRequestView({ request, onCancel }: { request: AuditRequest; onCancel?: () => void }) {
  return (
    // المالك 4 ديسمبر: بطاقة مختصرة بالتفاصيل المهمة؛ الأصناف تُفتح عند الطلب فقط.
    <article className={request.status === "Answered" && (request.score ?? 0) < 10 ? "inventory-row audit-request is-mismatch" : "inventory-row audit-request"}>
      <div className="inventory-row-name">
        <strong>{request.recipientName ?? "—"} · {request.branchName ?? "—"}</strong>
        <small>
          {request.processedByName ? `مراجعة: ${request.processedByName} · ` : ""}{formatDate(request.processedDate ?? request.createdAt)} · {request.items.length} صنف
        </small>
        <details className="audit-request-items">
          <summary>الأصناف</summary>
        <ul className="inventory-history">
          {request.items.map((item) => (
            <li key={item.requestItemId}>
              {item.taskType ? `${AUDIT_TYPE_LABELS[item.taskType] ?? item.taskType}: ` : ""}{item.itemNumber} {item.itemName ?? ""}
              {item.received === true ? " · تم الاستلام" : item.received === false ? " · لم يتم الاستلام" : ""}
              {item.received == null && item.receivedQuantity !== null
                ? ` · المتوقع ${formatQuantity(item.expectedQuantity)} · المستلم ${formatQuantity(item.receivedQuantity)}`
                : ""}
            </li>
          ))}
        </ul>
        </details>
      </div>
      <div className="inventory-counted">
        <span className="inventory-badge">{auditStatusLabel(request)}</span>
        {onCancel ? <button type="button" className="ghost-button" onClick={onCancel}>إلغاء</button> : null}
      </div>
    </article>
  );
}

// ======================================================================
// تقرير الكفاءة (والرد على طلبات التدقيق)
// ======================================================================

export function EfficiencyPanel({ client, onMessage, onBusy, onConfirm }: PanelProps) {
  const run = useAction(onMessage, onBusy);
  const [pending, setPending] = useState<AuditRequest[]>([]);
  /** كما في النظام القديم: «هل استلمت هذا الصنف؟» نعم/لا لكل صنف. */
  const [answers, setAnswers] = useState<Record<string, boolean>>({});
  const [rows, setRows] = useState<EfficiencyRow[]>([]);
  const [ownOnly, setOwnOnly] = useState(true);
  const [from, setFrom] = useState("");
  const [to, setTo] = useState("");
  const rowsPaging = usePaging(rows, `${from}|${to}`);

  const load = useCallback(async () => {
    const mine = await run("جاري التحميل...", () => client.myAudits(from, to));
    if (mine) setPending(mine.requests.filter((request) => request.status === "Pending" && !request.expired));
    const report = await run("جاري التحميل...", () => client.efficiency(from, to));
    if (report) {
      setRows(report.employees);
      setOwnOnly(report.ownOnly);
      if (!from) setFrom(report.from);
      if (!to) setTo(report.to);
    }
  }, [client, run, from, to]);

  useEffect(() => { void load(); }, []); // eslint-disable-line react-hooks/exhaustive-deps

  function answer(request: AuditRequest) {
    const unanswered = request.items.filter((item) => answers[item.requestItemId] === undefined).length;
    if (unanswered > 0) { onMessage(`أجب عن كل الأصناف بنعم أو لا (بقي ${unanswered}).`); return; }
    onConfirm({
      title: "تثبيت وإرسال الرد",
      message: "هل أنت متأكد من إرسال الإجابات؟ بعد التثبيت لن تتمكن من تعديلها.",
      accept: "تثبيت وإرسال الرد",
      onAccept: () => {
        const items = request.items.map((item) => ({ requestItemId: item.requestItemId, received: answers[item.requestItemId] }));
        void run("جاري الإرسال...", () => client.answerAuditYesNo(request.requestId, items)).then(async (value) => {
          if (!value) return;
          await load();
          onMessage("تم إرسال ردك بنجاح.");
        });
      },
    });
  }

  return (
    <div className="inventory-report">
      {pending.length > 0 ? (
        <section className="inventory-section" aria-label="طلبات بانتظار ردك">
          <strong>طلبات تأكيد استلام بانتظار ردك</strong>
          {pending.map((request) => (
            <div key={request.requestId} className="inventory-audit-start">
              <span>{request.createdByName ?? "—"} · {formatDateTime(request.createdAt)}{request.note ? ` · ${request.note}` : ""}</span>
              <small className="inventory-hint">
                تمت الإجابة عن {request.items.filter((item) => answers[item.requestItemId] !== undefined).length} من {request.items.length}
              </small>
              {request.items.map((item) => (
                <div key={item.requestItemId} className="inventory-yes-no" role="group" aria-label={`هل استلمت ${item.itemNumber}؟`}>
                  <span>{item.itemNumber} {item.itemName ?? ""} · هل استلمت هذا الصنف؟</span>
                  <button
                    type="button"
                    className={answers[item.requestItemId] === true ? "ghost-button is-selected" : "ghost-button"}
                    aria-pressed={answers[item.requestItemId] === true}
                    onClick={() => setAnswers((current) => ({ ...current, [item.requestItemId]: true }))}
                  >نعم، استلمته</button>
                  <button
                    type="button"
                    className={answers[item.requestItemId] === false ? "ghost-button is-selected" : "ghost-button"}
                    aria-pressed={answers[item.requestItemId] === false}
                    onClick={() => setAnswers((current) => ({ ...current, [item.requestItemId]: false }))}
                  >لا، لم أستلمه</button>
                </div>
              ))}
              <button type="button" className="primary-button" onClick={() => answer(request)}>تثبيت وإرسال الرد</button>
            </div>
          ))}
        </section>
      ) : null}

      <DateRange from={from} to={to} onChange={(nextFrom, nextTo) => { setFrom(nextFrom); setTo(nextTo); }} onSubmit={() => void load()} />
      {ownOnly ? <p className="inventory-hint">تعرض الشاشة تقاريرك فقط.</p> : null}
      <table className="inventory-table">
        <thead><tr><th>الموظف</th><th>الطلبات</th><th>تم الرد</th><th>بانتظار الرد</th><th>الدرجة من 10</th></tr></thead>
        <tbody>
          {rows.length === 0 ? <tr><td colSpan={5}>لا توجد طلبات تدقيق في هذه الفترة.</td></tr> : null}
          {rowsPaging.visible.map((row) => (
            <tr key={row.userId}>
              <td>{row.userName ?? "—"}</td>
              <td>{row.requests}</td>
              <td>{row.answered}</td>
              <td>{row.pending}</td>
              <td>{row.averageScore === null ? "—" : formatQuantity(row.averageScore)}</td>
            </tr>
          ))}
        </tbody>
      </table>
      <Pager {...rowsPaging} label="موظف" />
    </div>
  );
}

// ======================================================================
// تقرير معالجة النواقص
// ======================================================================

export function ShortageReportPanel({ client, onMessage, onBusy }: PanelProps) {
  const run = useAction(onMessage, onBusy);
  const [report, setReport] = useState<ProcessingReport | null>(null);
  const [from, setFrom] = useState("");
  const [to, setTo] = useState("");
  const runsPaging = usePaging(report?.runs ?? EMPTY, `${from}|${to}`);
  const overduePaging = usePaging(report?.overduePurchases ?? EMPTY, `${from}|${to}`);

  const load = useCallback(async () => {
    const value = await run("جاري التحميل...", () => client.report(from, to));
    if (!value) return;
    setReport(value);
    if (!from) setFrom(value.from);
    if (!to) setTo(value.to);
  }, [client, run, from, to]);

  useEffect(() => { void load(); }, []); // eslint-disable-line react-hooks/exhaustive-deps

  return (
    <div className="inventory-report">
      <DateRange from={from} to={to} onChange={(nextFrom, nextTo) => { setFrom(nextFrom); setTo(nextTo); }} onSubmit={() => void load()} />
      <section className="inventory-section" aria-label="المعالجات">
        <strong>المعالجات</strong>
        <table className="inventory-table">
          <thead><tr><th>النوع</th><th>الفروع</th><th>المعالج</th><th>الحالة</th><th>الأصناف</th><th>المهام</th><th>التاريخ</th></tr></thead>
          <tbody>
            {(report?.runs ?? []).length === 0 ? <tr><td colSpan={7}>لا توجد معالجات في هذه الفترة.</td></tr> : null}
            {runsPaging.visible.map((entry) => (
              <tr key={entry.runId}>
                <td>{entry.shortageTypeLabel} ({entry.supplyDays} يوم)</td>
                <td>{entry.branches ?? "—"}</td>
                <td>{entry.createdByName ?? "—"}</td>
                <td>{entry.status === "Completed" ? "مثبتة" : "مسودة"}</td>
                <td>{entry.processedCount} من {entry.itemCount}</td>
                <td>{entry.tasks}</td>
                <td>{formatDateTime(entry.completedAt ?? entry.createdAt)}</td>
              </tr>
            ))}
          </tbody>
        </table>
        <Pager {...runsPaging} label="معالجة" />
      </section>
      <section className="inventory-section" aria-label="مسؤول الشراء المتأخر">
        <strong>مسؤول الشراء المتأخر (أكثر من {report?.overdueDays ?? 3} أيام)</strong>
        <table className="inventory-table">
          <thead><tr><th>الصنف</th><th>الكمية</th><th>منذ</th><th>التاجر</th></tr></thead>
          <tbody>
            {(report?.overduePurchases ?? []).length === 0 ? <tr><td colSpan={4}>لا يوجد شراء متأخر.</td></tr> : null}
            {overduePaging.visible.map((entry, index) => (
              <tr key={`${entry.itemNumber}-${index}`}>
                <td>{entry.itemNumber} {entry.itemName ?? ""}</td>
                <td>{formatQuantity(entry.quantity)}</td>
                <td>{formatDateTime(entry.assignedAt)} · {entry.assignedByName ?? "—"}</td>
                <td>{entry.supplierName ?? "—"}</td>
              </tr>
            ))}
          </tbody>
        </table>
        <Pager {...overduePaging} />
      </section>
    </div>
  );
}
