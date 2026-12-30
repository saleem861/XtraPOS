import { useCallback, useEffect, useState } from "react";
import { cloudDay, type CloudVendorPage, type CloudVendorShop } from "../api/cloud";
import { send } from "../api/vendor";
import { DateInput } from "./DateInput";

const states = { Creating: "لم يكتمل", Trial: "تجربة", Active: "مشترك", Expired: "منتهٍ", Suspended: "موقوف" } as const;
type Filter = "All" | "Claimed" | "Waiting" | "Trial" | "Active" | "Expired";
const filters: { id: Filter; label: string }[] = [
  { id: "All", label: "الكل" },
  { id: "Claimed", label: "حوالات للفحص" },
  { id: "Waiting", label: "بانتظار المبلغ" },
  { id: "Trial", label: "تجربة" },
  { id: "Active", label: "مشترك" },
  { id: "Expired", label: "منتهٍ" },
];

const matches = (row: CloudVendorShop, filter: Filter) =>
  filter === "All" || (filter === "Claimed" ? Boolean(row.shop.claim) : filter === "Waiting" ? Boolean(row.shop.order) : row.shop.state === filter);

const when = (value: string | null | undefined) =>
  value ? new Date(value).toLocaleString("en-GB", { day: "numeric", month: "numeric", year: "numeric", hour: "2-digit", minute: "2-digit" }) : "لم يفتح بعد";

const transferHours = 24;
const late = (claimedAt: string) => Date.now() - new Date(claimedAt).getTime() > transferHours * 3_600_000;

const isoDay = (date: Date) => `${date.getFullYear()}-${String(date.getMonth() + 1).padStart(2, "0")}-${String(date.getDate()).padStart(2, "0")}`;

/** تعديل صاحب الموقع (المالك 30 ديسمبر 2026): الاسم، وتجربة أو مدفوع، والتواريخ، والأعداد. */
function ShopEdit({ row, pay = false, busy, onSave, onClose }: { row: CloudVendorShop; pay?: boolean; busy: boolean; onSave: (body: object) => void; onClose: () => void }) {
  const { shop } = row;
  const [shopName, setShopName] = useState(shop.shopName);
  const [paid, setPaid] = useState(row.paid);
  const [startsOn, setStartsOn] = useState(row.startsOn ?? isoDay(new Date(row.createdAt)));
  const [until, setUntil] = useState(shop.until ?? "");
  /** بلا نهاية: لمحلات يختارها صاحب الموقع. */
  const [permanent, setPermanent] = useState(row.paid && !shop.until);
  useEffect(() => { if (pay) choose(true); }, []);
  const [points, setPoints] = useState(String(shop.points));
  const [devices, setDevices] = useState(String(shop.devices));

  function choose(next: boolean, forever = false) {
    setPermanent(forever);
    if (next === paid && until >= isoDay(new Date())) return;
    setPaid(next);
    if (next && (!row.paid || !shop.until || shop.until.slice(0, 10) < isoDay(new Date()))) {
      // أول تحويل إلى مدفوع: شهر من اليوم، ويغيّره كما يريد.
      const end = new Date();
      const day = end.getDate();
      end.setMonth(end.getMonth() + 1);
      if (end.getDate() !== day) end.setDate(0);
      setStartsOn(isoDay(new Date()));
      setUntil(isoDay(end));
    } else {
      setStartsOn(row.startsOn ?? isoDay(new Date(row.createdAt)));
      setUntil(shop.until ?? "");
    }
  }

  return (
    <form className="vendor-cloud-edit" aria-label={`تعديل ${shop.shopName}`} onSubmit={(event) => {
      event.preventDefault();
      onSave({ shopName, paid, startsOn: startsOn || null, until: permanent ? null : until || null, points: Number(points), devices: Number(devices) });
    }}>
      <label className="field"><span>اسم المحل</span><input required maxLength={80} value={shopName} onChange={(event) => setShopName(event.target.value)} /></label>
      <div className="vendor-cloud-plan" role="group" aria-label="نوع النسخة">
        <button type="button" className={paid ? "ghost-button" : "primary-button"} aria-pressed={!paid} onClick={() => choose(false)}>تجربة</button>
        <button type="button" className={paid && !permanent ? "primary-button" : "ghost-button"} aria-pressed={paid && !permanent} onClick={() => choose(true)}>مدفوع</button>
        <button type="button" className={permanent ? "primary-button" : "ghost-button"} aria-pressed={permanent} onClick={() => choose(true, true)}>دائم</button>
      </div>
      <div className="vendor-cloud-pair">
        <label className="field"><span>من تاريخ</span><DateInput value={startsOn} onChange={(event) => setStartsOn(event.target.value)} /></label>
        {permanent
          ? <div className="field"><span>حتى تاريخ</span><strong className="vendor-cloud-forever">بلا نهاية</strong></div>
          : <label className="field"><span>حتى تاريخ</span><DateInput required value={until} onChange={(event) => setUntil(event.target.value)} /></label>}
        <label className="field"><span>الفروع</span><input type="number" inputMode="numeric" required min={shop.points} max={50} value={points} onChange={(event) => setPoints(event.target.value)} /></label>
        <label className="field"><span>الأجهزة</span><input type="number" inputMode="numeric" required min={Math.max(1, shop.usedDevices)} max={50} value={devices} onChange={(event) => setDevices(event.target.value)} /></label>
      </div>
      {!permanent && until && until < isoDay(new Date()) ? <p className="form-notice">هذا التاريخ مضى، فيتوقف المحل عند الحفظ. بياناته تبقى.</p> : null}
      {paid && !row.paid && shop.order ? <p className="form-notice">الطلب {shop.order.number} يُغلق مع الحفظ، لأن المحل صار مدفوعاً.</p> : null}
      <div className="vendor-actions">
        <button type="submit" className="primary-button" disabled={busy}>حفظ</button>
        <button type="button" className="ghost-button" disabled={busy} onClick={onClose}>إلغاء</button>
      </div>
    </form>
  );
}

