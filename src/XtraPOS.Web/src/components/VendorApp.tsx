import QRCode from "qrcode";
import { Fragment, useCallback, useEffect, useState, type FormEvent } from "react";
import {
  companyJoinCode,
  createLinkQr,
  eventLabel,
  issueLicense,
  kindLabel,
  linkQrUrl,
  listDevices,
  listEvents,
  listLicenses,
  renewCompanyJoinCode,
  setSuspended,
  statusLabel,
  testCentral,
  updateLicense,
  vendorLogin,
  vendorLoginPasskey,
  vendorLogout,
  vendorMe,
  VendorUnauthorizedError,
  type CentralTest,
  type IssuedLicense,
  type LicenseKind,
  type NewLicense,
  type VendorDevice,
  type VendorEvent,
  type VendorJoinCode,
  type VendorLicense,
  type VendorLinkQr,
  type VendorMe,
} from "../api/vendor";
import { DateInput } from "./DateInput";
import { formatDate, formatDateTime } from "../dateFormat";
import { askPasskey } from "../portal/passkeys";
import { vendorPortal } from "../vendor/api";
import { Catalog } from "../vendor/Catalog";
import { Dashboard, Payments } from "../vendor/Dashboard";
import { LinkBox, ReasonDialog } from "../vendor/parts";
import { Commissions, Customers, Leads, Staff } from "../vendor/Sales";
import { Security } from "../vendor/Security";
import "../vendor/vendor.css";

type View =
  | { kind: "loading" }
  | { kind: "login" }
  | { kind: "licenses" }
  | { kind: "new" }
  | { kind: "issued"; license: IssuedLicense; companyName: string }
  | { kind: "edit"; license: VendorLicense }
  | { kind: "events" }
  | { kind: "dashboard" }
  | { kind: "payments"; status: string }
  | { kind: "catalog" }
  | { kind: "sales" }
  | { kind: "customers" }
  | { kind: "commissions" }
  | { kind: "security" };

const isOwner = (me: VendorMe) => me.role !== "Sales";

/** أول شاشة لكل دور: المالك على التراخيص كما كانت، وموظف المبيعات على أول ما يملكه. */
function firstView(me: VendorMe): View {
  if (isOwner(me)) return { kind: "licenses" };
  const permissions = me.permissions ?? [];
  if (permissions.includes("Leads")) return { kind: "sales" };
  if (permissions.includes("Customers")) return { kind: "customers" };
  return permissions.includes("Commissions") ? { kind: "commissions" } : { kind: "security" };
}

function tabsOf(me: VendorMe): Array<{ label: string; view: View; also?: Array<View["kind"]> }> {
  if (isOwner(me)) {
    return [
      { label: "التراخيص", view: { kind: "licenses" }, also: ["new", "issued", "edit"] },
      { label: "الملخص", view: { kind: "dashboard" } },
      { label: "المدفوعات", view: { kind: "payments", status: "" } },
      { label: "الباقات", view: { kind: "catalog" } },
      { label: "المبيعات", view: { kind: "sales" } },
      { label: "الأمان", view: { kind: "security" } },
      { label: "السجل", view: { kind: "events" } },
    ];
  }
  const permissions = me.permissions ?? [];
  return [
    ...(permissions.includes("Leads") ? [{ label: "العملاء المحتملون", view: { kind: "sales" } as View }] : []),
    ...(permissions.includes("Customers") ? [{ label: "عملائي", view: { kind: "customers" } as View }] : []),
    ...(permissions.includes("Commissions") ? [{ label: "عمولاتي", view: { kind: "commissions" } as View }] : []),
    { label: "الأمان", view: { kind: "security" } },
  ];
}

const emptyLicense: NewLicense = {
  companyName: "",
  kind: "Central",
  maxBranches: 1,
  maxDevices: 3,
  expiresAt: null,
  note: "",
  centralServer: "",
  centralPort: null,
  centralDatabase: "",
  centralUser: "",
  centralPassword: "",
};

function errorText(error: unknown, fallback: string): string {
  return error instanceof Error ? error.message || fallback : fallback;
}

function dateText(value: string | null): string {
  if (!value) return "—";
  return formatDateTime(value);
}

