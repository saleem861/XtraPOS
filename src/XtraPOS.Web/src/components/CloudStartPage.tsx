import { Minus, MonitorSmartphone, Plus, Store } from "lucide-react";
import QRCode from "qrcode";
import { useEffect, useRef, useState, type ReactNode } from "react";
import { readFollowerDevice, saveFollowerDevice } from "../api/centralHost";
import {
  clearCloudEntry,
  cloudAddAmount,
  cloudDay,
  CloudEntryExpiredError,
  cloudPoints,
  cloudStatus,
  createCloudShop,
  openCloudShop,
  orderCloud,
  savedCloudEntry,
  startCloudEntry,
  waitCloudEntry,
  type CloudEntry,
  type CloudOpened,
  type CloudPoint,
  type CloudShop,
  type CloudStatus,
  type CloudView,
} from "../api/cloud";
import { mobilePlatform, type MobilePlatform } from "../centralHost/mobile";
import { saveSignedIn } from "../offline/offlineLogin";
import { MembershipPhoneShell, type MembershipTone } from "./MembershipPhoneShell";
import "./cloudStart.css";

type Step =
  | { kind: "loading" }
  | { kind: "closed"; message: string }
  | { kind: "send"; entry: CloudEntry }
  | { kind: "waiting"; entry: CloudEntry }
  | { kind: "setup"; entry: CloudEntry }
  | { kind: "staff"; entry: CloudEntry; view: CloudView }
  | { kind: "working"; title: string; text: string }
  | { kind: "shop"; entry: CloudEntry; view: CloudView; fresh?: boolean }
  | { kind: "subscribe"; entry: CloudEntry; view: CloudView; add?: boolean }
  | { kind: "points"; entry: CloudEntry; view: CloudView; points: CloudPoint[] }
  | { kind: "devices"; entry: CloudEntry; view: CloudView; points: NonNullable<CloudOpened["points"]>; shopId?: string }
  | { kind: "branches"; entry: CloudEntry; view: CloudView; branches: NonNullable<CloudOpened["branches"]>; shopId?: string };

type Choice = { shopId?: string; branchId?: string; replaceDeviceId?: string };

const pause = (ms: number) => new Promise((resolve) => window.setTimeout(resolve, ms));
const count = (value: number, one: string, two: string, few: string, many: string) =>
  value === 1 ? one : value === 2 ? two : value <= 10 ? `${value} ${few}` : `${value} ${many}`;
const devicesText = (value: number) => count(value, "جهاز واحد", "جهازان", "أجهزة", "جهازاً");
const pointsText = (value: number) => count(value, "نقطة واحدة", "نقطتان", "نقاط", "نقطة");

/**
 * «افتح محلك» (المالك 30 ديسمبر 2026): رقم الهاتف وحده برسالة واتساب. الهاتف زر يفتح واتساب، والحاسوب رمز QR.
 * بعد وصول الرسالة: عدد النقاط والأجهزة، ثم تجربة أو اشتراك، ثم يعمل هذا الجهاز على المحل. ومن له محل يفتحه أو يجدد أو يلغي من هنا.
 */
