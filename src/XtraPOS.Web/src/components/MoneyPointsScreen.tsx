import { Search } from "lucide-react";
import { useCallback, useEffect, useMemo, useState } from "react";
import { createMoneyPointsClient, matchesPoint, type MoneyPoint } from "../api/cashTransferPoints";
import type { DeviceSession } from "../types/setup";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import "./moneyPoints.css";

function errorText(error: unknown, fallback: string): string {
  return error instanceof Error ? error.message || fallback : fallback;
}

const keyOf = (point: Pick<MoneyPoint, "branchId" | "stationNumber">) => `${point.branchId}|${point.stationNumber}`;

/**
 * «نقاط إرسال واستقبال المال» في الإعدادات (طلب المالك 17 ديسمبر 2026): كل نقاط البيع مع بحث بالاسم،
 * ومفتاحان لكل نقطة: «إرسال» و«استقبال». كل نقطة جديدة تبدأ غير فعّالة للاثنين.
 * النقطة غير المفعّلة للاستقبال لا تظهر في وجهات التحويل، وغير المفعّلة للإرسال لا تحوّل.
 */
export function MoneyPointsScreen({ session, context, onBack }: { session: DeviceSession; context?: string; onBack: () => void }) {
  const client = useMemo(() => createMoneyPointsClient(session), [session]);
  const [points, setPoints] = useState<MoneyPoint[] | null>(null);
  const [notice, setNotice] = useState("");
  const [query, setQuery] = useState("");
  const [busy, setBusy] = useState<string | null>(null);
  const [error, setError] = useState("");

  const load = useCallback(async () => {
    try {
      const value = await client.list();
      setPoints(value.points ?? []);
      setNotice(value.notice ?? "");
    } catch (failure) {
      setPoints([]);
      setNotice(errorText(failure, "تعذر تحميل النقاط."));
    }
  }, [client]);

  useEffect(() => { void load(); }, [load]);

  const shown = useMemo(() => (points ?? []).filter((point) => matchesPoint(point, query)), [points, query]);

  async function toggle(point: MoneyPoint, field: "canSend" | "canReceive") {
    const next = { ...point, [field]: !point[field] };
    const key = keyOf(point);
    setError("");
    setBusy(key);
    setPoints((list) => list?.map((entry) => (keyOf(entry) === key ? next : entry)) ?? list);
    try {
      await client.save({ branchId: next.branchId, stationNumber: next.stationNumber, canSend: next.canSend, canReceive: next.canReceive });
    } catch (failure) {
      setPoints((list) => list?.map((entry) => (keyOf(entry) === key ? point : entry)) ?? list);
      setError(errorText(failure, "تعذر حفظ إعداد النقطة."));
    } finally {
      setBusy(null);
    }
  }

  return (
    <section className="card settings-screen money-points">
      <ScreenHeader title="نقاط إرسال واستقبال المال" context={context} onBack={onBack} />
      <p className="inventory-hint">فعّل النقاط التي ترسل المال أو تستقبله (مثل نقطة فيها خزنة). كل نقطة جديدة تبدأ غير مفعّلة.</p>
      {notice ? <p className="inventory-hint is-warning">{notice}</p> : null}
      <label className="money-points-search">
        <Search aria-hidden="true" />
        <input
          type="search"
          value={query}
          onChange={(event) => setQuery(event.target.value)}
          placeholder="ابحث باسم النقطة أو الفرع"
          aria-label="بحث باسم النقطة"
        />
      </label>
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {points === null ? <Waiting compact label="جاري تحميل النقاط..." /> : shown.length === 0 ? (
        <p className="inventory-hint">{points.length === 0 ? "لا توجد نقاط." : "لا توجد نقطة بهذا الاسم."}</p>
      ) : (
        <ul className="money-points-list">
          {shown.map((point) => {
            const key = keyOf(point);
            return (
              <li key={key} className={point.canSend || point.canReceive ? "is-on" : undefined}>
                <span className="money-point-name">
                  <strong>{point.stationName}</strong>
                  <small>{point.branchName} · نقطة {point.stationNumber}{point.current ? " · هذا الجهاز" : ""}</small>
                  {point.sharedWith ? <small className="money-point-shared">ومعها «{point.sharedWith}» بالرقم نفسه: المفتاحان لهما معاً</small> : null}
                </span>
                <span className="money-point-switches">
                  <label className="check-line">
                    <input type="checkbox" checked={point.canSend} disabled={busy === key} onChange={() => void toggle(point, "canSend")} aria-label={`إرسال — ${point.stationName}`} />
                    <span>إرسال</span>
                  </label>
                  <label className="check-line">
                    <input type="checkbox" checked={point.canReceive} disabled={busy === key} onChange={() => void toggle(point, "canReceive")} aria-label={`استقبال — ${point.stationName}`} />
                    <span>استقبال</span>
                  </label>
                </span>
              </li>
            );
          })}
        </ul>
      )}
    </section>
  );
}