/**
 * صفحة البائع (المسار 1): دخول البائع، إصدار ترخيص (مركزي أو مستقل) يظهر رمزه مرة واحدة،
 * الحدود والانتهاء، الإيقاف والاستئناف، وسجل الأحداث.
 */
export function VendorApp() {
  const [view, setView] = useState<View>({ kind: "loading" });
  const [me, setMe] = useState<VendorMe>({ username: "" });
  const [error, setError] = useState("");
  // الضغط على التبويب المفتوح نفسه يعيد قراءة بياناته.
  const [visit, setVisit] = useState(0);
  const owner = isOwner(me);

  const fail = useCallback((caught: unknown, fallback: string) => {
    if (caught instanceof VendorUnauthorizedError) {
      setView({ kind: "login" });
      return;
    }
    setError(errorText(caught, fallback));
  }, []);

  useEffect(() => {
    document.title = "VellPOS — البائع";
    vendorMe()
      .then((user) => {
        setMe(user);
        setView(firstView(user));
      })
      .catch((caught: unknown) => {
        if (caught instanceof VendorUnauthorizedError) setView({ kind: "login" });
        else {
          setError(errorText(caught, "تعذر فتح صفحة البائع."));
          setView({ kind: "login" });
        }
      });
  }, []);

  const go = (next: View) => {
    setError("");
    setVisit((value) => value + 1);
    setView(next);
  };

  if (view.kind === "loading") {
    return <main className="vendor-page" dir="rtl"><p className="form-notice">جاري التحميل…</p></main>;
  }

  if (view.kind === "login") {
    return (
      <main className="vendor-page" dir="rtl">
        <VendorLogin
          initialError={error}
          onDone={(user) => {
            setMe(user);
            go(firstView(user));
          }}
        />
      </main>
    );
  }

  return (
    <main className="vendor-page" dir="rtl">
      <header className="vendor-bar">
        <h1>VellPOS — البائع</h1>
        <nav className="vendor-tabs">
          {tabsOf(me).map((tab) => {
            const active = tab.view.kind === view.kind || Boolean(tab.also?.includes(view.kind));
            return <button key={tab.label} type="button" aria-current={active ? "page" : undefined} className={active ? "primary-button" : "ghost-button"} onClick={() => go(tab.view)}>{tab.label}</button>;
          })}
          <button
            type="button"
            className="ghost-button"
            onClick={() => {
              void vendorLogout().finally(() => go({ kind: "login" }));
            }}
          >
            خروج ({me.displayName ?? me.username})
          </button>
        </nav>
      </header>
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      <Fragment key={visit}>
      {view.kind === "licenses" ? (
        <LicenseList onNew={() => go({ kind: "new" })} onEdit={(license) => go({ kind: "edit", license })} onError={fail} />
      ) : null}
      {view.kind === "new" ? (
        <NewLicenseForm
          onCancel={() => go({ kind: "licenses" })}
          onIssued={(license, companyName) => go({ kind: "issued", license, companyName })}
          onError={fail}
        />
      ) : null}
      {view.kind === "issued" ? (
        <IssuedCode license={view.license} companyName={view.companyName} onDone={() => go({ kind: "licenses" })} />
      ) : null}
      {view.kind === "edit" ? (
        <EditLicense license={view.license} onDone={() => go({ kind: "licenses" })} onError={fail} />
      ) : null}
      {view.kind === "events" ? <EventList onError={fail} /> : null}
      {view.kind === "dashboard" ? <Dashboard onError={fail} onPayments={(status) => go({ kind: "payments", status })} /> : null}
      {view.kind === "payments" ? <Payments initialStatus={view.status} onError={fail} /> : null}
      {view.kind === "catalog" ? <Catalog onError={fail} /> : null}
      {view.kind === "sales" ? <Leads owner={owner} onError={fail} /> : null}
      {view.kind === "sales" && owner ? <Commissions owner onError={fail} /> : null}
      {view.kind === "sales" && owner ? <Staff onError={fail} /> : null}
      {view.kind === "customers" ? <Customers onError={fail} /> : null}
      {view.kind === "commissions" ? <Commissions owner={false} onError={fail} /> : null}
      {view.kind === "security" ? <Security owner={owner} onError={fail} onEnrolled={() => void vendorMe().then(setMe).catch(() => undefined)} /> : null}
      </Fragment>
    </main>
  );
}

