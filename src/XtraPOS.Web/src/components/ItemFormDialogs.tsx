import { useEffect, useState, type ReactNode } from "react";
import { formatQuantity, inventoryStatus, priceLabel } from "../catalog/format";
import type { ItemCatalogClient, ItemEditForm, ItemInventory, ItemMovement } from "../catalog/types";
import { formatDateTime } from "../dateFormat";
import { Waiting } from "./Waiting";

function message(error: unknown, fallback: string): string {
  return error instanceof Error && error.message ? error.message : fallback;
}

function amount(value: number | null | undefined): string {
  return value === null || value === undefined ? "—" : value.toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 4 });
}

function Dialog({ title, onClose, children }: { title: string; onClose: () => void; children: ReactNode }) {
  return (
    <div className="purchase-dialog-backdrop" role="presentation">
      <div className="purchase-dialog item-form-dialog" role="dialog" aria-modal="true" aria-label={title} data-own-enter="">
        <h3>{title}</h3>
        {children}
        <div className="purchase-dialog-actions">
          <button type="button" onClick={onClose}>إغلاق</button>
        </div>
      </div>
    </div>
  );
}

/** «المخزون»: كمية الصنف في هذا الفرع، وحالته في الفرع، وسعر الفرع الخاص. */
export function ItemStockDialog({ catalog, itemId, onClose }: { catalog: ItemCatalogClient; itemId: string; onClose: () => void }) {
  const [inventory, setInventory] = useState<ItemInventory | null>(null);
  const [form, setForm] = useState<ItemEditForm | null>(null);
  const [available, setAvailable] = useState(true);
  const [active, setActive] = useState(true);
  const [branchPrices, setBranchPrices] = useState<Record<string, string>>({});
  const [error, setError] = useState("");
  const [info, setInfo] = useState("");
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    let cancelled = false;
    void Promise.all([catalog.loadInventory(itemId), catalog.loadEditForm(itemId)])
      .then(([stock, edit]) => {
        if (cancelled) return;
        setInventory(stock);
        setForm(edit);
        setAvailable(edit.isAvailable);
        setActive(edit.branchActive);
        setBranchPrices(Object.fromEntries(edit.prices.map((price) => [price.priceCode, price.branchPrice === null || price.branchPrice === undefined ? "" : String(price.branchPrice)])));
      })
      .catch((failure: unknown) => { if (!cancelled) setError(message(failure, "تعذر تحميل مخزون الصنف.")); });
    return () => { cancelled = true; };
  }, [catalog, itemId]);

  async function saveState() {
    setBusy(true);
    setError("");
    try {
      await catalog.saveBranchState(itemId, { unitCost: null, isAvailable: available, isActive: active });
      setInfo("حُفظت حالة الصنف في الفرع.");
    } catch (failure) {
      setError(message(failure, "تعذر حفظ حالة الفرع."));
    } finally {
      setBusy(false);
    }
  }

  async function savePrice(priceCode: string) {
    const text = (branchPrices[priceCode] ?? "").trim();
    const price = text ? Number(text) : null;
    if (price !== null && (!Number.isFinite(price) || price < 0)) {
      setError("سعر الفرع غير صحيح.");
      return;
    }
    setBusy(true);
    setError("");
    try {
      await catalog.saveBranchPrice(itemId, { priceCode, price });
      setInfo(price === null ? "أُلغي سعر الفرع الخاص." : "حُفظ سعر الفرع.");
    } catch (failure) {
      setError(message(failure, "تعذر حفظ سعر الفرع."));
    } finally {
      setBusy(false);
    }
  }

  const status = inventory ? inventoryStatus(inventory) : null;
  return (
    <Dialog title="المخزون" onClose={onClose}>
      {!inventory && !error ? <Waiting compact label="جاري التحميل…" /> : null}
      {busy ? <Waiting variant="overlay" label="يرجى الانتظار…" /> : null}
      {inventory ? (
        <dl className="item-form-facts">
          <dt>الكمية في هذا الفرع</dt>
          <dd>{status ?? formatQuantity(inventory.onHandQuantity ?? 0)}</dd>
          {inventory.isDerived ? (
            <>
              <dt>مخزونه من</dt>
              <dd>{inventory.stockOwnerItemNumber} — {inventory.stockOwnerItemName} (×{formatQuantity(inventory.baseQuantityFactor)})</dd>
            </>
          ) : null}
        </dl>
      ) : null}
      {form ? (
        <>
          <div className="item-create-switches">
            <label className="item-toggle"><input type="checkbox" checked={available} disabled={!form.canEditBranchState} onChange={(event) => setAvailable(event.target.checked)} />متوفر في الفرع</label>
            <label className="item-toggle"><input type="checkbox" checked={active} disabled={!form.canEditBranchState} onChange={(event) => setActive(event.target.checked)} />نشط في الفرع</label>
            {form.canEditBranchState ? <button type="button" className="item-form-small" disabled={busy} onClick={() => void saveState()}>حفظ الحالة</button> : null}
          </div>
          <table className="item-form-table">
            <thead>
              <tr><th>السعر</th><th>سعر الشركة</th><th>سعر هذا الفرع</th><th aria-label="حفظ" /></tr>
            </thead>
            <tbody>
              {form.prices.map((price) => (
                <tr key={price.priceCode}>
                  <td>{priceLabel(price.priceName, price.priceCode)}</td>
                  <td>{amount(price.defaultPrice)}</td>
                  <td>
                    <input
                      aria-label={`سعر هذا الفرع ${priceLabel(price.priceName, price.priceCode)}`}
                      value={branchPrices[price.priceCode] ?? ""}
                      inputMode="decimal"
                      placeholder="سعر الشركة"
                      disabled={!form.canEditBranchPrice}
                      onChange={(event) => setBranchPrices((current) => ({ ...current, [price.priceCode]: event.target.value }))}
                    />
                  </td>
                  <td>
                    {form.canEditBranchPrice ? <button type="button" className="item-form-small" disabled={busy} onClick={() => void savePrice(price.priceCode)}>حفظ</button> : null}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </>
      ) : null}
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {info ? <p className="purchase-hint" role="status">{info}</p> : null}
    </Dialog>
  );
}

/** «الحركة»: حركات مخزون الصنف في هذا الفرع، الأحدث أولاً. */
export function ItemMovementsDialog({ catalog, itemId, onClose }: { catalog: ItemCatalogClient; itemId: string; onClose: () => void }) {
  const [rows, setRows] = useState<ItemMovement[] | null>(null);
  const [error, setError] = useState("");

  useEffect(() => {
    let cancelled = false;
    void catalog.loadMovements(itemId)
      .then((result) => {
        if (!cancelled) setRows([...result].sort((a, b) => b.occurredAt.localeCompare(a.occurredAt)));
      })
      .catch((failure: unknown) => { if (!cancelled) setError(message(failure, "تعذر تحميل حركات الصنف.")); });
    return () => { cancelled = true; };
  }, [catalog, itemId]);

  return (
    <Dialog title="الحركة" onClose={onClose}>
      {!rows && !error ? <Waiting compact label="جاري التحميل…" /> : null}
      {rows ? (
        rows.length === 0 ? <p className="purchase-empty">لا توجد حركات لهذا الصنف في هذا الفرع.</p> : (
          <div className="item-form-scroll">
            <table className="item-form-table">
              <thead>
                <tr><th>التاريخ والوقت</th><th>الحركة</th><th>الكمية</th><th>ملاحظات</th></tr>
              </thead>
              <tbody>
                {rows.map((row, index) => (
                  <tr key={`${row.occurredAt}-${index}`}>
                    <td>{formatDateTime(row.occurredAt)}</td>
                    <td>{row.movementName}</td>
                    <td dir="ltr" className={row.quantityDelta < 0 ? "is-negative" : undefined}>{formatQuantity(row.quantityDelta)}</td>
                    <td>{row.notes ?? "—"}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )
      ) : null}
      {error ? <p className="form-error" role="alert">{error}</p> : null}
    </Dialog>
  );
}
