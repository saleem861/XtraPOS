import { useEffect, useMemo, useRef, useState, type KeyboardEvent } from "react";
import { ArrowLeft, CircleCheck, Pencil, Save, Send, ShieldCheck, Tag } from "lucide-react";
import { SetupClientError, deviceHeaders } from "../api/client";
import { type CreditPolicy, type CustomerWriteBody, type SpecialPriceRow } from "../api/customers";
import { customerClientFor, OFFLINE_CUSTOMER_SAVED, queueMembershipException } from "../offline/offlineCustomers";
import { offlineItemClient, offlinePricingClient } from "../offline/offlineSale";
import { createItemClient } from "../api/items";
import { distinctBy } from "../distinct";
import { createPricingClient } from "../api/pricing";
import { ExceptionalPricesScreen } from "./ExceptionalPricesScreen";
import { ScreenHeader } from "./ScreenHeader";
import { clearNewCustomerDraft, pendingEnrollmentKey, writeNewCustomerDraft } from "../membership/newCustomerDraft";
import { CustomerWhatsAppVerify } from "./CustomerWhatsAppVerify";
import { CustomerMembershipSection } from "./CustomerMembershipSection";
import { CustomerWhatsAppNumbers } from "./CustomerWhatsAppNumbers";
import { walletAccountParts } from "../membership/walletCard";
import { FullKeyboard } from "./FullKeyboard";
import {
  alternatePalestinianPrefix,
  canSaveCustomer,
  customerSaveConfirmed,
  customerTypeDefault,
  customerTypeOrder,
  orderCustomerTypes,
  orderPriceTypes,
  priceTypeArabicName,
  defaultCallingCode,
  destinationE164,
  displayCallingCode,
  exceptionalPriceSummary,
  fallbackCallingCodes,
  nextCustomerField,
  normalizeCallingCodes,
  otpCodeLength,
  phoneOtpEnabled,
  prefixRetryAllowed,
  splitPastedCallingCode,
  usesDesktopCustomerKeyboard,
  whatsAppSendError,
  whatsAppLocalFromCustomerNumber,
  type CallingCodeOption,
} from "../customers/newCustomerForm";
import { creditActivationError, creditStatusState, creditSwitchState } from "../credit/creditPolicyForm";
import type { DeviceSession } from "../types/setup";
import { KeyboardToggle, useFullKeyboardVisible } from "./keyboardVisibility";

const countryFlags: Record<string, string> = {
  فلسطين: "🇵🇸",
  إسرائيل: "🇮🇱",
  الأردن: "🇯🇴",
  السعودية: "🇸🇦",
  الإمارات: "🇦🇪",
  مصر: "🇪🇬",
  لبنان: "🇱🇧",
  سوريا: "🇸🇾",
  العراق: "🇮🇶",
  الكويت: "🇰🇼",
  عمان: "🇴🇲",
  قطر: "🇶🇦",
  البحرين: "🇧🇭",
};

function countryOptionLabel(country: CallingCodeOption): string {
  const flag = countryFlags[country.name] ?? "";
  return `${flag ? `${flag} ` : ""}${country.name} ${displayCallingCode(country.code)}`;
}

function FieldCombo({ id, label, value, placeholder, options, onChange, onKeyDown, menuClass }: {
  id: string;
  label: string;
  value: string;
  placeholder: string;
  options: { value: string; label: string }[];
  onChange: (value: string) => void;
  onKeyDown?: (event: KeyboardEvent<HTMLButtonElement>) => void;
  menuClass?: string;
}) {
  const [open, setOpen] = useState(false);
  const selected = options.find((option) => option.value === value);
  return (
    <div className={`nc-combo ${menuClass ?? ""}`}>
      <button id={id} type="button" className="nc-combo-trigger" role="combobox" aria-expanded={open} aria-label={label} onClick={() => setOpen((current) => !current)} onKeyDown={onKeyDown}>
        <span>{selected?.label ?? placeholder}</span>
      </button>
      {open ? (
        <ul className="nc-combo-menu" role="listbox">
          {options.length === 0 ? <li><span className="nc-combo-empty">لا توجد خيارات محفوظة</span></li> : null}
          {distinctBy(options, (option) => option.label).map((option) => (
            <li key={`${option.value}-${option.label}`}>
              <button type="button" role="option" title={option.label} aria-selected={option.value === value} onClick={() => { onChange(option.value); setOpen(false); }}>{option.label}</button>
            </li>
          ))}
        </ul>
      ) : null}
    </div>
  );
}

