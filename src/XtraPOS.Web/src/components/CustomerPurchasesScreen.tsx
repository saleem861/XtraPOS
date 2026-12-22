import { ChartNoAxesCombined, ChevronLeft, ChevronRight, Cloud, HardDrive, RefreshCw, Search, Star, TrendingDown, TrendingUp, UserRound } from "lucide-react";
import { ScanWrap } from "./ScanButton";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { deviceHeaders } from "../api/client";
import type { CustomerListItem } from "../api/customers";
import {
  createCustomerPurchasesClient,
  DOUBLE_TAP_MS,
  pageCount,
  pageNumbers,
  PURCHASES_PAGE_SIZE,
  starGlyphs,
  trendText,
  type PurchaseFilters,
  type PurchaseLine,
  type PurchasesPage,
} from "../api/customerPurchases";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { CustomerSearchScreen } from "./CustomerSearchScreen";
import { OrderDetailsScreen, type DebtDocument } from "./OrderDetailsScreen";
import { FloatingFilters } from "./FloatingFilters";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import "./employeeCashErrors.css";
import "./customerPurchases.css";
import { DateInput } from "./DateInput";
import { formatDateTime, periodText } from "../dateFormat";

export interface PurchaseCustomerSeed {
  customerId: string;
  customerNumber?: string | null;
  name?: string | null;
}

function money(value: number | null | undefined) {
  return value == null ? "—" : value.toFixed(2);
}

function qty(value: number) {
  return Number.isInteger(value) ? String(value) : String(Number(value.toFixed(3)));
}

function stamp(value: string | null) {
  if (!value) return "—";
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return value;
  return formatDateTime(date);
}

/** الزبون العام لا تُعرض مشترياته (كما في النظام القديم). */
function isGeneralCustomer(number: string | null | undefined) {
  return number === "1" || number === "*";
}

