import { useCallback, useEffect, useMemo, useState } from "react";
import type { ReactNode } from "react";
import { Building2, Monitor, Printer, TrendingUp, type LucideIcon } from "lucide-react";
import {
  ALL_POINTS,
  CASH_DRAWER_MODE,
  CASH_DRAWER_PAPER_SOURCE,
  CASH_DRAWER_PRINTER,
  createDeviceSettingsClient,
  CUSTOMER_DISPLAY_ENABLED,
  pointLabel,
  RECEIPT_PAPER_SOURCE,
  RECEIPT_PAPER_WIDTH,
  RECEIPT_PRINT_ALWAYS,
  RECEIPT_PRINTER_ENABLED,
  settingValue,
  type DeviceSettingChanges,
  type DeviceSettingValue,
  type PointSettings,
} from "../api/deviceSettings";
import {
  chooseDrawerPort,
  describeBehavior,
  isSerialSupported,
  kickCashDrawer,
  listLocalPrinters,
  pickLocalPrinter,
  printReceipt,
  readReceiptConfig,
  type DrawerMode,
  type LocalPrinterList,
  type PaperWidth,
} from "../pos/receiptPrinter";
import {
  GROWTH_CALENDAR,
  GROWTH_CALENDARS,
  GROWTH_ENABLED,
  GROWTH_FORMULA,
  GROWTH_FORMULAS,
  GROWTH_SHIFT_START,
  GROWTH_SHIFT_STARTS,
  readGrowthConfig,
} from "../api/salesGrowth";
import { createTransferClient, type TransferSettings } from "../api/transfers";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { distinctBy } from "../distinct";
import { Waiting } from "./Waiting";
import { downloadDirectPrintFile, isWindows } from "../pos/directPrint";
import { ScreenHeader } from "./ScreenHeader";
import { formatDateTime } from "../dateFormat";

function formatTime(value: string | null) {
  if (!value) return "";
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return "";
  return formatDateTime(date);
}

function describeChange(setting: DeviceSettingValue | undefined) {
  if (!setting || setting.isDefault) return "القيمة الافتراضية، لم تُعدَّل بعد.";
  const where = setting.source === "Central" ? "وصل من الإدارة المركزية" : "عُدّل على فرع";
  const who = setting.updatedByName ? ` بواسطة ${setting.updatedByName}` : "";
  const when = formatTime(setting.updatedAtUtc);
  return `آخر تعديل: ${where}${who}${when ? ` · ${when}` : ""}`;
}

function syncLine(point: PointSettings) {
  if (point.centralVersion > 0 && point.syncedAtUtc) {
    return `مطابق لجدول الإدارة المركزية (الإصدار ${point.centralVersion}) · ${formatTime(point.syncedAtUtc)}`;
  }
  return "لم تصل نسخة هذه النقطة من الإدارة المركزية بعد.";
}

const PAPER_OPTIONS: { value: PaperWidth; label: string }[] = [
  { value: "80", label: "80 ملم" },
  { value: "58", label: "58 ملم" },
];

const DRAWER_OPTIONS: { value: DrawerMode; label: string; hint: string }[] = [
  { value: "rawKick", label: "أمر فتح مباشر عبر الطابعة (ESC/POS)", hint: "يُرسل أمر فتح الدرج إلى الطابعة المختارة دون ورق، ولا يعتمد على إعدادات تعريفها. الأنسب لطابعات الوصولات الحرارية." },
  { value: "emptyPrint", label: "أمر طباعة فارغ (كالنظام القديم)", hint: "يُرسل مستند فارغ إلى مصدر الورق «No Cut No Feed» فيُفتح الدرج دون أن يخرج ورق. يعمل على جهاز الكاشير الذي عليه برنامج الفرع." },
  { value: "printer", label: "مع الطباعة عبر تعريف الطابعة", hint: "الدرج موصول بالطابعة ويفتح مع كل وصل إذا فُعّل ذلك في تعريفها على ويندوز." },
  { value: "serial", label: "أمر فتح مباشر عبر منفذ الطابعة", hint: "يفتح الدرج عند إتمام البيع حتى دون طباعة، وزر «الجرار» يفتحه. يحتاج ربط المنفذ مرة واحدة على الجهاز." },
  { value: "none", label: "لا يوجد درج", hint: "لا يُرسل أي أمر لفتح الدرج." },
];