function VendorLogin({ initialError, onDone }: { initialError: string; onDone: (me: VendorMe) => void }) {
  const [username, setUsername] = useState("");
  const [password, setPassword] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState(initialError);

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    setBusy(true);
    setError("");
    try {
      const answer = await vendorLogin(username.trim(), password);
      if (answer.passkey) await vendorLoginPasskey(await askPasskey(answer.passkey));
      setPassword("");
      onDone(await vendorMe());
    } catch (caught) {
      setError(caught instanceof DOMException ? "لم يكتمل التأكيد بمفتاح الحماية. أعد المحاولة." : errorText(caught, "تعذر الدخول."));
    } finally {
      setBusy(false);
    }
  };

  return (
    <section className="card">
      <div className="card-header">
        <h1>دخول البائع</h1>
        <p>إصدار تراخيص VellPOS وإدارتها.</p>
      </div>
      <form className="form" onSubmit={submit}>
        <label className="field">
          <span>اسم المستخدم</span>
          <input autoComplete="username" value={username} onChange={(event) => setUsername(event.target.value)} required />
        </label>
        <label className="field">
          <span>كلمة المرور</span>
          <input type="password" autoComplete="current-password" value={password} onChange={(event) => setPassword(event.target.value)} required />
        </label>
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <button type="submit" className="primary-button" disabled={busy || !username.trim() || !password}>
          {busy ? "جاري الدخول…" : "دخول"}
        </button>
      </form>
    </section>
  );
}

