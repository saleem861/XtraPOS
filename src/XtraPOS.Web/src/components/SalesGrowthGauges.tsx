import { useEffect, useRef, useState } from "react";
import { TrendingUp } from "lucide-react";
import type { DeviceSession } from "../types/setup";
import { fetchSalesGrowth, type GrowthConfig, type GrowthGauge, type SalesGrowth } from "../api/salesGrowth";
import { inBackground } from "./waitingActivity";

/** يُحدَّث المؤشران كل 5 دقائق، وبعد كل بيعة (refreshKey) بعد مهلة قصيرة. */
const REFRESH_MS = 5 * 60 * 1000;
const AFTER_SALE_MS = 15 * 1000;
/** مدة حركة الإبرة والقوس والرقم. */
const ANIMATION_MS = 1200;

const money = new Intl.NumberFormat("en-US", { maximumFractionDigits: 0 });

/**
 * نسبة الإنجاز (المالك 14 ديسمبر): مبيعات الآن ÷ مبيعات الأساس حتى نفس الساعة × 100، دائماً موجبة.
 * 48% = بعنا 48% مما بيع في أيام المقارنة حتى هذه الساعة، و120% = زدنا عليها 20%.
 */
export function achievementPercent(gauge: Pick<GrowthGauge, "actual" | "baseline">): number | null {
  // محل بلا مبيعات سابقة: الخادم لا يرسل القيمة أصلاً.
  if (!gauge.baseline || gauge.baseline <= 0) return null;
  return Math.round((gauge.actual / gauge.baseline) * 100);
}

export function growthTone(percent: number | null): "up" | "near" | "down" | "none" {
  if (percent === null) return "none";
  if (percent >= 100) return "up";
  if (percent >= 90) return "near";
  return "down";
}

export function growthText(percent: number | null) {
  return percent === null ? "—" : `${percent}%`;
}

/** نقطة على نصف الدائرة: 0% يسار، 100% يمين؛ ما زاد على 100% يقف عند الطرف ويظهر رقمه. */
function point(percent: number, radius: number) {
  const clamped = Math.max(0, Math.min(100, percent));
  const angle = Math.PI * (1 - clamped / 100);
  return { x: 60 + radius * Math.cos(angle), y: 60 - radius * Math.sin(angle) };
}

function arc(from: number, to: number, radius: number) {
  const a = point(from, radius);
  const b = point(to, radius);
  return `M ${a.x.toFixed(2)} ${a.y.toFixed(2)} A ${radius} ${radius} 0 0 1 ${b.x.toFixed(2)} ${b.y.toFixed(2)}`;
}

/** يعدّ الرقم من القيمة السابقة إلى الجديدة خلال مدة الحركة (يتوقف إن طلب النظام تقليل الحركة). */
function useAnimatedNumber(target: number, duration = ANIMATION_MS) {
  const [value, setValue] = useState(0);
  const from = useRef(0);
  useEffect(() => {
    const reduce = typeof window.matchMedia === "function" && window.matchMedia("(prefers-reduced-motion: reduce)").matches;
    if (reduce || typeof window.requestAnimationFrame !== "function") { from.current = target; setValue(target); return undefined; }
    const start = Number.isFinite(from.current) ? from.current : 0;
    const began = performance.now();
    let frame = 0;
    // لا نعتمد على الوقت الذي يمرره requestAnimationFrame: على جهاز الفرع الأول ظهر NaN% لأن وقت الحركة لم يكن رقماً.
    // وإن تعذر قياس الوقت تُلغى الحركة ويظهر الرقم النهائي مباشرة.
    const step = () => {
      const elapsed = performance.now() - began;
      const t = Number.isFinite(elapsed) ? Math.max(0, Math.min(1, elapsed / duration)) : 1;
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

/** نسبة ما تحقق من مبيعات الأساس الكاملة (اليوم كله أو الوردية كلها)، كشريطي النظام القديم. */
export function targetPercent(gauge: Pick<GrowthGauge, "actual" | "baselineFull">): number | null {
  if (!gauge.baselineFull || gauge.baselineFull <= 0) return null;
  return Math.round((gauge.actual / gauge.baselineFull) * 100);
}

/**
 * العقرب والرقم = ما تحقق من هدف اليوم كاملاً (أو الوردية كاملة)، كما في النظام القديم، فيختلف مؤشر اليوم عن مؤشر الوردية.
 * اللون = الوتيرة مقابل أيام المقارنة حتى نفس الساعة: أخضر إن سبقناها، أصفر قريب، أحمر متأخر.
 */
function Gauge({ gauge, title, target }: { gauge: GrowthGauge; title: string; target: string }) {
  const percent = targetPercent(gauge);
  const pace = achievementPercent(gauge);
  const tone = growthTone(pace);
  // العقرب والقوس بمقدار النسبة: يتحركان من الصفر إليها عند الظهور، ومن القديمة إلى الجديدة عند كل تحديث.
  const moving = useAnimatedNumber(Math.max(0, Math.min(100, percent ?? 0)));
  const shown = useAnimatedNumber(percent ?? 0);
  const needle = point(moving, 40);
  return (
    <div className={`pos-growth-gauge is-${tone}`} role="group" aria-label={`${title}: ${growthText(percent)}`}>
      <span className="pos-growth-title">{title}</span>
      <svg viewBox="0 0 120 68" aria-hidden="true">
        <path className="pos-growth-track" d={arc(0, 100, 48)} />
        {percent !== null && moving >= 0.5 ? <path className="pos-growth-fill" d={arc(0, moving, 48)} /> : null}
        {percent !== null ? <line className="pos-growth-needle" x1="60" y1="60" x2={needle.x.toFixed(2)} y2={needle.y.toFixed(2)} /> : null}
        <circle className="pos-growth-hub" cx="60" cy="60" r="4" />
      </svg>
      <strong className="pos-growth-value" dir="ltr">{growthText(percent === null ? null : Math.round(shown))}</strong>
      {percent === null ? (
        <small>{gauge.samples === 0 ? "لا توجد مبيعات سابقة للمقارنة" : "لا مبيعات سابقة للمقارنة"}</small>
      ) : (
        <>
          <small title={target}>
            <span dir="ltr">{money.format(gauge.actual)}</span> من <span dir="ltr">{money.format(gauge.baselineFull ?? 0)}</span>
          </small>
          {pace !== null ? <small className="pos-growth-pace">حتى هذه الساعة: <span dir="ltr">{pace}%</span></small> : null}
        </>
      )}
    </div>
  );
}

/**
 * «مؤشر النمو اليومي والوردية» بين أزرار الإجراءات ولوحة الأرقام: مؤشر لليوم كاملاً ومؤشر للوردية الحالية كاملة.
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
    inBackground(() => fetchSalesGrowth(session, config, controller.signal))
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
            <Gauge gauge={data.day} title="اليوم كاملاً" target="من معدل مبيعات اليوم كاملاً" />
            <Gauge gauge={data.shift} title={data.shift.label} target="من معدل مبيعات هذه الوردية كاملة" />
          </div>
          <small className="pos-growth-basis">{data.basis}</small>
        </>
      ) : (
        <small className="pos-growth-basis">{failed ? "تعذر قراءة المبيعات الآن." : "جاري الحساب…"}</small>
      )}
    </section>
  );
}