/**
 * «المحلات الجديدة» (المالك 30 ديسمبر 2026): من سجّل بنفسه، تجربته أو اشتراكه، نقاطه وأجهزته الفعالة، وتأكيد وصول المبلغ.
 */
export function VendorCloudShops({ onError }: { onError: (error: unknown, fallback: string) => void }) {
  const [page, setPage] = useState<CloudVendorPage | null>(null);
  const [filter, setFilter] = useState<Filter>("All");
  const [confirming, setConfirming] = useState<string | null>(null);
  const [editing, setEditing] = useState<string | null>(null);
  const [paying, setPaying] = useState(false);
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
      setEditing(null);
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
            <p><strong>ما يراه المشترك:</strong> معك 24 ساعة لتحويل المبلغ {page.transferText || "(طريقة الدفع لم تُكتب بعد)"}</p>
            <button type="button" className="ghost-button" onClick={() => setTransfer(page.transferText ?? "")}>تعديل</button>
          </>
        ) : (
          <>
            <label className="field">
              <span>طريقة الدفع، تكملة لجملة «معك 24 ساعة لتحويل المبلغ …»</span>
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
        {rows.map((row) => {
          const { accountId, phone, createdAt, usedPoints, lastSeenAt, startsOn, shop } = row;
          return (
          <article key={accountId} className="vendor-cloud-card" aria-label={shop.shopName}>
            <header>
              <strong>{shop.shopName}</strong>
              <span className={`vendor-cloud-state is-${shop.state.toLowerCase()}`}>{states[shop.state]}{shop.cancelled ? "، أُلغي التجديد" : ""}</span>
            </header>
            {editing === accountId ? (
              <ShopEdit row={row} pay={paying} busy={busy} onClose={() => setEditing(null)}
                onSave={(body) => void run(() => send(`/api/vendor/cloud/shops/${accountId}`, { method: "PUT", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) }, "تعذر حفظ التعديل."))} />
            ) : (
              <>
            <dl>
              <div><dt>الهاتف</dt><dd dir="ltr">{phone}</dd></div>
              <div><dt>الفروع الفعالة</dt><dd>{usedPoints} من {shop.points}</dd></div>
              <div><dt>الأجهزة الفعالة</dt><dd>{shop.usedDevices} من {shop.devices}</dd></div>
              <div><dt>{shop.state === "Expired" ? "انتهى" : "ينتهي"}</dt><dd>{cloudDay(shop.until) || "بلا نهاية"}</dd></div>
              {startsOn ? <div><dt>بدأ</dt><dd>{cloudDay(startsOn)}</dd></div> : null}
              <div><dt>سجّل</dt><dd>{cloudDay(createdAt)}</dd></div>
              <div><dt>آخر عمل</dt><dd dir="auto">{when(lastSeenAt)}</dd></div>
            </dl>
            {shop.claim ? (
              <div className="vendor-cloud-order">
                <p>فُعّل على الثقة، طلب {shop.claim.number}: <strong>{shop.claim.amount} شيكل</strong> {shop.claim.kind === "Add" ? "إضافة أجهزة" : "عن شهر"}. طلبه {when(shop.claim.claimedAt)}.{late(shop.claim.claimedAt) ? <strong> مضت 24 ساعة.</strong> : null}</p>
                {confirming === shop.claim.orderId ? (
                  <>
                    <p>إذا لم تصل الحوالة، يرجع المحل إلى ما كان قبل هذا الطلب، أو يتوقف إن كان تجربة أو منتهياً. بياناته تبقى.</p>
                    <div className="vendor-actions">
                      <button type="button" className="primary-button" disabled={busy} onClick={() => void run(() => send(`/api/vendor/cloud/orders/${shop.claim!.orderId}/reject`, { method: "POST" }, "تعذر الإيقاف."))}>نعم، لم تصل</button>
                      <button type="button" className="ghost-button" disabled={busy} onClick={() => setConfirming(null)}>رجوع</button>
                    </div>
                  </>
                ) : (
                  <div className="vendor-actions">
                    <button type="button" className="primary-button" disabled={busy} onClick={() => void run(() => send(`/api/vendor/cloud/orders/${shop.claim!.orderId}/paid`, { method: "POST" }, "تعذر التأكيد."))}>وصلت الحوالة</button>
                    <button type="button" className="ghost-button" disabled={busy} onClick={() => setConfirming(shop.claim!.orderId)}>لم تصل، أوقفه</button>
                  </div>
                )}
              </div>
            ) : null}
            {shop.order ? (
              <div className="vendor-cloud-order">
                <p>طلب {shop.order.number}: <strong>{shop.order.amount} شيكل</strong> {shop.order.kind === "Add" ? "إضافة حتى نهاية المدة، ليصبح" : "عن شهر:"} {shop.order.devices} أجهزة و{shop.order.points} فروع</p>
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
            {shop.state === "Creating" ? null : (
              <div className="vendor-actions">
                {row.paid && shop.state !== "Expired" ? null : <button type="button" className="primary-button" onClick={() => { setPaying(true); setEditing(accountId); }}>حوّله إلى مدفوع</button>}
                <button type="button" className="ghost-button" onClick={() => { setPaying(false); setEditing(accountId); }}>تعديل المحل</button>
              </div>
            )}
              </>
            )}
          </article>
          );
        })}
      </div>
    </section>
  );
}
