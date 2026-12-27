import { RefreshCw, Trash2 } from "lucide-react";
import { useEffect, useRef, useState, type KeyboardEvent } from "react";
import { deviceHeaders } from "../api/client";
import { usesDesktopCustomerKeyboard } from "../customers/newCustomerForm";
import type { DeviceSession } from "../types/setup";
import { distinctBy } from "../distinct";
import { FullKeyboard } from "./FullKeyboard";
import { isPhoneUi } from "../centralHost/mobile";
import { FloatingFilters } from "./FloatingFilters";
import { ScreenHeader } from "./ScreenHeader";
import { KeyboardToggle, useFullKeyboardVisible } from "./keyboardVisibility";
import { DateInput } from "./DateInput";
import { formatDateTime, periodText } from "../dateFormat";
import { CARD_LABEL, DEFERRED_LABEL } from "./CashDrawerScreen";
import { ShiftReportDialog, countTypeLabel, isShiftType, printShiftReport } from "./CashShiftReport";

interface ReviewLine {
  countId: string;
  countedAt: string;
  cashier: string;
  branchName: string;
  stationNumber: number;
  stationName: string;
  attempt: number;
  countedAmount: number;
  difference: number;
  status: "Matched" | "Shortage" | "Surplus";
  justification: string | null;
  final: boolean;
  decision: string | null;
  deferredAmount?: number;
  cardAmount?: number;
  countType?: string;
}

interface DetailLine {
  displayName: string;
  unitValue: number;
  quantity: number;
  lineAmount: number;
}

interface CountDetail {
  countId: string;
  countedAt: string;
  cashier: string;
  branchName: string;
  stationNumber: number;
  stationName: string;
  attempt: number;
  countedAmount: number;
  difference: number;
  status: ReviewLine["status"];
  justification: string | null;
  final: boolean;
  decision: string | null;
  decisionNote: string | null;
  supervisorName: string | null;
  decidedAt: string | null;
  lines: DetailLine[];
  deferredAmount?: number;
  cardAmount?: number;
  countType?: string;
}

interface Options {
  branches: { id: string; name: string }[];
  stations: { id: string; branchId: string; stationNumber: number; name: string }[];
  users: { id: string; name: string }[];
}

