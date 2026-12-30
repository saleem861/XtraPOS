import { Minus, Plus } from "lucide-react";
import { useState, type ReactNode } from "react";
import { cloudAddAmount, cloudDay, type CloudShop, type CloudStatus } from "../api/cloud";
import "./cloudStart.css";

// ما تشترك فيه صفحة «افتح محلك» و«اشتراكي» داخل البرنامج.

const count = (value: number, one: string, two: string, few: string, many: string) =>
  value === 1 ? one : value === 2 ? two : value <= 10 ? `${value} ${few}` : `${value} ${many}`;
export const devicesText = (value: number) => count(value, "جهاز واحد", "جهازان", "أجهزة", "جهازاً");
export const branchesText = (value: number) => count(value, "فرع واحد", "فرعان", "فروع", "فرعاً");

export function stateText(shop: CloudShop): string {
  const until = cloudDay(shop.until);
  const end = shop.cancelled ? " أُلغي التجديد، ويعمل المحل حتى ذلك اليوم." : "";
  switch (shop.state) {
    case "Trial": return `تجربة مجانية حتى ${until}: جهاز واحد في فرع واحد.${end}`;
    case "Expired": return `انتهى يوم ${until}. بياناتك محفوظة، وتعود فور وصول الاشتراك.`;
    case "Suspended": return "هذا الاشتراك موقوف. راسلنا على واتساب.";
    default: return `${until ? `يعمل حتى ${until}: ` : ""}${devicesText(shop.devices)}، ${branchesText(shop.points)}.${end}`;
  }
}

/** المبلغ وطريقة الدفع: خدمة فُعّلت ومعه 24 ساعة للتحويل، أو طلب ينتظر وصول المبلغ. */
export function CloudPayment({ shop, transferText, receiptLink }: { shop: CloudShop; transferText?: string | null; receiptLink?: string | null }) {
  const { claim, order } = shop;
  return (
    <>
      {claim ? (
        <section className="cloud-order is-done" aria-label="الخدمة المدفوعة" role="status">
          <b>تم تفعيل خدمتك حتى التحقق من وصول الحوالة.</b>
          <p>معك 24 ساعة لتحويل <strong>{claim.amount} شيكل</strong>{transferText ? ` ${transferText}` : ". نرسل لك طريقة الدفع على واتساب."}</p>
        </section>
      ) : null}
      {order ? (
        <section className="cloud-order" aria-label="طلب الاشتراك">
          <strong>{order.amount} شيكل</strong>
          <span>طلب رقم {order.number}: {devicesText(order.devices)}، {branchesText(order.points)}، {order.kind === "Add" ? `عن الأيام الباقية حتى ${cloudDay(shop.until)}` : "لمدة شهر"}</span>
          <p>{transferText ? `التحويل ${transferText}` : "نرسل لك طريقة الدفع على واتساب."}</p>
          <p>يعمل هذا الطلب بعد وصول المبلغ.</p>
          {receiptLink ? <a className="mp-button is-whatsapp" href={receiptLink} target="_blank" rel="noreferrer">إرسال إشعار التحويل</a> : null}
        </section>
      ) : null}
    </>
  );
}

/** اختيار الأعداد ثم «تفعيل الخدمة المدفوعة»، أو إضافة لاشتراك يعمل عن أيامه الباقية. */
export function CloudOrderForm({ shop, price, maxCount, add = false, busy = false, problem, onOrder, onBack }: {
  shop: CloudShop;
  price: number;
  maxCount: number;
  add?: boolean;
  busy?: boolean;
  problem: ReactNode;
  onOrder: (points: number, devices: number) => void;
  onBack: () => void;
}) {
  const now = shop.trusted === false ? "يعمل بعد وصول المبلغ." : "يعمل فوراً، ومعك 24 ساعة لتحويل المبلغ.";
  const running = shop.state === "Active";
  return (
    <Counts
      status={{ maxCount }}
      points={add ? shop.points : shop.order?.points ?? shop.points}
      devices={add ? shop.devices : Math.max(shop.order?.devices ?? shop.devices, 1)}
      least={add ? { points: shop.points, devices: shop.devices } : undefined}
      render={(points, devices) => {
        const amount = add ? cloudAddAmount(price, devices - shop.devices, shop.daysLeft ?? 30) : devices * price;
        return (
          <>
            {add ? <p className="cloud-hint">نقطة بيع ثانية في الفرع نفسه: زد الأجهزة فقط. فرع أو مخزن جديد ببضاعته وحده: زد الفروع.</p> : null}
            <p className="cloud-state">
              {add
                ? amount ? `تدفع الآن ${amount} شيكل عن الأيام الباقية حتى ${cloudDay(shop.until)}، ثم ${devices * price} شيكل كل شهر. ` : "الفروع بلا رسوم."
                : `${devicesText(devices)}: ${amount} شيكل في الشهر، بحوالة. `}
              {amount ? now : null}
            </p>
            {problem}
            <div className="mp-actions">
              <button className="mp-button" type="button" disabled={busy || (add && points === shop.points && devices === shop.devices)} onClick={() => onOrder(points, devices)}>
                {add ? amount ? `إضافة: ${amount} شيكل` : "أضف الفرع مجاناً" : running ? `تجديد الاشتراك: ${amount} شيكل` : "تفعيل الخدمة المدفوعة"}
              </button>
              <button className="mp-button is-quiet" type="button" disabled={busy} onClick={onBack}>رجوع</button>
            </div>
          </>
        );
      }}
    />
  );
}

/** عدد الأجهزة والفروع. كل فرع يحتاج جهازاً، فزيادة الفروع ترفع الأجهزة معها. */
export function Counts({ status, points: firstPoints, devices: firstDevices, least = { points: 1, devices: 1 }, render }: { least?: { points: number; devices: number }; status: Pick<CloudStatus, "maxCount">; points: number; devices: number; render: (points: number, devices: number) => ReactNode }) {
  const [points, setPoints] = useState(firstPoints);
  const [devices, setDevices] = useState(Math.max(firstDevices, firstPoints));
  return (
    <>
      <div className="cloud-counts">
        <Stepper label="الأجهزة (نقاط البيع)" value={devices} min={least.devices} max={status.maxCount} onChange={(value) => { setDevices(value); if (points > value) setPoints(Math.max(value, least.points)); }} />
        <Stepper label="الفروع أو المخازن" value={points} min={least.points} max={status.maxCount} onChange={(value) => { setPoints(value); if (devices < value) setDevices(value); }} />
      </div>
      {render(points, devices)}
    </>
  );
}

function Stepper({ label, value, min, max, onChange }: { label: string; value: number; min: number; max: number; onChange: (value: number) => void }) {
  return (
    <div className="cloud-stepper" role="group" aria-label={label}>
      <span>{label}</span>
      <div>
        <button type="button" aria-label={`إنقاص ${label}`} disabled={value <= min} onClick={() => onChange(value - 1)}><Minus aria-hidden="true" /></button>
        <output>{value}</output>
        <button type="button" aria-label={`زيادة ${label}`} disabled={value >= max} onClick={() => onChange(value + 1)}><Plus aria-hidden="true" /></button>
      </div>
    </div>
  );
}