type Section = "display" | "printer" | "growth" | "company";

/** بطاقات شاشة القيم الأولية: كل بطاقة تفتح شاشة مستقلة لإعدادها. */
const SECTIONS: { id: Section; title: string; hint: string; icon: LucideIcon }[] = [
  { id: "display", title: "شاشة الزبون", hint: "تفعيلها على الشاشة الثانية لكل نقطة", icon: Monitor },
  { id: "printer", title: "طابعة الوصولات ودرج النقود", hint: "الطباعة وعرض الورق وفتح الدرج لكل نقطة", icon: Printer },
  { id: "growth", title: "مؤشر النمو في شاشة البيع", hint: "معادلة المقارنة والشهر الميلادي أو الهجري والوردية", icon: TrendingUp },
  { id: "company", title: "إعدادات الشركة", hint: "تأكيد استلام التحويل بين الفروع (كل الفروع)", icon: Building2 },
];

function valuesOf(settings: DeviceSettingValue[] | undefined): DeviceSettingChanges {
  const config = readReceiptConfig(settings);
  const growth = readGrowthConfig(settings);
  return {
    [GROWTH_ENABLED]: growth.enabled,
    [GROWTH_FORMULA]: growth.formula,
    [GROWTH_CALENDAR]: growth.calendar,
    [GROWTH_SHIFT_START]: growth.shiftStart,
    [CUSTOMER_DISPLAY_ENABLED]: settingValue(settings, CUSTOMER_DISPLAY_ENABLED),
    [RECEIPT_PRINTER_ENABLED]: config.enabled,
    [RECEIPT_PRINT_ALWAYS]: config.printAlways,
    [RECEIPT_PAPER_WIDTH]: config.paperWidth,
    [CASH_DRAWER_MODE]: config.drawerMode,
    [CASH_DRAWER_PRINTER]: config.drawerPrinter,
    [CASH_DRAWER_PAPER_SOURCE]: config.drawerPaperSource,
    [RECEIPT_PAPER_SOURCE]: config.receiptPaperSource,
  };
}

function asSettings(values: DeviceSettingChanges): DeviceSettingValue[] {
  return Object.entries(values).map(([key, value]) => ({
    key, label: key, kind: typeof value === "boolean" ? "boolean" : "text", value,
    isDefault: false, updatedAtUtc: null, updatedByName: null, source: null,
  }));
}

/** آخر تعديل بين إعدادات الطابعة والدرج. */
function latestOf(settings: DeviceSettingValue[] | undefined, keys: readonly string[]) {
  return (settings ?? [])
    .filter((item) => keys.includes(item.key) && !item.isDefault)
    .sort((a, b) => (b.updatedAtUtc ?? "").localeCompare(a.updatedAtUtc ?? ""))[0];
}

/**
 * القيم الأولية: تفتح على النقطة الحالية، ويختار المدير أي نقطة في أي فرع أو جميع النقاط.
 * تفتح على بطاقات (شاشة الزبون، طابعة الوصولات ودرج النقود، إعدادات الشركة)، وكل بطاقة تفتح شاشة مستقلة.
 * عند الفتح تُعرض القيم المحفوظة دائماً (كان النموذج القديم لا يعرضها).
 */