export function CloudStartPage({ mobile = mobilePlatform(), navigate = (url: string) => window.location.assign(url) }: {
  mobile?: MobilePlatform;
  navigate?: (url: string) => void;
}) {
  const [status, setStatus] = useState<CloudStatus | null>(null);
  const [step, setStep] = useState<Step>({ kind: "loading" });
  const [error, setError] = useState("");
  const [qr, setQr] = useState("");
  const platform = mobile ?? "windows";
  const started = useRef(false);

  useEffect(() => {
    if (started.current) return;
    started.current = true;
    void begin();
  }, []);

  async function begin(message = "") {
    setError(message);
    setStep({ kind: "loading" });
    try {
      const next = await cloudStatus();
      setStatus(next);
      if (!next.available) {
        setStep({ kind: "closed", message: "التسجيل غير متاح الآن. حاول بعد قليل." });
        return;
      }
      const saved = message ? null : savedCloudEntry();
      setStep(saved && mobile ? { kind: "waiting", entry: saved } : { kind: "send", entry: saved ?? await startCloudEntry() });
    } catch (failure) {
      setStep({ kind: "closed", message: text(failure) });
    }
  }

  function text(failure: unknown) {
    return failure instanceof Error && failure.message ? failure.message : "حدث خطأ. أعد المحاولة.";
  }

  function fail(failure: unknown, back: Step) {
    if (failure instanceof CloudEntryExpiredError) {
      clearCloudEntry();
      void begin(text(failure));
      return;
    }
    setError(text(failure));
    setStep(back);
  }

  const entry = step.kind === "send" || step.kind === "waiting" ? step.entry : null;

  useEffect(() => {
    if (!entry || mobile) return;
    let stop = false;
    void QRCode.toDataURL(entry.link, { width: 480, margin: 1, color: { dark: "#0b3f6b", light: "#ffffff" } }).then((image) => { if (!stop) setQr(image); });
    return () => { stop = true; };
  }, [entry?.id, mobile]);

  // انتظار الرسالة: سؤال مفتوح على الخادم يجيب لحظة وصولها، ويُعاد وحده بعد العودة من واتساب.
  useEffect(() => {
    if (!entry) return;
    const waiting = entry;
    let stop = false;
    async function listen() {
      while (!stop) {
        if (document.hidden) {
          await pause(400);
          continue;
        }
        try {
          const view = await waitCloudEntry(waiting.id);
          if (stop) return;
          if (view.status === "NoNumber") {
            setError("وصلت الرسالة دون رقمك، لأن واتساب يخفيه. أرسلها من واتساب يظهر رقمه.");
            await pause(3000);
          } else if (view.status === "Verified") {
            setError("");
            setStep(view.shop && view.shop.state !== "Creating" ? { kind: "shop", entry: waiting, view } : view.staffOf?.length ? { kind: "staff", entry: waiting, view } : { kind: "setup", entry: waiting });
            return;
          } else {
            // خادم أو وسيط يجيب فوراً بدل الانتظار: لا تُغرقه الأسئلة.
            await pause(300);
          }
        } catch (failure) {
          if (stop) return;
          if (failure instanceof CloudEntryExpiredError) {
            clearCloudEntry();
            // رمز QR على حاسوب مفتوح يتجدد وحده بلا رسالة.
            void begin(mobile ? text(failure) : "");
            return;
          }
          await pause(2000);
        }
      }
    }
    void listen();
    return () => { stop = true; };
  }, [entry?.id]);

  async function create(current: Extract<Step, { kind: "setup" }>, shop: { shopName: string; points: number; devices: number; buy: boolean }) {
    setError("");
    setStep({ kind: "working", title: "نجهّز محلك", text: "ننشئ قاعدة بيانات خاصة بك. لحظات قليلة." });
    try {
      setStep({ kind: "shop", entry: current.entry, view: await createCloudShop(current.entry.id, shop), fresh: true });
    } catch (failure) {
      fail(failure, current);
    }
  }

  async function order(current: Extract<Step, { kind: "subscribe" }>, points: number, devices: number) {
    setError("");
    setStep({ kind: "working", title: "نجهّز طلبك", text: "لحظة واحدة." });
    try {
      setStep({ kind: "shop", entry: current.entry, view: await orderCloud(current.entry.id, points, devices, current.add) });
    } catch (failure) {
      fail(failure, current);
    }
  }

  async function names(current: Extract<Step, { kind: "shop" }>) {
    setError("");
    try {
      setStep({ kind: "points", entry: current.entry, view: current.view, points: await cloudPoints(current.entry.id) });
    } catch (failure) {
      fail(failure, current);
    }
  }

  async function open(entry: CloudEntry, view: CloudView, back: Step, choice: Choice = {}) {
    setError("");
    setStep({ kind: "working", title: choice.shopId ? "نفتح المحل" : "نفتح محلك", text: "لحظة واحدة." });
    try {
      const answer = await openCloudShop(entry.id, { platform, ...choice });
      if (answer.full) setStep({ kind: "devices", entry, view, points: answer.points ?? [], shopId: choice.shopId });
      else if (answer.branches) setStep({ kind: "branches", entry, view, branches: answer.branches, shopId: choice.shopId });
      else if (answer.session) {
        clearCloudEntry();
        const session = { ...answer.session, follower: true };
        saveFollowerDevice(session);
        // بلا مستخدم: مدير أضافه صاحب المحل، يكتب كلمة مروره بعد ربط الجهاز.
        if (answer.user) await saveSignedIn(session.deviceId, answer.user.userId).catch(() => undefined);
        navigate("/");
      }
    } catch (failure) {
      fail(failure, back);
    }
  }

  const problem = error ? <p className="cloud-error" role="alert">{error}</p> : null;

  if (step.kind === "loading" || step.kind === "working") {
    return (
      <Shell tone="wait" title={step.kind === "working" ? step.title : "لحظة واحدة"}>
        {step.kind === "working" ? <p className="mp-text" role="status">{step.text}</p> : null}
      </Shell>
    );
  }

  if (step.kind === "closed") {
    return (
      <Shell tone="error" title="تعذر البدء">
        <p className="mp-text">{step.message}</p>
        <div className="mp-actions"><button className="mp-button" type="button" onClick={() => void begin()}>إعادة المحاولة</button></div>
      </Shell>
    );
  }

  if (step.kind === "send" && mobile) {
    return (
      <Shell tone="welcome" title="افتح محلك على VellPOS">
        <p className="mp-text">رقم هاتفك يكفي. أرسل لنا رسالة جاهزة على واتساب، ثم ارجع إلى هنا.</p>
        {problem}
        <div className="mp-actions">
          <a className="mp-button is-whatsapp" href={step.entry.link} onClick={() => setStep({ kind: "waiting", entry: step.entry })}>إرسال رسالة واتساب</a>
        </div>
        <p className="cloud-hint">لك محل عندنا أو تعمل في محل؟ الرسالة نفسها تفتحه.</p>
      </Shell>
    );
  }

  if (step.kind === "send") {
    return (
      <Shell tone="welcome" title="افتح محلك على VellPOS" wide>
        <div className="cloud-scan">
          <div className="cloud-qr">{qr ? <img src={qr} alt="رمز QR يفتح واتساب برسالة جاهزة" /> : null}</div>
          <div className="cloud-scan-text">
            <ol className="cloud-steps">
              <li>افتح كاميرا هاتفك ووجّهها إلى الرمز.</li>
              <li>أرسل الرسالة الجاهزة على واتساب.</li>
              <li>تكمل هنا وحدها، ورقمك هو حسابك.</li>
            </ol>
            <div className="cloud-listening" role="status">
              <span className="cloud-radar" aria-hidden="true"><i /><i /><span><b /><b /><b /></span></span>
              <strong>بانتظار رسالتك على واتساب</strong>
            </div>
            {problem}
            <a className="mp-button is-quiet" href={step.entry.link} target="_blank" rel="noreferrer">واتساب مفتوح على هذا الحاسوب</a>
          </div>
        </div>
      </Shell>
    );
  }

  if (step.kind === "waiting") {
    return (
      <Shell tone="wait" title="بانتظار رسالتك">
        <p className="mp-text" role="status">أرسل الرسالة الجاهزة كما هي، ثم ارجع إلى هنا. نكمل وحدنا لحظة وصولها.</p>
        {problem}
        <div className="mp-actions">
          <a className="mp-button is-whatsapp" href={step.entry.link}>فتح واتساب مرة أخرى</a>
          <button className="mp-button is-quiet" type="button" onClick={() => { clearCloudEntry(); void begin(" "); }}>البدء من جديد</button>
        </div>
      </Shell>
    );
  }

  if (step.kind === "setup") {
    return status?.newShops === false
      ? <Shell tone="info" title="تم التحقق من رقمك"><p className="mp-text">فتح محلات جديدة غير متاح الآن. حاول بعد قليل.</p></Shell>
      : <Setup status={status!} problem={problem} onCreate={(shop) => void create(step, shop)} />;
  }

  if (step.kind === "staff") {
    const shops = step.view.staffOf ?? [];
    return (
      <Shell tone="success" title="أهلاً بك" shop={shops.length === 1 ? { shopName: shops[0].shopName } : undefined} shopLabel="تعمل في">
        <p className="mp-text">{shops.length === 1 ? "رقمك مسجل عند صاحب المحل." : "رقمك مسجل في أكثر من محل. اختر المحل الذي يعمل عليه هذا الجهاز."}</p>
        {problem}
        {shops.length > 1 ? (
          <div className="cloud-list">
            {shops.map((item) => (
              <button key={item.shopId} type="button" onClick={() => void open(step.entry, step.view, step, { shopId: item.shopId })}>
                <Store aria-hidden="true" />
                <span><strong>{item.shopName}</strong></span>
              </button>
            ))}
          </div>
        ) : null}
        <div className="mp-actions">
          {shops.length === 1 ? <button className="mp-button" type="button" onClick={() => void open(step.entry, step.view, step, { shopId: shops[0].shopId })}>ادخل على هذا الجهاز</button> : null}
          <button className="mp-button is-quiet" type="button" onClick={() => { setError(""); setStep({ kind: "setup", entry: step.entry }); }}>أريد فتح محل خاص بي</button>
        </div>
      </Shell>
    );
  }

  if (step.kind === "subscribe") {
    const current = step.view.shop!;
    const back = <button className="mp-button is-quiet" type="button" onClick={() => { setError(""); setStep({ kind: "shop", entry: step.entry, view: step.view }); }}>رجوع</button>;
    if (step.add) {
      return (
        <Shell tone="welcome" title="إضافة جهاز أو فرع" shop={current}>
          <Counts
            key="add"
            status={status!}
            points={current.points}
            devices={current.devices}
            least={{ points: current.points, devices: current.devices }}
            render={(points, devices) => {
              const amount = cloudAddAmount(status!.pricePerDevice, devices - current.devices, current.daysLeft ?? 30);
              return (
                <>
                  <p className="cloud-hint">كاشير ثانٍ في المحل نفسه: زد الأجهزة. محل أو فرع جديد بكمياته وجراره: زد النقاط.</p>
                  {amount ? <p className="cloud-state">تدفع الآن {amount} شيكل عن الأيام الباقية حتى {cloudDay(current.until)}، ثم {devices * status!.pricePerDevice} شيكل كل شهر.</p> : null}
                  {problem}
                  <div className="mp-actions">
                    <button className="mp-button" type="button" disabled={points === current.points && devices === current.devices} onClick={() => void order(step, points, devices)}>
                      {amount ? `اطلب الإضافة: ${amount} شيكل` : "أضف الفرع مجاناً"}
                    </button>
                    {back}
                  </div>
                </>
              );
            }}
          />
        </Shell>
      );
    }
    return (
      <Shell tone="welcome" title="اشتراك شهري" shop={current}>
        <Counts
          status={status!}
          points={current.order?.points ?? current.points}
          devices={Math.max(current.order?.devices ?? current.devices, 1)}
          render={(points, devices) => (
            <>
              {problem}
              <div className="mp-actions">
                <button className="mp-button" type="button" onClick={() => void order(step, points, devices)}>اطلب الاشتراك: {devices * status!.pricePerDevice} شيكل في الشهر</button>
                {back}
              </div>
            </>
          )}
        />
      </Shell>
    );
  }

  if (step.kind === "points") {
    return (
      <Points
        points={step.points}
        onSave={(branchId, name) => cloudPoints(step.entry.id, { branchId, name })}
        onBack={() => { setError(""); setStep({ kind: "shop", entry: step.entry, view: step.view }); }}
      />
    );
  }

  if (step.kind === "devices") {
    return (
      <Shell tone="info" title="اكتمل عدد أجهزتك">
        <p className="mp-text">{step.shopId ? "" : `اشتراكك يشمل ${devicesText(step.view.shop!.devices)}. `}اختر الجهاز الذي يأخذ هذا الجهاز مكانه، فيخرج منه.</p>
        {problem}
        <div className="cloud-list">
          {step.points.map((point) => (
            <button key={point.deviceId} type="button" onClick={() => void open(step.entry, step.view, step, { shopId: step.shopId, replaceDeviceId: point.deviceId })}>
              <MonitorSmartphone aria-hidden="true" />
              <span><strong>{point.deviceName}</strong><small>{point.branchName}</small></span>
            </button>
          ))}
        </div>
        <div className="mp-actions">
          {step.shopId ? null : <button className="mp-button" type="button" onClick={() => setStep({ kind: "subscribe", entry: step.entry, view: step.view, add: step.view.shop!.state === "Active" })}>أضف جهازاً إلى الاشتراك</button>}
          <button className="mp-button is-quiet" type="button" onClick={() => setStep({ kind: step.shopId ? "staff" : "shop", entry: step.entry, view: step.view })}>رجوع</button>
        </div>
      </Shell>
    );
  }

  if (step.kind === "branches") {
    return (
      <Shell tone="info" title="أين يعمل هذا الجهاز؟">
        {problem}
        <div className="cloud-list">
          {step.branches.map((branch) => (
            <button key={branch.branchId} type="button" onClick={() => void open(step.entry, step.view, step, { shopId: step.shopId, branchId: branch.branchId })}>
              <Store aria-hidden="true" />
              <span><strong>{branch.branchName}</strong></span>
            </button>
          ))}
        </div>
      </Shell>
    );
  }

  const shop = step.view.shop!;
  const linked = readFollowerDevice();
  const elsewhere = linked && linked.businessId !== step.view.shopId ? linked.businessDisplayName ?? linked.businessName ?? "محل آخر" : null;
  const stopped = shop.state === "Expired" || shop.state === "Suspended";
  return (
    <Shell tone={stopped ? "info" : "success"} title={step.fresh ? "محلك جاهز" : stopped ? "الاشتراك متوقف" : "أهلاً بك"} shop={shop}>
      <p className="cloud-state">{stateText(shop)}</p>
      {shop.order ? (
        <section className="cloud-order" aria-label="طلب الاشتراك">
          <strong>{shop.order.amount} شيكل</strong>
          <span>طلب رقم {shop.order.number}: {devicesText(shop.order.devices)}، {pointsText(shop.order.points)}، {shop.order.kind === "Add" ? `عن الأيام الباقية حتى ${cloudDay(shop.until)}` : "لمدة شهر"}</span>
          <p>{step.view.transferText || "نرسل لك طريقة الدفع على واتساب."}</p>
          {step.view.receiptLink ? <a className="mp-button is-whatsapp" href={step.view.receiptLink} target={mobile ? undefined : "_blank"} rel="noreferrer">إرسال إشعار التحويل</a> : null}
        </section>
      ) : null}
      {elsewhere && !stopped ? <p className="cloud-warning">هذا الجهاز مربوط الآن بـ«{elsewhere}». فتح محلك هنا يفصله عنه.</p> : null}
      {problem}
      <div className="mp-actions">
        {stopped ? null : (
          <button className="mp-button" type="button" onClick={() => void open(step.entry, step.view, step)}>{elsewhere ? "افصله وافتح محلي هنا" : "افتح المحل على هذا الجهاز"}</button>
        )}
        {shop.state !== "Suspended" && !step.fresh ? (
          <button className={stopped && !shop.order ? "mp-button" : "mp-button is-outline"} type="button" onClick={() => { setError(""); setStep({ kind: "subscribe", entry: step.entry, view: step.view }); }}>
            {shop.order?.kind === "Month" ? "تعديل الطلب" : shop.state === "Trial" ? "اشترك الآن" : "تجديد الاشتراك"}
          </button>
        ) : null}
        {shop.state === "Active" ? (
          <div className="cloud-pair">
            <button className="mp-button is-outline" type="button" onClick={() => { setError(""); setStep({ kind: "subscribe", entry: step.entry, view: step.view, add: true }); }}>إضافة جهاز أو فرع</button>
            <button className="mp-button is-outline" type="button" onClick={() => void names(step)}>أسماء الفروع</button>
          </div>
        ) : null}
        {!shop.cancelled && !step.fresh && !stopped && step.view.cancelLink ? (
          <a className="mp-button is-quiet" href={step.view.cancelLink} target={mobile ? undefined : "_blank"} rel="noreferrer">إلغاء الاشتراك برسالة واتساب</a>
        ) : null}
      </div>
    </Shell>
  );
}

