import { useEffect, useRef, useState } from "react";
import { CalendarDays, Clock3, type LucideIcon } from "lucide-react";
import type { DeviceSession } from "../types/setup";
import { fetchSalesGrowth, type GrowthConfig, type GrowthGauge, type SalesGrowth } from "../api/salesGrowth";
import { inBackground } from "./waitingActivity";

/** يُحدَّث المؤشران كل 5 دقائق، وبعد كل بيعة (refreshKey) بعد مهلة قصيرة. */
const REFRESH_MS = 5 * 60 * 1000;
const AFTER_SALE_MS = 15 * 1000;
/** مدة حركة الشريط والرقم. */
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
 * الشريط والرقم = ما تحقق من هدف اليوم كاملاً (أو الوردية كاملة)، كما في النظام القديم، فيختلف مؤشر اليوم عن مؤشر الوردية.
 * اللون = الوتيرة مقابل أيام المقارنة حتى نفس الساعة: أخضر إن سبقناها، أصفر قريب، أحمر متأخر.
 */
function Gauge({ gauge, icon: Icon, title, target, note }: { gauge: GrowthGauge; icon: LucideIcon; title: string; target: string; note: string }) {
  const percent = targetPercent(gauge);
  const pace = achievementPercent(gauge);
  const tone = growthTone(pace);
  // الشريط بمقدار النسبة (يقف عند 100% ويظهر الرقم الأكبر): يتحرك من الصفر إليها عند الظهور، ومن القديمة إلى الجديدة عند كل تحديث.
  const moving = useAnimatedNumber(Math.max(0, Math.min(100, percent ?? 0)));
  const shown = useAnimatedNumber(percent ?? 0);
  return (
    <div
      className={`pos-growth-gauge is-${tone}`}
      role="group"
      aria-label={`${title}: ${growthText(percent)}`}
      title={[title, percent === null ? "" : target, pace === null ? "" : `حتى هذه الساعة: ${pace}% من المعتاد`, note].filter(Boolean).join("\n")}
    >
      <div className="pos-growth-body">
        <span className="pos-growth-title"><Icon aria-hidden="true" />{title}</span>
        <strong className="pos-growth-value" dir="ltr">{growthText(percent === null ? null : Math.round(shown))}</strong>
        {percent === null ? (
          <small>لا مبيعات سابقة</small>
        ) : (
          <small>
            <b dir="ltr">{money.format(gauge.actual)}</b> من <span dir="ltr">{money.format(gauge.baselineFull ?? 0)}</span>
          </small>
        )}
        <span className="pos-growth-bar" aria-hidden="true">
          {percent !== null ? <i className="pos-growth-fill" style={{ width: `${moving.toFixed(1)}%` }} /> : null}
        </span>
      </div>
    </div>
  );
}

/**
 * «مؤشر النمو اليومي والوردية» بين أزرار الإجراءات ولوحة الأرقام: مؤشر لليوم كاملاً ومؤشر للوردية الحالية كاملة.
 * بطاقتان كحليتان بشريط مضيء بلون الوتيرة، بلا عنوان ولا سطر أساس حتى يبقى قصيراً (المالك 30 و31 ديسمبر)؛ التفاصيل في تلميح كل مؤشر.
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
  const note = data ? [data.asOf, data.basis].filter(Boolean).join(" · ") : "";
  return (
    <section className="pos-side-card pos-growth-card" aria-label="مؤشر النمو">
      {data ? (
        <div className="pos-growth-row">
          <Gauge icon={CalendarDays} gauge={data.day} title="اليوم كاملاً" target="من معدل مبيعات اليوم كاملاً" note={note} />
          <Gauge icon={Clock3} gauge={data.shift} title={data.shift.label} target="من معدل مبيعات هذه الوردية كاملة" note={note} />
        </div>
      ) : (
        <small className="pos-growth-basis">{failed ? "مؤشر النمو: تعذر قراءة المبيعات الآن." : "مؤشر النمو: جاري الحساب…"}</small>
      )}
    </section>
  );
}
