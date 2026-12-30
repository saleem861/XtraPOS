import { useEffect, useRef, useState, type PointerEvent } from "react";
import type { CostRow } from "../api/itemCosts";
import { formatDate } from "../dateFormat";

const HEIGHT = 260;
const PAD = { top: 16, right: 16, bottom: 30, left: 56 };
const money = (value: number) => value.toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 4 });
const time = (row: CostRow) => new Date(`${row.invoiceDate}T00:00:00`).getTime();

/** «حركة التكلفة»: تكلفة كل توريد على خط الزمن (الأقدم يساراً)، واللمس أو المرور يعرض التاجر والتاريخ. الأرقام نفسها في «التوريدات». */
export function ItemCostChart({ rows }: { rows: CostRow[] }) {
  const box = useRef<HTMLDivElement>(null);
  const [width, setWidth] = useState(600);
  const [active, setActive] = useState<number | null>(null);

  useEffect(() => {
    const element = box.current;
    if (!element || typeof ResizeObserver === "undefined") return;
    const observer = new ResizeObserver(() => { if (element.clientWidth > 0) setWidth(element.clientWidth); });
    observer.observe(element);
    return () => observer.disconnect();
  }, []);

  const points = [...rows].sort((a, b) => a.invoiceDate.localeCompare(b.invoiceDate) || a.createdAt.localeCompare(b.createdAt));
  if (points.length < 2) return <p className="item-cost-hint">يظهر الرسم عندما يكون للصنف توريدان أو أكثر.</p>;

  const costs = points.map((row) => row.unitCost);
  const low = Math.min(...costs);
  const high = Math.max(...costs);
  const margin = (high - low) * 0.1 || high * 0.1 || 1;
  const bottom = Math.max(0, low - margin);
  const top = high + margin;
  const start = time(points[0]);
  const span = time(points[points.length - 1]) - start || 1;
  const plot = { width: width - PAD.left - PAD.right, height: HEIGHT - PAD.top - PAD.bottom };
  const x = (row: CostRow) => PAD.left + ((time(row) - start) / span) * plot.width;
  const y = (cost: number) => PAD.top + (1 - (cost - bottom) / (top - bottom)) * plot.height;
  const ticks = [0, 1, 2, 3].map((step) => bottom + ((top - bottom) * step) / 3);
  const dates = (width < 480 ? [0, 1] : [0, 0.5, 1]).map((part) => ({ part, label: formatDate(new Date(start + span * part)) }));
  const chosen = active === null ? null : points[Math.min(active, points.length - 1)];

  function move(event: PointerEvent<SVGSVGElement>) {
    const bounds = event.currentTarget.getBoundingClientRect();
    // الشاشة قد تكون مصغّرة (ملاءمة العرض): الموضع بنسبة عرض الرسم.
    const at = ((event.clientX - bounds.left) / (bounds.width || 1)) * width;
    let nearest = 0;
    points.forEach((row, index) => { if (Math.abs(x(row) - at) <= Math.abs(x(points[nearest]) - at)) nearest = index; });
    setActive(nearest);
  }

  return (
    <figure className="item-cost-chart">
      <figcaption>تكلفة الوحدة في كل توريد</figcaption>
      <div ref={box} className="item-cost-plot" dir="ltr">
        <svg width={width} height={HEIGHT} viewBox={`0 0 ${width} ${HEIGHT}`} role="img" aria-label={`تكلفة الصنف من ${formatDate(points[0].invoiceDate)} إلى ${formatDate(points[points.length - 1].invoiceDate)}، بين ${money(low)} و${money(high)}`}
          onPointerMove={move} onPointerDown={move} onPointerLeave={() => setActive(null)}>
          {ticks.map((tick) => (
            <g key={tick}>
              <line className="item-cost-grid" x1={PAD.left} x2={width - PAD.right} y1={y(tick)} y2={y(tick)} />
              <text className="item-cost-axis" x={PAD.left - 8} y={y(tick) + 4} textAnchor="end">{tick.toLocaleString("en-US", { maximumFractionDigits: 2 })}</text>
            </g>
          ))}
          {dates.map(({ part, label }) => (
            <text key={part} className="item-cost-axis" x={PAD.left + plot.width * part} y={HEIGHT - 8} textAnchor={part === 0 ? "start" : part === 1 ? "end" : "middle"}>{label}</text>
          ))}
          <polyline className="item-cost-curve" points={points.map((row) => `${x(row)},${y(row.unitCost)}`).join(" ")} />
          {points.length <= 40 ? points.map((row) => <circle key={row.lineId} className="item-cost-point" cx={x(row)} cy={y(row.unitCost)} r={4} />) : null}
          {chosen ? (
            <>
              <line className="item-cost-cursor" x1={x(chosen)} x2={x(chosen)} y1={PAD.top} y2={HEIGHT - PAD.bottom} />
              <circle className="item-cost-point is-active" cx={x(chosen)} cy={y(chosen.unitCost)} r={6} />
            </>
          ) : null}
        </svg>
        {chosen ? (
          <div className="item-cost-tip" dir="rtl" style={x(chosen) > width / 2 ? { left: 8 + PAD.left } : { right: PAD.right }}>
            <b dir="ltr">{money(chosen.unitCost)}</b>
            <span>{chosen.supplierName}</span>
            <small>{formatDate(chosen.invoiceDate)} · فاتورة {chosen.invoiceNumber}</small>
          </div>
        ) : null}
      </div>
    </figure>
  );
}