function stateText(shop: CloudShop): string {
  const until = cloudDay(shop.until);
  const end = shop.cancelled ? " أُلغي التجديد، ويعمل المحل حتى ذلك اليوم." : "";
  switch (shop.state) {
    case "Trial": return `تجربة مجانية حتى ${until}: جهاز واحد ونقطة واحدة.${end}`;
    case "Expired": return `انتهى يوم ${until}. بياناتك محفوظة، وتعود فور وصول الاشتراك.`;
    case "Suspended": return "هذا الاشتراك موقوف. راسلنا على واتساب.";
    default: return `${until ? `يعمل حتى ${until}: ` : ""}${devicesText(shop.devices)}، ${pointsText(shop.points)}.${end}`;
  }
}

function Setup({ status, problem, onCreate }: {
  status: CloudStatus;
  problem: ReactNode;
  onCreate: (shop: { shopName: string; points: number; devices: number; buy: boolean }) => void;
}) {
  const [shopName, setShopName] = useState("");
  const [buy, setBuy] = useState(false);
  const ready = shopName.trim().length >= 2;
  return (
    <Shell tone="success" title="تم التحقق من رقمك">
      <label className="cloud-field">
        <span>اسم المحل</span>
        <input value={shopName} maxLength={80} autoComplete="organization" onChange={(event) => setShopName(event.target.value)} />
      </label>
      <Counts
        status={status}
        points={1}
        devices={1}
        render={(points, devices) => (
          <>
            <div className="cloud-plans" role="radiogroup" aria-label="طريقة البدء">
              <button type="button" role="radio" aria-checked={!buy} onClick={() => setBuy(false)}>
                <strong>تجربة {status.trialDays} أيام</strong>
                <span>مجاناً، بجهاز واحد ونقطة واحدة</span>
              </button>
              <button type="button" role="radio" aria-checked={buy} onClick={() => setBuy(true)}>
                <strong>{devices * status.pricePerDevice} شيكل في الشهر</strong>
                <span>{status.pricePerDevice} شيكل لكل جهاز</span>
              </button>
            </div>
            {!buy && devices + points > 2 ? <p className="cloud-hint">تبدأ التجربة بجهاز واحد ونقطة واحدة، والباقي يعمل بعد الاشتراك.</p> : null}
            {buy ? <p className="cloud-hint">يعمل محلك الآن بجهاز واحد، والباقي عند وصول المبلغ.</p> : null}
            {problem}
            <p className="cloud-hint">موظف في محل؟ اطلب من صاحبه إضافة رقمك في «إدارة المستخدمين»، ثم أعد الدخول.</p>
            <div className="mp-actions">
              <button className="mp-button" type="button" disabled={!ready} onClick={() => onCreate({ shopName: shopName.trim(), points: buy ? points : 1, devices: buy ? devices : 1, buy })}>
                {buy ? "اشترك وافتح المحل" : "ابدأ التجربة"}
              </button>
            </div>
          </>
        )}
      />
    </Shell>
  );
}