function LicenseList({
  onNew,
  onEdit,
  onError,
}: {
  onNew: () => void;
  onEdit: (license: VendorLicense) => void;
  onError: (error: unknown, fallback: string) => void;
}) {
  const [licenses, setLicenses] = useState<VendorLicense[] | null>(null);
  const [busyId, setBusyId] = useState<string | null>(null);

  const load = useCallback(() => {
    listLicenses().then(setLicenses).catch((caught: unknown) => onError(caught, "تعذر قراءة التراخيص."));
  }, [onError]);

  useEffect(load, [load]);

  const [code, setCode] = useState<(VendorJoinCode & { licenseId: string }) | null>(null);

  const showCode = async (license: VendorLicense, renew: boolean) => {
    if (renew && !window.confirm(`تجديد رمز شركة «${license.companyName}»؟ الرمز القديم يتوقف، والموبايلات المربوطة تبقى تعمل.`)) return;
    setBusyId(license.licenseId);
    try {
      const value = renew ? await renewCompanyJoinCode(license.licenseId) : await companyJoinCode(license.licenseId);
      setCode({ ...value, licenseId: license.licenseId });
    } catch (caught) {
      onError(caught, "تعذر قراءة رمز الشركة.");
    } finally {
      setBusyId(null);
    }
  };

  const [linkQr, setLinkQr] = useState<(VendorLinkQr & { licenseId: string }) | null>(null);

  const showLinkQr = async (license: VendorLicense) => {
    setBusyId(license.licenseId);
    try {
      setLinkQr({ ...(await createLinkQr(license.licenseId)), licenseId: license.licenseId });
    } catch (caught) {
      onError(caught, "تعذر إنشاء QR الربط.");
    } finally {
      setBusyId(null);
    }
  };

  const [devices, setDevices] = useState<{ licenseId: string; rows: VendorDevice[] } | null>(null);

  const showDevices = async (license: VendorLicense) => {
    if (devices?.licenseId === license.licenseId) {
      setDevices(null);
      return;
    }
    setBusyId(license.licenseId);
    try {
      setDevices({ licenseId: license.licenseId, rows: await listDevices(license.licenseId) });
    } catch (caught) {
      onError(caught, "تعذر قراءة الأجهزة.");
    } finally {
      setBusyId(null);
    }
  };

  const [toggling, setToggling] = useState<VendorLicense | null>(null);
  const [claiming, setClaiming] = useState<VendorLicense | null>(null);
  const [claim, setClaim] = useState<{ url: string; expiresAt: string; companyName: string } | null>(null);

  const toggle = async (license: VendorLicense, reason: string) => {
    try {
      await setSuspended(license.licenseId, license.status !== "Suspended", reason);
      load();
    } catch (caught) {
      onError(caught, "تعذر تنفيذ الطلب.");
    }
    setToggling(null);
  };

  const createClaim = async (license: VendorLicense, reason: string) => {
    try {
      setClaim({ ...(await vendorPortal.claimLink(license.licenseId, reason)), companyName: license.companyName });
    } catch (caught) {
      onError(caught, "تعذر إنشاء الرابط.");
    }
    setClaiming(null);
  };

  return (
    <section className="vendor-section">
      <div className="vendor-section-head">
        <h2 className="section-title">التراخيص</h2>
        <button type="button" className="primary-button" onClick={onNew}>ترخيص جديد</button>
      </div>
      {licenses === null ? <p className="form-notice">جاري التحميل…</p> : null}
      {licenses?.length === 0 ? <p className="form-notice">لا تراخيص بعد.</p> : null}
      {licenses && licenses.length > 0 ? (
        <div className="vendor-table-wrap">
          <table className="vendor-table vendor-cards">
            <thead>
              <tr>
                <th>الشركة</th>
                <th>النوع</th>
                <th>الحالة</th>
                <th>الرمز</th>
                <th>الفروع</th>
                <th>الأجهزة</th>
                <th>ينتهي</th>
                <th>قاعدة المركز</th>
                <th />
              </tr>
            </thead>
            <tbody>
              {licenses.map((license) => (
                <Fragment key={license.licenseId}>
                <tr>
                  <td data-label="الشركة">
                    <strong>{license.companyName}</strong>
                    {license.note ? <div className="vendor-muted">{license.note}</div> : null}
                  </td>
                  <td data-label="النوع">{kindLabel[license.kind]}</td>
                  <td data-label="الحالة"><span className={`vendor-status vendor-status-${license.status.toLowerCase()}`}>{statusLabel[license.status]}</span></td>
                  <td data-label="الرمز"><bdi dir="ltr">{license.codeHint}</bdi></td>
                  <td data-label="الفروع"><span>{license.usedBranches} / {license.maxBranches}</span></td>
                  <td data-label="الأجهزة"><span>{license.usedDevices} / {license.maxDevices}</span></td>
                  <td data-label="ينتهي">{license.expiresAt ?? "بلا انتهاء"}</td>
                  <td data-label="قاعدة المركز"><bdi dir="ltr">{license.centralDatabase ? `${license.centralDatabase} @ ${license.centralServer}${license.centralPort ? `,${license.centralPort}` : ""}` : "—"}</bdi></td>
                  <td className="vendor-actions" data-label="">
                    <button type="button" className="ghost-button" onClick={() => onEdit(license)}>تعديل</button>
                    {license.activatedAt ? (
                      <button type="button" className="ghost-button" disabled={busyId === license.licenseId} onClick={() => void showCode(license, false)}>رمز الشركة</button>
                    ) : null}
                    {license.activatedAt && license.status !== "Suspended" ? (
                      <button type="button" className="ghost-button" disabled={busyId === license.licenseId} onClick={() => void showLinkQr(license)}>QR ربط جهاز</button>
                    ) : null}
                    {license.activatedAt ? (
                      <button type="button" className="ghost-button" disabled={busyId === license.licenseId} onClick={() => void showDevices(license)}>الأجهزة</button>
                    ) : null}
                    <button type="button" className="ghost-button" onClick={() => setClaiming(license)}>ربط بحساب العميل</button>
                    <button
                      type="button"
                      className={license.status === "Suspended" ? "primary-button" : "danger-button"}
                      disabled={busyId === license.licenseId}
                      onClick={() => setToggling(license)}
                    >
                      {license.status === "Suspended" ? "استئناف" : "إيقاف"}
                    </button>
                  </td>
                </tr>
                {code?.licenseId === license.licenseId ? (
                  <tr className="vendor-join-code-row">
                    <td colSpan={9}>
                      <div className="vendor-join-code" role="group" aria-label={`رمز شركة ${code.companyName}`}>
                        <span>رمز شركة «{code.companyName}» لربط الموبايلات{code.renewed ? " (جديد)" : ""}:</span>
                        <strong dir="ltr">{code.joinCode}</strong>
                        <button type="button" className="ghost-button" onClick={() => void navigator.clipboard?.writeText(code.joinCode)}>نسخ</button>
                        <button type="button" className="ghost-button" disabled={busyId === license.licenseId} onClick={() => void showCode(license, true)}>تجديد الرمز</button>
                        <button type="button" className="ghost-button" onClick={() => setCode(null)}>إخفاء</button>
                      </div>
                    </td>
                  </tr>
                ) : null}
                {linkQr?.licenseId === license.licenseId ? (
                  <tr className="vendor-link-qr-row">
                    <td colSpan={9}>
                      <LinkQrPanel
                        qr={linkQr}
                        busy={busyId === license.licenseId}
                        onRenew={() => void showLinkQr(license)}
                        onClose={() => setLinkQr(null)}
                      />
                    </td>
                  </tr>
                ) : null}
                {devices?.licenseId === license.licenseId ? (
                  <tr className="vendor-devices-row">
                    <td colSpan={9}>
                      <DeviceList rows={devices.rows} companyName={license.companyName} />
                    </td>
                  </tr>
                ) : null}
                </Fragment>
              ))}
            </tbody>
          </table>
        </div>
      ) : null}
      {toggling ? (
        <ReasonDialog
          title={toggling.status === "Suspended" ? `استئناف ترخيص «${toggling.companyName}»` : `إيقاف ترخيص «${toggling.companyName}»`}
          text={toggling.status === "Suspended" ? "يعود العمل في كل أجهزتها." : "يتوقف البيع في كل أجهزتها. لا تُحذف أي بيانات."}
          action={toggling.status === "Suspended" ? "تأكيد الاستئناف" : "تأكيد الإيقاف"}
          danger={toggling.status !== "Suspended"}
          onClose={() => setToggling(null)}
          onConfirm={(reason) => toggle(toggling, reason)}
        />
      ) : null}
      {claiming ? (
        <ReasonDialog
          title={`ربط «${claiming.companyName}» بحساب العميل`}
          text="رابط لمرة واحدة. من يفتحه ويدخل يصير الاشتراك في حسابه، فيجدده ويدير أجهزته بنفسه. أرسله إلى صاحب الشركة فقط."
          action="إنشاء الرابط"
          onClose={() => setClaiming(null)}
          onConfirm={(reason) => createClaim(claiming, reason)}
        />
      ) : null}
      {claim ? <LinkBox title={`رابط «${claim.companyName}»`} url={claim.url} text={`صالح حتى ${formatDate(claim.expiresAt)}، ولمرة واحدة.`} onClose={() => setClaim(null)} /> : null}
    </section>
  );
}

