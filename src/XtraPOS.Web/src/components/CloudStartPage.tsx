import { MonitorSmartphone, Pencil, Store } from "lucide-react";
import QRCode from "qrcode";
import { useEffect, useRef, useState, type ReactNode } from "react";
import { readFollowerDevice, saveFollowerDevice } from "../api/centralHost";
import {
  clearCloudEntry,
  CloudEntryExpiredError,
  cloudPoints,
  cloudStatus,
  createCloudShop,
  markCloudEntrySent,
  openCloudShop,
  rememberShopDevice,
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
import { CloudOrderForm, CloudPayment, Counts, devicesText, branchesText, stateText } from "./CloudParts";
import { MembershipPhoneShell, type MembershipTone } from "./MembershipPhoneShell";
import "./cloudStart.css";

type Step =
  | { kind: "loading" }
  | { kind: "closed"; message: string }
  | { kind: "send"; entry: CloudEntry }
  | { kind: "waiting"; entry: CloudEntry }
  | { kind: "setup"; entry: CloudEntry; back?: Step }
  | { kind: "staff"; entry: CloudEntry; view: CloudView }
  | { kind: "working"; title: string; text: string }
  | { kind: "shop"; entry: CloudEntry; view: CloudView; fresh?: boolean }
  | { kind: "subscribe"; entry: CloudEntry; view: CloudView; add?: boolean }
  | { kind: "points"; entry: CloudEntry; view: CloudView; points: CloudPoint[] }
  | { kind: "devices"; entry: CloudEntry; view: CloudView; points: NonNullable<CloudOpened["points"]>; shopId?: string }
  | { kind: "branches"; entry: CloudEntry; view: CloudView; branches: NonNullable<CloudOpened["branches"]>; canRename: boolean; shopId?: string };

type Choice = { shopId?: string; branchId?: string; replaceDeviceId?: string };

type NewShop = { shopName: string; pointNames: string[]; points: number; devices: number; buy: boolean };

/** المحل المختار من محلات الرقم، بروابطه هو. */
function pick(view: CloudView, shopId = view.shopId): CloudView {
  const owned = view.shops?.find((item) => item.shopId === shopId);
  return owned ? { ...view, ...owned } : view;
}

const pause = (ms: number) => new Promise((resolve) => window.setTimeout(resolve, ms));
/**
 * «افتح محلك» (المالك 30 ديسمبر 2026): رقم الهاتف وحده برسالة واتساب. الهاتف زر يفتح واتساب، والحاسوب رمز QR.
 * بعد وصول الرسالة: عدد الأجهزة والفروع، ثم تجربة أو اشتراك، ثم يعمل هذا الجهاز على المحل. ومن له محل يفتحه أو يجدد أو يلغي من هنا.
 */
export function CloudStartPage({ mobile = mobilePlatform(), navigate = (url: string) => window.location.assign(url) }: {
  mobile?: MobilePlatform;
  navigate?: (url: string) => void;
}) {
  const [status, setStatus] = useState<CloudStatus | null>(null);
  const [step, setStep] = useState<Step>({ kind: "loading" });
  const [error, setError] = useState("");
  const [qr, setQr] = useState("");
  const [phone, setPhone] = useState("");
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
            setPhone(view.phone ?? "");
            setStep(view.shop && view.shop.state !== "Creating" ? { kind: "shop", entry: waiting, view: pick(view) } : view.shops?.length || view.staffOf?.length ? { kind: "staff", entry: waiting, view } : { kind: "setup", entry: waiting });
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

  async function create(current: Extract<Step, { kind: "setup" }>, shop: NewShop) {
    setError("");
    setStep({ kind: "working", title: "نجهّز محلك", text: "ننشئ قاعدة بيانات خاصة بك. لحظات قليلة." });
    try {
      setStep({ kind: "shop", entry: current.entry, view: pick(await createCloudShop(current.entry.id, { ...shop, another: Boolean(current.back) })), fresh: true });
    } catch (failure) {
      fail(failure, current);
    }
  }

  async function order(current: Extract<Step, { kind: "subscribe" }>, points: number, devices: number) {
    setError("");
    setStep({ kind: "working", title: "نفعّل طلبك", text: "لحظة واحدة." });
    try {
      setStep({ kind: "shop", entry: current.entry, view: pick(await orderCloud(current.entry.id, points, devices, current.add, current.view.shopId)) });
    } catch (failure) {
      fail(failure, current);
    }
  }

  async function names(current: Extract<Step, { kind: "shop" }>) {
    setError("");
    try {
      setStep({ kind: "points", entry: current.entry, view: current.view, points: await cloudPoints(current.entry.id, current.view.shopId) });
    } catch (failure) {
      fail(failure, current);
    }
  }

  async function open(entry: CloudEntry, view: CloudView, back: Step, choice: Choice = {}) {
    setError("");
    setStep({ kind: "working", title: choice.shopId ? "نفتح المحل" : "نفتح محلك", text: "لحظة واحدة." });
    try {
      const answer = await openCloudShop(entry.id, { platform, ...choice, shopId: choice.shopId ?? view.shopId ?? undefined });
      if (answer.full) setStep({ kind: "devices", entry, view, points: answer.points ?? [], shopId: choice.shopId });
      else if (answer.branches) setStep({ kind: "branches", entry, view, branches: answer.branches, canRename: Boolean(answer.canRename), shopId: choice.shopId });
      else if (answer.session) {
        clearCloudEntry();
        const session = { ...answer.session, follower: true };
        rememberShopDevice(choice.shopId ?? view.shopId, session);
        saveFollowerDevice(session);
        // بلا مستخدم: مدير أضافه صاحب المحل، يكتب كلمة مروره بعد ربط الجهاز.
        if (answer.user) await saveSignedIn(session.deviceId, answer.user.userId).catch(() => undefined);
        navigate("/");
      }
    } catch (failure) {
      fail(failure, back);
    }
  }

  /** التطبيق المثبت على الهاتف بلا زر رجوع من المتصفح، فلا يعلق المستخدم هنا. */
  const leave = mobile ? (
    <button className="mp-button is-quiet" type="button" onClick={() => { clearCloudEntry(); navigate("/"); }}>{readFollowerDevice() ? "رجوع إلى شاشة الدخول" : "رجوع"}</button>
  ) : null;

  const problem = error ? <p className="cloud-error" role="alert">{error}</p> : null;

  /** وصلت الرسالة من واتساب آخر بالخطأ (المالك 30 ديسمبر 2026): يُنسى الرقم وتبدأ رسالة جديدة. */
  const otherNumber = (
    <div className="cloud-number">
      {phone ? <span>رقمك: <bdi dir="ltr">{phone}</bdi></span> : null}
      <button className="mp-button is-outline" type="button" onClick={() => { clearCloudEntry(); setPhone(""); setQr(""); void begin(); }}>استخدام رقم آخر</button>
    </div>
  );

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
        <div className="mp-actions"><button className="mp-button" type="button" onClick={() => void begin()}>إعادة المحاولة</button>{leave}</div>
      </Shell>
    );
  }

  if (step.kind === "send" && mobile) {
    // جهاز مربوط جاء من شاشة الدخول: يريد حساباً أو شركة له، لا فتح محل جديد.
    const switching = readFollowerDevice() !== null;
    return (
      <Shell tone="welcome" title={switching ? "الدخول بواتساب" : "افتح محلك على VellPOS"}>
        <p className="mp-text">{switching ? "أرسل الرسالة الجاهزة من رقمك، ثم ارجع إلى هنا. تظهر لك أسماء شركاتك، فتختار ما تدخل إليه." : "رقم هاتفك يكفي. أرسل لنا رسالة جاهزة على واتساب، ثم ارجع إلى هنا."}</p>
        {problem}
        <div className="mp-actions">
          <a className="mp-button is-whatsapp" href={step.entry.link} onClick={() => { markCloudEntrySent(); setStep({ kind: "waiting", entry: step.entry }); }}>إرسال رسالة واتساب</a>
          {leave}
        </div>
        {switching ? null : <p className="cloud-hint">لك محل عندنا أو تعمل في محل؟ الرسالة نفسها تفتحه.</p>}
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
          <a className="mp-button is-whatsapp" href={step.entry.link} onClick={markCloudEntrySent}>فتح واتساب مرة أخرى</a>
          <button className="mp-button is-quiet" type="button" onClick={() => { clearCloudEntry(); void begin(); }}>البدء من جديد</button>
          {leave}
        </div>
      </Shell>
    );
  }

  if (step.kind === "setup") {
    return status?.newShops === false
      ? <Shell tone="info" title="تم التحقق من رقمك">{otherNumber}<p className="mp-text">فتح محلات جديدة غير متاح الآن. حاول بعد قليل.</p></Shell>
      : <Setup status={status!} problem={problem} number={step.back ? null : otherNumber} onCreate={(shop) => void create(step, shop)} onBack={step.back ? () => { setError(""); setStep(step.back!); } : undefined} />;
  }

  if (step.kind === "staff") {
    const shops = step.view.staffOf ?? [];
    const owned = step.view.shops ?? [];
    if (owned.length) {
      return (
        <Shell tone="success" title="محلاتك">
          {otherNumber}
          <p className="mp-text">اختر المحل أو الشركة التي تريد فتحها.</p>
          {problem}
          <div className="cloud-list">
            {owned.map((item) => (
              <button key={item.shopId} type="button" onClick={() => { setError(""); setStep({ kind: "shop", entry: step.entry, view: pick(step.view, item.shopId) }); }}>
                <Store aria-hidden="true" />
                <span><strong>{item.shop.shopName}</strong><small>{stateText(item.shop)}</small></span>
              </button>
            ))}
            {shops.map((item) => (
              <button key={item.shopId} type="button" onClick={() => void open(step.entry, step.view, step, { shopId: item.shopId })}>
                <Store aria-hidden="true" />
                <span><strong>{item.shopName}</strong><small>{item.owner ? "شركتك. تفتح على هذا الجهاز." : "تعمل فيه موظفاً. يفتح على هذا الجهاز."}</small></span>
              </button>
            ))}
          </div>
          <div className="mp-actions">
            <button className="mp-button is-outline" type="button" onClick={() => { setError(""); setStep({ kind: "setup", entry: step.entry, back: step }); }}>فتح محل جديد</button>
            {leave}
          </div>
        </Shell>
      );
    }
    return (
      <Shell tone="success" title="أهلاً بك" shop={shops.length === 1 ? { shopName: shops[0].shopName } : undefined} shopLabel={shops[0]?.owner ? "شركتك" : "تعمل في"}>
        {otherNumber}
        <p className="mp-text">{shops.length === 1 ? (shops[0].owner ? "رقمك مسجل لصاحب هذه الشركة." : "رقمك مسجل عند صاحب المحل.") : "رقمك مسجل في أكثر من محل. اختر المحل الذي يعمل عليه هذا الجهاز."}</p>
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
          {leave}
        </div>
      </Shell>
    );
  }

  if (step.kind === "subscribe") {
    const current = step.view.shop!;
    return (
      <Shell tone="welcome" title={step.add ? "إضافة جهاز أو فرع" : current.state === "Active" ? "تجديد الاشتراك" : "الخدمة المدفوعة"} shop={current}>
        <CloudOrderForm
          key={step.add ? "add" : "month"}
          shop={current}
          price={status!.pricePerDevice}
          maxCount={status!.maxCount}
          add={step.add}
          problem={problem}
          onOrder={(points, devices) => void order(step, points, devices)}
          onBack={() => { setError(""); setStep({ kind: "shop", entry: step.entry, view: step.view }); }}
        />
      </Shell>
    );
  }

  if (step.kind === "points") {
    return (
      <Points
        points={step.points}
        onSave={(branchId, name) => cloudPoints(step.entry.id, step.view.shopId, { branchId, name })}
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
        <p className="mp-text">يبيع هذا الجهاز من بضاعة المكان الذي تختاره.</p>
        {problem}
        <div className="cloud-list">
          {step.branches.map((branch) => (
            <BranchChoice
              key={branch.branchId}
              name={branch.branchName}
              unused={step.branches.length > 1 && Boolean(branch.isNew)}
              onChoose={() => void open(step.entry, step.view, step, { shopId: step.shopId, branchId: branch.branchId })}
              onRename={step.canRename ? async (name) => {
                const renamed = await cloudPoints(step.entry.id, step.shopId ?? step.view.shopId, { branchId: branch.branchId, name });
                setStep((current) => current.kind !== "branches" ? current : {
                  ...current,
                  branches: current.branches.map((item) => ({ ...item, branchName: renamed.find((point) => point.branchId === item.branchId)?.branchName ?? item.branchName })),
                });
              } : undefined}
            />
          ))}
        </div>
        <div className="mp-actions"><button className="mp-button is-quiet" type="button" onClick={() => { setError(""); setStep({ kind: step.shopId ? "staff" : "shop", entry: step.entry, view: step.view }); }}>رجوع</button></div>
      </Shell>
    );
  }

  const shop = step.view.shop!;
  const linked = readFollowerDevice();
  const elsewhere = linked && linked.businessId !== step.view.shopId ? linked.businessDisplayName ?? linked.businessName ?? "محل آخر" : null;
  const many = (step.view.shops?.length ?? 0) + (step.view.staffOf?.length ?? 0) > 1;
  const permanent = shop.state === "Active" && !shop.until;
  const stopped = shop.state === "Expired" || shop.state === "Suspended";
  return (
    <Shell tone={stopped ? "info" : "success"} title={step.fresh ? "محلك جاهز" : stopped ? "الاشتراك متوقف" : "أهلاً بك"} shop={shop}>
      {step.fresh ? null : otherNumber}
      <p className="cloud-state">{stateText(shop)}</p>
      <CloudPayment shop={shop} transferText={step.view.transferText} receiptLink={step.view.receiptLink} />
      {elsewhere && !stopped ? <p className="cloud-warning">هذا الجهاز مربوط الآن بـ«{elsewhere}». فتح محلك هنا يفصله عنه.</p> : null}
      {problem}
      <div className="mp-actions">
        {stopped ? null : (
          <button className="mp-button" type="button" onClick={() => void open(step.entry, step.view, step)}>{elsewhere ? "افصله وافتح محلي هنا" : "افتح المحل على هذا الجهاز"}</button>
        )}
        {shop.state !== "Suspended" && !step.fresh && !shop.claim && !permanent ? (
          <button className={stopped && !shop.order ? "mp-button" : "mp-button is-outline"} type="button" onClick={() => { setError(""); setStep({ kind: "subscribe", entry: step.entry, view: step.view }); }}>
            {shop.order?.kind === "Month" ? "تعديل الطلب" : shop.state === "Active" ? "تجديد الاشتراك" : "تفعيل الخدمة المدفوعة"}
          </button>
        ) : null}
        {shop.state === "Active" ? (
          <div className="cloud-pair">
            {permanent ? null : <button className="mp-button is-outline" type="button" onClick={() => { setError(""); setStep({ kind: "subscribe", entry: step.entry, view: step.view, add: true }); }}>إضافة جهاز أو فرع</button>}
            <button className="mp-button is-outline" type="button" onClick={() => void names(step)}>أسماء الفروع</button>
          </div>
        ) : null}
        {step.fresh ? null : many ? (
          <button className="mp-button is-quiet" type="button" onClick={() => { setError(""); setStep({ kind: "staff", entry: step.entry, view: step.view }); }}>محلاتي الأخرى</button>
        ) : (
          <button className="mp-button is-quiet" type="button" onClick={() => { setError(""); setStep({ kind: "setup", entry: step.entry, back: step }); }}>فتح محل جديد</button>
        )}
        {!shop.cancelled && !permanent && !step.fresh && !stopped && step.view.cancelLink ? (
          <a className="mp-button is-quiet" href={step.view.cancelLink} target={mobile ? undefined : "_blank"} rel="noreferrer">إلغاء الاشتراك برسالة واتساب</a>
        ) : null}
        {step.fresh ? null : leave}
      </div>
    </Shell>
  );
}