/** أسماء الفروع كما تظهر في البيع والتقارير. */
function Points({ points: first, onSave, onBack }: { points: CloudPoint[]; onSave: (branchId: string, name: string) => Promise<CloudPoint[]>; onBack: () => void }) {
  const [points, setPoints] = useState(first);
  const [drafts, setDrafts] = useState<Record<string, string>>({});
  const [error, setError] = useState("");
  const [saving, setSaving] = useState(false);
  const changed = points.filter((point) => drafts[point.branchId] !== undefined && drafts[point.branchId].trim() !== point.branchName);

  async function save() {
    setSaving(true);
    setError("");
    try {
      for (const point of changed) setPoints(await onSave(point.branchId, drafts[point.branchId]));
      setDrafts({});
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "تعذر الحفظ.");
    } finally {
      setSaving(false);
    }
  }

  return (
    <Shell tone="info" title="أسماء الفروع">
      {points.map((point, index) => (
        <label key={point.branchId} className="cloud-field">
          <span>الفرع {index + 1}</span>
          <input value={drafts[point.branchId] ?? point.branchName} maxLength={80} onChange={(event) => setDrafts({ ...drafts, [point.branchId]: event.target.value })} />
        </label>
      ))}
      {error ? <p className="cloud-error" role="alert">{error}</p> : null}
      <div className="mp-actions">
        <button className="mp-button" type="button" disabled={saving || changed.length === 0} onClick={() => void save()}>{saving ? "جاري الحفظ..." : "حفظ"}</button>
        <button className="mp-button is-quiet" type="button" onClick={onBack}>رجوع</button>
      </div>
    </Shell>
  );
}

