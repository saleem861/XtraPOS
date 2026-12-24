import { useEffect, useState } from "react";
import { ScanWrap } from "./ScanButton";
import { blank } from "../catalog/format";
import type { ItemActivity, ItemCatalogClient, ItemListItem, ItemQuery, ItemSort } from "../catalog/types";
import { ItemPhoto } from "./ItemImageField";
import { ScreenHeader } from "./ScreenHeader";
import type { ItemCreateClient } from "../api/itemCreate";
import { ItemCreateScreen } from "./ItemCreateScreen";
import { ItemStockDialog } from "./ItemFormDialogs";
import { ItemReorderDialog } from "./ItemReorderDialog";
import "./purchases.css";
import "./itemCreate.css";
import { ItemDetailScreen } from "./ItemDetailScreen";
import { KeyboardDock } from "./KeyboardDock";
import { Waiting } from "./Waiting";

interface ItemCatalogScreenProps {
  client: ItemCatalogClient;
  onHome: () => void;
  debounceMs?: number;
  /** للمشرف والمدير: يفتح ضبط «الأصناف السريعة» لشاشة البيع. */
  onQuickItems?: () => void;
  /** مع هذا العميل تُفتح «تفاصيل الصنف» بنفس شاشة «إضافة صنف» (بلا تبويبات). */
  formClient?: ItemCreateClient;
  canManageLists?: boolean;
  /** «تصحيح الكمية» في نافذة المخزون (Inventory.CorrectQuantity). */
  canCorrectQuantity?: boolean;
  /** «حذف» في كل صف = إيقاف الصنف (والموقوف: «إعادة»)، للمدير أو صاحب Items.Deactivate. */
  canDeactivate?: boolean;
}

