import { CircleCheck, TriangleAlert } from "lucide-react";
import { useState } from "react";
import { DEALER_CODE, formatPrice, RETAIL_CODE } from "../api/itemCreate";
import { priceOf, priceWarnings, unitPrices, type LinkedUnit, type UnitPrice, type UnitPricePair, type UnitSuggestion } from "../api/linkedUnits";
import { parseAmount } from "../api/purchases";
import "./linkedUnitPricing.css";

const shown = (value: number | null | undefined) => value === null || value === undefined ? "—" : formatPrice(value);

const piecesText = (pieces: number) => pieces === 1 ? "أصغر وحدة" : `العدد ${shown(pieces)}`;

function Warnings({ row, all }: { row: UnitPricePair; all: UnitPricePair[] }) {
  return priceWarnings(row, all).map((warning) => (
    <span key={warning.text} className={`linked-unit-warning is-${warning.tone}`}><TriangleAlert aria-hidden="true" />{warning.text}</span>
  ));
}

interface DraftRow {
  unit: LinkedUnit;
  selected: boolean;
  dealer: string;
  retail: string;
}

export interface LinkedUnitPricingProps {
  itemLabel: string;
  units: LinkedUnit[];
  suggestions: UnitSuggestion[];
  costVisible: boolean;
  priceCodes: ReadonlySet<string>;
  onSave(units: { itemId: string; prices: UnitPrice[] }[]): Promise<void>;
  onKeep(): void;
}

/** نافذة «تسعير الوحدات المرتبطة»: تظهر بعد حفظ سعر أو تكلفة صنف له وحدات أخرى. */
export function LinkedUnitPricingDialog({ itemLabel, units, suggestions, costVisible, priceCodes, onSave, onKeep }: LinkedUnitPricingProps) {
  const [rows, setRows] = useState<DraftRow[]>(() => suggestions.map(({ unit, dealer, retail, changed }) => ({
    unit,
    selected: changed,
    dealer: dealer === null ? "" : formatPrice(dealer),
    retail: retail === null ? "" : formatPrice(retail),
  })));
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");

  function change(itemId: string, patch: Partial<DraftRow>) {
    setError("");
    setRows((current) => current.map((row) => row.unit.itemId === itemId ? { ...row, ...patch } : row));
  }

  // غير المحدد يبقى على سعره الحالي، فالتنبيهات تُحسب بما سيكون بعد الحفظ.
  const pairs: UnitPricePair[] = units.map((unit) => {
    const row = rows.find((item) => item.unit.itemId === unit.itemId && item.selected);
    return {
      itemId: unit.itemId,
      pieces: unit.pieces,
      cost: unit.unitCost ?? null,
      dealer: row ? parseAmount(row.dealer) : priceOf(unit, DEALER_CODE),
      retail: row ? parseAmount(row.retail) : priceOf(unit, RETAIL_CODE),
    };
  });
  const selected = rows.filter((row) => row.selected);

  async function save() {
    const input: { itemId: string; prices: UnitPrice[] }[] = [];
    for (const row of selected) {
      const retail = parseAmount(row.retail);
      const dealer = parseAmount(row.dealer);
      if (retail === null || retail <= 0) { setError(`اكتب السعر العادي للصنف ${row.unit.itemNumber}.`); return; }
      if (row.dealer.trim() ? dealer === null || dealer < 0 : priceOf(row.unit, DEALER_CODE) !== null) { setError(`سعر الجملة للصنف ${row.unit.itemNumber} غير صحيح.`); return; }
      input.push({ itemId: row.unit.itemId, prices: unitPrices(row.unit, dealer, retail, priceCodes) });
    }
    setBusy(true);
    setError("");
    try {
      await onSave(input);
    } catch (failure) {
      setError(failure instanceof Error && failure.message ? failure.message : "تعذر حفظ الأسعار.");
      setBusy(false);
    }
  }

  return (
    <div className="purchase-dialog-backdrop" role="presentation">
      <div className="purchase-dialog linked-units-dialog" role="dialog" aria-modal="true" aria-labelledby="linked-units-title" data-own-enter="">
        <h3 id="linked-units-title">تسعير الوحدات المرتبطة</h3>
        <p className="linked-units-saved" role="status"><CircleCheck aria-hidden="true" />حُفظ {itemLabel}. راجع أسعار وحداته ثم احفظ ما تريد تغييره.</p>
        <div className="linked-units-rows">
          {rows.map((row) => {
            const pair = pairs.find((item) => item.itemId === row.unit.itemId)!;
            const field = (label: string, key: "dealer" | "retail", code: string) => (
              <label className="purchase-field">
                <span>{label} <small>الحالي {shown(priceOf(row.unit, code))}</small></span>
                <input
                  value={row[key]}
                  inputMode="decimal"
                  disabled={busy}
                  aria-label={`${label} للصنف ${row.unit.itemNumber}`}
                  onFocus={(event) => event.currentTarget.select()}
                  onChange={(event) => change(row.unit.itemId, { [key]: event.target.value, selected: true })}
                />
              </label>
            );
            return (
              <section key={row.unit.itemId} className={row.selected ? "linked-unit-row is-selected" : "linked-unit-row"} aria-label={`الصنف ${row.unit.itemNumber}`}>
                <label className="linked-unit-name">
                  <input type="checkbox" checked={row.selected} disabled={busy} onChange={(event) => change(row.unit.itemId, { selected: event.target.checked })} />
                  <span><strong>{row.unit.itemName}</strong><small>{row.unit.itemNumber} · {piecesText(row.unit.pieces)}{row.unit.isActive ? "" : " · موقوف"}{costVisible ? ` · التكلفة ${shown(row.unit.unitCost)}` : ""}</small></span>
                </label>
                {field("الجملة", "dealer", DEALER_CODE)}
                {field("العادي", "retail", RETAIL_CODE)}
                <div className="linked-unit-warnings"><Warnings row={pair} all={pairs} /></div>
              </section>
            );
          })}
        </div>
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <div className="purchase-dialog-actions">
          <button type="button" className="primary-button" disabled={busy || selected.length === 0} onClick={() => void save()}>{busy ? "جاري الحفظ…" : "حفظ الأسعار المحددة"}</button>
          <button type="button" disabled={busy} onClick={onKeep}>إبقاء الأسعار كما هي</button>
        </div>
      </div>
    </div>
  );
}

