import { RefreshCw } from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { createMembershipRoutingClient, localDay, routingOutcomes, type RoutingEventRow, type RoutingOutcome } from "../api/membershipRouting";
import type { DeviceSession } from "../types/setup";
import { DateInput } from "./DateInput";
import { FloatingFilters } from "./FloatingFilters";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import "./membershipRouting.css";

function dayBefore(days: number) {
  const date = new Date();
  date.setDate(date.getDate() - days);
  return localDay(date);
}

function time(value: string) {
  const match = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})/.exec(value);
  return match ? `${match[3]}/${match[2]} ${match[4]}:${match[5]}` : value;
}

/**
 * «التدقيق والمراجعة ← التحقق»: كل مرة طلبت فيها شاشة البيع التحقق من عضوية زبون (أو إضافتها)، وكيف انتهت.
 * سطر لكل زبون في كل فاتورة، من كل الفروع. على الموبايل بطاقات، وعلى الشاشات العريضة جدول.
 */
export function MembershipRoutingAuditScreen({ session, onBack }: { session: DeviceSession; onBack: () => void }) {
  const client = useMemo(() => createMembershipRoutingClient(session), [session]);
  const [from, setFrom] = useState(() => localDay());
  const [to, setTo] = useState(() => localDay());
  const [rows, setRows] = useState<RoutingEventRow[] | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState("");
  const [only, setOnly] = useState<RoutingOutcome | null>(null);
  const request = useRef(0);

  const load = useCallback(async (start: string, end: string) => {
    const id = request.current + 1;
    request.current = id;
    setLoading(true);
    setError("");
    try {
      const result = await client.events(start, end);
      if (request.current === id) setRows(result.rows);
    } catch (caught) {
      if (request.current === id) setError(caught instanceof Error ? caught.message : "تعذر قراءة سجل التحقق.");
    } finally {
      if (request.current === id) setLoading(false);
    }
  }, [client]);

  useEffect(() => { void load(from, to); }, [load, from, to]);

  const counts = useMemo(() => {
    const result = new Map<RoutingOutcome, number>();
    for (const row of rows ?? []) result.set(row.outcome, (result.get(row.outcome) ?? 0) + 1);
    return result;
  }, [rows]);
  const shown = (rows ?? []).filter((row) => !only || row.outcome === only);

  function range(start: string, end: string) {
    setOnly(null);
    setFrom(start);
    setTo(end);
  }

  return (
    <section className="card settings-screen routing-audit" style={{ position: "relative" }}>
      <ScreenHeader title="التحقق" onBack={onBack} />
      <FloatingFilters
        className="routing-audit-filters"
        active={from !== localDay() || to !== localDay()}
        resetKey={`${from}|${to}|${only}`}
        main={<>
          <label>من <DateInput aria-label="من تاريخ" value={from} onChange={(event) => event.target.value && setFrom(event.target.value)} /></label>
          <label>حتى <DateInput aria-label="حتى تاريخ" value={to} onChange={(event) => event.target.value && setTo(event.target.value)} /></label>
        </>}
      >
        <div className="routing-audit-quick floating-wide">
          <button type="button" className="routing-chip" onClick={() => range(localDay(), localDay())}>اليوم</button>
          <button type="button" className="routing-chip" onClick={() => range(dayBefore(1), dayBefore(1))}>أمس</button>
          <button type="button" className="routing-chip" onClick={() => range(dayBefore(6), localDay())}>آخر 7 أيام</button>
          <button type="button" className="routing-chip" aria-label="تحديث" onClick={() => void load(from, to)}><RefreshCw size={16} aria-hidden="true" /></button>
        </div>
      </FloatingFilters>
      <div className="routing-audit-summary" role="group" aria-label="النتائج">
        <button type="button" className={`routing-audit-stat${only === null ? " is-on" : ""}`} onClick={() => setOnly(null)}>
          <b>{rows?.length ?? 0}</b><span>الكل</span>
        </button>
        {routingOutcomes.map((item) => (
          <button key={item.outcome} type="button" className={`routing-audit-stat is-${item.tone}${only === item.outcome ? " is-on" : ""}`} onClick={() => setOnly(only === item.outcome ? null : item.outcome)}>
            <b>{counts.get(item.outcome) ?? 0}</b><span>{item.label}</span>
          </button>
        ))}
      </div>
      {loading ? <Waiting label="جاري قراءة السجل…" /> : null}
      {error ? <p className="form-error">{error}</p> : null}
      {!loading && !error && shown.length === 0 ? <p className="routing-empty">لم تظهر شاشة التحقق لأي زبون في هذه الفترة.</p> : null}
      {shown.length > 0 ? (
        <div className="routing-audit-list" role="table" aria-label="سجل التحقق">
          <div className="routing-audit-row is-head" role="row">
            <span role="columnheader">الوقت</span><span role="columnheader">الفرع</span><span role="columnheader">الزبون</span>
            <span role="columnheader">البائع</span><span role="columnheader">القاعدة</span><span role="columnheader">النتيجة</span>
          </div>
          {shown.map((row, index) => {
            const outcome = routingOutcomes.find((item) => item.outcome === row.outcome);
            return (
              <div key={`${row.at}-${index}`} className="routing-audit-row" role="row">
                <span role="cell" className="routing-audit-time">{time(row.at)}</span>
                <span role="cell" className="routing-audit-branch">{row.branchName ?? "—"}</span>
                <span role="cell" className="routing-audit-customer"><b>{row.customerName ?? "—"}</b> <small>{row.customerNumber ?? ""}</small></span>
                <span role="cell" className="routing-audit-cashier">{row.cashierName ?? "—"}</span>
                <span role="cell" className="routing-audit-rule">{row.ruleName ?? "—"} · {row.action === "Enroll" ? "إضافة" : "تحقق"} {row.required ? "إجباري" : "اختياري"}</span>
                <span className="routing-audit-meta" aria-hidden="true">{time(row.at)} · {row.branchName ?? "—"} · {row.cashierName ?? "—"}</span>
                <span role="cell" className={`routing-audit-outcome is-${outcome?.tone ?? "muted"}`}>{outcome?.label ?? row.outcome}</span>
              </div>
            );
          })}
        </div>
      ) : null}
    </section>
  );
}