function Setup({ status, problem, number, onCreate, onBack }: {
  number: ReactNode;
  status: CloudStatus;
  problem: ReactNode;
  onCreate: (shop: NewShop) => void;
  onBack?: () => void;
}) {
  const [shopName, setShopName] = useState("");
  const [buy, setBuy] = useState(false);
  const [names, setNames] = useState<string[]>([]);
  /** اختار التجربة وعنده أكثر من جهاز أو فرع: يعرف حدودها قبل أن يبدأ. */
  const [asking, setAsking] = useState(false);
  return (
    <Shell tone="success" title={onBack ? "محل جديد" : "تم التحقق من رقمك"}>
      {number}
      <label className="cloud-field">
        <span>اسم المحل</span>
        <input value={shopName} maxLength={80} autoComplete="organization" onChange={(event) => setShopName(event.target.value)} />
      </label>
      <Counts
        status={status}
        points={1}
        devices={1}
        render={(points, devices) => {
          const shown = Array.from({ length: buy ? points : 1 }, (_, index) => names[index] ?? "");
          const clean = shown.map((name) => name.trim());
          const ready = shopName.trim().length >= 2 && clean.every((name) => name.length >= 2);
          const more = devices + points > 2;
          const amount = devices * status.pricePerDevice;
          const create = (paid: boolean) => onCreate({ shopName: shopName.trim(), pointNames: clean, points: paid ? points : 1, devices: paid ? devices : 1, buy: paid });
          return (
            <>
              {shown.map((name, index) => (
                <label key={index} className="cloud-field">
                  <span>{shown.length > 1 ? `اسم الفرع ${index + 1}` : "اسم الفرع"}</span>
                  <input value={name} maxLength={80} placeholder={index === 0 ? "مثل: الفرع الرئيسي" : "مثل: المخزن"} onChange={(event) => setNames(Object.assign([...names], { [index]: event.target.value }))} />
                </label>
              ))}
              <div className="cloud-plans" role="radiogroup" aria-label="طريقة البدء">
                <button type="button" role="radio" aria-checked={!buy} onClick={() => setBuy(false)}>
                  <strong>تجربة {status.trialDays} أيام</strong>
                  <span>مجاناً، بجهاز واحد وفرع واحد</span>
                </button>
                <button type="button" role="radio" aria-checked={buy} onClick={() => setBuy(true)}>
                  <strong>{amount} شيكل في الشهر</strong>
                  <span>{status.pricePerDevice} شيكل لكل جهاز</span>
                </button>
              </div>
              {buy ? <p className="cloud-hint">يعمل فوراً، ومعك 24 ساعة لتحويل المبلغ.</p> : null}
              {problem}
              <p className="cloud-hint">موظف في محل؟ اطلب من صاحبه إضافة رقمك في «إدارة المستخدمين»، ثم أعد الدخول.</p>
              <div className="mp-actions">
                <button className="mp-button" type="button" disabled={!ready} onClick={() => (!buy && more ? setAsking(true) : create(buy))}>
                  {buy ? "تفعيل الخدمة المدفوعة" : "ابدأ التجربة"}
                </button>
                {onBack ? <button className="mp-button is-quiet" type="button" onClick={onBack}>رجوع</button> : null}
              </div>
              {asking ? (
                <div className="cloud-ask">
                  <section role="alertdialog" aria-modal="true" aria-label="حدود النسخة المجانية">
                    <h2>النسخة المجانية تعمل على جهاز واحد في فرع واحد</h2>
                    <p>طلبك: {devicesText(devices)}، {branchesText(points)}. يعمل كله بالخدمة المدفوعة: {amount} شيكل في الشهر.</p>
                    <button className="mp-button" type="button" autoFocus onClick={() => { setAsking(false); setBuy(true); if (points === 1) create(true); }}>{points > 1 ? "اختيار الخدمة المدفوعة" : "تفعيل الخدمة المدفوعة"}</button>
                    <button className="mp-button is-outline" type="button" onClick={() => { setAsking(false); create(false); }}>أكمل مجاناً بجهاز واحد</button>
                    <button className="mp-button is-quiet" type="button" onClick={() => setAsking(false)}>رجوع</button>
                  </section>
                </div>
              ) : null}
            </>
          );
        }}
      />
    </Shell>
  );
}

