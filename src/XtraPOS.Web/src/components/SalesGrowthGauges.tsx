import { useEffect, useRef, useState } from "react";
import { TrendingUp } from "lucide-react";
import type { DeviceSession } from "../types/setup";
import { fetchSalesGrowth, type GrowthConfig, type GrowthGauge, type SalesGrowth } from "../api/salesGrowth";

/** يُحدَّث المؤشران كل 5 دقائق، وبعد كل بيعة (refreshKey) بعد مهلة قصيرة. */
const REFRESH_MS = 5 * 60 * 1000;
const AFTER_SALE_MS = 15 * 1000;
/** مدى القوس: من −50% إلى +50%؛ ما زاد يُعرض رقمه ويقف القوس عند طرفه. */
const RANGE = 50;
/** مدة حركة الإبرة والقوس والرقم. */
const ANIMATION_MS = 1200;

const money = new Intl.NumberFormat("en-US", { maximumFractionDigits: 0 });

export function growthTone(percent: number | null): "up" | "down" | "flat" | "none" {
  if (percent === null) return "none";
  if (percent >= 1) return "up";
  if (percent <= -1) return "down";
  return "flat";
}

export function growthText(percent: number | null) {
  if (percent === null) return "—";
  if (percent > 0) return `+${percent}%`;
  if (percent < 0) return `−${Math.abs(percent)}%`;
  return "0%";
}

/** نقطة على نصف الدائرة: الزاوية 180° يسار (−50%) و0° يمين (+50%). */
function point(percent: number, radius: number) {
  const clamped = Math.max(-RANGE, Math.min(RANGE, percent));
  const angle = Math.PI * (1 - (clamped + RANGE) / (2 * RANGE));
  return { x: 60 + radius * Math.cos(angle), y: 60 - radius * Math.sin(angle) };
}

function arc(from: number, to: number, radius: number) {
  const a = point(from, radius);
  const b = point(to, radius);
  const sweep = to > from ? 1 : 0;
  return `M ${a.x.toFixed(2)} ${a.y.toFixed(2)} A ${radius} ${radius} 0 0 ${sweep} ${b.x.toFixed(2)} ${b.y.toFixed(2)}`;
}

/** يعدّ الرقم من القيمة السابقة إلى الجديدة خلال مدة الحركة (يتوقف إن طلب النظام تقليل الحركة). */
function useAnimatedNumber(target: number, duration = ANIMATION_MS) {
  const [value, setValue] = useState(0);
  const from = useRef(0);
  useEffect(() => {
    const reduce = typeof window.matchMedia === "function" && window.matchMedia("(prefers-reduced-motion: reduce)").matches;
    if (reduce || typeof window.requestAnimationFrame !== "function") { from.current = target; setValue(target); return undefined; }
    const start = from.current;
    const began = performance.now();
    let frame = 0;
    const step = (now: number) => {
      const t = Math.min(1, (now - began) / duration);
      const eased = 1 - Math.pow(1 - t, 3);
      const current = start + (target - start) * eased;
      from.current = current;
      setValue(current);
      if (t < 1) frame = window.requestAnimationFrame(step);
    };
    frame = window.requestAnimationFrame(step);
    return () => window.cancelAnimationFrame(frame);
  }, [target, duration]);
  return value;
}