/** قسم «الوحدات المرتبطة» في بطاقة الصنف: الأسعار جنباً إلى جنب، والضغط على وحدة يفتح بطاقتها. */
export function LinkedUnitsCard({ units, currentId, costVisible, onOpen }: { units: LinkedUnit[]; currentId: string; costVisible: boolean; onOpen?: (itemId: string) => void }) {
  const pairs = units.map((unit) => ({ itemId: unit.itemId, pieces: unit.pieces, cost: unit.unitCost ?? null, dealer: priceOf(unit, DEALER_CODE), retail: priceOf(unit, RETAIL_CODE) }));
  return (
    <section className="item-create-card linked-units-card" aria-label="الوحدات المرتبطة">
      <h3>الوحدات المرتبطة</h3>
      <div className="linked-units-list">
        {units.map((unit, index) => {
          const current = unit.itemId === currentId;
          return (
            <button key={unit.itemId} type="button" className={current ? "linked-unit is-current" : "linked-unit"} disabled={current || !onOpen} aria-current={current || undefined} onClick={() => onOpen?.(unit.itemId)}>
              <span className="linked-unit-title"><strong>{unit.itemName}</strong><small>{unit.itemNumber} · {piecesText(unit.pieces)}{current ? " · هذا الصنف" : ""}{unit.isActive ? "" : " · موقوف"}</small></span>
              {costVisible ? <span><small>التكلفة</small>{shown(unit.unitCost)}</span> : null}
              <span><small>الجملة</small>{shown(priceOf(unit, DEALER_CODE))}</span>
              <span><small>العادي</small>{shown(priceOf(unit, RETAIL_CODE))}</span>
              <span className="linked-unit-warnings"><Warnings row={pairs[index]} all={pairs} /></span>
            </button>
          );
        })}
      </div>
    </section>
  );
}