export function ItemCatalogScreen({ client, onHome, debounceMs = 300, onQuickItems, formClient, canManageLists = false, canDeactivate = false, canCorrectQuantity = false }: ItemCatalogScreenProps) {
  const [searchInput, setSearchInput] = useState("");
  const [activity, setActivity] = useState<ItemActivity>("active");
  const [sort, setSort] = useState<ItemSort>("number");
  const [page, setPage] = useState(1);
  const [pageSize, setPageSize] = useState(50);
  const [items, setItems] = useState<ItemListItem[]>([]);
  const [totalCount, setTotalCount] = useState(0);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState("");
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [stockFor, setStockFor] = useState<{ item: ItemListItem; view: "stock" | "moves" } | null>(null);
  const [toggling, setToggling] = useState<ItemListItem | null>(null);
  const [reorderFor, setReorderFor] = useState<ItemListItem | null>(null);
  const [toggleBusy, setToggleBusy] = useState(false);
  const [toggleError, setToggleError] = useState("");
  const [reload, setReload] = useState(0);

  useEffect(() => {
    let cancelled = false;
    const timer = window.setTimeout(() => {
      const query: ItemQuery = { search: searchInput.trim(), activity, page, pageSize, sort };
      setLoading(true);
      setError("");
      void client.loadItems(query)
      .then((result) => {
        if (cancelled) {
          return;
        }
        setItems(result.items);
        setTotalCount(result.totalCount);
      })
      .catch((failure: unknown) => {
        if (!cancelled) {
          console.error(failure);
          setError("تعذر تحميل الأصناف");
          setItems([]);
          setTotalCount(0);
        }
      })
      .finally(() => {
        if (!cancelled) {
          setLoading(false);
        }
      });
    }, debounceMs);
    return () => {
      cancelled = true;
      window.clearTimeout(timer);
    };
  }, [client, searchInput, activity, page, pageSize, sort, debounceMs, reload]);

  if (selectedId && formClient) {
    return (
      <ItemCreateScreen
        key={selectedId}
        mode="edit"
        itemId={selectedId}
        client={formClient}
        catalog={client}
        canManageLists={canManageLists}
        canCorrectQuantity={canCorrectQuantity}
        onOpenItem={setSelectedId}
        onBack={() => setSelectedId(null)}
      />
    );
  }

  if (selectedId) {
    return (
      <ItemDetailScreen
        client={client}
        itemId={selectedId}
        onHome={onHome}
        onBack={() => setSelectedId(null)}
      />
    );
  }

  const pageCount = Math.max(1, Math.ceil(totalCount / pageSize));

  async function confirmToggle() {
    if (!toggling || !client.setActive) return;
    setToggleBusy(true);
    setToggleError("");
    try {
      await client.setActive(toggling.itemId, !toggling.isActive);
      setToggling(null);
      setReload((current) => current + 1);
    } catch (failure) {
      setToggleError(failure instanceof Error && failure.message ? failure.message : "تعذر تنفيذ الطلب.");
    } finally {
      setToggleBusy(false);
    }
  }

  /** «إدخال» في لوحة المفاتيح: يفتح الصنف المحدد، وإلا ينقل التركيز إلى أول نتيجة. */
  function enterFromKeyboard() {
    const focused = document.activeElement;
    const focusedId = focused instanceof HTMLElement ? focused.dataset.itemId : undefined;
    if (focusedId) {
      setSelectedId(focusedId);
      return;
    }
    document.querySelector<HTMLElement>(".item-table tbody tr[data-item-id]")?.focus();
  }

  return (
    <section className="catalog">
      <ScreenHeader title="الأصناف" onBack={onHome} />
      <div className="catalog-tools">
        <label className="catalog-search">
          <span className="sr-only">بحث</span>
          <ScanWrap onScan={(code) => { setSearchInput(code); setPage(1); }}>
            <input
              value={searchInput}
              placeholder="ابحث برقم الصنف أو الاسم"
              onChange={(event) => {
                setSearchInput(event.target.value);
                setPage(1);
              }}
            />
          </ScanWrap>
        </label>
        <label>
          الحالة
          <select
            aria-label="تصفية الحالة"
            value={activity}
            disabled={loading}
            onChange={(event) => {
              setActivity(event.target.value as ItemActivity);
              setPage(1);
            }}
          >
            <option value="active">نشط</option>
            <option value="inactive">غير نشط</option>
            <option value="all">الكل</option>
          </select>
        </label>
        <label>
          الترتيب
          <select
            aria-label="الترتيب"
            value={sort}
            disabled={loading}
            onChange={(event) => {
              setSort(event.target.value as ItemSort);
              setPage(1);
            }}
          >
            <option value="number">رقم الصنف</option>
            <option value="name">اسم الصنف</option>
          </select>
        </label>
        <label>
          الصفحة
          <select
            aria-label="حجم الصفحة"
            value={pageSize}
            disabled={loading}
            onChange={(event) => {
              setPageSize(Number(event.target.value));
              setPage(1);
            }}
          >
            <option value={25}>25</option>
            <option value={50}>50</option>
            <option value={100}>100</option>
          </select>
        </label>
        {onQuickItems ? (
          <button type="button" className="catalog-quick-items" onClick={onQuickItems}>⚡ الأصناف السريعة لشاشة البيع</button>
        ) : null}
        <p className="result-count">{totalCount.toLocaleString("ar-EG")} صنف</p>
      </div>
      {error ? <p className="form-error">{error}</p> : null}
      {loading ? <Waiting compact label="جاري تحميل الأصناف…" /> : null}
      {!loading && !error && items.length === 0 ? <p className="catalog-status">لا توجد أصناف مطابقة للبحث</p> : null}
      <div className="item-table-wrap">
        <table className="data-table item-table">
          <thead>
            <tr>
              <th>رقم الصنف</th>
              <th>اسم الصنف</th>
              <th>النوع</th>
              <th>الشركة</th>
              <th>التصنيف</th>
              <th>الحالة</th>
              <th>ممنوع البيع</th>
              <th aria-label="إجراءات" />
            </tr>
          </thead>
          <tbody>
            {items.map((item) => (
              <tr
                key={item.itemId}
                className={item.isActive ? "item-row" : "item-row is-inactive"}
                tabIndex={0}
                data-item-id={item.itemId}
                onClick={() => setSelectedId(item.itemId)}
                onKeyDown={(event) => {
                  if (event.key === "Enter") {
                    setSelectedId(item.itemId);
                  }
                }}
              >
                <td>
                  <ItemPhoto load={client.loadImage} itemId={item.itemId} size="thumb" alt="" className="item-thumb" />
                  {item.itemNumber}
                </td>
                <td>{item.itemName}</td>
                <td>{blank(item.itemType)}</td>
                <td>{blank(item.manufacturer)}</td>
                <td>{blank(item.classification)}</td>
                <td>{item.isActive ? "نشط" : "غير نشط"}</td>
                <td>{item.isProhibited ? "ممنوع البيع" : "—"}</td>
                <td className="item-row-actions" onClick={(event) => event.stopPropagation()} onKeyDown={(event) => event.stopPropagation()}>
                  <button type="button" onClick={() => setStockFor({ item, view: "stock" })}>المخزون</button>
                  <button type="button" onClick={() => setStockFor({ item, view: "moves" })}>الحركة</button>
                  {client.loadReorder ? <button type="button" onClick={() => setReorderFor(item)}>أرقام الطلب</button> : null}
                  {canDeactivate && client.setActive ? (
                    <button type="button" className={item.isActive ? "is-danger" : undefined} onClick={() => { setToggleError(""); setToggling(item); }}>
                      {item.isActive ? "حذف" : "إعادة"}
                    </button>
                  ) : null}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      <div className="item-cards">
        {items.map((item) => (
          <button
            key={item.itemId}
            className={item.isActive ? "item-card" : "item-card is-inactive"}
            type="button"
            onClick={() => setSelectedId(item.itemId)}
          >
            <strong className="item-card-title">
              <ItemPhoto load={client.loadImage} itemId={item.itemId} size="thumb" alt="" className="item-thumb" />
              {item.itemNumber}
            </strong>
            <span className="item-card-name">{item.itemName}</span>
            <span className="item-card-meta">{blank(item.itemType)}</span>
            <span className={item.isActive ? "item-card-state" : "item-card-state is-off"}>{item.isActive ? "نشط" : "غير نشط"}</span>
            {item.isProhibited ? <span className="item-card-state is-off">ممنوع البيع</span> : null}
          </button>
        ))}
      </div>
      <div className="pager">
        <button type="button" onClick={() => setPage((current) => Math.max(1, current - 1))} disabled={loading || page <= 1}>
          السابق
        </button>
        <span>صفحة {page} من {pageCount}</span>
        <button type="button" onClick={() => setPage((current) => current + 1)} disabled={loading || page >= pageCount}>
          التالي
        </button>
      </div>
      {stockFor ? (
        <ItemStockDialog
          catalog={client}
          itemId={stockFor.item.itemId}
          initialView={stockFor.view}
          title={`${stockFor.item.itemNumber} — ${stockFor.item.itemName}`}
          canCorrectQuantity={canCorrectQuantity}
          onClose={() => setStockFor(null)}
        />
      ) : null}
      {reorderFor ? (
        <ItemReorderDialog
          catalog={client}
          itemId={reorderFor.itemId}
          title={`${reorderFor.itemNumber} — ${reorderFor.itemName}`}
          onClose={() => setReorderFor(null)}
        />
      ) : null}
      {toggling ? (
        <div className="purchase-dialog-backdrop" role="presentation">
          <div className="purchase-dialog" role="dialog" aria-modal="true" aria-label={toggling.isActive ? "إيقاف الصنف" : "إعادة الصنف"}>
            <h3>{toggling.isActive ? "إيقاف الصنف" : "إعادة الصنف"}</h3>
            <p>
              {toggling.isActive
                ? `سيُوقف الصنف ${toggling.itemNumber} — ${toggling.itemName}: يختفي من البيع والبحث، ويبقى تاريخه وحركاته، ويمكن إعادته لاحقاً. لا يُحذف نهائياً.`
                : `سيُعاد الصنف ${toggling.itemNumber} — ${toggling.itemName} نشطاً في البيع والبحث.`}
            </p>
            {toggleError ? <p className="form-error" role="alert">{toggleError}</p> : null}
            <div className="purchase-dialog-actions">
              <button type="button" className={toggling.isActive ? "purchase-delete" : "primary-button"} disabled={toggleBusy} onClick={() => void confirmToggle()}>
                {toggling.isActive ? "إيقاف" : "إعادة"}
              </button>
              <button type="button" onClick={() => setToggling(null)}>رجوع</button>
            </div>
          </div>
        </div>
      ) : null}
      <KeyboardDock onEnter={enterFromKeyboard} />
    </section>
  );
}