/**
 * QR ربط جهاز (طلب المالك 14 ديسمبر 2026): يُمسح من الموبايل أو التابلت أو الحاسوب، فيُفتح الموقع مباشرة على
 * اختيار الفرع واسم النقطة، بلا رمز شركة ولا اسم مدير ولا كلمة مرور. لجهاز واحد ولعشر دقائق.
 */
export function LinkQrPanel({ qr, busy, onRenew, onClose }: {
  qr: VendorLinkQr;
  busy: boolean;
  onRenew: () => void;
  onClose: () => void;
}) {
  const url = linkQrUrl(qr.ticket);
  const [image, setImage] = useState("");
  const [now, setNow] = useState(() => Date.now());

  useEffect(() => {
    let cancelled = false;
    void QRCode.toDataURL(url, { margin: 1, width: 240 })
      .then((value) => { if (!cancelled) setImage(value); })
      .catch(() => { if (!cancelled) setImage(""); });
    return () => { cancelled = true; };
  }, [url]);

  useEffect(() => {
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, []);

  const left = Math.max(0, Math.floor((new Date(qr.expiresAt).getTime() - now) / 1000));
  const expired = left === 0;
  const minutes = Math.floor(left / 60);
  const seconds = String(left % 60).padStart(2, "0");

  return (
    <div className="vendor-link-qr" role="group" aria-label={`QR ربط جهاز لشركة ${qr.companyName}`}>
      {image && !expired ? <img src={image} alt="رمز QR لربط جهاز" width={240} height={240} /> : null}
      <div className="vendor-link-qr-text">
        <strong>ربط جهاز بشركة «{qr.companyName}»</strong>
        <span>امسح الرمز بكاميرا الجهاز الجديد: يفتح التطبيق ويطلب اختيار الفرع فقط، ثم يدخل مباشرة.</span>
        <span>{expired ? "انتهت صلاحية الرمز." : `صالح لجهاز واحد، وينتهي بعد ${minutes}:${seconds}.`}</span>
        <div className="vendor-link-qr-actions">
          <button type="button" className="primary-button" disabled={busy} onClick={onRenew}>QR جديد</button>
          <button type="button" className="ghost-button" onClick={() => void navigator.clipboard?.writeText(url)}>نسخ الرابط</button>
          <button type="button" className="ghost-button" onClick={onClose}>إخفاء</button>
        </div>
      </div>
    </div>
  );
}

function deviceState(device: VendorDevice): string {
  if (!device.isActive) return "موقوف";
  if (device.slotState === "Pending") return "لم يكتمل إعداده (لا يُحسب)";
  if (device.slotState === "Stopped") return "مفصول (لا يُحسب)";
  if (device.slotState === "Removed") return "أُلغي ربطه (لا يُحسب)";
  return "فعّال";
}

function DeviceList({ rows, companyName }: { rows: VendorDevice[]; companyName: string }) {
  if (rows.length === 0) return <p className="form-notice">لا أجهزة مسجّلة لشركة «{companyName}» بعد.</p>;
  return (
    <table className="vendor-table" aria-label={`أجهزة ${companyName}`}>
      <thead>
        <tr>
          <th>الجهاز</th>
          <th>النوع</th>
          <th>الفرع</th>
          <th>النقطة</th>
          <th>الحالة</th>
          <th>آخر اتصال</th>
          <th>البصمة</th>
        </tr>
      </thead>
      <tbody>
        {rows.map((device) => (
          <tr key={device.deviceId}>
            <td>{device.name}</td>
            <td>{device.kind === "Phone" ? "موبايل" : "حاسوب"}</td>
            <td>{device.branchName ?? "—"}</td>
            <td>{device.posNumber ?? "—"}</td>
            <td>{deviceState(device)}</td>
            <td>{device.lastSeenAt ? `${formatDateTime(device.lastSeenAt)}${device.lastSeenIp ? ` (${device.lastSeenIp})` : ""}` : "لم يتصل"}</td>
            <td>
              {device.kind === "Phone" ? "—" : device.fingerprintBound ? "مربوطة" : "غير مربوطة"}
              {device.duplicateFlaggedAt ? <div className="vendor-muted">نسخة مشبوهة: {formatDateTime(device.duplicateFlaggedAt)}</div> : null}
            </td>
          </tr>
        ))}
      </tbody>
    </table>
  );
}

function NewLicenseForm({
  onCancel,
  onIssued,
  onError,
}: {
  onCancel: () => void;
  onIssued: (license: IssuedLicense, companyName: string) => void;
  onError: (error: unknown, fallback: string) => void;
}) {
  const [input, setInput] = useState<NewLicense>(emptyLicense);
  const [busy, setBusy] = useState(false);
  const [test, setTest] = useState<CentralTest | null>(null);
  const [testing, setTesting] = useState(false);
  const set = <K extends keyof NewLicense>(key: K, value: NewLicense[K]) => {
    setInput((current) => ({ ...current, [key]: value }));
    if (key.startsWith("central")) setTest(null);
  };
  const central = input.kind === "Central";
  const centralFilled = Boolean(input.centralServer.trim() && input.centralDatabase.trim() && input.centralUser.trim() && input.centralPassword);

  const runTest = async () => {
    setTesting(true);
    try {
      setTest(await testCentral(input));
    } catch (caught) {
      onError(caught, "تعذر اختبار الاتصال.");
    } finally {
      setTesting(false);
    }
  };

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    setBusy(true);
    try {
      const issued = await issueLicense(input);
      onIssued(issued, input.companyName.trim());
    } catch (caught) {
      onError(caught, "تعذر إصدار الترخيص.");
    } finally {
      setBusy(false);
    }
  };

  return (
    <section className="card vendor-card">
      <div className="card-header">
        <h2>ترخيص جديد</h2>
        <p>يظهر رمز الترخيص مرة واحدة بعد الإصدار.</p>
      </div>
      <form className="form" onSubmit={submit}>
        <label className="field">
          <span>اسم الشركة</span>
          <input value={input.companyName} onChange={(event) => set("companyName", event.target.value)} required maxLength={200} />
        </label>
        <fieldset className="field">
          <legend>نوع الترخيص</legend>
          <div className="type-grid">
            {(["Central", "Standalone"] as LicenseKind[]).map((kind) => (
              <label key={kind} className={`type-option${input.kind === kind ? " is-selected" : ""}`}>
                <input type="radio" name="kind" checked={input.kind === kind} onChange={() => set("kind", kind)} />
                {kind === "Central" ? "مركزي (فروع + موبايل)" : "مستقل (فرع واحد)"}
              </label>
            ))}
          </div>
        </fieldset>
        <div className="type-grid">
          <label className="field">
            <span>أقصى عدد فروع</span>
            <input type="number" min={1} max={10000} value={input.maxBranches} onChange={(event) => set("maxBranches", Number(event.target.value))} required />
          </label>
          <label className="field">
            <span>أقصى عدد أجهزة</span>
            <input type="number" min={1} max={10000} value={input.maxDevices} onChange={(event) => set("maxDevices", Number(event.target.value))} required />
          </label>
        </div>
        <label className="field">
          <span>تاريخ الانتهاء (اختياري)</span>
          <DateInput value={input.expiresAt ?? ""} onChange={(event) => set("expiresAt", event.target.value || null)} />
        </label>
        <label className="field">
          <span>ملاحظة (اختياري)</span>
          <input value={input.note} onChange={(event) => set("note", event.target.value)} maxLength={500} />
        </label>
        {central ? (
          <fieldset className="field vendor-central">
            <legend>قاعدة المركز لهذه الشركة</legend>
            <p className="vendor-muted">تُنشأ القاعدة بهذا الاسم عند أول استعمال للترخيص إن لم تكن موجودة.</p>
            <div className="type-grid">
              <label className="field">
                <span>عنوان الخادم</span>
                <input dir="ltr" value={input.centralServer} onChange={(event) => set("centralServer", event.target.value)} required />
              </label>
              <label className="field">
                <span>المنفذ (اختياري)</span>
                <input
                  dir="ltr"
                  type="number"
                  min={1}
                  max={65535}
                  value={input.centralPort ?? ""}
                  onChange={(event) => set("centralPort", event.target.value ? Number(event.target.value) : null)}
                />
              </label>
            </div>
            <label className="field">
              <span>اسم قاعدة المركز</span>
              <input dir="ltr" value={input.centralDatabase} onChange={(event) => set("centralDatabase", event.target.value)} required />
            </label>
            <div className="type-grid">
              <label className="field">
                <span>حساب SQL</span>
                <input dir="ltr" autoComplete="off" value={input.centralUser} onChange={(event) => set("centralUser", event.target.value)} required />
              </label>
              <label className="field">
                <span>كلمة المرور</span>
                <input type="password" autoComplete="new-password" value={input.centralPassword} onChange={(event) => set("centralPassword", event.target.value)} required />
              </label>
            </div>
            <button type="button" className="ghost-button" disabled={!centralFilled || testing} onClick={() => void runTest()}>
              {testing ? "جاري الاختبار…" : "اختبار الاتصال"}
            </button>
            {test ? <p className={test.ok ? "form-notice" : "form-error"} role="status">{test.message}</p> : null}
          </fieldset>
        ) : null}
        <div className="vendor-actions">
          <button type="submit" className="primary-button" disabled={busy || !input.companyName.trim() || (central && !centralFilled)}>
            {busy ? "جاري الإصدار…" : "إصدار الترخيص"}
          </button>
          <button type="button" className="ghost-button" onClick={onCancel}>إلغاء</button>
        </div>
      </form>
    </section>
  );
}