export function DeviceInitialValuesScreen({ session, user, onBack }: {
  session: DeviceSession;
  user: CurrentUser;
  onBack: () => void;
}) {
  const client = useMemo(() => createDeviceSettingsClient(session), [session]);
  const [points, setPoints] = useState<PointSettings[]>([]);
  const [canManageAll, setCanManageAll] = useState(false);
  const [notice, setNotice] = useState<string | null>(null);
  const [selected, setSelected] = useState<string>("");
  const [values, setValues] = useState<DeviceSettingChanges>(() => valuesOf(undefined));
  const [initial, setInitial] = useState<DeviceSettingChanges>(() => valuesOf(undefined));
  const [touched, setTouched] = useState<string[]>([]);
  const [pending, setPending] = useState(true);
  const [loaded, setLoaded] = useState(false);
  const [message, setMessage] = useState("");
  const [error, setError] = useState("");
  const [deviceNote, setDeviceNote] = useState("");
  const [localPrinters, setLocalPrinters] = useState<LocalPrinterList | null>(null);
  const [section, setSection] = useState<Section | null>(null);

  const point = selected === ALL_POINTS ? null : points.find((item) => item.deviceId === selected) ?? null;
  const transfers = useMemo(() => createTransferClient(session), [session]);
  const [transferSettings, setTransferSettings] = useState<TransferSettings | null>(null);
  const [requireReceipt, setRequireReceipt] = useState(false);
  const [transferNote, setTransferNote] = useState("");
  const [transferBusy, setTransferBusy] = useState(false);

  useEffect(() => {
    let alive = true;
    transfers.settings()
      .then((loaded) => { if (alive) { setTransferSettings(loaded); setRequireReceipt(loaded.requireReceipt === true); } })
      .catch((cause) => { if (alive) setTransferNote(cause instanceof Error ? cause.message : "تعذر تحميل إعداد التحويل."); });
    return () => { alive = false; };
  }, [transfers]);

  async function saveTransferSettings() {
    setTransferBusy(true);
    setTransferNote("");
    try {
      const saved = await transfers.saveSettings(requireReceipt);
      setTransferSettings(saved);
      setRequireReceipt(saved.requireReceipt);
      setTransferNote("تم حفظ إعداد التحويل لكل الفروع.");
    } catch (cause) {
      setTransferNote(cause instanceof Error ? cause.message : "تعذر حفظ إعداد التحويل.");
    } finally {
      setTransferBusy(false);
    }
  }

  const load = useCallback(async (keep?: string) => {
    setPending(true);
    setError("");
    try {
      const list = await client.points();
      // قاعدة ثابتة: أي قائمة اختيار تُعبّأ بقيم مميزة (distinct). الحالية أولًا فتبقى هي.
      setPoints(distinctBy([...list.points].sort((a, b) => Number(b.isCurrent) - Number(a.isCurrent)), pointLabel));
      setCanManageAll(list.canManageAll);
      setNotice(list.notice);
      const next = keep && (keep === ALL_POINTS || list.points.some((item) => item.deviceId === keep))
        ? keep
        : list.points.find((item) => item.isCurrent)?.deviceId ?? list.points[0]?.deviceId ?? "";
      setSelected(next);
    } catch (caught) {
      setError(caught instanceof Error ? caught.message : "تعذر تحميل نقاط البيع.");
    } finally {
      setPending(false);
      setLoaded(true);
    }
  }, [client]);

  useEffect(() => { void load(); }, [load]);

  // القيم المحفوظة تُعرض عند الفتح وعند تغيير النقطة. لجميع النقاط: نقطة البداية هي النقطة الحالية،
  // و«شاشة الزبون» مفعّلة فقط إن كانت مفعّلة في كل النقاط.
  useEffect(() => {
    setTouched([]);
    setDeviceNote("");
    let next: DeviceSettingChanges;
    if (selected === ALL_POINTS) {
      const base = points.find((item) => item.isCurrent) ?? points[0];
      next = {
        ...valuesOf(base?.settings),
        [CUSTOMER_DISPLAY_ENABLED]: points.length > 0 && points.every((item) => settingValue(item.settings, CUSTOMER_DISPLAY_ENABLED)),
      };
    } else {
      next = valuesOf(point?.settings);
    }
    setValues(next);
    setInitial(next);
  }, [selected, points, point]);

  function change(updates: DeviceSettingChanges) {
    setMessage("");
    setValues((current) => ({ ...current, ...updates }));
    setTouched((current) => [...new Set([...current, ...Object.keys(updates)])]);
  }

  // لجميع النقاط يُرسل كل ما لمسه المستخدم؛ لنقطة واحدة يُرسل ما اختلف عن المحفوظ فقط.
  const changes: DeviceSettingChanges = Object.fromEntries(
    touched
      .filter((key) => selected === ALL_POINTS || values[key] !== initial[key])
      .map((key) => [key, values[key]]),
  );
  const dirty = Object.keys(changes).length > 0;

  async function save() {
    if (!selected || !dirty) return;
    setPending(true);
    setError("");
    setMessage("");
    try {
      const target = selected === ALL_POINTS ? ALL_POINTS : point;
      if (!target) throw new Error("اختر نقطة.");
      const result = await client.save(target, changes);
      setMessage(result.message);
      await load(selected);
    } catch (caught) {
      setError(caught instanceof Error ? caught.message : "تعذر حفظ القيم الأولية.");
    } finally {
      setPending(false);
    }
  }

  const config = readReceiptConfig(asSettings(values));
  const behavior = describeBehavior(config);
  const isCurrentPoint = point?.isCurrent === true;
  const wantsPrinters = section === "printer" && isCurrentPoint && config.enabled;

  // طابعات هذا الجهاز ومصادر ورقها (كقائمتي النموذج القديم)، من برنامج الفرع.
  useEffect(() => {
    if (!wantsPrinters || localPrinters) return undefined;
    let alive = true;
    void listLocalPrinters(session).then((list) => { if (alive) setLocalPrinters(list); });
    return () => { alive = false; };
  }, [wantsPrinters, localPrinters, session]);

  const printerOptions = localPrinters?.supported ? localPrinters.printers : [];
  // «تلقائي» يعرض مصادر الطابعة التي سيختارها برنامج الفرع، حتى يختار المستخدم منها.
  const drawerPrinter = pickLocalPrinter(printerOptions, config.drawerPrinter);
  const sourceOptions = drawerPrinter?.paperSources ?? [];

  async function testPrint() {
    setDeviceNote("جاري إرسال وصل تجريبي…");
    const result = await printReceipt(session, config, {
      businessName: user.businessDisplayName || user.businessName,
      branchName: user.branchName,
      cashierName: user.displayName,
      saleNumber: null,
      when: new Date(),
      customerName: null,
      lines: [{ name: "صنف تجريبي", quantity: "1", unitPrice: "10.00", total: "10.00" }],
      discountTotal: "0",
      total: "10.00",
      payments: [{ method: "Cash", amount: "10.00", tenderedAmount: "20.00", changeAmount: "10.00" }],
      test: true,
    });
    setDeviceNote(result.message);
  }

  async function linkPort() {
    setDeviceNote(await chooseDrawerPort());
  }

  async function testDrawer() {
    setDeviceNote((await kickCashDrawer(session, config)).message);
  }

  const displaySetting = point?.settings.find((item) => item.key === CUSTOMER_DISPLAY_ENABLED);
  const growthSetting = latestOf(point?.settings, [GROWTH_ENABLED, GROWTH_FORMULA, GROWTH_CALENDAR, GROWTH_SHIFT_START]);
  const printerSetting = latestOf(point?.settings, [RECEIPT_PRINTER_ENABLED, RECEIPT_PRINT_ALWAYS, RECEIPT_PAPER_WIDTH, CASH_DRAWER_MODE]);
  const locked = pending || !selected;

  // الرجوع إلى البطاقات يلغي ما لم يُحفظ في الشاشة المفتوحة.
  function closeSection() {
    setValues(initial);
    setTouched([]);
    setMessage("");
    setError("");
    setDeviceNote("");
    setTransferNote("");
    if (transferSettings) setRequireReceipt(transferSettings.requireReceipt === true);
    setSection(null);
  }

  const context = `${user.branchName} · ${user.deviceName}`;

  if (!section) {
    return (
      <section className="card device-settings iv-hub">
        <ScreenHeader title="القيم الأولية" context={context} onBack={onBack} />
        <div className="home-nav">
          {SECTIONS.map(({ id, title, hint, icon: Icon }) => (
            <button key={id} className="home-nav-card" type="button" onClick={() => setSection(id)}>
              <span className="home-nav-icon" aria-hidden="true"><Icon /></span>
              <span><strong>{title}</strong><small>{hint}</small></span>
            </button>
          ))}
        </div>
      </section>
    );
  }

  const title = SECTIONS.find((item) => item.id === section)?.title ?? "القيم الأولية";
  const cards: Record<Section, ReactNode> = {
    display: (
      <section className="iv-card" aria-label="شاشة الزبون">
        <h3 className="iv-card-title"><Monitor aria-hidden="true" />شاشة الزبون</h3>
        <label className="iv-switch">
          <input
            type="checkbox"
            checked={values[CUSTOMER_DISPLAY_ENABLED] === true}
            disabled={locked}
            onChange={(event) => change({ [CUSTOMER_DISPLAY_ENABLED]: event.target.checked })}
          />
          <span>تفعيل شاشة الزبون</span>
        </label>
        <small>تُفتح على الشاشة الثانية تلقائياً عند فتح شاشة البيع.</small>
        {point ? <small>{describeChange(displaySetting)}</small> : null}
      </section>
    ),
    printer: (
      <section className="iv-card iv-printer" aria-label="طابعة الوصولات ودرج النقود">
        <h3 className="iv-card-title"><Printer aria-hidden="true" />طابعة الوصولات ودرج النقود</h3>

        <div className="iv-field">
          <span className="iv-field-label" id="iv-has-printer">هل توجد طابعة وصولات على هذه النقطة؟</span>
          <div className="iv-segment" role="radiogroup" aria-labelledby="iv-has-printer">
            {[{ value: true, label: "نعم" }, { value: false, label: "لا" }].map((option) => (
              <button
                key={option.label}
                type="button"
                role="radio"
                aria-checked={config.enabled === option.value}
                className={config.enabled === option.value ? "is-selected" : undefined}
                disabled={locked}
                onClick={() => {
                  if (config.enabled === option.value) return;
                  // كالنظام القديم: اختيار «نعم» يبدأ دائماً بـ«الطباعة لكل زبون» مطفأة.
                  change(option.value
                    ? { [RECEIPT_PRINTER_ENABLED]: true, [RECEIPT_PRINT_ALWAYS]: false }
                    : { [RECEIPT_PRINTER_ENABLED]: false });
                }}
              >
                {option.label}
              </button>
            ))}
          </div>
          <small>تُرسل الطباعة مباشرة إلى الطابعة المضبوطة على جهاز الكاشير، دون نافذة طباعة.</small>
        </div>

        {config.enabled ? <>
          <label className="iv-switch">
            <input
              type="checkbox"
              checked={config.printAlways}
              disabled={locked}
              onChange={(event) => change({ [RECEIPT_PRINT_ALWAYS]: event.target.checked })}
            />
            <span>طباعة وصل لكل زبون تلقائياً</span>
          </label>
          <small>إن أُطفئ: لا يُطبع وصل إلا بزر «طباعة وصل» عندما يطلبه الزبون.</small>

          <div className="iv-field">
            <span className="iv-field-label" id="iv-paper">عرض ورق الوصل</span>
            <div className="iv-segment" role="radiogroup" aria-labelledby="iv-paper">
              {PAPER_OPTIONS.map((option) => (
                <button
                  key={option.value}
                  type="button"
                  role="radio"
                  aria-checked={config.paperWidth === option.value}
                  className={config.paperWidth === option.value ? "is-selected" : undefined}
                  disabled={locked}
                  onClick={() => change({ [RECEIPT_PAPER_WIDTH]: option.value })}
                >
                  {option.label}
                </button>
              ))}
            </div>
          </div>

          <fieldset className="iv-field iv-choices">
            <legend className="iv-field-label">طريقة فتح درج النقود</legend>
            {DRAWER_OPTIONS.map((option) => (
              <label key={option.value} className={config.drawerMode === option.value ? "iv-choice is-selected" : "iv-choice"}>
                <input
                  type="radio"
                  name="iv-drawer"
                  value={option.value}
                  checked={config.drawerMode === option.value}
                  disabled={locked}
                  onChange={() => change({ [CASH_DRAWER_MODE]: option.value })}
                />
                <span>
                  <strong>{option.label}</strong>
                  <small>{option.hint}</small>
                </span>
              </label>
            ))}
          </fieldset>

          {wantsPrinters && localPrinters ? (
            localPrinters.supported && printerOptions.length > 0 ? (
              <div className="iv-field iv-drawer-printer">
                <label className="iv-select">
                  <span className="iv-field-label">طابعة الوصولات</span>
                  <select
                    value={config.drawerPrinter}
                    disabled={locked}
                    onChange={(event) => change({ [CASH_DRAWER_PRINTER]: event.target.value, [CASH_DRAWER_PAPER_SOURCE]: "", [RECEIPT_PAPER_SOURCE]: "" })}
                  >
                    <option value="">تلقائي (الطابعة التي فيها No Cut No Feed)</option>
                    {printerOptions.map((item) => (
                      <option key={item.name} value={item.name}>{item.name}{item.isDefault ? " (الافتراضية)" : ""}</option>
                    ))}
                  </select>
                </label>
                <label className="iv-select">
                  <span className="iv-field-label">مصدر الورق لطباعة الوصل وقصه</span>
                  <select
                    value={config.receiptPaperSource}
                    disabled={locked}
                    onChange={(event) => change({ [RECEIPT_PAPER_SOURCE]: event.target.value })}
                  >
                    <option value="">تلقائي (Document Cut)</option>
                    {sourceOptions.map((source) => <option key={source} value={source}>{source}</option>)}
                  </select>
                </label>
                {config.drawerMode === "emptyPrint" ? <label className="iv-select">
                  <span className="iv-field-label">مصدر الورق لفتح الدرج</span>
                  <select
                    value={config.drawerPaperSource}
                    disabled={locked}
                    onChange={(event) => change({ [CASH_DRAWER_PAPER_SOURCE]: event.target.value })}
                  >
                    <option value="">تلقائي (No Cut No Feed)</option>
                    {sourceOptions.map((source) => <option key={source} value={source}>{source}</option>)}
                  </select>
                </label> : null}
                <small>اختر نفس المصادر التي كانت مضبوطة في النظام القديم: مصدر يطبع ويقص للوصل، ومصدر لا يسحب ولا يقص لفتح الدرج. تُحفظ بالاسم.</small>
              </div>
            ) : (
              <p className="device-settings-hint">{localPrinters.message || "لا توجد طابعات معرّفة على هذا الجهاز."} سيُختار تلقائياً عند البيع.</p>
            )
          ) : null}

          {wantsPrinters && localPrinters?.supported === false && isWindows() ? (
            <div className="iv-device-tools" role="group" aria-label="الطباعة المباشرة">
              <span className="iv-field-label">طباعة الوصل مباشرة بدون نافذة</span>
              <ol className="iv-steps">
                <li>اطبع وصلاً تجريبياً واختر طابعة الوصولات من النافذة، ليتذكرها المتصفح.</li>
                <li>اضغط «تفعيل الطباعة المباشرة»، وافتح الملف الذي ينزل مرة واحدة.</li>
                <li>افتح البرنامج بعدها دائماً من أيقونة VellPOS على سطح المكتب.</li>
              </ol>
              <div className="iv-tool-buttons">
                <button type="button" className="primary-button" onClick={() => { downloadDirectPrintFile(); setDeviceNote("نزل الملف. افتحه من تنزيلات المتصفح، واضغط «نعم»."); }}>تفعيل الطباعة المباشرة</button>
              </div>
              <small>ليست خدمة ولا برنامجاً. بعد التفعيل يخرج كل ما يُطبع من هذا المتصفح مباشرة على طابعة الوصولات، إلا الباركود إذا فعّلت طباعته من شاشة «طباعة الباركود».</small>
            </div>
          ) : null}

          {isCurrentPoint ? (
            <div className="iv-device-tools" aria-label="تجربة على هذا الجهاز">
              <span className="iv-field-label">تجربة على هذا الجهاز</span>
              <div className="iv-tool-buttons">
                <button type="button" className="ghost-button" disabled={pending} onClick={() => void testPrint()}>طباعة وصل تجريبي</button>
                {config.drawerMode === "serial" ? (
                  <button type="button" className="ghost-button" disabled={pending || !isSerialSupported()} onClick={() => void linkPort()}>ربط منفذ الطابعة</button>
                ) : null}
                {config.drawerMode === "serial" || config.drawerMode === "emptyPrint" || config.drawerMode === "rawKick" ? (
                  <button type="button" className="ghost-button" disabled={pending || (config.drawerMode === "serial" && !isSerialSupported())} onClick={() => void testDrawer()}>تجربة فتح الدرج</button>
                ) : null}
              </div>
              {deviceNote ? <p className="device-settings-hint" role="status">{deviceNote}</p> : null}
            </div>
          ) : null}
        </> : null}

        <div className="iv-summary" aria-label="ماذا يحدث عند البيع">
          <strong>ماذا يحدث عند البيع؟</strong>
          <ul>{behavior.map((line) => <li key={line}>{line}</li>)}</ul>
        </div>
        {point ? <small>{describeChange(printerSetting)}</small> : null}
      </section>
    ),
    growth: (
      <section className="iv-card" aria-label="مؤشر النمو في شاشة البيع">
        <h3 className="iv-card-title"><TrendingUp aria-hidden="true" />مؤشر النمو في شاشة البيع</h3>
        <label className="iv-switch">
          <input
            type="checkbox"
            checked={values[GROWTH_ENABLED] !== false}
            disabled={locked}
            onChange={(event) => change({ [GROWTH_ENABLED]: event.target.checked })}
          />
          <span>إظهار مؤشري النمو (اليوم والوردية)</span>
        </label>
        <small>مؤشران بين أزرار الإجراءات ولوحة الأرقام: نسبة ما حققه الفرع كله من معدل اليوم كاملاً ومن معدل الوردية الحالية.</small>

        <fieldset className="iv-field iv-choices">
          <legend className="iv-field-label">معادلة المقارنة</legend>
          {GROWTH_FORMULAS.map((option) => (
            <label key={option.value} className={values[GROWTH_FORMULA] === option.value ? "iv-choice is-selected" : "iv-choice"}>
              <input
                type="radio"
                name="iv-growth-formula"
                value={option.value}
                checked={values[GROWTH_FORMULA] === option.value}
                disabled={locked}
                onChange={() => change({ [GROWTH_FORMULA]: option.value })}
              />
              <span>
                <strong>{option.label}</strong>
                <small>{option.hint}</small>
              </span>
            </label>
          ))}
        </fieldset>

        <div className="iv-field">
          <span className="iv-field-label" id="iv-growth-calendar">الشهر المعتمد في الحسابات</span>
          <div className="iv-segment" role="radiogroup" aria-labelledby="iv-growth-calendar">
            {GROWTH_CALENDARS.map((option) => (
              <button
                key={option.value}
                type="button"
                role="radio"
                aria-checked={values[GROWTH_CALENDAR] === option.value}
                className={values[GROWTH_CALENDAR] === option.value ? "is-selected" : undefined}
                disabled={locked}
                onClick={() => change({ [GROWTH_CALENDAR]: option.value })}
              >
                {option.label}
              </button>
            ))}
          </div>
          <small>الهجري يقارن رمضان برمضان والأعياد بالأعياد في معادلة النظام القديم و«العام الماضي».</small>
        </div>

        <label className="iv-select">
          <span className="iv-field-label">بداية الوردية المسائية</span>
          <select
            value={String(values[GROWTH_SHIFT_START] ?? "16:00")}
            disabled={locked}
            onChange={(event) => change({ [GROWTH_SHIFT_START]: event.target.value })}
          >
            {GROWTH_SHIFT_STARTS.map((time) => <option key={time} value={time}>{time}</option>)}
          </select>
        </label>
        <small>قبلها الوردية الصباحية، وبعدها المسائية حتى آخر اليوم (كالنظام القديم: 16:00).</small>
        <small>مؤشر «اليوم كاملاً» = مبيعات اليوم حتى الآن ÷ معدل مبيعات اليوم كاملاً، ومؤشر الوردية = مبيعات الوردية حتى الآن ÷ معدل الوردية كاملة (كالنظام القديم). العقرب يقف عند النسبة، واللون يبيّن الوتيرة مقابل نفس الساعة: أخضر سابق، أصفر قريب (90-99%)، أحمر متأخر.</small>
        {point ? <small>{describeChange(growthSetting)}</small> : null}
      </section>
    ),
    company: (
      <section className="iv-card device-company-settings" aria-label="إعدادات الشركة">
        <h3 className="iv-card-title"><Building2 aria-hidden="true" />إعدادات الشركة (كل الفروع)</h3>
        <label className="iv-switch">
          <input
            type="checkbox"
            checked={requireReceipt}
            disabled={transferBusy || !transferSettings?.canManage}
            onChange={(event) => { setRequireReceipt(event.target.checked); setTransferNote(""); }}
          />
          <span>تأكيد استلام التحويل بين الفروع</span>
        </label>
        <small>
          {requireReceipt
            ? "عند التثبيت تُخصم الكميات من المرسِل، وتُضاف للمستلِم عندما يؤكد الاستلام ويكتب ما وصل فعلاً."
            : "بلا تأكيد (الافتراضي): عند التثبيت تُخصم الكميات من المرسِل وتُضاف للمستلِم معاً."}
        </small>
        {transferSettings?.updatedAt ? <small>آخر تعديل{transferSettings.updatedByName ? ` بواسطة ${transferSettings.updatedByName}` : ""} · {formatTime(transferSettings.updatedAt)}</small> : null}
        {transferSettings && !transferSettings.canManage ? <small>تغيير هذا الإعداد للمدير والمشرف فقط.</small> : null}
        {transferNote ? <p className="device-settings-hint" role="status">{transferNote}</p> : null}
        {transferSettings?.canManage ? (
          <button
            className="primary-button"
            type="button"
            disabled={transferBusy || requireReceipt === transferSettings.requireReceipt}
            onClick={() => void saveTransferSettings()}
          >
            حفظ إعداد التحويل
          </button>
        ) : null}
      </section>
    ),
  };

  if (section === "company") {
    return (
      <section className="card device-settings">
        <ScreenHeader title={title} context={context} onBack={closeSection} />
        <div className="iv-cards is-single">{cards.company}</div>
      </section>
    );
  }

  return (
    <section className="card device-settings" style={{ position: "relative" }}>
      <ScreenHeader title={title} context={context} onBack={closeSection} />
      {!loaded ? <Waiting label="جاري تحميل نقاط البيع وقيمها…" /> : <>
      {pending ? <Waiting variant="overlay" label="يرجى الانتظار…" /> : null}

      <div className="iv-target">
        <label className="device-point-picker">
          <span>النقطة</span>
          <select
            value={selected}
            disabled={pending || !canManageAll}
            onChange={(event) => { setMessage(""); setSelected(event.target.value); }}
          >
            {points.map((item) => (
              <option key={item.deviceId} value={item.deviceId}>
                {pointLabel(item)}{item.isCurrent ? " — النقطة الحالية" : ""}
              </option>
            ))}
            {canManageAll ? <option value={ALL_POINTS}>جميع النقاط في كل الفروع</option> : null}
          </select>
        </label>
        {notice ? <p className="device-settings-hint">{notice}</p> : null}
        <p className="device-settings-hint">
          {selected === ALL_POINTS
            ? "سيُطبَّق ما تغيّره فقط على كل نقاط البيع في كل الفروع."
            : point?.isCurrent
              ? "هذه النقطة التي تعمل عليها الآن. التعديل يخصها وحدها."
              : "التعديل يخص النقطة المختارة وحدها، ويصل إلى فرعها بعد ترحيله إلى الإدارة المركزية."}
        </p>
        {point ? <small className="iv-sync">{syncLine(point)}</small> : null}
      </div>

      <div className="iv-cards is-single">{cards[section]}</div>

      <div className="iv-savebar">
        <button className="primary-button" type="button" disabled={pending || !dirty} onClick={() => void save()}>
          {selected === ALL_POINTS ? "حفظ لجميع النقاط" : "حفظ"}
        </button>
        <div className="iv-savebar-status">
          {error ? <p className="form-error">{error}</p> : null}
          {message ? <p className="update-result is-ok" role="status">{message}</p> : null}
          {!error && !message ? <small>{dirty ? `تغييرات غير محفوظة: ${Object.keys(changes).length}` : "لا تغييرات غير محفوظة."}</small> : null}
        </div>
      </div>
      </>}
    </section>
  );
}