export function CashDrawerReviewScreen({ session, onBack }: { session: DeviceSession; onBack: () => void }) {
  const [lines, setLines] = useState<ReviewLine[]>([]);
  const [total, setTotal] = useState(0);
  const [shortage, setShortage] = useState(0);
  const [options, setOptions] = useState<Options>({ branches: [], stations: [], users: [] });
  const [page, setPage] = useState(0);
  const [branchId, setBranchId] = useState("");
  const [stationId, setStationId] = useState("");
  const [userId, setUserId] = useState("");
  const [dateFrom, setDateFrom] = useState("");
  const [dateTo, setDateTo] = useState("");
  const [status, setStatus] = useState("");
  const [decision, setDecision] = useState("");
  const [countType, setCountType] = useState("");
  const [attempt, setAttempt] = useState("");
  const [reportId, setReportId] = useState<string | null>(null);
  const [detail, setDetail] = useState<{ count: CountDetail; firstAttempt: CountDetail | null } | null>(null);
  const [note, setNote] = useState("");
  const [message, setMessage] = useState("");
  const desktop = usesDesktopCustomerKeyboard() || (typeof window.matchMedia === "function" && window.matchMedia("(orientation: landscape) and (min-width: 900px)").matches);
  const [keyboardOpen] = useFullKeyboardVisible();
  const [showFirst, setShowFirst] = useState(false);
  const { branches, stations } = reviewChoices(options, branchId);

  async function load(nextPage = page) {
    const params = new URLSearchParams({ skip: String(nextPage * 50), take: "50" });
    if (branchId) params.set("branchId", branchId);
    if (stationId) params.set("stationId", stationId);
    if (userId) params.set("userId", userId);
    if (dateFrom) params.set("dateFrom", dateFrom);
    if (dateTo) params.set("dateTo", dateTo);
    if (status) params.set("status", status);
    if (decision) params.set("decision", decision);
    if (countType) params.set("countType", countType);
    if (attempt) params.set("attempt", attempt);
    const response = await fetch(`/api/cash-drawer/reviews?${params}`, { headers: deviceHeaders(session) });
    if (!response.ok) {
      setMessage("تعذر قراءة عمليات الجرد.");
      return;
    }
    const payload = await response.json() as { total: number; shortageTotal: number; lines: ReviewLine[]; options: Options };
    setLines(payload.lines);
    setTotal(payload.total);
    setShortage(payload.shortageTotal);
    setOptions(payload.options);
    setMessage("");
  }

  useEffect(() => { void load(0); }, [session]);

  function apply() {
    setPage(0);
    void load(0);
  }

  function reset() {
    setBranchId("");
    setStationId("");
    setUserId("");
    setDateFrom("");
    setDateTo("");
    setStatus("");
    setDecision("");
    setCountType("");
    setAttempt("");
    setPage(0);
  }

  const phone = isPhoneUi();
  const filterKey = JSON.stringify([branchId, stationId, userId, dateFrom, dateTo, status, decision, countType, attempt]);
  const loadedKey = useRef(filterKey);
  useEffect(() => {
    // على الموبايل يُطبَّق الفلتر فور تغييره؛ على الحاسوب بزر «تحديث» أو Enter كما هو.
    if (!phone || loadedKey.current === filterKey) return;
    const timer = window.setTimeout(() => { loadedKey.current = filterKey; apply(); }, 350);
    return () => window.clearTimeout(timer);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [filterKey]);

  function move(event: KeyboardEvent<HTMLElement>) {
    if (event.key !== "Enter") return;
    const fields = [...document.querySelectorAll<HTMLElement>("[data-review-field]")].filter((field) => !field.hasAttribute("disabled"));
    const index = fields.indexOf(event.target as HTMLElement);
    if (index < 0) return;
    event.preventDefault();
    if (index === fields.length - 1) apply();
    else fields[index + 1]?.focus();
  }

  async function open(countId: string) {
    const response = await fetch(`/api/cash-drawer/reviews/${countId}`, { headers: deviceHeaders(session) });
    if (!response.ok) return;
    setNote("");
    setShowFirst(false);
    setDetail(await response.json());
  }

  async function decide(code: string) {
    if (!detail || note.trim().length === 0) {
      setMessage("ملاحظة القرار مطلوبة.");
      return;
    }
    const response = await fetch(`/api/cash-drawer/reviews/${detail.count.countId}/decision`, {
      method: "POST",
      headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
      body: JSON.stringify({ decisionCode: code, note }),
    });
    const payload = await response.json().catch(() => null) as { message?: string } | null;
    if (!response.ok) {
      setMessage(payload?.message || "تعذر حفظ القرار.");
      return;
    }
    setMessage("");
    await open(detail.count.countId);
    void load();
  }

  const count = detail?.count;
  const canDecide = count?.attempt === 2 && count.final && count.status !== "Matched" && !count.decision;
  const shown = showFirst && detail?.firstAttempt ? detail.firstAttempt : count;
  function moveDecision() {
    const fields = [...document.querySelectorAll<HTMLElement>("[data-decision-field]")];
    if (fields.length === 0) return;
    const index = fields.indexOf(document.activeElement as HTMLElement);
    fields[index < 0 ? 0 : (index + 1) % fields.length]?.focus();
  }
  return (
    <section className={desktop && keyboardOpen ? "new-customer sales-review has-keyboard" : "new-customer sales-review"} dir="rtl" aria-label="مراجعة الجرد" onKeyDown={move}>
      <ScreenHeader title={detail ? "عرض جرد الموظف" : "مراجعة الجرد"} onBack={detail ? () => setDetail(null) : onBack} />
      {detail && count && shown ? (
        <div className="drawer-view">
          <aside className="drawer-view-side">
            <dl className="drawer-view-info">
              <div><dt>الموظف</dt><dd>{count.cashier}</dd></div>
              <div><dt>الفرع</dt><dd>{count.branchName}</dd></div>
              <div><dt>النقطة</dt><dd>{count.stationNumber} {count.stationName}</dd></div>
              <div><dt>الوقت</dt><dd>{stamp(count.countedAt)}</dd></div>
              <div><dt>نوع الجرد</dt><dd>{countTypeLabel(count.countType)}</dd></div>
            </dl>
            {isShiftType(count.countType) && count.final ? (
              <div className="drawer-view-report" role="group" aria-label="تقرير الشيفت">
                <button type="button" onClick={() => setReportId(count.countId)}>استعراض التقرير</button>
                <button type="button" onClick={() => void printShiftReport(session, count.countId).then((text) => setMessage(text))}>طباعة التقرير</button>
              </div>
            ) : null}
            <div className="drawer-view-totals">
              {detail.firstAttempt ? (
                <button type="button" className={showFirst ? "is-selected" : undefined} aria-pressed={showFirst} onClick={() => setShowFirst(true)}>
                  <span>العد الأول</span><strong>₪ {money(detail.firstAttempt.countedAmount)}</strong>
                </button>
              ) : null}
              <button type="button" className={!showFirst ? "is-selected" : undefined} aria-pressed={!showFirst} onClick={() => setShowFirst(false)}>
                <span>{count.attempt === 2 ? "العد الثاني" : "العد الأول"}</span>
                <strong>₪ {money(count.countedAmount)}</strong>
                <em className={count.status === "Shortage" ? "is-short" : count.status === "Surplus" ? "is-over" : "is-match"}>{diffText(count.status, count.difference)}</em>
              </button>
            </div>
            <p className="drawer-view-reason">{count.justification ? `التبرير: ${count.justification}` : "لا يوجد تبرير"}</p>
            {canDecide ? (
              <div className="drawer-decision" onKeyDown={(event) => {
                if (event.key !== "Enter") return;
                event.preventDefault();
                event.stopPropagation();
                moveDecision();
              }}>
                <label>ملاحظة<textarea data-decision-field value={note} onChange={(event) => setNote(event.target.value)} rows={2} /></label>
                <div className="drawer-decision-actions">
                  <button data-decision-field type="button" onClick={() => void decide(count.status === "Shortage" ? "KeepShortage" : "KeepSurplus")}>{count.status === "Shortage" ? "إبقاء النقص" : "إبقاء الزيادة"}</button>
                  {count.status === "Shortage" ? <button data-decision-field type="button" onClick={() => void decide("Waive")}>إعفاء الموظف</button> : null}
                </div>
              </div>
            ) : count.decision ? (
              <p className="drawer-view-reason">القرار: {decisionText(count.decision)} — {count.supervisorName} — {count.decidedAt ? stamp(count.decidedAt) : ""} — {count.decisionNote}</p>
            ) : null}
            {message ? <p className="form-error">{message}</p> : null}
          </aside>
          <div className="drawer-view-main">
            <div className="drawer-view-tabs" role="tablist" aria-label="فئات العد">
              {detail.firstAttempt ? (
                <button type="button" role="tab" aria-selected={showFirst} className={showFirst ? "is-selected" : undefined} onClick={() => setShowFirst(true)}>فئات العد الأول</button>
              ) : null}
              <button type="button" role="tab" aria-selected={!showFirst} className={!showFirst ? "is-selected" : undefined} onClick={() => setShowFirst(false)}>{count.attempt === 2 ? "فئات العد الثاني" : "فئات العد الأول"}</button>
            </div>
            <div
              className="drawer-view-grid"
              style={{ gridTemplateColumns: "repeat(3, minmax(0, 1fr))", gridTemplateRows: `repeat(${Math.max(1, Math.ceil((shown.lines.length + (shown.deferredAmount ? 1 : 0) + (shown.cardAmount ? 1 : 0)) / 3))}, minmax(0, 1fr))` }}
            >
              {shown.lines.map((line) => (
                <article key={line.displayName + line.unitValue}>
                  <strong>{line.displayName}</strong>
                  <b>{line.quantity}</b>
                  <span>₪ {money(line.lineAmount)}</span>
                </article>
              ))}
              {shown.deferredAmount ? (
                <article className="drawer-deferred">
                  <strong>{DEFERRED_LABEL}</strong>
                  <b>ورقي</b>
                  <span>₪ {money(shown.deferredAmount)}</span>
                </article>
              ) : null}
              {shown.cardAmount ? (
                <article className="drawer-deferred drawer-card">
                  <strong>{CARD_LABEL}</strong>
                  <b>بطاقة</b>
                  <span>₪ {money(shown.cardAmount)}</span>
                </article>
              ) : null}
            </div>
          </div>
        </div>
      ) : (
      <div className="sales-review-body">
        <aside className="sales-review-actions">
          <h3>إجراءات سريعة</h3>
          <button type="button" onClick={() => void load()}><RefreshCw aria-hidden="true" />تحديث</button>
          {phone ? null : <button type="button" className="is-danger" onClick={reset}><Trash2 aria-hidden="true" />إلغاء الفلاتر</button>}
          <article className="is-sales"><div><span>عدد عمليات الجرد</span><strong>{total}</strong></div></article>
          <article className="is-profit"><div><span>مجموع النقص المحسوم</span><strong>₪ {money(shortage)}</strong></div></article>
        </aside>
        <div className="sales-review-main">
          <FloatingFilters
            className="sales-review-filters drawer-filters"
            active={!!(branchId || stationId || userId || dateFrom || dateTo || status || decision || countType || attempt)}
            summary={periodText(dateFrom, dateTo, "")}
            resetKey={filterKey}
            onSubmit={apply}
            lead={<>
              <label>من تاريخ<DateInput data-review-field value={dateFrom} onChange={(event) => setDateFrom(event.target.value)} /></label>
              <label>إلى تاريخ<DateInput data-review-field value={dateTo} onChange={(event) => setDateTo(event.target.value)} /></label>
            </>}
            main={<>
              <label>الموظف<select data-review-field value={userId} onChange={(event) => setUserId(event.target.value)}><option value="">الكل</option>{distinctBy(options.users, (user) => user.name).map((user) => <option key={user.id} value={user.id}>{user.name}</option>)}</select></label>
              <label>الفرع<select data-review-field value={branchId} onChange={(event) => { setBranchId(event.target.value); setStationId(""); }}><option value="">كل الفروع</option>{distinctBy(branches, (branch) => branch.name).map((branch) => <option key={branch.id} value={branch.id}>{branch.name}</option>)}</select></label>
            </>}
          >
            <label>النقطة<select data-review-field value={stationId} onChange={(event) => setStationId(event.target.value)}><option value="">كل النقاط</option>{distinctBy(stations, (station) => `${station.stationNumber} — ${station.name}`).map((station) => <option key={station.id} value={station.id}>{station.stationNumber} — {station.name}</option>)}</select></label>
            <label>الحالة<select data-review-field value={status} onChange={(event) => setStatus(event.target.value)}><option value="">الكل</option><option value="Matched">مطابق</option><option value="Shortage">نقص</option><option value="Surplus">زيادة</option></select></label>
            <label>نوع الجرد<select data-review-field value={countType} onChange={(event) => setCountType(event.target.value)}><option value="">الكل</option><option value="ShiftReceive">استلام شيفت</option><option value="ShiftEnd">إنهاء شيفت</option><option value="Periodic">جرد طبيعي دوري</option></select></label>
            <label>المحاولة<select data-review-field value={attempt} onChange={(event) => setAttempt(event.target.value)}><option value="">الكل</option><option value="1">الأول</option><option value="2">الثاني</option></select></label>
            <label>القرار<select data-review-field value={decision} onChange={(event) => setDecision(event.target.value)}><option value="">الكل</option><option value="None">بلا قرار</option><option value="KeepShortage">إبقاء النقص</option><option value="KeepSurplus">اعتماد الزيادة</option><option value="Waive">إعفاء</option></select></label>
            {phone ? <button type="button" className="is-danger floating-half" onClick={reset}><Trash2 aria-hidden="true" />إلغاء الفلاتر</button> : null}
          </FloatingFilters>
        </div>
        <div className="sales-review-results">
          {message ? <p className="form-error">{message}</p> : null}
          <div className="sales-review-table">
            <table>
              <thead><tr><th>عرض</th><th>النوع</th><th>الوقت</th><th>الموظف</th><th>الفرع</th><th>النقطة</th><th>المحاولة</th><th>المعدود</th><th>منه مؤجل</th><th>منه بطاقات ووصولات</th><th>الفارق</th><th>الحالة</th><th>التبرير</th><th>القرار</th></tr></thead>
              <tbody>
                {lines.length === 0 ? <tr><td colSpan={14}>لا توجد عمليات جرد.</td></tr> : lines.map((line) => (
                  <tr key={line.countId}>
                    <td><button type="button" className="sales-review-view" onClick={() => void open(line.countId)}>عرض</button></td>
                    <td>
                      {countTypeLabel(line.countType)}
                      {isShiftType(line.countType) && line.final ? (
                        <button type="button" className="sales-review-view drawer-row-report" onClick={() => setReportId(line.countId)}>تقرير</button>
                      ) : null}
                    </td>
                    <td>{stamp(line.countedAt)}</td>
                    <td>{line.cashier}</td>
                    <td>{line.branchName}</td>
                    <td>{line.stationNumber}</td>
                    <td>{line.attempt === 1 ? "الأول" : "الثاني"}</td>
                    <td>{money(line.countedAmount)}</td>
                    <td>{line.deferredAmount ? money(line.deferredAmount) : "—"}</td>
                    <td>{line.cardAmount ? money(line.cardAmount) : "—"}</td>
                    <td className={line.status === "Shortage" ? "is-short" : line.status === "Surplus" ? "is-over" : "is-match"}>{diffText(line.status, line.difference)}</td>
                    <td>{statusText(line.status)}</td>
                    <td>{line.justification || "—"}</td>
                    <td>{line.attempt === 2 ? decisionText(line.decision) : "—"}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          <div className="sales-review-pager">
            <span>الصفحة {page + 1} — {total} عملية</span>
            <button type="button" disabled={page <= 0} onClick={() => { setPage(page - 1); void load(page - 1); }}>السابق</button>
            <button type="button" disabled={(page + 1) * 50 >= total} onClick={() => { setPage(page + 1); void load(page + 1); }}>التالي</button>
          </div>
        </div>
      </div>
      )}
      {desktop ? (
        <KeyboardToggle />
      ) : null}
      {desktop && keyboardOpen ? <FullKeyboard onEnter={canDecide ? moveDecision : apply} /> : null}
      {reportId ? <ShiftReportDialog session={session} countId={reportId} onClose={() => setReportId(null)} /> : null}
    </section>
  );
}

function statusText(status: ReviewLine["status"]) {
  if (status === "Matched") return "مطابق";
  if (status === "Shortage") return "نقص";
  return "زيادة";
}

function decisionText(decision: string | null) {
  if (decision === "KeepShortage") return "إبقاء النقص";
  if (decision === "KeepSurplus") return "اعتماد الزيادة";
  if (decision === "Waive") return "إعفاء";
  return "بلا قرار";
}

function diffText(status: ReviewLine["status"], difference: number) {
  if (status === "Matched") return "مطابق";
  const amount = money(Math.abs(difference));
  return status === "Shortage" ? `نقص ${amount}` : `زيادة ${amount}`;
}

export function reviewChoices(options: Options, branchId: string) {
  const branches = distinctBy(options.branches, (branch) => branch.name);
  const selectedName = options.branches.find((branch) => branch.id === branchId)?.name.trim();
  const branchIds = new Set(options.branches.filter((branch) => !branchId || branch.name.trim() === selectedName).map((branch) => branch.id));
  const stations = distinctBy(
    options.stations.filter((station) => branchIds.has(station.branchId)),
    (station) => `${station.stationNumber}|${station.name.trim()}`,
  );
  return { branches, stations };
}

function money(value: number) {
  return Number(value).toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 2 });
}

function stamp(value: string) {
  return formatDateTime(value);
}