export function NewCustomerScreen({ session, onBack, onSaved, title = "إضافة زبون جديد", customerId, permissions = [], readOnly = false, hideCredit = false, scannedAccount = "", whatsAppVerified, phoneOtp = phoneOtpEnabled }: {
  /** رقم وصل برسالة واتساب في شاشة البيع وليس مسجلاً: يُعبّأ محققاً للزبون الجديد. */
  whatsAppVerified?: { phoneE164: string; verificationId: string };
  /** يظهر إرسال رمز التحقق للهاتف (مخفي افتراضياً، انظر phoneOtpEnabled). */
  phoneOtp?: boolean;
  session: DeviceSession;
  /** حساب ممسوح عند البيع غير مربوط بزبون: يظهر في خانة العضوية ويُربط بعد الحفظ. */
  scannedAccount?: string;
  onBack: () => void;
  onSaved: (customerId: string) => void;
  title?: string;
  customerId?: string;
  permissions?: string[];
  readOnly?: boolean;
  hideCredit?: boolean;
}) {
  const customers = useMemo(() => customerClientFor(session), [session]);
  const items = useMemo(() => offlineItemClient(session, createItemClient(session)), [session]);
  const pricing = useMemo(() => offlinePricingClient(session, createPricingClient(session)), [session]);
  const [codes, setCodes] = useState<CallingCodeOption[]>(fallbackCallingCodes);
  const [classifications, setClassifications] = useState<{ customerClassificationId: string; name: string }[]>([]);
  const [priceTypes, setPriceTypes] = useState<{ priceTypeId: string; priceCode: string; priceName: string }[]>([]);
  const [customerNumber, setCustomerNumber] = useState("");
  const [name, setName] = useState("");
  const [whatsAppLocal, setWhatsAppLocal] = useState("");
  const [whatsAppEdited, setWhatsAppEdited] = useState(false);
  const [countryCode, setCountryCode] = useState(defaultCallingCode);
  const [classificationId, setClassificationId] = useState("");
  const [priceTypeId, setPriceTypeId] = useState("");
  const [discount, setDiscount] = useState("");
  const storedPriceMissing = useRef(false);
  const loadedPriceCode = useRef("");
  const loadedClassificationName = useRef("");
  const loadedCredit = useRef({ enabled: false, limit: "0", terms: "30", status: "Inactive" });
  const [notes, setNotes] = useState("");
  const [recordVersion, setRecordVersion] = useState("");
  const [verifiedDestination, setVerifiedDestination] = useState<string | null>(null);
  const [originalDestination, setOriginalDestination] = useState<string | null>(null);
  const [otp, setOtp] = useState(() => Array.from({ length: otpCodeLength }, () => ""));
  const [verificationId, setVerificationId] = useState<string | null>(null);
  const [resendAt, setResendAt] = useState(0);
  const [now, setNow] = useState(Date.now());
  const [message, setMessage] = useState("");
  const [duplicateNotice, setDuplicateNotice] = useState("");
  const [saveUi, setSaveUi] = useState<"idle" | "saving" | "success">("idle");
  const [passkeyVerified, setPasskeyVerified] = useState(false);
  const [passkeySessionId, setPasskeySessionId] = useState<string | null>(null);
  const [specials, setSpecials] = useState<SpecialPriceRow[]>([]);
  const [specialsOpen, setSpecialsOpen] = useState(false);
  const [desktopKeyboard, setDesktopKeyboard] = useState(usesDesktopCustomerKeyboard);
  const [keyboardOpen] = useFullKeyboardVisible();
  const [savedCustomerId, setSavedCustomerId] = useState(customerId);
  const [pendingEnrollment, setPendingEnrollment] = useState("");
  const [membershipDisplay, setMembershipDisplay] = useState(scannedAccount);
  const [skipMembership, setSkipMembership] = useState(false);
  const [whatsAppReady, setWhatsAppReady] = useState(Boolean(whatsAppVerified));
  const [creditEnabled, setCreditEnabled] = useState(false);
  const [creditLimit, setCreditLimit] = useState("0");
  const [paymentTermDays, setPaymentTermDays] = useState("30");
  const [creditStatus, setCreditStatus] = useState("Inactive");
  const [creditVersion, setCreditVersion] = useState("");
  const [creditOutstanding, setCreditOutstanding] = useState(0);
  const [creditAvailable, setCreditAvailable] = useState(!customerId);
  const [creditNotice, setCreditNotice] = useState("");
  const [creditAvailableAmount, setCreditAvailableAmount] = useState<number | null>(null);

  useEffect(() => {
    if (customerId) return;
    clearNewCustomerDraft();
    setPendingEnrollment("");
    setMembershipDisplay(scannedAccount);
    // بطاقة محفظة غير مربوطة مُسحت عند البيع: اسم صاحبها وجواله كما كتبهما على هاتفه يُعبَّآن هنا.
    const card = walletAccountParts(scannedAccount);
    if (card) {
      setName((current) => current || card.name);
      if (card.phone && !card.phone.startsWith("+")) setWhatsAppLocal((current) => current || card.phone);
    }
  }, [customerId, scannedAccount]);

  useEffect(() => {
    if (desktopKeyboard || !window.visualViewport) return undefined;
    const viewport = window.visualViewport;
    const apply = () => {
      const inset = Math.max(0, window.innerHeight - viewport.height - viewport.offsetTop);
      document.documentElement.style.setProperty("--keyboard-inset", `${inset}px`);
    };
    viewport.addEventListener("resize", apply);
    viewport.addEventListener("scroll", apply);
    return () => {
      viewport.removeEventListener("resize", apply);
      viewport.removeEventListener("scroll", apply);
      document.documentElement.style.removeProperty("--keyboard-inset");
    };
  }, [desktopKeyboard]);
  const canManageCredit = permissions.includes("System.Administer") || permissions.includes("Credit.ManageLimit");
  const canSuspendCredit = canManageCredit || permissions.includes("Credit.Suspend");

  useEffect(() => {
    void customers.classifications().then(setClassifications).catch(() => setMessage("تعذر تحميل أنواع الزبائن."));
    void customers.priceTypes().then(setPriceTypes).catch(() => setMessage("تعذر تحميل التسعيرات."));
    void customers.callingCodes().then((rows) => setCodes(normalizeCallingCodes(rows))).catch(() => setMessage("تعذر تحميل القائمة الدولية. +972 و +970 متاحتان."));
    if (customerId) {
      void customers.get(customerId).then((row) => {
        if (!row) return;
        setCustomerNumber(row.customerNumber ?? "");
        setName(row.name ?? "");
        setClassificationId(row.customerClassificationId ?? "");
        const storedPrice = row.priceTypeId ?? "";
        storedPriceMissing.current = storedPrice === "";
        loadedPriceCode.current = row.priceCode ?? "";
        setPriceTypeId(storedPrice);
        setDiscount(row.variableValueDiscountPercent == null || row.variableValueDiscountPercent === "" ? "" : String(row.variableValueDiscountPercent));
        setNotes(row.notes ?? "");
        setRecordVersion(row.rowVersion ?? "");
        loadedClassificationName.current = row.classificationName ?? "";
        const phone = row.whatsAppPhoneE164 || row.phone || "";
        const split = splitPastedCallingCode(phone, codes);
        const loadedCode = split?.countryCode ?? countryCode;
        const loadedLocal = split ? split.localNumber : phone.replace(/\D/g, "");
        if (split) setCountryCode(split.countryCode);
        if (loadedLocal) setWhatsAppLocal(loadedLocal);
        setOriginalDestination(destinationE164(loadedCode, loadedLocal));
        if (row.phoneVerificationStatus === "Verified" && row.whatsAppPhoneE164) setVerifiedDestination(row.whatsAppPhoneE164);
      }).catch(() => setMessage("تعذر تحميل بيانات الزبون."));
      void customers.specialPrices(customerId).then(setSpecials).catch(() => setSpecials([]));
      void loadCreditPolicy(customerId);
    }
  }, [customers, customerId]);

  useEffect(() => {
    if (!customerId || priceTypes.length === 0) return;
    const known = priceTypes.some((price) => price.priceTypeId === priceTypeId);
    if (known) return;
    const byCode = loadedPriceCode.current
      ? priceTypes.find((price) => price.priceCode.localeCompare(loadedPriceCode.current, undefined, { sensitivity: "accent" }) === 0)
      : undefined;
    if (byCode) {
      setPriceTypeId(byCode.priceTypeId);
      return;
    }
    if (!storedPriceMissing.current) return;
    const selected = classifications.find((row) => row.customerClassificationId === classificationId);
    const defaults = selected ? customerTypeDefault(selected.name, priceTypes) : null;
    if (defaults?.priceTypeId) setPriceTypeId(defaults.priceTypeId);
  }, [customerId, classificationId, classifications, priceTypes, priceTypeId]);

  useEffect(() => {
    if (!customerId || classifications.length === 0 || !classificationId) return;
    if (classifications.some((row) => row.customerClassificationId === classificationId)) return;
    const match = classifications.find((row) => row.name === loadedClassificationName.current);
    if (match) setClassificationId(match.customerClassificationId);
  }, [customerId, classificationId, classifications]);

  // م2: الشاشة تبدأ والمؤشر على «رقم الزبون»، في الإضافة والتعديل.
  useEffect(() => {
    if (readOnly) return;
    const field = document.getElementById("customer-number");
    if (field instanceof HTMLInputElement && !field.disabled) field.focus({ preventScroll: true });
  }, [readOnly, customerId]);

  useEffect(() => {
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, []);

  useEffect(() => {
    if (typeof window.matchMedia !== "function") return;
    const query = window.matchMedia("(pointer: fine) and (hover: hover)");
    const apply = () => setDesktopKeyboard(query.matches);
    apply();
    query.addEventListener("change", apply);
    window.addEventListener("resize", apply);
    return () => {
      query.removeEventListener("change", apply);
      window.removeEventListener("resize", apply);
    };
  }, []);

  const destination = destinationE164(countryCode, whatsAppLocal);
  const saveEnabled = !readOnly && canSaveCustomer({ verifiedDestination, originalDestination, countryCode, whatsAppLocal, name, classificationId, priceTypeId, passkeyVerified, skipElectronicId: skipMembership, membershipVerified: Boolean(pendingEnrollment || scannedAccount) });
  const wait = Math.max(0, Math.ceil((resendAt - now) / 1000));
  const orderedTypes = orderCustomerTypes(classifications);
  const knownTypes = orderedTypes.filter((row) => (customerTypeOrder as readonly string[]).includes(row.name.trim()));
  const shownTypes = knownTypes.length > 0 ? knownTypes : orderedTypes;
  const shownPrices = orderPriceTypes(priceTypes);

  function focusField(id: string | null) {
    if (!id) return;
    const field = document.getElementById(id);
    field?.focus();
    if (field && !desktopKeyboard && typeof field.scrollIntoView === "function") field.scrollIntoView({ block: "center" });
  }

  function fieldAvailable(id: string): boolean {
    const field = document.getElementById(id);
    if (!field) return false;
    if ((field as HTMLInputElement | HTMLButtonElement).disabled) return false;
    return !field.closest("fieldset:disabled");
  }

  function advance(current: string) {
    // التحقق يلزم فقط إن لم يكتمل بعد (الحفظ ممكن = لا حاجة لإرسال الرمز).
    focusField(nextCustomerField(current, fieldAvailable, !saveEnabled));
  }

  function onEnter(event: KeyboardEvent<HTMLElement>, current: string) {
    if (event.key !== "Enter") return;
    event.preventDefault();
    advance(current);
  }

  function changeCustomerNumber(value: string) {
    setCustomerNumber(value);
    if (!whatsAppEdited) {
      setWhatsAppLocal(whatsAppLocalFromCustomerNumber(value));
      setVerifiedDestination(null);
    }
  }

  function changeWhatsApp(value: string) {
    const pasted = splitPastedCallingCode(value, codes);
    if (pasted) {
      setCountryCode(pasted.countryCode);
      setWhatsAppLocal(pasted.localNumber);
    } else {
      setWhatsAppLocal(value.replace(/\D/g, ""));
    }
    setWhatsAppEdited(value.trim() !== "");
    setVerifiedDestination(null);
    setPasskeyVerified(false);
    setPasskeySessionId(null);
  }

  /** رقم الزبون كما وصل من واتسابه (بمقدمته الصحيحة) يحل محل المكتوب. */
  function applyWhatsAppVerified(phoneE164: string, id: string) {
    const phone = splitPastedCallingCode(phoneE164, codes);
    if (!phone) {
      setMessage("وصلت رسالة الزبون، ولم تُعرف مقدمة رقمه.");
      return;
    }
    setCountryCode(phone.countryCode);
    setWhatsAppLocal(phone.localNumber);
    setWhatsAppEdited(true);
    setVerificationId(id);
    setVerifiedDestination(destinationE164(phone.countryCode, phone.localNumber));
    setMessage("");
  }

  const whatsAppApplied = useRef("");
  useEffect(() => {
    if (!whatsAppVerified || customerId || whatsAppApplied.current === whatsAppVerified.verificationId) return;
    whatsAppApplied.current = whatsAppVerified.verificationId;
    applyWhatsAppVerified(whatsAppVerified.phoneE164, whatsAppVerified.verificationId);
  });

  function changeType(id: string) {
    setClassificationId(id);
    const selected = classifications.find((row) => row.customerClassificationId === id);
    const defaults = selected ? customerTypeDefault(selected.name, priceTypes) : null;
    if (defaults) {
      setPriceTypeId(defaults.priceTypeId);
      setDiscount(defaults.discount);
    }
  }

  function body(): CustomerWriteBody {
    const parsed = Number(discount);
    return {
      customerNumber,
      name,
      phone: whatsAppLocal,
      whatsAppCountryCode: countryCode,
      whatsAppConsent: false,
      customerClassificationId: classificationId,
      priceTypeId,
      notes,
      rowVersion: recordVersion || undefined,
      verificationId: verificationId ?? undefined,
      variableValueDiscountPercent: Number.isFinite(parsed) ? parsed : undefined,
      passkeySessionId: !customerId && passkeyVerified ? passkeySessionId ?? undefined : undefined,
      membershipAttemptId: !customerId && pendingEnrollment ? pendingEnrollment : undefined,
      withoutElectronicId: !customerId && skipMembership && !pendingEnrollment ? true : undefined,
      specialPrices: customerId ? undefined : specials.filter((row) => row.isActive).map((row) => ({
        itemNumber: row.itemNumber,
        minimumQuantity: row.minimumQuantity,
        bundlePrice: row.bundlePrice,
      })),
    };
  }

  async function send(country = countryCode, usedFallback = false) {
    setMessage("");
    const destinationForSend = destinationE164(country, whatsAppLocal);
    if (!customerNumber.trim() || !name.trim() || !classificationId || !priceTypeId || !destinationForSend) {
      setMessage("يرجى إكمال رقم الزبون والاسم ورقم الهاتف ونوع الزبون والتسعيرة.");
      return;
    }
    try {
      const sent = await customers.sendRegistration(customerNumber.trim(), destinationForSend);
      setCountryCode(country);
      setVerificationId(sent.verificationId);
      setResendAt(Date.parse(sent.resendAvailableAt));
      setMessage(`تم إرسال رمز التحقق إلى ${sent.maskedDestination}`);
    } catch (error) {
      const text = error instanceof SetupClientError ? error.message : "";
      const alternate = alternatePalestinianPrefix(country);
      if (prefixRetryAllowed(country, text, usedFallback) && alternate) {
        setMessage("تعذر الإرسال. تجري محاولة المقدمة البديلة.");
        await send(alternate, true);
        return;
      }
      setMessage(whatsAppSendError(text));
    }
  }

  async function verify() {
    if (!verificationId || !destination) return;
    try {
      await customers.verifyRegistration(verificationId, destination, otp.join(""));
      const pending = sessionStorage.getItem(pendingEnrollmentKey);
      if (pending) {
        const proved = await fetch("/api/membership/enrollment/prove", {
          method: "POST",
          credentials: "same-origin",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ attemptId: pending, verificationId, destination, otp: otp.join("") }),
        });
        if (!proved.ok) {
          setMessage("تم التحقق من الهاتف، وتعذر تثبيت تسجيل العضوية.");
          return;
        }
        setPendingEnrollment(pending);
      }
      setVerifiedDestination(destination);
      setMessage("تم التحقق من رقم الهاتف بنجاح");
    } catch (error) {
      setMessage(error instanceof SetupClientError ? error.message : "رمز التحقق غير صحيح.");
    }
  }

  function fillOtp(index: number, value: string) {
    const digits = value.replace(/\D/g, "");
    if (digits.length > 1) {
      const next = digits.slice(0, otpCodeLength).split("");
      setOtp([...next, ...Array.from({ length: otpCodeLength }, () => "")].slice(0, otpCodeLength));
      return;
    }
    const next = [...otp];
    next[index] = digits;
    setOtp(next);
    const boxes = document.querySelectorAll<HTMLInputElement>(".new-customer-otp input");
    if (digits && boxes[index + 1]) boxes[index + 1].focus();
  }

  function applyCreditPolicy(policy: CreditPolicy) {
    setCreditEnabled(policy.creditEnabled);
    setCreditLimit(String(policy.creditLimit));
    setPaymentTermDays(String(policy.paymentTermDays));
    setCreditStatus(policy.creditStatus);
    setCreditVersion(policy.rowVersion);
    setCreditOutstanding(policy.outstanding);
    setCreditAvailableAmount(policy.available);
    setCreditAvailable(policy.centralReachable);
    setCreditNotice(policy.centralReachable ? "" : "تعذر الاتصال بجهة الائتمان المركزية.");
    loadedCredit.current = {
      enabled: policy.creditEnabled,
      limit: String(policy.creditLimit),
      terms: String(policy.paymentTermDays),
      status: policy.creditStatus,
    };
  }

  function loadCreditPolicy(id: string) {
    void customers.creditPolicy(id).then(applyCreditPolicy).catch((error: unknown) => {
      setCreditAvailable(false);
      setCreditAvailableAmount(null);
      setCreditNotice(error instanceof SetupClientError ? error.message : "تعذر الاتصال بجهة الائتمان المركزية.");
    });
  }

  async function saveCredit(customerIdToSave: string, activation: { enabled: boolean; status: "Active" | "Inactive" | "Suspended" }, limit: number, terms: number) {
    const policy = await customers.saveCreditPolicy(customerIdToSave, {
      creditEnabled: activation.enabled,
      creditLimit: limit,
      paymentTermDays: terms,
      creditStatus: activation.status,
      rowVersion: creditVersion || undefined,
      reason: "customer-screen",
    });
    applyCreditPolicy(policy);
  }

  function applyLoaded(row: { customerNumber?: string | null; name?: string; customerClassificationId?: string | null; priceTypeId?: string | null; priceCode?: string | null; variableValueDiscountPercent?: string | number | null; notes?: string | null; rowVersion?: string | null; whatsAppPhoneE164?: string | null; phone?: string | null; phoneVerificationStatus?: string | null }) {
    setCustomerNumber(row.customerNumber ?? "");
    setName(row.name ?? "");
    setClassificationId(row.customerClassificationId ?? "");
    const storedPrice = row.priceTypeId ?? "";
    storedPriceMissing.current = storedPrice === "";
    loadedPriceCode.current = row.priceCode ?? "";
    setPriceTypeId(storedPrice);
    setDiscount(row.variableValueDiscountPercent == null || row.variableValueDiscountPercent === "" ? "" : String(row.variableValueDiscountPercent));
    setNotes(row.notes ?? "");
    setRecordVersion(row.rowVersion ?? "");
  }

  async function duplicateReason() {
    const selfId = customerId || savedCustomerId || "";
    const number = customerNumber.trim();
    if (number) {
      const found = await customers.search(number).catch(() => null);
      if (found?.customers.some((row) => row.customerId !== selfId && (row.customerNumber ?? "").trim() === number)) {
        return "رقم الزبون مستخدم بالفعل.";
      }
    }
    const phoneDigits = whatsAppLocal.replace(/\D/g, "");
    if (phoneDigits.length >= 7) {
      const found = await customers.search(phoneDigits).catch(() => null);
      if (found?.customers.some((row) => {
        if (row.customerId === selfId) return false;
        const stored = (row.phone ?? "").replace(/\D/g, "");
        return stored.length >= 7 && (stored.endsWith(phoneDigits) || phoneDigits.endsWith(stored));
      })) {
        return "رقم الهاتف مستخدم بالفعل.";
      }
    }
    // عند تعديل زبون موجود لا يُعتد بمحاولة تسجيل قديمة باقية في الجلسة، والحساب المربوط بالزبون نفسه ليس تعارضاً.
    const ownerId = customerId || savedCustomerId || "";
    const attempt = ownerId ? pendingEnrollment : pendingEnrollment || sessionStorage.getItem(pendingEnrollmentKey) || "";
    if (attempt) {
      const owner = ownerId ? `?customerId=${encodeURIComponent(ownerId)}` : "";
      const response = await fetch(`/api/membership/enrollment/attempt/${encodeURIComponent(attempt)}/taken${owner}`, { credentials: "same-origin", headers: deviceHeaders(session) }).catch(() => null);
      if (response?.ok) {
        const body = await response.json().catch(() => ({})) as { taken?: boolean };
        if (body.taken) return "مفتاح التعريف مستخدم بالفعل.";
      }
    }
    return "";
  }

  async function save() {
    if (saveUi === "saving") return;
    const activation = creditSwitchState(creditEnabled, creditStatus);
    const limit = Number(creditLimit);
    const terms = Number(paymentTermDays);
    const loaded = loadedCredit.current;
    const changed = activation.enabled !== loaded.enabled
      || activation.status !== loaded.status
      || Number(creditLimit) !== Number(loaded.limit)
      || Number(paymentTermDays) !== Number(loaded.terms);
    if (canManageCredit && changed) {
      const problem = creditActivationError({ enabled: activation.enabled, limit: creditLimit, paymentTermDays, status: activation.status });
      if (problem) {
        setMessage(problem);
        return;
      }
    }
    if (readOnly) {
      if (!customerId || !canManageCredit) return;
      try {
        await saveCredit(customerId, activation, limit, terms);
        setMessage("تم حفظ إعدادات الاستدانة.");
      } catch (error) {
        setMessage(error instanceof SetupClientError ? error.message : "تعذر حفظ إعدادات الاستدانة.");
      }
      return;
    }
    if (!saveEnabled) return;
    if (!customerId && !verificationId && !passkeyVerified && !skipMembership && !pendingEnrollment && !scannedAccount) return;
    const clash = await duplicateReason();
    if (clash) {
      setDuplicateNotice(clash);
      return;
    }
    setSaveUi("saving");
    setMessage("");
    try {
      const sent = body();
      const existingId = customerId || savedCustomerId || "";
      let saved: Awaited<ReturnType<typeof customers.saveCustomer>> | null = null;
      let customerFailure = "";
      try {
        saved = await customers.saveCustomer(sent, savedCustomerId);
        setSavedCustomerId(saved.customerId);
      } catch (error) {
        const text = error instanceof SetupClientError ? error.message : "تعذر حفظ الزبون.";
        if (!existingId) {
          setSaveUi("idle");
          if (text.includes("مستخدم بالفعل") || text.includes("تتعارض")) {
            setDuplicateNotice(text.includes("رقم الزبون") ? "رقم الزبون مستخدم بالفعل." : text.includes("هاتف") ? "رقم الهاتف مستخدم بالفعل." : "مفتاح التعريف مستخدم بالفعل.");
            return;
          }
          setMessage(text);
          return;
        }
        customerFailure = text;
      }
      const creditCustomerId = saved?.customerId || existingId;
      if (saved) {
        const pending = existingId ? pendingEnrollment : sessionStorage.getItem(pendingEnrollmentKey);
        if (pending) {
          const committed = await fetch("/api/membership/enrollment/commit", {
            method: "POST",
            credentials: "same-origin",
            headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
            body: JSON.stringify({ attemptId: pending, customerId: saved.customerId }),
          });
          if (!committed.ok) {
            const failure = await committed.json().catch(() => ({})) as { code?: string };
            if (failure.code === "MEMBERSHIP_PROVIDER_CONFLICT") {
              sessionStorage.removeItem(pendingEnrollmentKey);
              setPendingEnrollment("");
              setMembershipDisplay("");
            }
            customerFailure = failure.code === "MEMBERSHIP_PROVIDER_CONFLICT"
              ? "مفتاح التعريف مستخدم بالفعل."
              : "تم حفظ الزبون، ولم يُربط حساب العضوية. أعد المحاولة دون إنشاء زبون آخر.";
          } else {
            clearNewCustomerDraft();
            sessionStorage.removeItem(pendingEnrollmentKey);
            setPendingEnrollment("");
          }
        }
        if (!customerId && skipMembership && !customerFailure) {
          // زبون حُفظ دون اتصال: «تخطي العضوية» يُرسل بعده بالترتيب.
          if (saved.offline) await queueMembershipException(saved.customerId);
          else await fetch(`/api/customers/${saved.customerId}/membership/exception`, { method: "POST", credentials: "same-origin" });
        }
      }
      let creditFailure = "";
      if (canManageCredit && changed && creditCustomerId) {
        try {
          await saveCredit(creditCustomerId, activation, limit, terms);
        } catch (error) {
          creditFailure = error instanceof SetupClientError ? error.message : "تعذر حفظ إعدادات الائتمان.";
        }
      }
      if (customerFailure || creditFailure) {
        setSaveUi("idle");
        const creditNote = changed && canManageCredit && !creditFailure ? "تم حفظ إعدادات الائتمان." : "";
        const customerNote = !customerFailure && creditFailure ? "تم حفظ بيانات الزبون." : "";
        const notice = [creditNote, customerNote, customerFailure, creditFailure].filter(Boolean).join(" ");
        if (customerFailure.includes("مفتاح التعريف مستخدم بالفعل") || customerFailure.includes("مستخدم بالفعل")) {
          setDuplicateNotice(notice);
          return;
        }
        setMessage(notice);
        return;
      }
      if (!saved) {
        setSaveUi("idle");
        return;
      }
      const selectedPriceCode = priceTypes.find((price) => price.priceTypeId === sent.priceTypeId)?.priceCode ?? null;
      if (customerId && !customerSaveConfirmed(sent, saved, selectedPriceCode)) {
        setSaveUi("idle");
        setMessage(changed && canManageCredit ? "تم حفظ إعدادات الائتمان. تعذر تأكيد حفظ التعديلات." : "تعذر تأكيد حفظ التعديلات.");
        return;
      }
      if (customerId) {
        const fresh = await customers.get(saved.customerId);
        if (fresh && customerSaveConfirmed(sent, fresh, selectedPriceCode)) applyLoaded(fresh);
        else applyLoaded({ ...sent, customerNumber, priceCode: saved.priceCode, rowVersion: saved.rowVersion, priceTypeId: saved.priceTypeId ?? sent.priceTypeId });
        setRecordVersion(saved.rowVersion || fresh?.rowVersion || "");
      }
      if (saved.offline) setMessage(OFFLINE_CUSTOMER_SAVED);
      setSaveUi("success");
    } catch (error) {
      setSaveUi("idle");
      setMessage(error instanceof SetupClientError ? error.message : "تعذر حفظ الزبون.");
    }
  }

  async function commitSpecial(row: { item: { itemId: string; itemNumber: string; itemName: string }; minimumQuantity: string; bundlePrice: string; targetUnitPrice: string; existing?: SpecialPriceRow }) {
    const minimumQuantity = Number(row.minimumQuantity);
    const bundlePrice = Number(row.bundlePrice);
    const specialPrice = Number(row.targetUnitPrice);
    if (customerId) {
      await customers.saveSpecialPrice(customerId, {
        itemNumber: row.item.itemNumber,
        specialPrice,
        minimumQuantity,
        bundlePrice,
        priceId: row.existing?.customerItemSpecialPriceId,
        rowVersion: row.existing?.rowVersion,
      });
      setSpecials(await customers.specialPrices(customerId));
      return;
    }
    const draft: SpecialPriceRow = {
      customerItemSpecialPriceId: row.existing?.customerItemSpecialPriceId ?? crypto.randomUUID(),
      itemId: row.item.itemId,
      itemNumber: row.item.itemNumber,
      itemName: row.item.itemName,
      basePrice: row.existing?.basePrice ?? 0,
      specialPrice,
      minimumQuantity,
      bundlePrice,
      validFrom: null,
      validTo: null,
      isActive: true,
      rowVersion: "",
    };
    setSpecials((current) => {
      const rest = current.filter((item) => item.itemNumber !== draft.itemNumber);
      return [...rest, draft];
    });
  }

  function closeSaveSuccess() {
    const id = savedCustomerId;
    setSaveUi("idle");
    if (!customerId) {
      clearNewCustomerDraft();
      setName("");
      setWhatsAppLocal("");
      setCustomerNumber("");
      setNotes("");
      setDiscount("");
      setClassificationId("");
      setPriceTypeId("");
      setPendingEnrollment("");
      setMembershipDisplay("");
      setVerifiedDestination(null);
      setVerificationId(null);
    }
    if (id) onSaved(id);
  }

  const searchEnter = useRef<() => void>(() => undefined);

  return (
    <section className={desktopKeyboard && keyboardOpen ? "new-customer full-keyboard-screen has-keyboard" : "new-customer"} dir="rtl" aria-label={specialsOpen ? "الأسعار الاستثنائية للزبون" : title}>
      <ScreenHeader title={specialsOpen ? "الأسعار الاستثنائية للزبون" : title} onBack={onBack} />
      <header className="new-customer-bar shell-page-bar">
        <strong className="new-customer-brand">VellPOS</strong>
        <h2>{specialsOpen ? "الأسعار الاستثنائية للزبون" : title}</h2>
        <button type="button" className="new-customer-back" onClick={specialsOpen ? () => setSpecialsOpen(false) : onBack}><ArrowLeft aria-hidden="true" />رجوع</button>
      </header>
      {specialsOpen ? (
        <ExceptionalPricesScreen
          customerNumber={customerNumber}
          customerName={name}
          rows={specials}
          onSearch={async (term) => (await items.loadItems({ search: term, activity: "active", page: 1, pageSize: 12, sort: "number" })).items}
          currentPrice={async (item) => (await pricing.resolveFixed(item.itemId, customerId ?? null, item.itemNumber, item.itemName, "1", false)).unitPrice}
          onCommit={commitSpecial}
          onDelete={async (row) => {
            if (customerId && row.rowVersion) {
              await customers.saveSpecialPrice(customerId, { itemNumber: row.itemNumber, specialPrice: row.specialPrice, minimumQuantity: row.minimumQuantity, bundlePrice: row.bundlePrice, priceId: row.customerItemSpecialPriceId, rowVersion: row.rowVersion, isActive: false });
              setSpecials(await customers.specialPrices(customerId));
            } else {
              setSpecials((current) => current.filter((item) => item.customerItemSpecialPriceId !== row.customerItemSpecialPriceId));
            }
          }}
          onClose={() => setSpecialsOpen(false)}
          bindSearchEnter={(handler) => { searchEnter.current = handler; }}
        />
      ) : null}
      {specialsOpen ? null : <>
      <div className="new-customer-card">
        <fieldset className="customer-identity" disabled={readOnly}>
        <div className="new-customer-row">
          <label><span>رقم الزبون <i>*</i></span><input id="customer-number" aria-label="رقم الزبون" inputMode="tel" value={customerNumber} onChange={(event) => changeCustomerNumber(event.target.value)} onKeyDown={(event) => onEnter(event, "customer-number")} /></label>
          <label><span>اسم الزبون <i>*</i></span><input id="customer-name" aria-label="اسم الزبون" value={name} onChange={(event) => setName(event.target.value)} onKeyDown={(event) => onEnter(event, "customer-name")} /></label>
          <label><span>{phoneOtp ? <>رقم الهاتف للتحقق <i>*</i></> : "رقم الهاتف"}</span><input id="customer-phone" aria-label={phoneOtp ? "رقم الهاتف للتحقق" : "رقم الهاتف"} inputMode="tel" value={whatsAppLocal} onChange={(event) => changeWhatsApp(event.target.value)} onKeyDown={(event) => onEnter(event, "customer-phone")} /></label>
          <label className="new-customer-country"><span>مقدمة الدولة</span>
            <FieldCombo id="customer-country" label="مقدمة الدولة" value={countryCode} placeholder="اختر" options={codes.map((country) => ({ value: country.code, label: countryOptionLabel(country) }))} onChange={(code) => { setCountryCode(code); setVerifiedDestination(null); }} onKeyDown={(event) => onEnter(event, "customer-country")} />
          </label>
        </div>
        <div className="new-customer-row is-second">
          <label className="is-type"><span>نوع الزبون <i>*</i></span>
            <FieldCombo id="customer-type" label="نوع الزبون" value={classificationId} placeholder="اختر" options={shownTypes.map((row) => ({ value: row.customerClassificationId, label: row.name }))} onChange={changeType} onKeyDown={(event) => onEnter(event, "customer-type")} />
          </label>
          <label className="is-price"><span>نوع التسعيرة</span>
            <FieldCombo id="customer-price" label="نوع التسعيرة" value={priceTypeId} placeholder="اختر" options={shownPrices.map((row) => ({ value: row.priceTypeId, label: priceTypeArabicName(row.priceCode, row.priceName) }))} onChange={setPriceTypeId} onKeyDown={(event) => onEnter(event, "customer-price")} />
          </label>
          <label className="is-discount"><span>نسبة الخصم</span><span className="discount-field"><input id="customer-discount" aria-label="نسبة الخصم" inputMode="decimal" value={discount} onChange={(event) => setDiscount(event.target.value.replace(/[^\d.]/g, ""))} onKeyDown={(event) => onEnter(event, "customer-discount")} /><Pencil aria-hidden="true" />{discount ? <b>%</b> : null}</span></label>
          <label className="new-customer-notes"><span>ملاحظات</span><input id="customer-notes" aria-label="ملاحظات" placeholder="ملاحظات إضافية عن الزبون ..." value={notes} onChange={(event) => setNotes(event.target.value)} onKeyDown={(event) => onEnter(event, "customer-notes")} /></label>
        </div>
        </fieldset>
        {hideCredit ? null : (
        <fieldset className="credit-settings" aria-label="إعدادات الائتمان والديون">
          <legend>إعدادات الائتمان والديون</legend>
          <label className={creditEnabled ? "credit-toggle is-on" : "credit-toggle"}>
            <span>السماح بالبيع بالدين</span>
            <span className="credit-switch">
              <input aria-label="السماح بالبيع بالدين" role="switch" type="checkbox" checked={creditEnabled} disabled={!canManageCredit} onChange={(event) => {
                const next = creditSwitchState(event.target.checked, creditStatus);
                setCreditEnabled(next.enabled);
                setCreditStatus(next.status);
              }} />
              <span className="credit-switch-track" aria-hidden="true">
                <span className="credit-switch-on">ON</span>
                <span className="credit-switch-off">OFF</span>
                <span className="credit-switch-knob" />
              </span>
            </span>
          </label>
          <label><span>الحد الأقصى للاستدانة</span><input id="credit-limit" aria-label="الحد الأقصى للاستدانة" onKeyDown={(event) => onEnter(event, "credit-limit")} inputMode="decimal" value={creditLimit} disabled={!canManageCredit || !creditEnabled} onChange={(event) => setCreditLimit(event.target.value.replace(/[^\d.]/g, ""))} onFocus={(event) => event.currentTarget.scrollIntoView({ block: "nearest" })} /></label>
          <label><span>مدة السداد الافتراضية</span><input id="credit-days" aria-label="مدة السداد الافتراضية" onKeyDown={(event) => onEnter(event, "credit-days")} inputMode="numeric" value={paymentTermDays} disabled={!canManageCredit || !creditEnabled} onChange={(event) => setPaymentTermDays(event.target.value.replace(/\D/g, ""))} onFocus={(event) => event.currentTarget.scrollIntoView({ block: "nearest" })} /></label>
          <label><span>حالة الحساب الائتماني</span>
            <FieldCombo id="credit-status" label="حالة الحساب الائتماني" value={creditEnabled ? "Active" : creditStatus === "Suspended" ? "Suspended" : "Inactive"} placeholder="غير مفعّل" options={[{ value: "Inactive", label: "غير مفعّل" }, { value: "Active", label: "مفعّل" }, { value: "Suspended", label: "موقوف" }]} onChange={(value) => {
              if (!canSuspendCredit) return;
              const next = creditStatusState(value);
              if (!next) return;
              if (!canManageCredit && next.status !== "Suspended") return;
              setCreditEnabled(next.enabled);
              setCreditStatus(next.status);
            }} />
          </label>
          <p className="credit-balance">{creditAvailable ? `الرصيد القائم ${creditOutstanding} — المتاح ${creditAvailableAmount ?? "—"}` : "الرصيد القائم والمتاح غير معروفين."}</p>
          {creditNotice ? <p className="status-error credit-notice">{creditNotice}</p> : null}
          {customerId && creditNotice ? <button type="button" className="credit-retry" onClick={() => loadCreditPolicy(customerId)}>إعادة المحاولة</button> : null}
          {readOnly && customerId && canManageCredit ? <button type="button" onClick={() => void save()}>حفظ الاستدانة</button> : null}
        </fieldset>
        )}
        <fieldset className="customer-identity" disabled={readOnly}>
        {readOnly ? null : (
        <div className="new-customer-specials">
          <button className="specials-button" type="button" onClick={() => setSpecialsOpen(true)}><Tag aria-hidden="true" />إضافة / تعديل الأصناف الاستثنائية</button>
          <p>{exceptionalPriceSummary(specials)}</p>
        </div>
        )}
        {message && saveUi !== "success" ? <p className="new-customer-message">{message}</p> : null}
        {saveUi === "saving" ? (
          <div className="customer-save-progress" role="status" aria-label="جاري الحفظ">
            <span className="customer-save-spinner" />
          </div>
        ) : null}
        {verifiedDestination && verifiedDestination === destination && (phoneOtp || verificationId) ? <p className="new-customer-success" role="status">تم التحقق من رقم الهاتف بنجاح</p> : null}
        {readOnly ? null : <CustomerWhatsAppVerify session={session} onVerified={applyWhatsAppVerified} onAvailable={() => setWhatsAppReady(true)} />}
        </fieldset>
      {customerId ? <CustomerWhatsAppNumbers session={session} customerId={customerId} canEdit={!readOnly && (permissions.includes("Customers.Manage") || permissions.includes("System.Administer"))} /> : null}
      {!readOnly || customerId ? <CustomerMembershipSection key={pendingEnrollment || customerId || "new"} session={session} identityKey={membershipDisplay} customerId={customerId || savedCustomerId || ""} canUnlink={!readOnly && (permissions.includes("Customers.Manage") || permissions.includes("System.Administer"))} canExcept={permissions.includes("Customers.Manage") || permissions.includes("System.Administer")} exceptionLocked={readOnly} canApproveException={permissions.includes("System.Administer")} pendingEnrollment={Boolean(pendingEnrollment)} hideCard={whatsAppReady} onException={setSkipMembership} onBeforeEnroll={() => writeNewCustomerDraft({ customerNumber, name, whatsAppLocal, countryCode, classificationId, priceTypeId, discount, notes })} onPending={(attemptId, display) => { if (!attemptId) { sessionStorage.removeItem(pendingEnrollmentKey); setPendingEnrollment(""); setMembershipDisplay(""); setMessage("مفتاح التعريف مستخدم بالفعل."); return; } sessionStorage.setItem(pendingEnrollmentKey, attemptId); setPendingEnrollment(attemptId); setMembershipDisplay(display); setMessage("تم التحقق بنجاح"); }} /> : null}
      {readOnly ? null : (
      <div className={phoneOtp ? "new-customer-actions" : "new-customer-actions is-save-only"}>
        {phoneOtp ? <>
        <button id="send-code" className="send-button" type="button" onClick={() => void send()} onKeyDown={(event) => onEnter(event, "send-code")}><Send aria-hidden="true" />إرسال رمز التحقق</button>
        <div className="new-customer-otp" dir="ltr">
          {otp.map((digit, index) => (
            <input id={index === 0 ? "otp-0" : undefined} key={index} aria-label={`رمز ${index + 1}`} inputMode="numeric" maxLength={otpCodeLength} value={digit} onChange={(event) => fillOtp(index, event.target.value)} onKeyDown={(event) => {
              if (event.key === "Enter") onEnter(event, "otp-0");
              if (event.key === "Backspace" && !otp[index] && index > 0) {
                document.querySelectorAll<HTMLInputElement>(".new-customer-otp input")[index - 1]?.focus();
              }
            }} />
          ))}
        </div>
        <button id="verify-code" className="verify-button" type="button" disabled={otp.join("").length !== otpCodeLength || !verificationId} onClick={() => void verify()} onKeyDown={(event) => onEnter(event, "verify-code")}><ShieldCheck aria-hidden="true" />التحقق من الرمز</button>
        <button className="resend-button" type="button" disabled={wait > 0 || !verificationId} onClick={() => void send()}>{wait > 0 ? `00:${String(wait).padStart(2, "0")}` : "إعادة الإرسال"}</button>
        </> : null}
        <button id="save-customer" className="save-button" type="button" disabled={!saveEnabled || saveUi === "saving"} onClick={() => void save()}><Save aria-hidden="true" />{customerId ? "حفظ" : "حفظ الزبون"}</button>
      </div>
      )}
      </div>
      </>}
      {duplicateNotice ? (
        <div className="customer-save-progress" role="presentation">
          <div className="customer-save-card" role="dialog" aria-modal="true" aria-label="قيمة مكررة">
            <p>{duplicateNotice}</p>
            <button type="button" onClick={() => setDuplicateNotice("")}>إغلاق</button>
          </div>
        </div>
      ) : null}
      {saveUi === "success" ? (
        <div className="customer-save-progress" role="presentation">
          <div className="customer-save-card" role="dialog" aria-modal="true" aria-label={customerId ? "تم حفظ تعديلات الزبون بنجاح" : "تم حفظ الزبون بنجاح"}>
            <CircleCheck size={64} aria-hidden="true" />
            <p>{customerId ? "تم حفظ تعديلات الزبون بنجاح" : "تم حفظ الزبون بنجاح"}</p>
            {message ? <p>{message}</p> : null}
            <button type="button" onClick={closeSaveSuccess}>إغلاق</button>
          </div>
        </div>
      ) : null}
      {desktopKeyboard ? <KeyboardToggle /> : null}
      {desktopKeyboard && keyboardOpen ? <FullKeyboard onEnter={() => (specialsOpen ? searchEnter.current() : advance(document.activeElement?.id || ""))} /> : null}
    </section>
  );
}