function Gauge({ gauge, title }: { gauge: GrowthGauge; title: string }) {
  const tone = growthTone(gauge.growthPercent);
  const target = gauge.growthPercent ?? 0;
  // الإبرة والقوس يتحركان من الصفر إلى النسبة عند الظهور، ومن النسبة القديمة إلى الجديدة عند كل تحديث.
  const moving = useAnimatedNumber(Math.max(-RANGE, Math.min(RANGE, target)));
  const shown = useAnimatedNumber(target);
  const needle = point(moving, 40);
  const progressTarget = gauge.progressPercent === null ? 0 : Math.max(0, Math.min(100, gauge.progressPercent));
  const progress = useAnimatedNumber(progressTarget);
  const shownPercent = gauge.growthPercent === null ? null : Math.round(shown);
  return (
    <div className={`pos-growth-gauge is-${tone}`} role="group" aria-label={`${title}: ${growthText(gauge.growthPercent)}`}>
      <span className="pos-growth-title">{title}</span>
      <svg viewBox="0 0 120 68" aria-hidden="true">
        <path className="pos-growth-track" d={arc(-RANGE, RANGE, 48)} />
        {gauge.growthPercent !== null && Math.abs(moving) >= 0.5 ? <path className="pos-growth-fill" d={moving > 0 ? arc(0, moving, 48) : arc(moving, 0, 48)} /> : null}
        <line className="pos-growth-zero" x1="60" y1="6" x2="60" y2="16" />
        {gauge.growthPercent !== null ? <line className="pos-growth-needle" x1="60" y1="60" x2={needle.x.toFixed(2)} y2={needle.y.toFixed(2)} /> : null}
        <circle className="pos-growth-hub" cx="60" cy="60" r="4" />
      </svg>
      <strong className="pos-growth-value" dir="ltr">{growthText(shownPercent)}</strong>
      {gauge.growthPercent === null ? (
        <small>{gauge.samples === 0 ? "لا توجد مبيعات سابقة للمقارنة" : "لا مبيعات سابقة حتى هذه الساعة"}</small>
      ) : (
        <small>
          <span dir="ltr">{money.format(gauge.actual)}</span> مقابل <span dir="ltr">{money.format(gauge.baseline ?? 0)}</span>
        </small>
      )}
      {gauge.progressPercent !== null ? (
        <span className="pos-growth-progress" title={`تحقق ${gauge.progressPercent}% من المعدل الكامل (${money.format(gauge.baselineFull ?? 0)})`}>
          <span style={{ width: `${progress}%` }} />
        </span>
      ) : null}
    </div>
  );
}

/**
 * «مؤشر النمو اليومي والوردية» بين أزرار الإجراءات ولوحة الأرقام. النمو مقابل الأساس حتى نفس الساعة،
 * والشريط الرفيع تحت الرقم = ما تحقق من مبيعات الأساس لليوم/الوردية كاملاً (شريط النظام القديم).
 */
export function SalesGrowthGauges({ session, config, refreshKey }: {
  session: DeviceSession;
  config: GrowthConfig;
  refreshKey: number;
}) {
  const [data, setData] = useState<SalesGrowth | null>(null);
  const [failed, setFailed] = useState(false);
  const [tick, setTick] = useState(0);

  useEffect(() => {
    const timer = window.setInterval(() => setTick((value) => value + 1), REFRESH_MS);
    return () => window.clearInterval(timer);
  }, []);

  useEffect(() => {
    if (refreshKey === 0) return undefined;
    const timer = window.setTimeout(() => setTick((value) => value + 1), AFTER_SALE_MS);
    return () => window.clearTimeout(timer);
  }, [refreshKey]);

  useEffect(() => {
    if (!config.enabled) return undefined;
    const controller = new AbortController();
    fetchSalesGrowth(session, config, controller.signal)
      .then((result) => { setData(result); setFailed(false); })
      .catch(() => { if (!controller.signal.aborted) setFailed(true); });
    return () => controller.abort();
  }, [session, config, tick]);

  if (!config.enabled) return null;
  return (
    <section className="pos-side-card pos-growth-card" aria-label="مؤشر النمو">
      <h3><TrendingUp aria-hidden="true" />مؤشر النمو{data ? <small className="pos-growth-asof">{data.asOf}</small> : null}</h3>
      {data ? (
        <>
          <div className="pos-growth-row">
            <Gauge gauge={data.day} title="اليوم" />
            <Gauge gauge={data.shift} title={data.shift.label} />
          </div>
          <small className="pos-growth-basis">{data.basis}</small>
        </>
      ) : (
        <small className="pos-growth-basis">{failed ? "تعذر قراءة المبيعات الآن." : "جاري الحساب…"}</small>
      )}
    </section>
  );
}