function IssuedCode({ license, companyName, onDone }: { license: IssuedLicense; companyName: string; onDone: () => void }) {
  const [copied, setCopied] = useState(false);
  const copy = async () => {
    try {
      await navigator.clipboard.writeText(license.code);
      setCopied(true);
    } catch {
      setCopied(false);
    }
  };
  return (
    <section className="card vendor-card">
      <div className="card-header">
        <h2>رمز ترخيص {companyName}</h2>
        <p>انسخ الرمز الآن؛ لن يظهر مرة أخرى.</p>
      </div>
      <p className="vendor-code" dir="ltr" data-testid="license-code">{license.code}</p>
      <div className="vendor-actions">
        <button type="button" className="primary-button" onClick={() => void copy()}>{copied ? "نُسخ ✓" : "نسخ الرمز"}</button>
        <a className="ghost-button vendor-link" href={`https://wa.me/?text=${encodeURIComponent(license.whatsAppText)}`} target="_blank" rel="noreferrer">
          إرسال عبر واتساب
        </a>
        <button type="button" className="ghost-button" onClick={onDone}>تم</button>
      </div>
    </section>
  );
}

function EditLicense({
  license,
  onDone,
  onError,
}: {
  license: VendorLicense;
  onDone: () => void;
  onError: (error: unknown, fallback: string) => void;
}) {
  const [maxBranches, setMaxBranches] = useState(license.maxBranches);
  const [maxDevices, setMaxDevices] = useState(license.maxDevices);
  const [expiresAt, setExpiresAt] = useState(license.expiresAt ?? "");
  const [note, setNote] = useState(license.note ?? "");
  const [reason, setReason] = useState("");
  const [busy, setBusy] = useState(false);

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    setBusy(true);
    try {
      await updateLicense(license.licenseId, maxBranches, maxDevices, expiresAt || null, note, reason);
      onDone();
    } catch (caught) {
      onError(caught, "تعذر حفظ التعديل.");
    } finally {
      setBusy(false);
    }
  };

  return (
    <section className="card vendor-card">
      <div className="card-header">
        <h2>تعديل ترخيص {license.companyName}</h2>
        <p>{kindLabel[license.kind]} — {statusLabel[license.status]}</p>
      </div>
      <form className="form" onSubmit={submit}>
        <div className="type-grid">
          <label className="field">
            <span>أقصى عدد فروع</span>
            <input type="number" min={1} max={10000} value={maxBranches} onChange={(event) => setMaxBranches(Number(event.target.value))} required />
          </label>
          <label className="field">
            <span>أقصى عدد أجهزة</span>
            <input type="number" min={1} max={10000} value={maxDevices} onChange={(event) => setMaxDevices(Number(event.target.value))} required />
          </label>
        </div>
        <label className="field">
          <span>تاريخ الانتهاء (فارغ = بلا انتهاء)</span>
          <DateInput value={expiresAt} onChange={(event) => setExpiresAt(event.target.value)} />
        </label>
        <label className="field">
          <span>ملاحظة</span>
          <input value={note} onChange={(event) => setNote(event.target.value)} maxLength={500} />
        </label>
        <label className="field">
          <span>سبب التعديل</span>
          <input value={reason} onChange={(event) => setReason(event.target.value)} maxLength={300} required />
        </label>
        <div className="vendor-actions">
          <button type="submit" className="primary-button" disabled={busy}>{busy ? "جاري الحفظ…" : "حفظ"}</button>
          <button type="button" className="ghost-button" onClick={onDone}>إلغاء</button>
        </div>
      </form>
    </section>
  );
}

