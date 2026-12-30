import { useCallback, useEffect, useState } from "react";
import { cloudDay, type CloudVendorPage, type CloudVendorShop } from "../api/cloud";
import { send } from "../api/vendor";

const states = { Creating: "لم يكتمل", Trial: "تجربة", Active: "مشترك", Expired: "منتهٍ", Suspended: "موقوف" } as const;
type Filter = "All" | "Waiting" | "Trial" | "Active" | "Expired";
const filters: { id: Filter; label: string }[] = [
  { id: "All", label: "الكل" },
  { id: "Waiting", label: "بانتظار المبلغ" },
  { id: "Trial", label: "تجربة" },
  { id: "Active", label: "مشترك" },
  { id: "Expired", label: "منتهٍ" },
];

const matches = (row: CloudVendorShop, filter: Filter) =>
  filter === "All" || (filter === "Waiting" ? Boolean(row.shop.order) : row.shop.state === filter);

const when = (value: string | null | undefined) =>
  value ? new Date(value).toLocaleString("en-GB", { day: "numeric", month: "numeric", year: "numeric", hour: "2-digit", minute: "2-digit" }) : "لم يفتح بعد";

/**
 * «المحلات الجديدة» (المالك 30 ديسمبر 2026): من سجّل بنفسه، تجربته أو اشتراكه، نقاطه وأجهزته الفعالة، وتأكيد وصول المبلغ.
 */
export function VendorCloudShops({ onError }: { onError: (error: unknown, fallback: string) => void }) {
  const [page, setPage] = useState<CloudVendorPage | null>(null);
  const [filter, setFilter] = useState<Filter>("All");
  const [confirming, setConfirming] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [transfer, setTransfer] = useState<string | null>(null);

  const load = useCallback(() => send<CloudVendorPage>("/api/vendor/cloud/", {}, "تعذر قراءة المحلات.")
    .then(setPage)
    .catch((error) => onError(error, "تعذر قراءة المحلات.")), [onError]);
  useEffect(() => { void load(); }, [load]);

  async function run(work: () => Promise<unknown>) {
    setBusy(true);
    try {
      await work();
      setConfirming(null);
      setTransfer(null);
      await load();
    } catch (error) {
      onError(error, "تعذر تنفيذ الطلب.");
    } finally {
      setBusy(false);
    }
  }

  if (!page) return <section className="vendor-section"><p className="form-notice">جاري التحميل…</p></section>;
  const rows = page.shops.filter((row) => matches(row, filter));

  return (
    <section className="vendor-section">
      <div className="vendor-section-head"><h2 className="section-title">المحلات الجديدة</h2></div>
      {page.available ? null : <p className="form-notice">التسجيل الجديد مغلق الآن: حساب قاعدة البيانات على الخادم لا يملك إنشاء القواعد، أو واتساب غير مضبوط.</p>}
      {page.canReply ? null : <p className="form-notice">الردود على واتساب متوقفة حتى يُكتب رمز الدخول الدائم على الخادم. التسجيل والإلغاء يعملان.</p>}

      <div className="vendor-cloud-transfer">
        {transfer === null ? (
          <>
            <p><strong>طريقة الدفع التي يراها المشترك:</strong> {page.transferText || "لم تُكتب بعد."}</p>
            <button type="button" className="ghost-button" onClick={() => setTransfer(page.transferText ?? "")}>تعديل</button>
          </>
        ) : (
          <>
            <label className="field">
              <span>طريقة الدفع التي يراها المشترك</span>
              <textarea rows={3} maxLength={600} value={transfer} onChange={(event) => setTransfer(event.target.value)} />
            </label>
            <div className="vendor-actions">
              <button type="button" className="primary-button" disabled={busy} onClick={() => void run(() => send("/api/vendor/cloud/transfer-text", { method: "PUT", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ text: transfer }) }, "تعذر الحفظ."))}>حفظ</button>
              <button type="button" className="ghost-button" onClick={() => setTransfer(null)}>إلغاء</button>
            </div>
          </>
        )}
      </div>

      <div className="vendor-tabs" role="group" aria-label="تصفية المحلات">
        {filters.map((item) => (
          <button key={item.id} type="button" className={filter === item.id ? "primary-button" : "ghost-button"} aria-pressed={filter === item.id} onClick={() => setFilter(item.id)}>
            {item.label} ({page.shops.filter((row) => matches(row, item.id)).length})
          </button>
        ))}
      </div>

      {rows.length === 0 ? <p className="form-notice">{filter === "All" ? "لم يسجّل أحد بعد." : "لا محلات في هذه القائمة."}</p> : null}
      <div className="vendor-cloud-grid">
        {rows.map(({ accountId, phone, createdAt, usedPoints, lastSeenAt, shop }) => (
          <article key={accountId} className="vendor-cloud-card" aria-label={shop.shopName}>
            <header>
              <strong>{shop.shopName}</strong>
              <span className={`vendor-cloud-state is-${shop.state.toLowerCase()}`}>{states[shop.state]}{shop.cancelled ? "، أُلغي التجديد" : ""}</span>
            </header>
            <dl>
              <div><dt>الهاتف</dt><dd dir="ltr">{phone}</dd></div>
              <div><dt>النقاط الفعالة</dt><dd>{usedPoints} من {shop.points}</dd></div>
              <div><dt>الأجهزة الفعالة</dt><dd>{shop.usedDevices} من {shop.devices}</dd></div>
              <div><dt>{shop.state === "Expired" ? "انتهى" : "ينتهي"}</dt><dd>{cloudDay(shop.until) || "بلا نهاية"}</dd></div>
              <div><dt>سجّل</dt><dd>{cloudDay(createdAt)}</dd></div>
              <div><dt>آخر عمل</dt><dd dir="auto">{when(lastSeenAt)}</dd></div>
            </dl>
            {shop.order ? (
              <div className="vendor-cloud-order">
                <p>طلب {shop.order.number}: <strong>{shop.order.amount} شيكل</strong> {shop.order.kind === "Add" ? "إضافة حتى نهاية المدة، ليصبح" : "عن شهر:"} {shop.order.devices} أجهزة و{shop.order.points} نقاط</p>
                {confirming === shop.order.orderId ? (
                  <div className="vendor-actions">
                    <button type="button" className="primary-button" disabled={busy} onClick={() => void run(() => send(`/api/vendor/cloud/orders/${shop.order!.orderId}/paid`, { method: "POST" }, "تعذر التأكيد."))}>نعم، وصل {shop.order.amount} شيكل</button>
                    <button type="button" className="ghost-button" disabled={busy} onClick={() => setConfirming(null)}>رجوع</button>
                  </div>
                ) : (
                  <div className="vendor-actions">
                    <button type="button" className="primary-button" onClick={() => setConfirming(shop.order!.orderId)}>وصل المبلغ</button>
                    <button type="button" className="ghost-button" disabled={busy} onClick={() => void run(() => send(`/api/vendor/cloud/orders/${shop.order!.orderId}/drop`, { method: "POST" }, "تعذر حذف الطلب."))}>حذف الطلب</button>
                  </div>
                )}
              </div>
            ) : null}
          </article>
        ))}
      </div>
    </section>
  );
}