export function CustomerPurchasesScreen({ session, user, initialCustomer, onBack }: {
  session: DeviceSession;
  user: CurrentUser;
  initialCustomer?: PurchaseCustomerSeed | null;
  onBack: () => void;
}) {
  const client = useMemo(() => createCustomerPurchasesClient(session), [session]);
  const [customer, setCustomer] = useState<PurchaseCustomerSeed | null>(
    initialCustomer && !isGeneralCustomer(initialCustomer.customerNumber) ? initialCustomer : null,
  );
  const [searching, setSearching] = useState(!initialCustomer || isGeneralCustomer(initialCustomer.customerNumber));
  const [filters, setFilters] = useState<PurchaseFilters>({ from: "", to: "", item: "" });
  const [page, setPage] = useState<PurchasesPage | null>(null);
  const [lines, setLines] = useState<PurchaseLine[]>([]);
  const [loading, setLoading] = useState(false);
  const [pageNumber, setPageNumber] = useState(1);
  const [error, setError] = useState("");
  const [order, setOrder] = useState<DebtDocument | null>(null);
  const [selected, setSelected] = useState<string | null>(null);
  const request = useRef(0);
  const tableTop = useRef<HTMLDivElement>(null);
  const itemInput = useRef<HTMLInputElement>(null);
  const lastTap = useRef<{ lineId: string; at: number } | null>(null);

  // رقم الصنف جاهز للكتابة فوراً، حتى أثناء تحميل المشتريات.
  useEffect(() => {
    if (customer && !searching) itemInput.current?.focus();
  }, [customer, searching]);

  const load = useCallback(async (target: PurchaseCustomerSeed, next: PurchaseFilters, number = 1) => {
    const id = request.current + 1;
    request.current = id;
    setLoading(true);
    setError("");
    try {
      const result = await client.page(target.customerId, next, (number - 1) * PURCHASES_PAGE_SIZE);
      if (request.current !== id) return;
      // النجوم تأتي مع الصفحة الأولى فقط؛ نبقيها عند التنقل بين الصفحات.
      setPage((current) => (number > 1 && current ? { ...result, stars: current.stars } : result));
      setLines(result.lines);
      setPageNumber(number);
      setSelected(null);
    } catch (caught) {
      if (request.current === id) {
        setPage(null);
        setLines([]);
        setError(caught instanceof Error ? caught.message : "تعذر تحميل مشتريات الزبون.");
      }
    } finally {
      if (request.current === id) setLoading(false);
    }
  }, [client]);

  // التصفية تُطبَّق وحدها بعد لحظة من آخر تغيير.
  useEffect(() => {
    if (!customer) return undefined;
    const timer = window.setTimeout(() => void load(customer, filters), 350);
    return () => window.clearTimeout(timer);
  }, [customer, filters, load]);

  function goToPage(number: number) {
    if (!customer || loading) return;
    void load(customer, filters, number);
    tableTop.current?.scrollIntoView?.({ block: "start", behavior: "smooth" });
  }

  /** النقر مرة يحدد السطر، والنقر مرتين على السطر نفسه يفتح الفاتورة (فأرة أو لمس). */
  function tapLine(line: PurchaseLine) {
    const now = Date.now();
    const previous = lastTap.current;
    if (previous && previous.lineId === line.lineId && now - previous.at <= DOUBLE_TAP_MS) {
      lastTap.current = null;
      void openOrder(line);
      return;
    }
    lastTap.current = { lineId: line.lineId, at: now };
    setSelected(line.lineId);
  }

  async function openOrder(line: PurchaseLine) {
    if (line.legacy) {
      if (line.legacyInvoiceId == null) return;
      try {
        setOrder(await client.legacyInvoice(line.legacyInvoiceId) as DebtDocument);
      } catch (caught) {
        setError(caught instanceof Error ? caught.message : "تعذر فتح الفاتورة.");
      }
      return;
    }
    if (!line.saleId) return;
    const response = await fetch(`/api/pos/sales-inquiry/${line.saleId}?central=${page?.source === "central"}`, { headers: deviceHeaders(session) });
    if (!response.ok) {
      setError("تعذر فتح الفاتورة.");
      return;
    }
    setOrder(await response.json() as DebtDocument);
  }

  if (order) {
    return (
      <section className="new-customer sales-review customer-purchases" dir="rtl" aria-label="تفاصيل الفاتورة">
        <ScreenHeader title="تفاصيل الفاتورة" onBack={() => setOrder(null)} />
        <div className="customer-purchases-order">
          <OrderDetailsScreen embedded session={session} title="تفاصيل الفاتورة" document={order} onClose={() => setOrder(null)} />
        </div>
      </section>
    );
  }

  const shown = page?.customer ?? (customer ? { customerId: customer.customerId, customerNumber: customer.customerNumber ?? null, name: customer.name ?? "", phone: null } : null);
  const stars = page?.stars ?? null;
  const showItem = Boolean(page?.totals.itemNumber);
  const showEarn = Boolean(page?.seeTotals && page.totals.earnTotal != null);
  const totalLines = page?.totals.lineCount ?? lines.length;
  const pages = pageCount(totalLines);
  const firstRow = (pageNumber - 1) * PURCHASES_PAGE_SIZE + 1;

  return (
    <section className="new-customer sales-review customer-purchases" dir="rtl" aria-label="مشتريات الزبون">
      <ScreenHeader title="مشتريات الزبون" context={user.branchName} onBack={searching ? undefined : onBack} />
      <div className="customer-purchases-body">
        <div className="customer-purchases-top">
          <div className="customer-purchases-who">
            <span className="customer-purchases-avatar" aria-hidden="true"><UserRound /></span>
            {shown ? (
              <div>
                <strong>{shown.name || "زبون"}</strong>
                <small>{[shown.customerNumber ? `رقم ${shown.customerNumber}` : null, shown.phone].filter(Boolean).join(" — ")}</small>
                {page ? (
                  <span className={`customer-purchases-source is-${page.source}`}>
                    {page.source === "central" ? <Cloud aria-hidden="true" /> : <HardDrive aria-hidden="true" />}
                    {page.source === "central" ? "من المركز: كل الفروع" : "من هذا الفرع فقط"}
                  </span>
                ) : null}
              </div>
            ) : <div><strong>لم يُختر زبون</strong><small>اختر زبوناً لعرض مشترياته</small></div>}
            <button type="button" onClick={() => setSearching(true)}><Search aria-hidden="true" />{shown ? "تغيير الزبون" : "اختيار زبون"}</button>
          </div>

          {stars ? (
            <div className={`customer-stars is-${stars.trend.toLowerCase()}`} aria-label={`${stars.stars} من 5 نجوم`}>
              <span className="customer-stars-glyphs" aria-hidden="true">{starGlyphs(stars.stars)}</span>
              <span className="customer-stars-trend">
                {stars.trend === "Up" ? <TrendingUp aria-hidden="true" /> : stars.trend === "Down" ? <TrendingDown aria-hidden="true" /> : null}
                {trendText(stars)}
              </span>
              <small>
                آخر {stars.windowDays} يوماً مقارنة بالـ {stars.windowDays} يوماً التي قبلها
                {stars.neededForNext != null && stars.stars < 5 ? ` — يلزمه ${money(stars.neededForNext)} للنجمة التالية` : ""}
              </small>
              {stars.thresholdsAreDefault ? <small className="customer-stars-default">حدود افتراضية؛ يحددها المدير من الإعدادات ← نجوم الزبائن.</small> : null}
            </div>
          ) : customer && loading ? (
            <div className="customer-stars is-loading" aria-label="جاري حساب النجوم">
              <span className="customer-stars-glyphs" aria-hidden="true"><Star /><Star /><Star /><Star /><Star /></span>
              <small>جاري حساب النجوم…</small>
            </div>
          ) : null}
        </div>

        <FloatingFilters
          className="customer-purchases-filters"
          active={!!filters.from || !!filters.to || !!filters.item.trim()}
          summary={periodText(filters.from, filters.to, "")}
          resetKey={JSON.stringify(filters)}
          main={<label className="customer-purchases-item">رقم الصنف<ScanWrap onScan={(code) => setFilters((current) => ({ ...current, item: code }))}><input ref={itemInput} value={filters.item} inputMode="search" enterKeyHint="search" placeholder="كل الأصناف" onChange={(event) => setFilters((current) => ({ ...current, item: event.target.value }))} /></ScanWrap></label>}
        >
          <label className="customer-purchases-date">من<DateInput value={filters.from} onChange={(event) => setFilters((current) => ({ ...current, from: event.target.value }))} /></label>
          <label className="customer-purchases-date">إلى<DateInput value={filters.to} onChange={(event) => setFilters((current) => ({ ...current, to: event.target.value }))} /></label>
          <div className="customer-purchases-filter-actions floating-wide">
            <button type="button" onClick={() => setFilters({ from: "", to: "", item: "" })}>مسح الفلترة</button>
            <button type="button" disabled={!customer} onClick={() => customer && void load(customer, filters, pageNumber)}><RefreshCw aria-hidden="true" />تحديث</button>
          </div>
        </FloatingFilters>

        {page?.notice ? <p className="cash-errors-notice customer-purchases-notice">{page.notice}</p> : null}

        {page ? (
          <div className="customer-purchases-cards">
            <article><span>الفواتير</span><strong>{page.totals.count}</strong></article>
            <article><span>أسطر الأصناف</span><strong>{page.totals.lineCount ?? lines.length}</strong></article>
            {page.seeTotals ? <article><span>مجموع المشتريات</span><strong>{money(page.totals.salesTotal)}</strong></article> : null}
            {page.seeTotals && page.totals.earnTotal != null ? <article className="is-earn"><span>الأرباح</span><strong>{money(page.totals.earnTotal)}</strong></article> : null}
            {showItem ? (
              <article className="is-item">
                <span>{page.totals.itemName ?? page.totals.itemNumber}</span>
                <strong>{page.totals.itemQuantity ?? 0}</strong>
                <small>الكمية{page.seeTotals && page.totals.itemTotal != null ? ` — ${money(page.totals.itemTotal)}` : ""}</small>
              </article>
            ) : null}
          </div>
        ) : null}

        <div ref={tableTop} className="customer-purchases-results" style={{ position: "relative" }}>
          {error ? <p className="form-error">{error}</p> : null}
          {loading && !page ? <Waiting label="جاري تحميل مشتريات الزبون…" /> : null}
          {loading && page ? <Waiting variant="overlay" label="جاري التحديث…" /> : null}
          {!customer && !loading ? (
            <div className="customer-purchases-empty"><ChartNoAxesCombined aria-hidden="true" /><p>اختر زبوناً لعرض مشترياته في كل الفروع.</p></div>
          ) : null}
          {page ? (
            <div className="cash-errors-table customer-purchases-table">
              <p className="customer-purchases-hint">انقر على السطر مرتين لفتح تفاصيل الفاتورة.</p>
              <table>
                <thead>
                  <tr>
                    <th>التاريخ</th>
                    <th>رقم الفاتورة</th>
                    <th>رقم الصنف</th>
                    <th>الصنف</th>
                    <th>الكمية</th>
                    <th>السعر</th>
                    <th>الإجمالي</th>
                    {showEarn ? <th>الربح</th> : null}
                    <th>الفرع</th>
                    <th>البائع</th>
                  </tr>
                </thead>
                <tbody>
                  {lines.length === 0 ? (
                    <tr><td colSpan={10} className="cash-errors-empty">لا توجد مشتريات مطابقة.</td></tr>
                  ) : lines.map((line) => (
                    <tr
                      key={line.lineId}
                      className={selected === line.lineId ? "is-selected" : undefined}
                      tabIndex={0}
                      aria-selected={selected === line.lineId}
                      onClick={() => tapLine(line)}
                      onKeyDown={(event) => { if (event.key === "Enter") { event.preventDefault(); void openOrder(line); } }}
                      title="انقر مرتين لفتح الفاتورة"
                    >
                      <td className="cp-date" data-label="التاريخ">{stamp(line.completedAt)}</td>
                      <td className="cp-number" data-label="رقم الفاتورة">{line.saleNumber}{line.legacy ? <span className="cp-legacy" title="فاتورة من النظام القديم">قديم</span> : null}</td>
                      <td className="cp-item-number" data-label="رقم الصنف">{line.itemNumber}</td>
                      <td className="cp-item-name" data-label="الصنف">{line.itemName}</td>
                      <td className="cp-qty" data-label="الكمية"><bdi dir="ltr">{qty(line.quantity)}</bdi></td>
                      <td className="cash-errors-amount" data-label="السعر">{money(line.unitPrice)}</td>
                      <td className="cash-errors-amount cp-total" data-label="الإجمالي"><bdi dir="ltr">{money(line.total)}</bdi></td>
                      {showEarn ? <td className="cash-errors-amount" data-label="الربح">{money(line.earn)}</td> : null}
                      <td className="cp-branch" data-label="الفرع">{line.branchName ?? "—"}{line.stationNumber != null ? ` · نقطة ${line.stationNumber}` : ""}</td>
                      <td data-label="البائع">{line.cashier || "—"}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
              {totalLines > 0 ? (
                <nav className="customer-purchases-pager" aria-label="صفحات المشتريات">
                  <button type="button" aria-label="الصفحة السابقة" disabled={pageNumber <= 1 || loading} onClick={() => goToPage(pageNumber - 1)}><ChevronRight aria-hidden="true" />السابق</button>
                  <span className="customer-purchases-pages">
                    {pageNumbers(pageNumber, pages).map((number, index) => (number === 0
                      ? <span key={`gap-${index}`} className="customer-purchases-gap">…</span>
                      : (
                        <button
                          key={number}
                          type="button"
                          className={number === pageNumber ? "is-current" : undefined}
                          aria-current={number === pageNumber ? "page" : undefined}
                          disabled={loading}
                          onClick={() => number !== pageNumber && goToPage(number)}
                        >{number}</button>
                      )))}
                  </span>
                  <button type="button" aria-label="الصفحة التالية" disabled={!page.hasMore || pageNumber >= pages || loading} onClick={() => goToPage(pageNumber + 1)}>التالي<ChevronLeft aria-hidden="true" /></button>
                  <small>الأسطر {firstRow}–{firstRow + lines.length - 1} من {totalLines}</small>
                </nav>
              ) : null}
            </div>
          ) : null}
        </div>
      </div>

      {searching ? (
        <CustomerSearchScreen
          session={session}
          permissions={user.permissions}
          onClose={() => { setSearching(false); if (!customer) onBack(); }}
          onChoose={(picked: CustomerListItem | null) => {
            setSearching(false);
            if (!picked) return;
            if (isGeneralCustomer(picked.customerNumber)) {
              setError("الزبون العام لا تُعرض مشترياته. اختر زبوناً مسجّلاً.");
              return;
            }
            setPage(null);
            setLines([]);
            setCustomer({ customerId: picked.customerId, customerNumber: picked.customerNumber, name: picked.name });
          }}
        />
      ) : null}
    </section>
  );
}
