import { useEffect, useState, type ReactNode } from "react";
import { distinctBranches } from "../distinct";
import { formatQuantity, priceLabel } from "../catalog/format";
import type { ItemCatalogClient, ItemEditForm, ItemInventory, ItemMovement, ItemStockBranch } from "../catalog/types";
import { formatDateTime } from "../dateFormat";
import { Waiting } from "./Waiting";

function message(error: unknown, fallback: string): string {
  return error instanceof Error && error.message ? error.message : fallback;
}

function amount(value: number | null | undefined): string {
  return value === null || value === undefined ? "—" : value.toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 4 });
}

function newCorrectionId(): string {
  if (typeof crypto !== "undefined" && typeof crypto.randomUUID === "function") return crypto.randomUUID();
  const hex = () => Math.floor(Math.random() * 0x10000).toString(16).padStart(4, "0");
  return `${hex()}${hex()}-${hex()}-4${hex().slice(1)}-a${hex().slice(1)}-${hex()}${hex()}${hex()}`;
}

function differenceLabel(delta: number): string {
  if (Math.abs(delta) < 0.00005) return "لا فرق";
  return `${delta < 0 ? "نقص" : "زيادة"} ${formatQuantity(Math.abs(delta))}`;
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

/**
 * «المخزون» و«الحركة» في نافذة واحدة بفلتر «الفرع» (ملاحظة المالك 8 ديسمبر):
 * فرع هذا الجهاز افتراضياً من قاعدته، مع حالته في الفرع وسعره الخاص؛ والفروع الأخرى من المركز (الكمية والحركات).
 */
export function ItemStockDialog({ catalog, itemId, initialView = "stock", title, canCorrectQuantity = false, onClose }: {
  catalog: ItemCatalogClient;
  itemId: string;
  initialView?: "stock" | "moves";
  title?: string;
  /** «تصحيح الكمية» (المالك 20 ديسمبر 2026): للمدير والمشرف (Inventory.CorrectQuantity). */
  canCorrectQuantity?: boolean;
  onClose: () => void;
}) {
  const [view, setView] = useState<"stock" | "moves">(initialView);
  const [branches, setBranches] = useState<ItemStockBranch[]>([]);
  const [branchId, setBranchId] = useState("");
  const [inventory, setInventory] = useState<ItemInventory | null>(null);
  const [moves, setMoves] = useState<ItemMovement[] | null>(null);
  const [form, setForm] = useState<ItemEditForm | null>(null);
  const [available, setAvailable] = useState(true);
  const [active, setActive] = useState(true);
  const [branchPrices, setBranchPrices] = useState<Record<string, string>>({});
  const [error, setError] = useState("");
  const [info, setInfo] = useState("");
  const [busy, setBusy] = useState(false);
  const [loading, setLoading] = useState(true);
  const [reload, setReload] = useState(0);
  const [correcting, setCorrecting] = useState(false);
  const [newQuantity, setNewQuantity] = useState("");
  const [reason, setReason] = useState("");
  const [correctionId, setCorrectionId] = useState("");

  const current = branches.find((branch) => branch.branchId === branchId);
  const isCurrent = !branchId || !!current?.isCurrent;
  const remoteBranch = isCurrent ? undefined : branchId;

  useEffect(() => {
    let cancelled = false;
    if (!catalog.loadStockBranches) return;
    void catalog.loadStockBranches()
      .then((list) => {
        if (cancelled) return;
        setBranches(list);
        setBranchId((selected) => selected || list.find((branch) => branch.isCurrent)?.branchId || "");
      })
      .catch(() => { /* بلا قائمة فروع: فرع هذا الجهاز وحده */ });
    return () => { cancelled = true; };
  }, [catalog]);

  useEffect(() => {
    let cancelled = false;
    setLoading(true);
    setError("");
    const load = view === "stock"
      ? Promise.all([
          catalog.loadInventory(itemId, remoteBranch),
          isCurrent ? catalog.loadEditForm(itemId) : Promise.resolve(null),
        ]).then(([stock, edit]) => {
          if (cancelled) return;
          setInventory(stock);
          setForm(edit);
          if (edit) {
            setAvailable(edit.isAvailable);
            setActive(edit.branchActive);
            setBranchPrices(Object.fromEntries(edit.prices.map((price) => [price.priceCode, price.branchPrice === null || price.branchPrice === undefined ? "" : String(price.branchPrice)])));
          }
        })
      : catalog.loadMovements(itemId, remoteBranch).then((result) => {
          if (!cancelled) setMoves([...result].sort((a, b) => b.occurredAt.localeCompare(a.occurredAt)));
        });
    void load
      .catch((failure: unknown) => { if (!cancelled) setError(message(failure, view === "stock" ? "تعذر تحميل مخزون الصنف." : "تعذر تحميل حركات الصنف.")); })
      .finally(() => { if (!cancelled) setLoading(false); });
    return () => { cancelled = true; };
  }, [catalog, itemId, view, remoteBranch, isCurrent, reload]);

  function switchTo(next: { view?: "stock" | "moves"; branchId?: string }) {
    setCorrecting(false);
    setInfo("");
    if (next.view) setView(next.view);
    if (next.branchId !== undefined) setBranchId(next.branchId);
  }

  function openCorrection() {
    setNewQuantity(inventory?.onHandQuantity === null || inventory?.onHandQuantity === undefined ? "" : String(inventory.onHandQuantity));
    setReason("");
    setCorrectionId(newCorrectionId());
    setError("");
    setInfo("");
    setCorrecting(true);
  }

  async function saveCorrection() {
    const text = newQuantity.trim();
    const quantity = text ? Number(text) : NaN;
    if (!Number.isFinite(quantity) || quantity < 0) {
      setError("أدخل الكمية الصحيحة (صفر أو أكثر).");
      return;
    }
    if (reason.trim().length < 3) {
      setError("يرجى كتابة سبب التصحيح.");
      return;
    }
    if (!catalog.correctQuantity) return;
    setBusy(true);
    setError("");
    try {
      await catalog.correctQuantity(itemId, { correctionId, quantity, reason: reason.trim(), branchId: branchId || undefined });
      setCorrecting(false);
      setInfo(`صُحّحت الكمية في ${current?.branchName ?? "هذا الفرع"} إلى ${formatQuantity(quantity)}. قد يحتاج الرصيد دقيقة ليظهر بعد المزامنة.`);
      setReload((value) => value + 1);
    } catch (failure) {
      setError(message(failure, "تعذر تصحيح الكمية. لم يتغير الرصيد."));
    } finally {
      setBusy(false);
    }
  }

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

  const showForm = view === "stock" && isCurrent && form;
  return (
    <Dialog title={title ?? (view === "stock" ? "المخزون" : "الحركة")} onClose={onClose}>
      <div className="item-form-filter">
        <div className="item-form-views" role="tablist" aria-label="العرض">
          <button type="button" role="tab" aria-selected={view === "stock"} className={view === "stock" ? "is-active" : undefined} onClick={() => switchTo({ view: "stock" })}>المخزون</button>
          <button type="button" role="tab" aria-selected={view === "moves"} className={view === "moves" ? "is-active" : undefined} onClick={() => switchTo({ view: "moves" })}>الحركة</button>
        </div>
        {branches.length > 0 ? (
          <label className="item-form-branch">الفرع
            <select value={branchId} onChange={(event) => switchTo({ branchId: event.target.value })}>
              {distinctBranches(branches, (branch) => branch.branchName, (branch) => branch.isCurrent).map((branch) => (
                <option key={branch.branchId} value={branch.branchId}>{branch.branchName}{branch.isCurrent ? " (هذا الجهاز)" : ""}</option>
              ))}
            </select>
          </label>
        ) : null}
      </div>
      {loading ? <Waiting compact label="جاري التحميل…" /> : null}
      {busy ? <Waiting variant="overlay" label="يرجى الانتظار…" /> : null}
      {view === "stock" && inventory && !loading ? (
        <dl className="item-form-facts">
          <dt>الكمية في {current?.branchName ?? "هذا الفرع"}</dt>
          <dd>{formatQuantity(inventory.onHandQuantity ?? 0)}</dd>
          {inventory.isDerived ? (
            <>
              <dt>مخزونه من</dt>
              <dd>{inventory.stockOwnerItemNumber} — {inventory.stockOwnerItemName} (×{formatQuantity(inventory.baseQuantityFactor)})</dd>
            </>
          ) : null}
        </dl>
      ) : null}
      {view === "stock" && inventory && !loading && canCorrectQuantity && catalog.correctQuantity && !inventory.isDerived ? (
        correcting ? (
          <div className="item-form-correct" role="group" aria-label="تصحيح الكمية">
            <label>الكمية الصحيحة
              <input
                value={newQuantity}
                inputMode="decimal"
                dir="ltr"
                autoFocus
                onFocus={(event) => event.currentTarget.select()}
                onChange={(event) => setNewQuantity(event.target.value)}
              />
            </label>
            <label>سبب التصحيح
              <input value={reason} maxLength={500} placeholder="مثال: جرد يدوي، كسر، خطأ إدخال" onChange={(event) => setReason(event.target.value)} />
            </label>
            {newQuantity.trim() && Number.isFinite(Number(newQuantity)) ? (
              <p className="item-form-correct-diff">الفرق: <b>{differenceLabel(Number(newQuantity) - (inventory.onHandQuantity ?? 0))}</b></p>
            ) : null}
            <div className="item-form-correct-actions">
              <button type="button" className="item-form-small is-primary" disabled={busy} onClick={() => void saveCorrection()}>حفظ التصحيح</button>
              <button type="button" className="item-form-small" disabled={busy} onClick={() => setCorrecting(false)}>إلغاء</button>
            </div>
          </div>
        ) : (
          <div className="item-form-correct-open">
            <button type="button" className="item-form-small" onClick={openCorrection}>تصحيح الكمية</button>
          </div>
        )
      ) : null}
      {showForm ? (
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
                      onChange={(event) => setBranchPrices((currentPrices) => ({ ...currentPrices, [price.priceCode]: event.target.value }))}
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
      {view === "moves" && moves && !loading ? (
        moves.length === 0 ? <p className="purchase-empty">لا توجد حركات لهذا الصنف في {current?.branchName ?? "هذا الفرع"}.</p> : (
          <div className="item-form-scroll">
            <table className="item-form-table">
              <thead>
                <tr><th>التاريخ والوقت</th><th>الحركة</th><th>الكمية</th><th>ملاحظات</th></tr>
              </thead>
              <tbody>
                {moves.map((row, index) => (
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
      {info ? <p className="purchase-hint" role="status">{info}</p> : null}
    </Dialog>
  );
}

/** «الحركة»: النافذة نفسها مفتوحة على الحركات. */
export function ItemMovementsDialog(props: { catalog: ItemCatalogClient; itemId: string; title?: string; onClose: () => void }) {
  return <ItemStockDialog {...props} initialView="moves" />;
}