/** فرع في «أين يعمل هذا الجهاز؟»، وتسميته بجانبه دون الخروج من الشاشة (المالك 31 ديسمبر 2026). */
function BranchChoice({ name, unused, onChoose, onRename }: { name: string; unused: boolean; onChoose: () => void; onRename?: (name: string) => Promise<void> }) {
  const [draft, setDraft] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState("");

  async function save() {
    const next = draft!.trim();
    if (next === name) return setDraft(null);
    setSaving(true);
    setError("");
    try {
      await onRename!(next);
      setDraft(null);
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "تعذر الحفظ.");
    } finally {
      setSaving(false);
    }
  }

  if (draft !== null) {
    return (
      <form className="cloud-branch-edit" onSubmit={(event) => { event.preventDefault(); void save(); }}>
        <label className="cloud-field">
          <span>اسم الفرع</span>
          <input autoFocus value={draft} maxLength={80} onFocus={(event) => event.target.select()} onChange={(event) => setDraft(event.target.value)} />
        </label>
        {error ? <p className="cloud-error" role="alert">{error}</p> : null}
        <div className="cloud-pair">
          <button className="mp-button" type="submit" disabled={saving || draft.trim().length < 2}>{saving ? "جاري الحفظ..." : "حفظ"}</button>
          <button className="mp-button is-outline" type="button" disabled={saving} onClick={() => { setError(""); setDraft(null); }}>إلغاء</button>
        </div>
      </form>
    );
  }
  return (
    <div className="cloud-branch">
      <button type="button" onClick={onChoose}>
        <Store aria-hidden="true" />
        <span><strong>{name}</strong>{unused ? <small>(غير معد حتى الآن)</small> : null}</span>
      </button>
      {onRename ? <button className="cloud-branch-rename" type="button" aria-label={`إعادة تسمية ${name}`} title="إعادة التسمية" onClick={() => setDraft(name)}><Pencil aria-hidden="true" /></button> : null}
    </div>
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

function Shell({ tone, title, shop, shopLabel = "محلك", wide = false, children }: { tone: MembershipTone; title: string; shop?: Pick<CloudShop, "shopName">; shopLabel?: string; wide?: boolean; children?: ReactNode }) {
  return (
    <div className={wide ? "cloud-page is-wide" : "cloud-page"}>
      <MembershipPhoneShell tone={tone} title={title} shop={shop ? { name: shop.shopName } : null} shopLabel={shopLabel} foot="VellPOS">{children}</MembershipPhoneShell>
    </div>
  );
}