function EventList({ onError }: { onError: (error: unknown, fallback: string) => void }) {
  const [events, setEvents] = useState<VendorEvent[] | null>(null);
  useEffect(() => {
    listEvents().then(setEvents).catch((caught: unknown) => onError(caught, "تعذر قراءة السجل."));
  }, [onError]);
  return (
    <section className="vendor-section">
      <h2 className="section-title">السجل</h2>
      {events === null ? <p className="form-notice">جاري التحميل…</p> : null}
      {events?.length === 0 ? <p className="form-notice">لا أحداث بعد.</p> : null}
      {events && events.length > 0 ? (
        <div className="vendor-table-wrap">
          <table className="vendor-table">
            <thead>
              <tr>
                <th>الوقت</th>
                <th>الحدث</th>
                <th>الشركة</th>
                <th>التفاصيل</th>
                <th>العنوان</th>
              </tr>
            </thead>
            <tbody>
              {events.map((item) => (
                <tr key={item.eventId}>
                  <td>{dateText(item.occurredAt)}</td>
                  <td>{eventLabel[item.eventType] ?? item.eventType}</td>
                  <td>{item.companyName ?? "—"}</td>
                  <td>{item.detail ?? "—"}</td>
                  <td dir="ltr">{item.address ?? "—"}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : null}
    </section>
  );
}