/** عدد النقاط والأجهزة. كل نقطة تحتاج جهازاً، فزيادة النقاط ترفع الأجهزة معها. */
function Counts({ status, points: firstPoints, devices: firstDevices, least = { points: 1, devices: 1 }, render }: { least?: { points: number; devices: number }; status: CloudStatus; points: number; devices: number; render: (points: number, devices: number) => ReactNode }) {
  const [points, setPoints] = useState(firstPoints);
  const [devices, setDevices] = useState(Math.max(firstDevices, firstPoints));
  return (
    <>
      <div className="cloud-counts">
        <Stepper label="نقاط البيع أو التوزيع" value={points} min={least.points} max={status.maxCount} onChange={(value) => { setPoints(value); if (devices < value) setDevices(value); }} />
        <Stepper label="الأجهزة العاملة" value={devices} min={least.devices} max={status.maxCount} onChange={(value) => { setDevices(value); if (points > value) setPoints(Math.max(value, least.points)); }} />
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

function Shell({ tone, title, shop, shopLabel = "محلك", wide = false, children }: { tone: MembershipTone; title: string; shop?: Pick<CloudShop, "shopName">; shopLabel?: string; wide?: boolean; children?: ReactNode }) {
  return (
    <div className={wide ? "cloud-page is-wide" : "cloud-page"}>
      <MembershipPhoneShell tone={tone} title={title} shop={shop ? { name: shop.shopName } : null} shopLabel={shopLabel} foot="VellPOS">{children}</MembershipPhoneShell>
    </div>
  );
}
