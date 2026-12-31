import { useEffect, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore, type PointerEvent, type ReactNode } from "react";
import { stepDownLevels } from "../cart/model";
import { smartMembership } from "../membership/smartMembership";
import { ScanButton, ScanWrap } from "./ScanButton";
import QRCode from "qrcode";
import {
  Archive,
  ArrowDown,
  ArrowLeft,
  Banknote,
  Box,
  ChartNoAxesColumnIncreasing,
  CirclePlus,
  Clock3,
  Coins,
  Monitor,
  PackageSearch,
  Percent,
  Printer,
  KeyRound, Link2,
  QrCode,
  Wifi,
  ReceiptText,
  RefreshCw,
  Save,
  Search,
  ShoppingBag,
  ShoppingBasket,
  ShoppingCart,
  Store,
  Tag,
  Trash2,
  ArrowUp,
  ArrowUpDown,
  CircleAlert,
  Undo2,
  UserRound,
  UserRoundX,
  X,
  type LucideIcon,
  LayoutGrid,
  ChevronDown,
  ChevronUp,
  Keyboard,
  KeyboardOff,
  Zap,
  ZapOff,
  MessageSquareWarning,
} from "lucide-react";
import { isPhoneUi } from "../centralHost/mobile";
import { InvoicePreview } from "./SaleA4Sheet";
import { buildA4Document, publicHttpsBase, whatsAppShareUrl } from "../cart/saleA4";
import {
  drawerButtonAction,
  kickCashDrawer,
  listLocalPrinters,
  NO_PRINTER,
  printReceipt,
  readReceiptConfig,
  saleAction,
  type ReceiptData,
  type ReceiptPrinterConfig,
} from "../pos/receiptPrinter";
import { HeldDraftsScreen } from "./HeldDraftsScreen";
import { createCashSessionClient, isNonNegativeMoney, type CashSessionState } from "../api/cashSession";
import { CheckoutClientError, createCheckoutClient, type CompletedSale } from "../api/checkout";
import { createHeldSaleClient, HeldSaleClientError } from "../api/heldSales";
import { createItemClient } from "../api/items";
import { type CustomerListItem } from "../api/customers";
import { customerClientFor, offlineRoutingClient } from "../offline/offlineCustomers";
import { NewCustomerScreen } from "./NewCustomerScreen";
import { CustomerWifiDialog, customerWifiQr, loadCustomerWifi, type CustomerWifi } from "./CustomerWifiDialog";
import { ScreenHeader } from "./ScreenHeader";
import { CreditSaleScreen } from "./CreditSaleScreen";
import { PosCollectionScreen } from "./PosCollectionScreen";
import { SalesInquiryScreen } from "./SalesInquiryScreen";
import { CashDrawerScreen } from "./CashDrawerScreen";
import { CashTransferReceiveDialog, CashTransferSendDialog } from "./CashTransferDialogs";
import { DrawerActionsMenu, type DrawerAction } from "./DrawerActionsMenu";
import { DebtAccountScreen } from "./DebtAccountScreen";
import { DebtRepaymentScreen } from "./DebtRepaymentScreen";
import { deviceHeaders } from "../api/client";
import { membershipPricingCustomer } from "../membership/membershipPricing";
import { phoneMembershipUrl } from "../membership/phoneMembershipUrl";
import { stampedCardUrl, walletCardNumber, walletCardUrl } from "../membership/walletCard";
import { savedMembershipIdentity } from "../membership/savedIdentity";
import { useWhatsAppEntry } from "../membership/whatsAppEntry";
import { FullKeyboard } from "./FullKeyboard";
import { PosPadCard } from "./PosNumberPad";
import { SaleAttendanceNotice } from "./SaleAttendanceNotice";
import { SalesGrowthGauges } from "./SalesGrowthGauges";
import { readGrowthConfig, type GrowthConfig } from "../api/salesGrowth";
import { buildDisplayState, customerDisplayChannel, isSpecialPriceLine, isCustomerDisplayOpen, openCustomerDisplay, type CustomerDisplayState } from "../customerDisplay/customerDisplay";
import { Waiting, WaitingText } from "./Waiting";
import { CustomerPurchasesScreen } from "./CustomerPurchasesScreen";
import { CustomerFeedbackDialog } from "./CustomerFeedback";
import { SalesTargetsGauge } from "./SalesTargets";
import { InventoryScreen } from "./InventoryScreen";
import { canOpenInventory } from "../inventory/inventoryRules";
import { QuickItemsStrip } from "./QuickItemsStrip";
import { ActiveOffersNote, OfferRows } from "./PosOffers";
import { loadOffers, NO_OFFERS, savedOffers, type SavedOffers } from "../api/offers";
import { applyOffers, offerHint, runningOffers } from "../cart/offers";
import { createDeviceSettingsClient, CUSTOMER_DISPLAY_ENABLED, settingValue } from "../api/deviceSettings";
import { createPricingClient, PricingClientError } from "../api/pricing";
import { offlineCheckoutClient, offlineItemClient, offlinePricingClient, OFFLINE_SAVED_MESSAGE } from "../offline/offlineSale";
import { connectionState, subscribeConnection } from "../offline/connection";
import { useWorksOffline } from "../offline/worksOffline";
import { cartAfterSuccessfulHold, cartFromHeldSale, claimSingleHold, currentInvoiceNeedsGuard, holdSaveRequest } from "../cart/heldInvoice";
import { createIndexedDbDraftDatabase, loadDraft, publishCartRestoreView, recordCartStorageEvent, saveDraft } from "../cart/draftStore";
import { isSoldCart, rememberSoldCart } from "../cart/soldCart";
import { addDecimals, compareDecimals, decimalEquals, formatPosMoney, isNonZeroInteger, isPositiveDecimal, multiplyDecimals, roundDecimal, subtractDecimals } from "../cart/decimal";
import { hebronToday } from "../cart/heldDraftFilters";
import { interpretFastEntry, sameItemNumber } from "../cart/fastEntry";
import { POS_SEARCH_PAGE_SIZE, sortSearchResults, type SearchSortColumn } from "../cart/itemSearch";
import { sortCustomers, type CustomerSortColumn } from "../cart/customerSearch";
import { KeyboardToggle, useFullKeyboardVisible } from "./keyboardVisibility";
import {
  addFixedLine,
  addVariableLine,
  cartTotals,
  originalCartTotal,
  clearCart,
  clearPriceOverride,
  createCart,
  isReturnLine,
  overrideLineTotal,
  overrideUnitPrice,
  removeLine,
  backfillOriginalPrices,
  repriceCart,
  updateFixedQuantity,
  updateVariableQuantity,
  type CartDraft,
  type CartScope,
  type FixedCartLine,
  type PricingGateway,
  type VariableCartLine,
} from "../cart/model";
import { NumericEditModal } from "./NumericEditModal";
import { NumericKeypad } from "./NumericKeypad";
import { nextScale, scaleLabel, setDisplayScale, useDesktopFit, useDisplayScale } from "./displayFit";
import { priceTypeArabicName, usesDesktopCustomerKeyboard } from "../customers/newCustomerForm";
import type { ItemListItem } from "../catalog/types";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { createMembershipRoutingClient, type RoutingDecision, type RoutingOutcome } from "../api/membershipRouting";
import "./membershipRouting.css";
import { inBackground } from "./waitingActivity";

const COUNTER_WATCH_REFRESH_MS = 30_000;
const COUNTER_HIDDEN_READ_MS = 5_000;

/** إجراء داخل شاشة البيع يُفتح مباشرة من «اختصارات» الرئيسية؛ عند إغلاقه يعود المستخدم للرئيسية. */
export type PosShortcutAction = "drawer" | "count" | "send" | "receive" | "budget" | "expense" | "sales" | "held" | "inventory";

interface PosScreenProps {
  session: DeviceSession;
  user: CurrentUser;
  onBack: () => void;
  onLogout?: () => void;
  initialAction?: PosShortcutAction;
}

const QUICK_ACTIONS: { label: string; icon: LucideIcon; title: string }[] = [
  { label: "إيصال", icon: ReceiptText, title: "إيصال" },
  { label: "استرجاع", icon: Undo2, title: "استرجاع" },
  { label: "المبيعات", icon: ChartNoAxesColumnIncreasing, title: "المبيعات" },
  { label: "الجرار", icon: Banknote, title: "درج النقدية" },
  { label: "تأجيل الدفع", icon: Clock3, title: "تأجيل الدفع" },
  { label: "شاشة", icon: Monitor, title: "شاشة الزبون" },
];

/**
 * اختيار المالك 20 ديسمبر 2026: أهم 8 إجراءات في أول صفين من القائمة الجانبية في كل الأوضاع،
 * وفي الوضع «ذكي» يظهر الباقي بزر «المزيد» أو بالسحب للأسفل.
 */
const SMART_QUICK_TOP = ["الجرار", "حفظ", "المحفوظات", "إيصال", "المبيعات", "الجرد", "ملاحظات الزبائن", "تأجيل الدفع"];

const PHONE_KEYPAD_KEY = "xtrapos.pos.phoneKeypad";
const PHONE_QUICK_ITEMS_KEY = "xtrapos.pos.phoneQuickItems";

/** اختيار محفوظ على الجهاز (إظهار/إخفاء)؛ الافتراضي مخفي. */
function readPhoneChoice(key: string): boolean {
  try { return window.localStorage.getItem(key) === "1"; } catch { return false; }
}

function writePhoneChoice(key: string, on: boolean) {
  try { window.localStorage.setItem(key, on ? "1" : "0"); } catch { /* التخزين غير متاح: يبقى الاختيار لهذه الجلسة فقط */ }
}

/** هل الشاشة طولية؟ يُتابع تدوير الهاتف. */
function usePortrait(enabled: boolean): boolean {
  const [portrait, setPortrait] = useState(() => enabled && typeof window.matchMedia === "function" && window.matchMedia("(orientation: portrait)").matches);
  useEffect(() => {
    if (!enabled || typeof window.matchMedia !== "function") return;
    const query = window.matchMedia("(orientation: portrait)");
    const onChange = () => setPortrait(query.matches);
    onChange();
    query.addEventListener("change", onChange);
    return () => query.removeEventListener("change", onChange);
  }, [enabled]);
  return portrait;
}

function placeEntryCaret(field: HTMLInputElement) {
  const pin = () => {
    if (!field.isConnected) return;
    const end = field.value.length;
    try {
      field.setSelectionRange(end, end);
    } catch {
      return;
    }
    const overflow = field.scrollWidth - field.clientWidth;
    field.scrollLeft = overflow > 0 ? overflow : 0;
  };
  pin();
  window.requestAnimationFrame(pin);
}

function prefersProfessionalShell(): boolean {
  if (typeof window.matchMedia !== "function") return false;
  return window.matchMedia("(pointer: fine) and (hover: hover), (orientation: landscape) and (min-width: 1000px) and (min-height: 640px)").matches;
}

function appendMoney(current: string, digit: string, fresh = false): string {
  const base = fresh ? "" : current;
  if (digit === ".") {
    if (base.includes(".")) return base;
    return `${base || "0"}.`;
  }
  const next = `${base}${digit}`;
  const fraction = next.split(".")[1];
  if ((fraction?.length ?? 0) > 2) return base;
  return next.replace(/^0+(?=\d)/, "");
}

const ARABIC_KEY_ROWS = [
  ["1", "2", "3", "4", "5", "6", "7", "8", "9", "0"],
  ["ض", "ص", "ث", "ق", "ف", "غ", "ع", "ه", "خ", "ح", "ج"],
  ["ش", "س", "ي", "ب", "ل", "ا", "ت", "ن", "م", "ك", "ط"],
  ["ئ", "ء", "ؤ", "ر", "لا", "ى", "ة", "و", "ز", "ظ"],
];

const ENGLISH_KEY_ROWS = [
  ["1", "2", "3", "4", "5", "6", "7", "8", "9", "0"],
  ["q", "w", "e", "r", "t", "y", "u", "i", "o", "p"],
  ["a", "s", "d", "f", "g", "h", "j", "k", "l"],
  ["z", "x", "c", "v", "b", "n", "m"],
];

export function customerSyncLabel(state: string | null): string {
  switch (state) {
    case "Current": return "محدث";
    case "Offline": return "دون اتصال";
    case "Preparing": return "جارٍ التحضير";
    case "Failed": return "تعذرت المزامنة";
    default: return "";
  }
}

export function PosScreen({ session, user, onBack, initialAction }: PosScreenProps) {
  const [professionalShell, setProfessionalShell] = useState(prefersProfessionalShell);
  useEffect(() => {
    if (typeof window.matchMedia !== "function") return;
    const query = window.matchMedia("(pointer: fine) and (hover: hover), (orientation: landscape) and (min-width: 1000px) and (min-height: 640px)");
    const apply = () => setProfessionalShell(query.matches);
    apply();
    query.addEventListener("change", apply);
    return () => query.removeEventListener("change", apply);
  }, []);
  useEffect(() => {
    document.documentElement.classList.toggle("pos-pro-shell", professionalShell);
    return () => document.documentElement.classList.remove("pos-pro-shell");
  }, [professionalShell]);
  // ملاءمة المساحة على الكمبيوتر فقط (ماوس)، لا على شاشات اللمس.
  const finePointerShell = professionalShell && usesDesktopCustomerKeyboard();
  const displayScale = useDisplayScale();
  const appliedScale = useDesktopFit(finePointerShell);
  const scope: CartScope = {
    businessId: session.businessId,
    branchId: session.branchId,
    stationId: session.stationId,
    deviceId: session.deviceId,
    userId: user.userId,
  };
  const entryRef = useRef<HTMLInputElement>(null);
  const entryValueRef = useRef("");
  const entryCaretPin = useRef(false);
  const [cart, setCart] = useState<CartDraft | null>(null);
  const cartRef = useRef<CartDraft | null>(null);
  cartRef.current = cart;
  // إعادة تسعير السلة الجارية الآن: الأحدث يلغي ما قبله، و«إتمام البيع» ينتظرها فلا يتغير سعر بعد فتح الدفع.
  const repricingRef = useRef<Promise<void> | null>(null);
  const repricingRun = useRef(0);
  // «العروض والحزم»: تُطبَّق على السلة تلقائياً عند كل تغيير (withOffers).
  const [offers, setOffers] = useState<SavedOffers>(NO_OFFERS);
  const offersRef = useRef<SavedOffers>(NO_OFFERS);
  const [cartRestore, setCartRestore] = useState<"loading" | "ready" | "unavailable">("loading");
  const [entry, setEntry] = useState("");
  const [searchOpen, setSearchOpen] = useState(false);
  const [customerOpen, setCustomerOpen] = useState(false);
  const [registerOpen, setRegisterOpen] = useState(false);
  // م4: الإنترنت للزبائن (للفرع كله): رمز على شاشة الزبون حتى يُخفى.
  const [wifi, setWifi] = useState<CustomerWifi | null>(null);
  const [wifiOpen, setWifiOpen] = useState(false);
  const wifiQrRef = useRef({ qr: "", ssid: "" });
  // رمز التحقق الثابت على شاشة الزبون في كل المراحل، وحالته بعد التحقق.
  const memberCodeRef = useRef({ qr: "", verified: false, card: "", link: false, whatsApp: false });
  const canLinkAccounts = ["System.Administer", "Customers.Create", "Customers.Manage"].some((code) => user.permissions.includes(code));
  const [creditOpen, setCreditOpen] = useState(false);
  const [collectOpen, setCollectOpen] = useState(false);
  const [salesOpen, setSalesOpen] = useState(false);
  const [purchasesOpen, setPurchasesOpen] = useState(false);
  const [feedbackOpen, setFeedbackOpen] = useState(false);
  const [inventoryOpen, setInventoryOpen] = useState(false);
  /** شاشة الجرار المفتوحة: عد الجرار أو النفقات أو الميزانية (false = مغلقة). */
  const [drawerOpen, setDrawerOpen] = useState<false | "count" | "expense" | "budget">(false);
  /** قائمة بطاقات زر «الجرار»، ونافذة الإرسال أو الاستقبال إن اختيرت منها. */
  const [drawerMenu, setDrawerMenu] = useState(false);
  const [drawerTransfer, setDrawerTransfer] = useState<"send" | "receive" | null>(null);
  const [customerTarget, setCustomerTarget] = useState<"sale" | "collection">("sale");
  const [collectionPick, setCollectionPick] = useState<CustomerListItem | null>(null);
  const [invoicePrompt, setInvoicePrompt] = useState(false);
  const [creditEnabled, setCreditEnabled] = useState(false);
  const [creditOperationId, setCreditOperationId] = useState("");
  const [collectionEnabled, setCollectionEnabled] = useState(false);
  const [reversalEnabled, setReversalEnabled] = useState(false);
  const [debtCustomer, setDebtCustomer] = useState<{ customerId: string; customerNumber: string | null; name: string; phone: string | null } | null>(null);
  const [debtRepay, setDebtRepay] = useState(false);
  useEffect(() => {
    let cancelled = false;
    void fetch("/api/pos/credit-sales/enabled", { headers: deviceHeaders(session) })
      .then((response) => response.ok ? response.json() as Promise<{ enabled?: boolean }> : { enabled: false })
      .then((body) => { if (!cancelled) setCreditEnabled(body.enabled === true); })
      .catch(() => { if (!cancelled) setCreditEnabled(false); });
    return () => { cancelled = true; };
  }, [session]);
  useEffect(() => {
    let cancelled = false;
    void fetch("/api/pos/credit-collections/enabled", { headers: deviceHeaders(session) })
      .then((response) => response.ok ? response.json() as Promise<{ enabled?: boolean }> : { enabled: false })
      .then((body) => { if (!cancelled) setCollectionEnabled(body.enabled === true); })
      .catch(() => { if (!cancelled) setCollectionEnabled(false); });
    return () => { cancelled = true; };
  }, [session]);
  useEffect(() => {
    let cancelled = false;
    void fetch("/api/pos/credit-reversals/enabled", { headers: deviceHeaders(session) })
      .then((response) => response.ok ? response.json() as Promise<{ enabled?: boolean }> : { enabled: false })
      .then((body) => { if (!cancelled) setReversalEnabled(body.enabled === true); })
      .catch(() => { if (!cancelled) setReversalEnabled(false); });
    return () => { cancelled = true; };
  }, [session]);
  const [editCustomerId, setEditCustomerId] = useState<string | undefined>();
  const [customerQuery, setCustomerQuery] = useState("");
  const [customerResults, setCustomerResults] = useState<CustomerListItem[]>([]);
  const [customerSyncState, setCustomerSyncState] = useState<string | null>(null);
  const [customerTotal, setCustomerTotal] = useState(0);
  const [customerPage, setCustomerPage] = useState(1);
  const [customerDone, setCustomerDone] = useState(false);
  const [customerLoading, setCustomerLoading] = useState(false);
  const [customerMessage, setCustomerMessage] = useState("");
  const [customerError, setCustomerError] = useState("");
  const [customerSelected, setCustomerSelected] = useState(-1);
  const [customerSort, setCustomerSort] = useState<{ column: CustomerSortColumn; direction: "asc" | "desc" } | null>(null);
  const [saleCustomer, setSaleCustomer] = useState<CustomerListItem | null>(null);
  const [customerIdentity, setCustomerIdentity] = useState("");
  const [membershipOpen, setMembershipOpen] = useState(false);
  const [counterQr, setCounterQr] = useState("");
  // «بطاقة المحفظة»: رمز ثانٍ على شاشة الزبون لمن ليس له عضوية (صفحة إنشاء البطاقة لهذه النقطة).
  const [cardQr, setCardQr] = useState("");
  // «إدخال OTP»: رمز من 6 خانات في تطبيق VELLPOS على هاتف زبون بلا إنترنت (المالك 25 ديسمبر 2026).
  const [otpOpen, setOtpOpen] = useState(false);
  const [otpError, setOtpError] = useState("");
  // «إضافة حساب آخر» لزبون له عضوية (ابنه، زوجته…): البائع يضغطها فيعمل رمز البطاقة لهذا الزبون مرة واحدة.
  // «ربط الحساب» (19 ديسمبر 2026): زبون أُدخل رقمه وليس له عضوية. البائع يضغط الزر فيظهر رمز الربط كبيراً على
  // شاشة الزبون مع عبارة تشجيع. اختياري: البيع مستمر بخصمه المعتاد سواء ربط أم لا.
  const [linkOffer, setLinkOffer] = useState("");
  const [linkDialog, setLinkDialog] = useState(false);
  const [earlyMember, setEarlyMember] = useState<{ customerId: string; hasMembership: boolean | null } | null>(null);
  const [memberAdd, setMemberAdd] = useState("");
  const memberAddRef = useRef("");
  memberAddRef.current = memberAdd;
  const [membershipVerifiedFor, setMembershipVerifiedFor] = useState<string | null>(null);
  const [configRestrict, setMembershipRestrict] = useState(false);
  // «التقيد بالتحقق» (19 ديسمبر 2026): إن ألغى المدير «متابعة البيع بالخصم» فلا خصم لزبون أُدخل رقمه حتى يتحقق ببطاقته.
  const [strictVerify, setStrictVerify] = useState(false);
  const membershipRestrict = configRestrict || strictVerify;
  // الموقع يجيب هذه النقطة (وصل ختم الرمز): «إدخال OTP» يعمل، فيتلون الزر باستمرار حتى يتحقق الزبون.
  const [cardOnline, setCardOnline] = useState(false);
  const [membershipMark, setMembershipMark] = useState<"ok" | "bad" | null>(null);
  const membershipHadCustomer = useRef(false);
  const membershipSettled = useRef(false);
  const saleCustomerRef = useRef(saleCustomer);
  const cartIdRef = useRef("");
  const applyCounterResultRef = useRef<(status: string, customerId?: string, account?: string) => void>(() => undefined);
  const memberMismatchRef = useRef<(customerId: string) => boolean>(() => false);
  // م3: حساب ممسوح غير مسجّل؛ البائع يضيف زبوناً جديداً أو يربطه بزبون موجود.
  const [unlinkedAccount, setUnlinkedAccount] = useState<string | null>(null);
  // رقم واتساب أرسل منه الزبون وليس مسجلاً لأحد: يُربط بزبون موجود أو يُسجَّل به زبون جديد (بدل البطاقة غير المربوطة).
  const [whatsAppUnknown, setWhatsAppUnknown] = useState<{ phoneE164: string; verificationId: string } | null>(null);
  // فاتورة اختار بائعها «متابعة البيع» برقم واتساب غير مسجل: زبونها يُسعَّر أقل بدرجتين حتى يتحقق.
  const unknownContinueRef = useRef("");
  const whatsAppUnknownRef = useRef(whatsAppUnknown);
  whatsAppUnknownRef.current = whatsAppUnknown;
  // ترحيب كبير وسريع على شاشة الزبون لحظة وصول رسالته أو قبول رمزه، ثم يُكمَّل باسمه حين يُقرأ، ويدخل البيع.
  function welcomeCustomer(customerId: string) {
    displayChannelRef.current?.postMessage({ type: "welcome", name: "" });
    void customers.get(customerId)
      .then((customer) => { if (customer) displayChannelRef.current?.postMessage({ type: "welcome", name: customer.name }); })
      .catch(() => undefined);
    applyCounterResultRef.current("Verified", customerId);
  }
  const whatsAppEntry = useWhatsAppEntry(session, (result) => {
    if (result.kind === "customer") {
      welcomeCustomer(result.customerId);
      return;
    }
    displayChannelRef.current?.postMessage({ type: "welcome", name: "" });
    setMembershipOpen(false);
    setLinkError("");
    setWhatsAppUnknown({ phoneE164: result.phoneE164, verificationId: result.verificationId });
    setUnlinkedAccount(result.phoneE164);
  });
  const whatsAppOn = whatsAppEntry !== null;
  // واتساب مضبوط: رمزه يحل محل رمز البطاقة في كل مكان. غير ذلك تبقى البطاقة كما هي.
  // العضوية الذكية ملغاة (25 ديسمبر 2026): لا رمز بطاقة على الشاشة، ورمز واتساب وحده إن كان مضبوطاً.
  const shownCounterQr = whatsAppEntry?.qr ?? (smartMembership.enabled ? counterQr : "");
  const shownCardQr = whatsAppEntry?.largeQr ?? (smartMembership.enabled ? cardQr : "");
  const memberQrLabel = whatsAppOn ? "رمز التحقق بالواتساب" : "رمز بطاقة العضوية";
  const [replaceAsk, setReplaceAsk] = useState<CustomerListItem | null>(null);
  const [linkError, setLinkError] = useState("");
  const [linkBusy, setLinkBusy] = useState(false);
  const pendingLinkRef = useRef<"new" | "existing" | null>(null);
  const holdSaleCustomer = useRef(false);
  const counterTokenRef = useRef("");
  saleCustomerRef.current = saleCustomer;
  cartIdRef.current = cart?.cartId ?? "";
  // «توجيه التحقق»: قرار القواعد لزبون البيع (يجب التحقق أو إضافة العضوية، إجباري أو اختياري).
  // الحاسوب التابع دون اتصال: لا نافذة تحقق، والتسعير بالمستوى الأدنى لمن يُطلب منه التحقق (offlineCustomers.ts).
  const routingClient = useMemo(() => offlineRoutingClient(session, createMembershipRoutingClient(session)), [session]);
  const [routing, setRouting] = useState<{ cartId: string; customerId: string; decision: RoutingDecision; open: boolean; skipped: boolean; refused?: boolean } | null>(null);
  const routingRef = useRef(routing);
  routingRef.current = routing;
  // استطلاع رمز العضوية يتوقف ما دامت شاشة الجرد مفتوحة فوق البيع (لا زبون أمام النقطة).
  const counterPausedRef = useRef(false);
  counterPausedRef.current = inventoryOpen;
  const [regularPricing, setRegularPricing] = useState(false);
  const regularPricingRef = useRef(false);
  const customerInputRef = useRef<HTMLInputElement>(null);
  const [searchSort, setSearchSort] = useState<{ column: SearchSortColumn; direction: "asc" | "desc" } | null>(null);
  const [searchFrame, setSearchFrame] = useState<{ top: number; height: number } | null>(null);
  const [search, setSearch] = useState("");
  const [searchDone, setSearchDone] = useState(false);
  const [selectedResult, setSelectedResult] = useState(-1);
  const [searchLang, setSearchLang] = useState<"ar" | "en">("ar");
  const [results, setResults] = useState<ItemListItem[]>([]);
  const [visibleResults, setVisibleResults] = useState(POS_SEARCH_PAGE_SIZE);
  const [searchPage, setSearchPage] = useState(1);
  const [searchTotal, setSearchTotal] = useState(0);
  const [message, setMessage] = useState("");
  const [missingItem, setMissingItem] = useState<string | null>(null);
  const lookupBusy = useRef(false);
  const suppressEntryFocus = useRef(false);
  const [connected, setConnected] = useState(true);
  const [confirmClear, setConfirmClear] = useState(false);
  // الموبايل: الإجراءات السريعة (الجرار، المحفوظات، تأجيل الدفع...) في لوحة تُفتح من أسفل الشاشة.
  const phone = isPhoneUi();
  const [phoneActions, setPhoneActions] = useState(false);
  // الموبايل: لوحة الأرقام لخانة «رقم الصنف» مخفية حتى يطلبها المستخدم، والأصناف السريعة مخفية في الوضع الطولي.
  // يبقى آخر اختيار للمستخدم محفوظاً على الجهاز.
  const [phoneKeypad, setPhoneKeypad] = useState(() => readPhoneChoice(PHONE_KEYPAD_KEY));
  const [phoneQuickItems, setPhoneQuickItems] = useState(() => readPhoneChoice(PHONE_QUICK_ITEMS_KEY));
  const phonePortrait = usePortrait(phone);
  const showQuickItems = !phone || !phonePortrait || phoneQuickItems;
  const [quantityTarget, setQuantityTarget] = useState<string | null>(null);
  const [quantityDraft, setQuantityDraft] = useState("");
  const [quantityError, setQuantityError] = useState("");
  const [priceEdit, setPriceEdit] = useState<{ lineId: string; kind: "unit" | "total"; value: string } | null>(null);
  const [priceError, setPriceError] = useState("");
  const searchInputRef = useRef<HTMLInputElement>(null);
  // الحاسوب التابع: الاتصال بالمركز كما تراه طبقة العمل دون اتصال.
  const centre = useSyncExternalStore(subscribeConnection, connectionState);
  const [cashSession, setCashSession] = useState<CashSessionState | null>(null);
  const database = useMemo(() => createIndexedDbDraftDatabase(), []);
  const draftSaveRef = useRef(0);
  // الحاسوب التابع: الأصناف والتسعير والبيع من المحفوظ حين لا اتصال (offlineSale.ts). غيره كما هو.
  const pricing = useMemo(() => offlinePricingClient(session, createPricingClient(session)), [session]);
  const customers = useMemo(() => customerClientFor(session), [session]);
  const items = useMemo(() => offlineItemClient(session, createItemClient(session)), [session]);
  const cashSessions = useMemo(() => createCashSessionClient(session), [session]);
  const checkoutClient = useMemo(() => offlineCheckoutClient(session, user.userId, createCheckoutClient(session)), [session, user.userId]);
  const heldSales = useMemo(() => createHeldSaleClient(session), [session]);
  const holdBusy = useRef({ busy: false });
  const [heldOpen, setHeldOpen] = useState(false);
  // البيع يعمل دون اتصال فلا يُذكر الانقطاع هنا؛ النوافذ التي تقرأ من المركز أو تحفظ عليه تُظهره.
  useWorksOffline(Boolean(session.follower) && !(drawerOpen || drawerTransfer || salesOpen || heldOpen || inventoryOpen || wifiOpen
    || creditOpen || collectOpen || purchasesOpen || feedbackOpen || membershipOpen || otpOpen || linkDialog));

  // «اختصارات»: يُفتح الإجراء المطلوب مرة عند الدخول، وبعد إغلاقه يعود المستخدم للرئيسية لا لشاشة البيع.
  const shortcutShown = useRef(false);
  useEffect(() => {
    switch (initialAction) {
      case "drawer": setDrawerMenu(true); break;
      case "count": case "budget": case "expense": setDrawerOpen(initialAction); break;
      case "send": case "receive": setDrawerTransfer(initialAction); break;
      case "sales": setSalesOpen(true); break;
      case "held": setHeldOpen(true); break;
      case "inventory": setInventoryOpen(true); break;
      default: break;
    }
    // مرة واحدة عند الدخول فقط.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);
  const shortcutOverlayOpen = Boolean(drawerMenu || drawerOpen || drawerTransfer || salesOpen || heldOpen || inventoryOpen);
  useEffect(() => {
    if (!initialAction) return;
    if (shortcutOverlayOpen) {
      shortcutShown.current = true;
    } else if (shortcutShown.current) {
      shortcutShown.current = false;
      onBack();
    }
  }, [initialAction, shortcutOverlayOpen, onBack]);
  const [heldRestoring, setHeldRestoring] = useState(false);
  const [heldGuard, setHeldGuard] = useState<string | null>(null);
  const [completedShare, setCompletedShare] = useState<{ saleId: string; phone: string | null } | null>(null);
  const [printSheet, setPrintSheet] = useState<ReturnType<typeof buildA4Document>>(null);
  const [paying, setPaying] = useState(false);
  const [finePointer, setFinePointer] = useState(() => typeof window.matchMedia === "function" && window.matchMedia("(pointer: fine)").matches);
  const [desktopKeyboard, setDesktopKeyboard] = useState(() => typeof window.matchMedia === "function" && window.matchMedia("(pointer: fine) and (hover: hover)").matches);
  const [keyboardOpen] = useFullKeyboardVisible();
  const [payField, setPayField] = useState<"tendered" | "cashPart">("tendered");
  const [payFresh, setPayFresh] = useState(true);
  const [payMethod, setPayMethod] = useState<"Cash" | "Card" | "Split">("Cash");
  const [tendered, setTendered] = useState("");
  const [cashPart, setCashPart] = useState("");
  const [checkoutPending, setCheckoutPending] = useState(false);
  const [receipt, setReceipt] = useState<CompletedSale | null>(null);
  const [receiptAt, setReceiptAt] = useState(0);
  const [creditDeferred, setCreditDeferred] = useState("");
  const [invoiceQr, setInvoiceQr] = useState("");
  const [displayEnabled, setDisplayEnabled] = useState(false);
  const [growthConfig, setGrowthConfig] = useState<GrowthConfig | null>(null);
  const [growthRefresh, setGrowthRefresh] = useState(0);
  const smartLayout = professionalShell && displayScale === "smart" && !phone;
  useEffect(() => {
    document.documentElement.classList.toggle("pos-fit-smart", smartLayout);
    return () => document.documentElement.classList.remove("pos-fit-smart");
  }, [smartLayout]);
  const [quickMore, setQuickMore] = useState(false);
  const [quickCardHeight, setQuickCardHeight] = useState(0);
  const quickCardRef = useRef<HTMLElement | null>(null);
  const quickDragY = useRef<number | null>(null);
  useEffect(() => {
    if (!quickMore) return undefined;
    const close = (event: Event) => {
      if (event instanceof KeyboardEvent ? event.key === "Escape" : !(event.target instanceof Node && quickCardRef.current?.contains(event.target))) setQuickMore(false);
    };
    document.addEventListener("pointerdown", close, true);
    document.addEventListener("keydown", close, true);
    return () => {
      document.removeEventListener("pointerdown", close, true);
      document.removeEventListener("keydown", close, true);
    };
  }, [quickMore]);
  // طابعة الوصولات ودرج النقود لهذه النقطة (الإعدادات، القيم الأولية)، ووصل آخر بيعة لزر «طباعة وصل».
  const [printerConfig, setPrinterConfig] = useState<ReceiptPrinterConfig>(NO_PRINTER);
  const [lastReceipt, setLastReceipt] = useState<ReceiptData | null>(null);
  const gesture = useRef({ x: 0, y: 0, moved: false, scrolled: false, cancelled: false });
  const cartRegionRef = useRef<HTMLDivElement>(null);

  const restoreRun = useRef(0);

  useEffect(() => {
    const runId = restoreRun.current + 1;
    restoreRun.current = runId;
    const run = `[run ${runId}]`;
    let effectCancelled = false;
    let resultApplied = false;
    const note = (event: string) => recordCartStorageEvent(`${run} ${event}`);
    note("restore-effect-start");
    const finish = (next: CartDraft, unavailable = false) => {
      note(`post-result-guard cancelled=${effectCancelled} settled=${resultApplied}`);
      if (effectCancelled) {
        note("post-result-cancelled-return");
        note("effect-cancelled-before-result");
        return;
      }
      if (resultApplied) {
        note("post-result-settled-return");
        return;
      }
      resultApplied = true;
      note("post-result-continue");
      if (unavailable) note("fallback-active");
      else if (next.lines.length === 0) note("empty-cart-created");
      else note("restored-cart-applied");
      note("cart-state-set");
      setCart(withOffers(next));
      note(unavailable ? "cartRestore-set-unavailable" : "cartRestore-set-ready");
      setCartRestore(unavailable ? "unavailable" : "ready");
      if (unavailable) {
        setConnected(false);
        setMessage("تعذر الوصول إلى التخزين المحلي. ستعمل السلة مؤقتًا خلال هذه الجلسة.");
      }
    };
    const timer = window.setTimeout(() => finish(createCart(scope), true), 4000);
    void loadDraft(database, scope, run)
      .then(async (draft) => {
        window.clearTimeout(timer);
        note("effect-result-received");
        note("post-result-enter");
        if (!draft || isSoldCart(draft.cartId)) {
          note("post-result-null-continue");
          finish(createCart(scope));
          return;
        }
        let hydrated = draft;
        try {
          hydrated = await backfillOriginalPrices(draft, (line) => pricing.resolveFixed(line.itemId, draft.customerId, line.itemNumber, line.itemName));
          if (hydrated !== draft) await saveDraft(database, hydrated);
        } catch {
          hydrated = draft;
        }
        finish(hydrated);
      })
      .catch(() => {
        window.clearTimeout(timer);
        if (resultApplied || effectCancelled) return;
        note("loadDraft-rejected");
        finish(createCart(scope), true);
      });
    void refreshConnection();
    return () => {
      effectCancelled = true;
      window.clearTimeout(timer);
    };
  }, [database, scope.businessId, scope.branchId, scope.stationId, scope.deviceId, scope.userId]);

  useEffect(() => {
    if (!cart?.customerId) {
      if (!regularPricingRef.current && !holdSaleCustomer.current) setSaleCustomer(null);
      setCustomerIdentity("");
      return;
    }
    if (holdSaleCustomer.current && saleCustomer?.customerId === cart.customerId) holdSaleCustomer.current = false;
    if (membershipRestrict && membershipVerifiedFor !== cart.customerId) {
      regularPricingRef.current = true;
      setRegularPricing(true);
      if (saleCustomer?.customerId !== cart.customerId) {
        void customers.get(cart.customerId).then((customer) => { if (customer) setSaleCustomer(customer); });
      }
      void changeCustomer(null);
      return;
    }
    if (saleCustomer?.customerId === cart.customerId) return;
    regularPricingRef.current = false;
    setRegularPricing(false);
    let cancelled = false;
    void customers.get(cart.customerId).then((customer) => {
      if (!cancelled && customer) setSaleCustomer(customer);
    }).catch(() => undefined);
    return () => {
      cancelled = true;
    };
  }, [cart?.customerId, customers, saleCustomer?.customerId, membershipRestrict, membershipVerifiedFor]);

  useEffect(() => {
    if (!cart?.customerId) return;
    let cancelled = false;
    setCustomerIdentity("");
    void fetch(`/api/customers/${cart.customerId}/membership`, { credentials: "same-origin", headers: deviceHeaders(session) })
      .then(async (response) => response.ok ? await response.json() as { display?: string | null } : null)
      .then((body) => { if (!cancelled) setCustomerIdentity(savedMembershipIdentity(body?.display)); })
      .catch(() => { if (!cancelled) setCustomerIdentity(""); });
    return () => { cancelled = true; };
  }, [cart?.customerId, session]);

  // No shift start/close in the POS: signing in is enough to sell. The server opens the
  // device's cash session implicitly; it is read here only for debt collections.
  useEffect(() => {
    let cancelled = false;
    void cashSessions.current()
      .then((current) => {
        if (cancelled) return;
        setCashSession(current.session);
      })
      .catch(() => undefined);
    return () => {
      cancelled = true;
    };
  }, [cashSessions]);

  const surfaceOpen = searchOpen || customerOpen || paying || quantityTarget !== null || priceEdit !== null || missingItem !== null;

  function focusEntry() {
    if (surfaceOpen) return;
    const field = entryRef.current;
    if (!field) return;
    if (document.activeElement !== field) field.focus({ preventScroll: true });
    placeEntryCaret(field);
  }

  useEffect(() => {
    if (typeof window.matchMedia !== "function") return;
    const query = window.matchMedia("(pointer: fine)");
    const onChange = () => setFinePointer(query.matches);
    query.addEventListener("change", onChange);
    const keyboardQuery = window.matchMedia("(pointer: fine) and (hover: hover)");
    const onKeyboard = () => setDesktopKeyboard(keyboardQuery.matches);
    keyboardQuery.addEventListener("change", onKeyboard);
    return () => {
      query.removeEventListener("change", onChange);
      keyboardQuery.removeEventListener("change", onKeyboard);
    };
  }, []);

  useEffect(() => {
    if (customerOpen) customerInputRef.current?.focus();
    // أُغلقت شاشة الربط دون اختيار: البحث العادي بعدها لا يربط البطاقة بمن يُختار.
    else if (pendingLinkRef.current === "existing") pendingLinkRef.current = null;
  }, [customerOpen]);

  useEffect(() => {
    if ((!searchOpen && !customerOpen) || desktopKeyboard) {
      setSearchFrame(null);
      return;
    }
    const viewport = window.visualViewport;
    if (!viewport) return;
    const sync = () => {
      const keyboardOpen = window.innerHeight - viewport.height > 80;
      setSearchFrame(keyboardOpen ? { top: viewport.offsetTop + 12, height: Math.max(220, viewport.height - 24) } : null);
    };
    sync();
    viewport.addEventListener("resize", sync);
    viewport.addEventListener("scroll", sync);
    return () => {
      viewport.removeEventListener("resize", sync);
      viewport.removeEventListener("scroll", sync);
    };
  }, [searchOpen, customerOpen, desktopKeyboard]);

  useEffect(() => {
    entryValueRef.current = entry;
  }, [entry]);

  useEffect(() => {
    if (surfaceOpen || creditOpen || registerOpen || membershipOpen || heldOpen || printSheet || debtCustomer) return;
    const timer = window.setTimeout(() => focusEntry(), 0);
    return () => window.clearTimeout(timer);
  }, [surfaceOpen, creditOpen, registerOpen, membershipOpen, heldOpen, printSheet, debtCustomer, cartRestore]);

  useLayoutEffect(() => {
    if (!entryCaretPin.current || surfaceOpen) return;
    entryCaretPin.current = false;
    const field = entryRef.current;
    if (!field || document.activeElement !== field) return;
    placeEntryCaret(field);
  }, [entry, surfaceOpen]);

  useEffect(() => {
    if (surfaceOpen) return;
    function routeScanner(event: KeyboardEvent) {
      if (event.ctrlKey || event.altKey || event.metaKey) return;
      const target = event.target;
      if (target instanceof HTMLElement && target.closest("input, textarea, select, [contenteditable='true']")) return;
      if (event.key === "Enter") {
        event.preventDefault();
        void submitEntry(entryValueRef.current);
        return;
      }
      const dialogOpen = document.querySelector(".pos-overlay, .pos-drawer, [role='dialog'], [aria-modal='true']") !== null;
      if (event.key === "Backspace" || event.key === "Delete") {
        if (dialogOpen) return;
        // التركيز خارج خانة رقم الصنف (مثلاً على زر صار معطّلاً): نحذف آخر رقم ونعيد التركيز إليها.
        event.preventDefault();
        const field = entryRef.current;
        if (event.key === "Backspace") {
          const next = entryValueRef.current.slice(0, -1);
          entryValueRef.current = next;
          entryCaretPin.current = true;
          setEntry(next);
        }
        if (field) field.focus({ preventScroll: true });
        return;
      }
      if (event.key.length !== 1) return;
      event.preventDefault();
      const next = entryValueRef.current + event.key;
      entryValueRef.current = next;
      entryCaretPin.current = true;
      setEntry(next);
      if (!dialogOpen) entryRef.current?.focus({ preventScroll: true });
    }
    window.addEventListener("keydown", routeScanner);
    return () => window.removeEventListener("keydown", routeScanner);
  }, [surfaceOpen, cart]);

  // مؤشر الكتابة يبقى دائماً في خانة رقم الصنف على الحاسوب: بعد أي نقرة أو فقدان تركيز (زر صار معطّلاً،
  // زر أُزيل من الصفحة، نقرة على زر عادي) نعيد التركيز إليها، ما لم تكن شاشة أو نافذة أخرى مفتوحة
  // أو كان التركيز في خانة كتابة أخرى.
  const keepEntryBlocked = useRef(false);
  keepEntryBlocked.current = surfaceOpen || creditOpen || registerOpen || membershipOpen || heldOpen || Boolean(printSheet) || Boolean(debtCustomer);
  useEffect(() => {
    if (phone) return;
    let frame = 0;
    const reclaim = () => {
      window.cancelAnimationFrame(frame);
      frame = window.requestAnimationFrame(() => {
        const field = entryRef.current;
        if (!field || !field.isConnected || keepEntryBlocked.current || suppressEntryFocus.current) return;
        const active = document.activeElement;
        if (active === field) return;
        if (active instanceof Element && active !== document.body
          && active.closest("input, textarea, select, [contenteditable='true'], [role='dialog'], [aria-modal='true'], .pos-overlay, .pos-drawer")) return;
        if (document.querySelector(".pos-overlay, .pos-drawer, [role='dialog'], [aria-modal='true']") !== null) return;
        if (active instanceof HTMLElement && active !== document.body && !field.closest(".pos-screen")?.contains(active)) return;
        field.focus({ preventScroll: true });
        placeEntryCaret(field);
      });
    };
    document.addEventListener("click", reclaim);
    document.addEventListener("focusout", reclaim);
    return () => {
      window.cancelAnimationFrame(frame);
      document.removeEventListener("click", reclaim);
      document.removeEventListener("focusout", reclaim);
    };
  }, [phone]);

  const entryReady = cartRestore === "ready" && cart !== null;
  useEffect(() => {
    if (surfaceOpen || !entryReady) return;
    suppressEntryFocus.current = false;
    const field = entryRef.current;
    if (!field) return;
    field.focus({ preventScroll: true });
    placeEntryCaret(field);
  }, [surfaceOpen, entryReady]);

  useEffect(() => {
    function onKey(event: KeyboardEvent) {
      if (event.key !== "Escape") return;
      if (quantityTarget) setQuantityTarget(null);
      else if (priceEdit) setPriceEdit(null);
      else if (paying) setPaying(false);
      else if (missingItem) setMissingItem(null);
      else if (customerOpen) setCustomerOpen(false);
      else if (searchOpen) closeSearch();
    }
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [quantityTarget, priceEdit, paying, searchOpen, customerOpen, missingItem]);

  // اختصارات لوحة المفاتيح: F9 = إتمام البيع ثم تأكيد الدفع، F8 = مسح السلة (ضغطة ثانية للتأكيد)،
  // F3 = فتح شاشة رقم الزبون (مثل النقر على «رقم الزبون»)، F4 = حذف الزبون من الفاتورة (يعود «زبون عادي»)،
  // F2 = فتح «بحث عن صنف»؛ على الحاسوب فقط.
  // قارئ الباركود يرسل Enter فقط، فلا تعارض مع مفاتيح F.
  const shortcutRef = useRef<(event: KeyboardEvent) => void>(() => undefined);
  shortcutRef.current = (event: KeyboardEvent) => {
    if (event.key !== "F9" && event.key !== "F8" && event.key !== "F4" && event.key !== "F3" && event.key !== "F2") return;
    if ((event.key === "F4" || event.key === "F3" || event.key === "F2") && phone) return;
    if (event.ctrlKey || event.altKey || event.metaKey || event.shiftKey) return;
    event.preventDefault();
    if (event.repeat || !cart) return;
    if (event.key === "F9" && paying) {
      void submitCheckout();
      return;
    }
    const otherScreenOpen = surfaceOpen || creditOpen || registerOpen || membershipOpen || heldOpen || printSheet || debtCustomer
      || document.querySelector(".pos-overlay, .pos-drawer, [role='dialog'], [aria-modal='true']") !== null;
    if (event.key === "F2") {
      if (paying) return;
      if (searchOpen) {
        searchInputRef.current?.focus();
        return;
      }
      if (otherScreenOpen) return;
      setSearchOpen(true);
      return;
    }
    if (event.key === "F3") {
      if (paying) return;
      if (customerOpen) {
        customerInputRef.current?.focus();
        return;
      }
      if (otherScreenOpen) return;
      setCustomerTarget("sale");
      openCustomerSearch();
      return;
    }
    if (otherScreenOpen) return;
    if (event.key === "F4") {
      // حذف الزبون من الفاتورة الحالية فقط (لا يحذف بطاقة الزبون)، كزر «استخدام زبون عادي».
      if (paying || (!saleCustomer && !cart.customerId)) return;
      setWalkInCustomer();
      return;
    }
    if (event.key === "F9") {
      if (cart.lines.length === 0 || checkoutPending) return;
      void startPay();
      return;
    }
    if (cart.lines.length === 0) return;
    if (confirmClear) {
      setConfirmClear(false);
      void persist(clearCart(cart));
    } else {
      setConfirmClear(true);
    }
  };
  useEffect(() => {
    const onShortcut = (event: KeyboardEvent) => shortcutRef.current(event);
    window.addEventListener("keydown", onShortcut, true);
    return () => window.removeEventListener("keydown", onShortcut, true);
  }, []);

  /** المسودة نسخة احتياطية: تعذر حفظها (متصفح بطيء أو قرص ممتلئ) لا يوقف البيع، ويُعاد حفظها في الخلفية. */
  async function persist(next: CartDraft) {
    const priced = withOffers(next);
    cartRef.current = priced;
    setCart(priced);
    draftSaveRef.current += 1;
    await storeDraft(priced, draftSaveRef.current, 3);
  }

  async function storeDraft(draft: CartDraft, save: number, retries: number): Promise<void> {
    try {
      await saveDraft(database, draft);
    } catch {
      if (retries === 0) return;
      window.setTimeout(() => {
        // حُفظت سلة أحدث منها: لا تُكتب القديمة فوقها.
        if (draftSaveRef.current === save) void storeDraft(draft, save, retries - 1);
      }, 1000);
    }
  }

  function offersNow() {
    return new Date(Date.now() + offersRef.current.skewMs);
  }

  function withOffers(next: CartDraft): CartDraft {
    return applyOffers(next, offersRef.current.offers, offersNow());
  }

  async function reloadOffers() {
    const loaded = await loadOffers(session);
    if (!loaded) return;
    offersRef.current = loaded;
    setOffers(loaded);
  }

  /** زر «أضف» في تنبيه العرض: يضيف الصنف الناقص بكميته. */
  async function addOfferItem(itemNumber: string, quantity: number) {
    if (!cart) return;
    try {
      const item = await findExactItem(itemNumber);
      if (!item) { setMessage("الصنف الناقص للعرض غير موجود."); return; }
      const before = cart.lines.find((line) => line.lineType === "Fixed" && line.itemId === item.itemId && line.priceOverrideMode === "None");
      const total = before && !isReturnLine(before) ? addDecimals(before.quantity, String(quantity)) : String(quantity);
      const quote = await pricing.resolveFixed(item.itemId, cart.customerId, item.itemNumber, item.itemName, total, true, stepDownLevels(cart));
      const added = addFixedLine(cart, quote, String(quantity));
      await persist(added);
      setMessage("");
    } catch (error) {
      setMessage(error instanceof PricingClientError ? error.message : "تعذرت إضافة الصنف.");
    }
    focusEntry();
  }

  async function refreshConnection() {
    try {
      const response = await fetch("/health");
      setConnected(response.ok);
    } catch {
      setConnected(false);
    }
  }

  async function findExactItem(itemNumber: string) {
    const page = await items.loadItems({ search: itemNumber, activity: "active", page: 1, pageSize: 25, sort: "number", exact: true });
    return page.items.find((item) => sameItemNumber(item.itemNumber, itemNumber)) ?? null;
  }

  async function addItem(item: ItemListItem) {
    if (!cart) return false;
    const quote = await pricing.resolveFixed(item.itemId, cart.customerId, item.itemNumber, item.itemName, "1", true, stepDownLevels(cart));
    const added = addFixedLine(cart, quote);
    await persist(added);
    setConnected(true);
    setMessage("");
    return true;
  }

  async function addScale(value: string) {
    if (!cart) return false;
    const quote = await pricing.resolveVariable(value, cart.customerId, "", stepDownLevels(cart));
    let named = quote;
    try {
      const page = await items.loadItems({ search: quote.referenceItemNumber, activity: "active", page: 1, pageSize: 25, sort: "number" });
      const reference = page.items.find((item) => item.itemNumber === quote.referenceItemNumber);
      named = { ...quote, referenceItemName: reference?.itemName || quote.referenceItemNumber };
    } catch {
      named = { ...quote, referenceItemName: quote.referenceItemNumber };
    }
    await persist(addVariableLine(cart, named));
    setConnected(true);
    setMessage("");
    return true;
  }

  /**
   * «بطاقة المحفظة»: البائع مسح باركود بطاقة العضوية من هاتف الزبون بقارئ الباركود (في خانة رقم الصنف أو بحث
   * الزبون). النتيجة تمر بالمسار نفسه الذي يمر به مسح رمز النقطة من الهاتف: بطاقة مربوطة = تحقق ناجح للزبون،
   * وغير مربوطة = «ربط بزبون / زبون جديد» في شريط المجموع.
   */
  async function scanWalletCard(card: string, otp = false): Promise<string> {
    if (lookupBusy.current) return otp ? "انتظر لحظة ثم حاول مرة أخرى." : "";
    lookupBusy.current = true;
    entryValueRef.current = "";
    setEntry("");
    try {
      const response = await fetch("/api/pos/membership-counter/card", {
        method: "POST",
        credentials: "same-origin",
        headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
        body: JSON.stringify(otp ? { code: card, otp: true } : { code: card }),
      });
      const body = await response.json().catch(() => ({})) as { status?: string; customerId?: string; account?: string; message?: string };
      if (!response.ok || !body.status) {
        const failure = body.message || "تعذر قراءة بطاقة العضوية الآن.";
        if (!otp) setMessage(failure);
        return failure;
      }
      setMessage("");
      applyCounterResultRef.current(body.status, body.customerId, body.account);
      return "";
    } catch {
      if (!otp) setMessage("تعذر قراءة بطاقة العضوية الآن.");
      return "تعذر قراءة بطاقة العضوية الآن.";
    } finally {
      lookupBusy.current = false;
      if (!suppressEntryFocus.current) focusEntry();
    }
  }

  /** رمز OTP من تطبيق VELLPOS على هاتف زبون بلا إنترنت: يدخل البيع باسمه كأنه أرسل رسالة واتساب. "" عند النجاح. */
  async function enterAppOtp(code: string): Promise<string> {
    try {
      const response = await fetch("/api/pos/whatsapp-entry/otp", {
        method: "POST",
        credentials: "same-origin",
        headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
        body: JSON.stringify({ code }),
      });
      const body = await response.json().catch(() => ({})) as { customerId?: string; message?: string };
      if (!response.ok || !body.customerId) return body.message || "تعذر التحقق من الرمز الآن.";
      welcomeCustomer(body.customerId);
      return "";
    } catch {
      return "تعذر التحقق من الرمز الآن.";
    }
  }

  async function submitEntry(text = entryValueRef.current) {
    if (lookupBusy.current || missingItem) return;
    const card = walletCardNumber(text);
    if (card) {
      await scanWalletCard(card);
      return;
    }
    const route = interpretFastEntry(text);
    if (route.kind === "empty") {
      focusEntry();
      return;
    }
    if (route.kind === "invalid") {
      setMessage(route.message);
      focusEntry();
      return;
    }

    lookupBusy.current = true;
    try {
      const added = route.kind === "scale"
        ? await addScale(route.value)
        : await addResolvedItem(route.itemNumber);
      if (added) {
        entryValueRef.current = "";
        setEntry("");
      }
      if (!suppressEntryFocus.current) focusEntry();
    } catch (error) {
      if (!(error instanceof PricingClientError)) setConnected(false);
      setMessage(error instanceof Error ? error.message : "تعذر إضافة السطر.");
      focusEntry();
    } finally {
      lookupBusy.current = false;
    }
  }

  function showMissingItem(itemNumber: string) {
    suppressEntryFocus.current = true;
    entryValueRef.current = "";
    setEntry("");
    setMissingItem(itemNumber);
  }

  function dismissMissingItem() {
    setMissingItem(null);
  }

  async function addResolvedItem(itemNumber: string) {
    const item = await findExactItem(itemNumber);
    if (!item) {
      showMissingItem(itemNumber);
      return false;
    }
    return addItem(item);
  }

  function closeSearch() {
    setSearchOpen(false);
    setSearch("");
    setSearchDone(false);
    setSearchSort(null);
    setSelectedResult(-1);
    setResults([]);
    setVisibleResults(POS_SEARCH_PAGE_SIZE);
    setSearchPage(1);
    setSearchTotal(0);
    focusEntry();
  }

  function placeSearchCaret(next: string, caret: number) {
    setSearch(next);
    requestAnimationFrame(() => {
      const input = searchInputRef.current;
      input?.focus({ preventScroll: true });
      input?.setSelectionRange(caret, caret);
    });
  }

  function writeSearch(value: string) {
    const input = searchInputRef.current;
    const start = input?.selectionStart ?? search.length;
    const end = input?.selectionEnd ?? search.length;
    placeSearchCaret(search.slice(0, start) + value + search.slice(end), start + value.length);
  }

  function backspaceSearch() {
    const input = searchInputRef.current;
    const start = input?.selectionStart ?? search.length;
    const end = input?.selectionEnd ?? search.length;
    if (start !== end) placeSearchCaret(search.slice(0, start) + search.slice(end), start);
    else if (start > 0) placeSearchCaret(search.slice(0, start - 1) + search.slice(end), start - 1);
    else searchInputRef.current?.focus({ preventScroll: true });
  }

  function toggleSearchSort(column: SearchSortColumn) {
    setSearchSort((current) => current?.column === column
      ? { column, direction: current.direction === "asc" ? "desc" : "asc" }
      : { column, direction: "asc" });
  }

  async function selectSearchItem(item: ItemListItem) {
    try {
      const added = await addItem(item);
      if (!added) return;
      closeSearch();
    } catch (error) {
      if (!(error instanceof PricingClientError)) setConnected(false);
      setMessage(error instanceof Error ? error.message : "تعذر إضافة السطر.");
    }
  }

  async function searchItems(page = 1) {
    setMessage("");
    try {
      const loaded = await items.loadItems({ search, activity: "active", page, pageSize: 25, sort: "number", resolvePrice: true, customerId: cart?.customerId ?? null });
      const next = page === 1 ? loaded.items : [...results, ...loaded.items];
      setResults(next);
      setSearchPage(page);
      setSearchTotal(loaded.totalCount);
      setVisibleResults(page === 1 ? POS_SEARCH_PAGE_SIZE : visibleResults + POS_SEARCH_PAGE_SIZE);
      if (page === 1) setSelectedResult(-1);
      setSearchDone(true);
      setConnected(true);
    } catch (error) {
      setConnected(false);
      setMessage(error instanceof Error ? error.message : "تعذر البحث.");
    }
  }

  function showMoreResults() {
    if (visibleResults < results.length) {
      setVisibleResults(visibleResults + POS_SEARCH_PAGE_SIZE);
      return;
    }
    if (results.length < searchTotal) void searchItems(searchPage + 1);
  }

  function openCustomerSearch() {
    setCustomerOpen(true);
    setCustomerError("");
    setCustomerMessage("");
  }

  /** «ربط بزبون»: شاشة البحث نفسها بعنوان الربط، واختيار الزبون فيها يربط البطاقة به. */
  function openLinkSearch() {
    pendingLinkRef.current = "existing";
    setCustomerTarget("sale");
    setCustomerQuery("");
    setCustomerResults([]);
    setCustomerTotal(0);
    setCustomerDone(false);
    setCustomerSelected(-1);
    openCustomerSearch();
  }

  async function searchCustomers(page = 1) {
    const term = customerQuery.trim();
    setCustomerError("");
    setCustomerMessage("");
    const card = walletCardNumber(term);
    if (card) {
      // باركود بطاقة العضوية مُسح في خانة بحث الزبون: يدخل صاحبها مباشرة.
      setCustomerQuery("");
      setCustomerOpen(false);
      await scanWalletCard(card);
      return;
    }
    if (!term) {
      setCustomerResults([]);
      setCustomerDone(true);
      setCustomerSelected(-1);
      return;
    }
    setCustomerLoading(true);
    try {
      const loaded = await customers.search(term, page);
      setCustomerSyncState(loaded.syncState);
      setCustomerResults(page === 1 ? loaded.customers : [...customerResults, ...loaded.customers]);
      setCustomerTotal(loaded.totalCount);
      setCustomerPage(page);
      if (page === 1) setCustomerSelected(-1);
      setCustomerDone(true);
    } catch (error) {
      setCustomerError(error instanceof Error ? error.message : "تعذر تحميل بيانات الزبائن");
      setCustomerDone(false);
    } finally {
      setCustomerLoading(false);
    }
  }

  function cancelMembershipSale(saleContextId: string | undefined) {
    if (!saleContextId) return;
    void inBackground(() => fetch("/api/pos/membership-verifications/cancel-sale", {
      method: "POST",
      headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
      body: JSON.stringify({ saleContextId }),
    })).catch(() => undefined);
  }

  function failMembershipScan() {
    setMembershipVerifiedFor(null);
    setMembershipMark("bad");
    if (!membershipHadCustomer.current) return;
    regularPricingRef.current = true;
    setRegularPricing(true);
    void changeCustomer(null);
  }

  async function linkAccount(customerId: string, viaRouting = false): Promise<boolean> {
    setLinkBusy(true);
    setLinkError("");
    try {
      const whatsApp = whatsAppUnknownRef.current;
      const response = await fetch(whatsApp ? `/api/pos/whatsapp-entry/${whatsApp.verificationId}/link` : "/api/pos/membership-counter/link", {
        method: "POST",
        credentials: "same-origin",
        headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
        body: JSON.stringify({ customerId, routing: viaRouting }),
      });
      if (response.ok) return true;
      const body = await response.json().catch(() => ({})) as { message?: string };
      setLinkError(body.message || (whatsApp ? "تعذر ربط الرقم بالزبون." : "تعذر ربط الحساب بالزبون."));
      return false;
    } catch {
      setLinkError(whatsAppUnknownRef.current ? "تعذر ربط الرقم بالزبون." : "تعذر ربط الحساب بالزبون.");
      return false;
    } finally {
      setLinkBusy(false);
    }
  }

  /**
   * «متابعة البيع» (المالك 25 ديسمبر 2026): الزبون أرسل من رقم واتساب غير مسجل ولا يُربط الآن.
   * البيع يكمل، وزبون هذه الفاتورة (الموجود أو الذي يُدخل بعدها) يُسعَّر أقل بدرجتين حتى يتحقق برسالة من رقم مسجل.
   */
  async function continueUnknownWhatsApp() {
    const current = cart;
    endAccountLink();
    if (!current) return;
    unknownContinueRef.current = current.cartId;
    if (current.customerId) {
      await changeCustomer(current.customerId, true, 2);
      setMessage("متابعة البيع برقم واتساب غير مسجل: التسعير أقل بدرجتين.");
    } else {
      setMessage("متابعة البيع برقم واتساب غير مسجل: أي زبون يُدخل في هذه الفاتورة يُسعَّر أقل بدرجتين.");
    }
  }

  function endAccountLink() {
    pendingLinkRef.current = null;
    setUnlinkedAccount(null);
    setWhatsAppUnknown(null);
    setLinkError("");
  }

  /** يربط البطاقة الممسوحة بالزبون ويدخله البيع متحققاً. إن فشل الربط يبقى الشريط ومعه السبب. */
  async function linkToCustomer(customer: CustomerListItem, viaRouting = false) {
    pendingLinkRef.current = null;
    if (!(await linkAccount(customer.customerId, viaRouting))) return;
    endAccountLink();
    chooseCustomer(customer, true);
  }

  function chooseCustomer(customer: CustomerListItem, verified = false) {
    if (pendingLinkRef.current === "existing" && !verified && customerTarget !== "collection") {
      // المالك، 23 ديسمبر 2026: الشاشة فُتحت للربط، فاختيار الزبون يربط البطاقة به مباشرة دون «تأكيد» ثانٍ في الشريط.
      setCustomerOpen(false);
      void linkToCustomer(customer);
      return;
    }
    if (customerTarget === "collection") {
      setCollectionPick(customer);
      setCustomerOpen(false);
      setCustomerTarget("sale");
      return;
    }
    holdSaleCustomer.current = true;
    regularPricingRef.current = false;
    setRegularPricing(false);
    setMembershipOpen(false);
    setMembershipVerifiedFor(verified ? customer.customerId : null);
    setMembershipMark(verified ? "ok" : null);
    setSaleCustomer(customer);
    setCustomerOpen(false);
    cancelMembershipSale(cart?.cartId);
    const pricingId = membershipPricingCustomer(membershipRestrict, verified, customer.customerId);
    if (!pricingId) {
      regularPricingRef.current = true;
      setRegularPricing(true);
      void changeCustomer(null);
      return;
    }
    // «متابعة البيع» برقم واتساب غير مسجل في هذه الفاتورة: الزبون غير المتحقق يُسعَّر أقل بدرجتين، والتحقق يلغيها.
    if (verified) unknownContinueRef.current = "";
    const unknownContinue = !verified && Boolean(cart) && unknownContinueRef.current === cart?.cartId;
    void changeCustomer(pricingId, unknownContinue, unknownContinue ? 2 : 1);
  }

  function setWalkInCustomer() {
    regularPricingRef.current = false;
    setRegularPricing(false);
    setMembershipOpen(false);
    setMembershipVerifiedFor(null);
    setMembershipMark(null);
    holdSaleCustomer.current = false;
    setSaleCustomer(null);
    setCustomerOpen(false);
    cancelMembershipSale(cart?.cartId);
    void changeCustomer(null);
    // زر «حذف الزبون» يصبح معطّلاً بعد النقر فيفقد التركيز إلى الصفحة، فتصل الأرقام إلى خانة رقم الصنف
    // عبر موجّه القارئ لكن Backspace وDelete لا تعمل؛ نعيد التركيز إلى خانة رقم الصنف.
    requestAnimationFrame(() => focusEntry());
  }

  const showCheckoutKeypad = payMethod !== "Card";

  function pushPayDigit(digit: string) {
    const write = (current: string) => appendMoney(current, digit, payFresh);
    if (payField === "cashPart") setCashPart(write);
    else setTendered(write);
    setPayFresh(false);
  }

  function checkoutAmountsValid(total: string) {
    if (payMethod === "Card") return true;
    if (payMethod === "Cash") return isNonNegativeMoney(tendered) && compareDecimals(tendered, total) >= 0;
    return isPositiveDecimal(cashPart) && compareDecimals(cashPart, total) <= 0 && (tendered.trim() === "" || (isNonNegativeMoney(tendered) && compareDecimals(tendered, cashPart) >= 0));
  }

  async function saveHeldInvoice() {
    if (!cart || !claimSingleHold(holdBusy.current)) return false;
    const request = holdSaveRequest(cart);
    if ("error" in request) {
      holdBusy.current.busy = false;
      setMessage(request.error);
      return false;
    }
    try {
      await heldSales.save(request);
      await persist(cartAfterSuccessfulHold(scope));
      setMessage("تم حفظ الفاتورة كمسودة.");
      return true;
    } catch (error) {
      setMessage(error instanceof HeldSaleClientError ? error.message : "تعذر حفظ المسودة. الفاتورة الحالية ما زالت على الشاشة.");
      return false;
    } finally {
      holdBusy.current.busy = false;
    }
  }

  async function restoreHeld(saleId: string) {
    if (!cart || heldRestoring) return;
    setHeldRestoring(true);
    cancelMembershipSale(cart.cartId);
    setMembershipOpen(false);
    setMembershipVerifiedFor(null);
    setMembershipMark(null);
    try {
      const detail = await heldSales.get(saleId);
      await persist(cartFromHeldSale(scope, detail));
      setHeldOpen(false);
      setHeldGuard(null);
      setMessage("");
    } catch (error) {
      setMessage(error instanceof HeldSaleClientError ? error.message : "تعذر استعادة المسودة.");
    } finally {
      setHeldRestoring(false);
    }
  }

  function openInvoicePreview() {
    if (!cart || cart.lines.length === 0) {
      setMessage("لا توجد أصناف للطباعة.");
      return;
    }
    setPrintSheet(buildA4Document({
      cart,
      businessName: user.businessDisplayName || user.businessName,
      branchName: user.branchName,
      cashierName: user.displayName,
      customerNumber: saleCustomer?.customerNumber ?? null,
      customerName: saleCustomer?.name ?? null,
    }));
  }

  function sharePreview() {
    const base = publicHttpsBase(import.meta.env.VITE_PUBLIC_INVOICE_BASE as string | undefined);
    if (!printSheet || printSheet.draft || !completedShare || !base) return;
    window.open(whatsAppShareUrl(completedShare.phone, `${base}/invoices/${completedShare.saleId}`), "_blank", "noopener");
  }

  function requestRestore(saleId: string) {
    if (!cart) return;
    if (currentInvoiceNeedsGuard(cart)) {
      setHeldGuard(saleId);
      return;
    }
    void restoreHeld(saleId);
  }

  async function submitCheckout() {
    if (!cart || cart.lines.length === 0 || checkoutPending) return;
    const total = cartTotals(cart).total;
    const refundSale = compareDecimals(total, "0") <= 0;
    if (!refundSale && !checkoutAmountsValid(total)) {
      setMessage(payMethod === "Split" ? "راجع المبلغ النقدي والمبلغ المستلم." : "المبلغ المستلم أقل من الإجمالي.");
      return;
    }
    // المرتجع أكبر من المبيع: يُرد الفرق للزبون نقداً بدفعة واحدة سالبة. إجمالي صفر (تبديل) بلا دفعة.
    const payments = refundSale
      ? compareDecimals(total, "0") === 0 ? [] : [{ method: "Cash", amount: total, tenderedAmount: total, clientPaymentKey: crypto.randomUUID() }]
      : payMethod === "Card"
      ? [{ method: "Card", amount: total, tenderedAmount: null, clientPaymentKey: crypto.randomUUID() }]
      : payMethod === "Cash"
        ? [{ method: "Cash", amount: total, tenderedAmount: tendered, clientPaymentKey: crypto.randomUUID() }]
        : [
            { method: "Cash", amount: cashPart, tenderedAmount: tendered || cashPart, clientPaymentKey: crypto.randomUUID() },
            { method: "Card", amount: subtractDecimals(total, cashPart), tenderedAmount: null, clientPaymentKey: crypto.randomUUID() },
          ];
    setCheckoutPending(true);
    try {
      const heldId = cart.heldSaleId;
      const phone = saleCustomer?.phone ?? null;
      const receiptSource = buildA4Document({
        cart,
        businessName: user.businessDisplayName || user.businessName,
        branchName: user.branchName,
        cashierName: user.displayName,
        customerNumber: saleCustomer?.customerNumber ?? null,
        customerName: saleCustomer?.name ?? null,
      });
      const completed = await checkoutClient.checkout(cart, payments);
      if (heldId) {
        try { await heldSales.release(heldId); } catch { setMessage("تم البيع، وتعذر إغلاق المسودة المحفوظة."); }
      }
      // البيع تم: من هنا لا شيء على الجهاز يجوز أن يظهر كفشل للبيع أو يؤخر إغلاق نافذة الدفع.
      rememberSoldCart(cart.cartId);
      cancelMembershipSale(cart.cartId);
      void persist(createCart(scope));
      setSaleCustomer(null);
      regularPricingRef.current = false;
      setRegularPricing(false);
      setMembershipOpen(false);
      setMembershipVerifiedFor(null);
      setMembershipMark(null);
      holdSaleCustomer.current = false;
      setCompletedShare({ saleId: completed.saleId, phone });
      setReceipt(completed);
      setReceiptAt(Date.now());
      setPaying(false);
      setTendered("");
      setCashPart("");
      setMessage(completed.offline ? OFFLINE_SAVED_MESSAGE : "");
      const saleReceipt: ReceiptData | null = receiptSource ? {
        businessName: receiptSource.businessName,
        branchName: receiptSource.branchName,
        cashierName: receiptSource.cashierName,
        saleNumber: completed.saleNumber || null,
        when: new Date(),
        customerName: saleCustomer?.name ?? null,
        lines: receiptSource.lines.map((line) => ({ name: line.name, quantity: line.quantity, unitPrice: line.unitPrice, total: line.total })),
        discountTotal: receiptSource.discountTotal,
        total: completed.total || receiptSource.total,
        payments: completed.payments,
      } : null;
      setLastReceipt(saleReceipt);
      setGrowthRefresh((value) => value + 1);
      runPrinterAction(saleAction(printerConfig), saleReceipt);
      focusEntry();
    } catch (error) {
      setMessage(error instanceof CheckoutClientError ? error.message : "تعذر إتمام البيع. السلة محفوظة.");
      if (error instanceof CheckoutClientError && error.code === "OFFERS_CHANGED") {
        // المجموع تغيّر: يُغلق الدفع ليراجعه البائع، وتُحسب السلة بالعروض الجديدة.
        setPaying(false);
        setTendered("");
        setCashPart("");
        await reloadOffers();
        setCart((current) => current && withOffers(current));
      }
    } finally {
      setCheckoutPending(false);
    }
  }

  /** طباعة الوصل و/أو فتح الدرج بحسب إعدادات النقطة. الفشل لا يمس البيع المحفوظ، ويظهر كرسالة فقط. */
  function runPrinterAction(action: { print: boolean; kickDrawer: boolean }, data: ReceiptData | null, config: ReceiptPrinterConfig = printerConfig) {
    if (action.print && data) {
      void printReceipt(session, config, data).then((result) => { if (!result.ok) setMessage(`تعذرت طباعة الوصل. ${result.message}`); });
    }
    if (action.kickDrawer) {
      void kickCashDrawer(session, config).then((result) => { if (!result.ok) setMessage(`تم البيع. ${result.message}`); });
    }
  }

  /** يقرأ إعدادات الطابعة من جديد، فيعمل ما عُدّل في القيم الأولية دون إعادة فتح شاشة البيع. */
  async function freshPrinterConfig(): Promise<ReceiptPrinterConfig> {
    try {
      const config = readReceiptConfig((await createDeviceSettingsClient(session).current()).settings);
      setPrinterConfig(config);
      return config;
    } catch {
      return printerConfig;
    }
  }

  /** زر «إيصال»: وصل البيعة الحالية ما دام في السلة أصناف، وإن كانت فارغة فوصل آخر بيعة، مباشرة على الطابعة المضبوطة. */
  async function printReceiptButton() {
    const config = await freshPrinterConfig();
    if (!config.enabled) {
      setMessage("لا توجد طابعة وصولات لهذه النقطة. أضفها من الإعدادات، القيم الأولية.");
      return;
    }
    let data = lastReceipt;
    if (cart && cart.lines.length > 0) {
      const draft = buildA4Document({
        cart,
        businessName: user.businessDisplayName || user.businessName,
        branchName: user.branchName,
        cashierName: user.displayName,
        customerNumber: saleCustomer?.customerNumber ?? null,
        customerName: saleCustomer?.name ?? null,
      });
      data = draft ? {
        businessName: draft.businessName, branchName: draft.branchName, cashierName: draft.cashierName,
        saleNumber: null, when: new Date(), customerName: saleCustomer?.name ?? null,
        lines: draft.lines.map((line) => ({ name: line.name, quantity: line.quantity, unitPrice: line.unitPrice, total: line.total })),
        discountTotal: draft.discountTotal, total: draft.total, payments: [],
      } : null;
    }
    if (!data) {
      setMessage("لا توجد بيعة ولا أصناف في السلة لطباعة وصل.");
      return;
    }
    const result = await printReceipt(session, config, data);
    setMessage(result.ok ? "" : `تعذرت طباعة الوصل. ${result.message}`);
  }

  /** زر «الجرار»: يفتح الدرج دون طباعة، ويُظهر السبب إن لم يُفتح. */
  async function openDrawerButton() {
    const config = await freshPrinterConfig();
    if (!config.enabled) {
      setMessage("لا توجد طابعة وصولات لهذه النقطة، فلا يُفتح الدرج. أضفها من الإعدادات، القيم الأولية.");
      return;
    }
    if (!drawerButtonAction(config).kickDrawer) {
      setMessage("طريقة فتح الدرج المختارة لا تفتحه دون طباعة. غيّرها من الإعدادات، القيم الأولية.");
      return;
    }
    const result = await kickCashDrawer(session, config);
    if (!result.ok) setMessage(result.message);
  }

  function openPrice(lineId: string, kind: "unit" | "total", value: string) {
    // إجمالي سطر المرتجع سالب؛ يُعدَّل بقيمته الموجبة ويأخذ إشارة الكمية تلقائياً.
    setPriceEdit({ lineId, kind, value: value.replace(/^-/, "") });
    setPriceError("");
  }

  function confirmPrice(value: string) {
    if (!cart || !priceEdit || !/^\d+(\.\d{1,2})?$/.test(value)) {
      setPriceError("أدخل سعراً صحيحاً أكبر من أو يساوي صفر");
      return;
    }
    const next = priceEdit.kind === "unit"
      ? overrideUnitPrice(cart, priceEdit.lineId, value)
      : overrideLineTotal(cart, priceEdit.lineId, value);
    void persist(next);
    setPriceEdit(null);
  }

  function openQuantity(lineId: string, quantity: string) {
    setQuantityTarget(lineId);
    setQuantityDraft(quantity);
    setQuantityError("");
  }

  function confirmQuantity(value: string) {
    // الكمية السالبة = إرجاع الصنف داخل الفاتورة (مثل النظام القديم). الصفر غير مقبول.
    if (!cart || !quantityTarget || !isNonZeroInteger(value)) {
      setQuantityError("أدخل كمية صحيحة غير الصفر (السالب مرتجع)");
      return;
    }
    const target = cart.lines.find((line) => line.cartLineId === quantityTarget);
    if (!target) return;
    const next = target.lineType === "Fixed"
      ? updateFixedQuantity(cart, quantityTarget, value)
      : updateVariableQuantity(cart, quantityTarget, value);
    void commitRepriced(next, [quantityTarget]);
    setQuantityTarget(null);
  }

  function pricingGateway(current: CartDraft): PricingGateway {
    return {
      resolveFixed: (itemId, nextCustomer, quantity) => {
        const line = current.lines.find((item): item is FixedCartLine => item.lineType === "Fixed" && item.itemId === itemId);
        return pricing.resolveFixed(itemId, nextCustomer, line?.itemNumber ?? "", line?.itemName ?? "", quantity ?? line?.quantity ?? "1", true, stepDownLevels(current));
      },
      resolveVariable: (entered, nextCustomer) => {
        const line = current.lines.find((item): item is VariableCartLine => item.lineType === "VariableValueByWeight" && item.enteredScaleValue === entered);
        return pricing.resolveVariable(entered, nextCustomer, line?.referenceItemName ?? "", stepDownLevels(current));
      },
    };
  }

  async function commitRepriced(next: CartDraft, changedLineIds?: readonly string[]) {
    const repriced = await repriceCart(next, next.customerId, pricingGateway(next), changedLineIds);
    await persist(repriced.status === "NeedsReprice" ? next : repriced);
    setMessage(repriced.status === "NeedsReprice" ? "تعذر إعادة تسعير بعض الأسطر. السلة محفوظة." : "");
  }

  async function refreshPricesAndCosts() {
    if (!cart) return;
    try {
      await fetch("/api/central/refresh-prices", { method: "POST", headers: deviceHeaders(session) });
    } catch {
      setMessage("تعذر تحديث الأسعار والتكاليف.");
    }
    await changeCustomer(cart.customerId);
  }

  function changeCustomer(customerId: string | null, stepDown = false, levels = 1): Promise<void> {
    const started = cartRef.current;
    if (!started) return Promise.resolve();
    // تغيير الزبون أو التحقق منه يعيد التسعير الكامل؛ «الزبون رفض» يُنزله درجة، و«متابعة البيع» برقم واتساب غير مسجل درجتين.
    const down = stepDown && Boolean(customerId);
    const run = (repricingRun.current += 1);
    const work = (async () => {
      let from = started;
      for (;;) {
        const base: CartDraft = { ...from, pricingStepDown: down, pricingStepLevels: down && levels === 2 ? 2 : undefined };
        const next = await repriceCart(base, customerId, pricingGateway(base));
        const latest = cartRef.current;
        if (repricingRun.current !== run || !latest || latest.cartId !== started.cartId || latest.customerId !== started.customerId) return;
        if (latest === from) {
          await persist(next);
          setMessage(next.status === "NeedsReprice" ? "تعذر إعادة تسعير بعض الأسطر. السلة محفوظة." : "");
          return;
        }
        // عدّل البائع السلة (سعراً يدوياً أو كمية أو صنفاً) أثناء التسعير: يُعاد على السلة الحالية فلا يضيع تعديله.
        from = latest;
      }
    })().finally(() => { if (repricingRun.current === run) repricingRef.current = null; });
    repricingRef.current = work;
    return work;
  }

  const renderMark = useRef("");
  useEffect(() => {
    if (!import.meta.env.DEV) return;
    const phase = cartRestore === "loading" || !cart ? "loading" : cartRestore;
    const event = `render-${phase}`;
    if (renderMark.current !== event) {
      renderMark.current = event;
      recordCartStorageEvent(event);
    }
    publishCartRestoreView({
      effectRunId: restoreRun.current,
      cartRestore,
      cart: cart ? "present" : "null",
      scopeKey: scope.businessId && scope.deviceId && scope.userId ? "present" : "missing",
    });
  }, [cart, cartRestore, scope.businessId, scope.deviceId, scope.userId]);

  applyCounterResultRef.current = (status, recognizedCustomerId, account) => {
    const recognized = recognizedCustomerId && recognizedCustomerId !== "00000000-0000-0000-0000-000000000000" ? recognizedCustomerId : "";
    if (status === "Verified") {
      unknownContinueRef.current = "";
      membershipSettled.current = true;
      setMembershipOpen(false);
      const current = saleCustomerRef.current;
      if (recognized && current && current.customerId !== recognized && memberMismatch(current.customerId)) {
        // «توجيه التحقق»: للزبون عضوية، والحساب الممسوح عضوية زبون آخر: لا تطابق، فينزل التسعير درجة بصمت.
        void refuseRouting(true);
        return;
      }
      if (recognized && current?.customerId !== recognized) {
        void customers.get(recognized).then((customer) => {
          if (!customer) return;
          // في الفاتورة زبون آخر: البائع يؤكّد الاستبدال.
          if (current) setReplaceAsk(customer);
          else chooseCustomer(customer, true);
        });
        return;
      }
      if (current) {
        chooseCustomer(current, true);
        return;
      }
      if (recognized) {
        void customers.get(recognized).then((customer) => { if (customer) chooseCustomer(customer, true); });
      }
      return;
    }
    if (status !== "Unlinked" && status !== "Rejected") return;
    if (status === "Unlinked" && account) {
      membershipSettled.current = true;
      setMembershipOpen(false);
      setLinkError("");
      const current = saleCustomerRef.current;
      if (current && memberMismatch(current.customerId) && memberAddRef.current !== current.customerId) {
        // للزبون عضوية مسجلة والحساب الممسوح غير مربوط بها: لا يُربط، وينزل التسعير درجة بصمت (قرار المالك 15 ديسمبر 2026).
        void refuseRouting(true);
        return;
      }
      if (current) {
        setMemberAdd("");
        // قرار المالك 16 ديسمبر 2026: رقم الزبون مُدخل في البيع، فالحساب الممسوح يُربط به مباشرة دون سؤال البائع،
        // ويظهر «نجح التحقق» بجانب رقمه والبيع مستمر (عضوية جديدة أو حساب إضافي له).
        void linkAccount(current.customerId, true).then((linked) => {
          if (linked) chooseCustomer(current, true);
          else setUnlinkedAccount(account);
        });
        return;
      }
      setUnlinkedAccount(account);
      return;
    }
    membershipHadCustomer.current = Boolean(saleCustomerRef.current);
    membershipSettled.current = true;
    setMembershipOpen(false);
    failMembershipScan();
  };

  // «القيم الأولية للنقطة الحالية»: شاشة الزبون تعمل فقط إذا فُعّلت لهذه النقطة. القراءة من قاعدة الفرع المحلية.
  useEffect(() => {
    let stop = false;
    void createDeviceSettingsClient(session).current()
      .then((current) => {
        if (stop) return;
        setDisplayEnabled(settingValue(current.settings, CUSTOMER_DISPLAY_ENABLED));
        setGrowthConfig(readGrowthConfig(current.settings));
        const config = readReceiptConfig(current.settings);
        setPrinterConfig(config);
        // يجهّز برنامج الفرع قائمة الطابعات مسبقاً، فلا يتأخر أول فتح للدرج أو أول وصل.
        if (config.enabled) void listLocalPrinters(session);
      })
      .catch(() => { if (!stop) { setDisplayEnabled(false); setPrinterConfig(NO_PRINTER); } });
    return () => { stop = true; };
  }, [session]);

  // عند فتح شاشة البيع: إن كانت شاشة الزبون مفعّلة لهذه النقطة وغير مفتوحة، تُفتح تلقائيًا
  // على الشاشة الثانية بكامل حجمها. إن منع المتصفح النافذة تُفتح عند أول لمسة على شاشة البيع.
  const displayAutoOpened = useRef(false);
  useEffect(() => {
    if (!displayEnabled || displayAutoOpened.current) return undefined;
    let stop = false;
    let armed: (() => void) | null = null;
    void isCustomerDisplayOpen().then(async (open) => {
      if (stop || displayAutoOpened.current) return;
      displayAutoOpened.current = true;
      if (open) return;
      if (await openCustomerDisplay()) return;
      if (stop) return;
      armed = () => {
        if (armed) window.removeEventListener("pointerdown", armed, true);
        armed = null;
        void openCustomerDisplay();
      };
      window.addEventListener("pointerdown", armed, true);
    });
    return () => {
      stop = true;
      if (armed) window.removeEventListener("pointerdown", armed, true);
    };
  }, [displayEnabled]);

  // العروض: المحفوظ على الجهاز فوراً (تعمل دون اتصال)، ومن الخادم عند الفتح وكل 5 دقائق.
  useEffect(() => {
    let stop = false;
    void savedOffers(session).then((saved) => {
      if (stop || offersRef.current !== NO_OFFERS || saved.offers.length === 0) return;
      offersRef.current = saved;
      setOffers(saved);
    });
    inBackground(() => void reloadOffers());
    const timer = window.setInterval(() => inBackground(() => void reloadOffers()), 5 * 60_000);
    return () => { stop = true; window.clearInterval(timer); };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [session]);
  // عرض بدأ أو تغيّر والسلة مفتوحة: يُحسب من جديد، إلا أثناء الدفع فلا يتغيّر المجموع أمام الزبون.
  const pricingFrozen = paying || creditOpen || checkoutPending;
  useEffect(() => {
    if (!pricingFrozen) setCart((current) => current && withOffers(current));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [offers, pricingFrozen]);

  // Customer display on the second screen: same computer, BroadcastChannel, customer-facing fields only.
  const displayState = useMemo(() => buildDisplayState({
    business: session.businessName,
    branch: session.branchName,
    cart,
    customerName: cart?.customerId ? saleCustomer?.name ?? null : null,
    paying,
    payMethod,
    tendered,
    cashPart,
    creditOpen,
    deferred: creditDeferred,
    receipt,
    receiptAt,
    memberQr: shownCounterQr,
    whatsApp: whatsAppOn,
    invoiceQr,
  }), [session.businessName, session.branchName, cart, saleCustomer, paying, payMethod, tendered, cashPart, creditOpen, creditDeferred, receipt, receiptAt, shownCounterQr, invoiceQr]);
  const displayStateRef = useRef<CustomerDisplayState>(displayState);
  const displayChannelRef = useRef<BroadcastChannel | null>(null);
  useEffect(() => {
    if (typeof BroadcastChannel !== "function") return undefined;
    const channel = new BroadcastChannel(customerDisplayChannel);
    displayChannelRef.current = channel;
    channel.onmessage = (event: MessageEvent<{ type?: string }>) => {
      if (event.data?.type === "hello") {
        channel.postMessage({ type: "state", state: displayStateRef.current });
        channel.postMessage({ type: "wifi", ...wifiQrRef.current });
        channel.postMessage({ type: "member", ...memberCodeRef.current });
      }
    };
    return () => {
      channel.postMessage({ type: "state", state: { phase: "idle", business: session.businessName, branch: session.branchName, memberQr: "" } });
      channel.postMessage({ type: "member", qr: "", verified: false, card: "", link: false });
      channel.close();
      displayChannelRef.current = null;
    };
  }, [session.businessName, session.branchName]);
  useEffect(() => {
    memberCodeRef.current = { qr: shownCounterQr, verified: membershipMark === "ok", card: shownCardQr, link: Boolean(linkOffer), whatsApp: whatsAppOn };
    displayChannelRef.current?.postMessage({ type: "member", ...memberCodeRef.current });
  }, [shownCounterQr, membershipMark, shownCardQr, linkOffer, whatsAppOn]);
  useEffect(() => {
    let stop = false;
    void loadCustomerWifi(session).then((loaded) => { if (!stop) setWifi(loaded); }).catch(() => undefined);
    return () => { stop = true; };
  }, [session]);
  useEffect(() => {
    let stop = false;
    void customerWifiQr(wifi).then((qr) => {
      if (stop) return;
      wifiQrRef.current = { qr, ssid: qr ? wifi?.ssid ?? "" : "" };
      displayChannelRef.current?.postMessage({ type: "wifi", ...wifiQrRef.current });
    }).catch(() => undefined);
    return () => { stop = true; };
  }, [wifi]);
  useEffect(() => {
    displayStateRef.current = displayState;
    displayChannelRef.current?.postMessage({ type: "state", state: displayState });
  }, [displayState]);
  useEffect(() => {
    const base = publicHttpsBase(import.meta.env.VITE_PUBLIC_INVOICE_BASE as string | undefined);
    if (!base || !completedShare) {
      setInvoiceQr("");
      return undefined;
    }
    let stop = false;
    void QRCode.toDataURL(`${base}/invoices/${completedShare.saleId}`, { margin: 1, width: 360 }).then((image) => { if (!stop) setInvoiceQr(image); }).catch(() => undefined);
    return () => { stop = true; };
  }, [completedShare]);

  useEffect(() => {
    let stop = false;
    let shownDay = "";
    let shownAt = 0;
    let loadingQr = false;
    const loadCounterQr = () => {
      if (loadingQr) return;
      loadingQr = true;
      void fetch("/api/pos/membership-counter", { headers: deviceHeaders(session), credentials: "same-origin" }).finally(() => { loadingQr = false; }).then(async (response) => {
        const body = await response.json().catch(() => ({})) as { token?: string; phoneUrl?: string; stamp?: string | null; online?: boolean };
        const page = phoneMembershipUrl(body.phoneUrl);
        // online: ردّ الموقع الآن. الختم قد يحسبه جهاز الفرع بنفسه والإنترنت متقطع (البرنامج القديم بلا online).
        if (!stop) setCardOnline(response.ok && (body.online ?? Boolean(body.stamp)));
        if (!response.ok || stop || !body.token || !page) return;
        shownDay = hebronToday();
        shownAt = Date.now();
        // قرار المالك 19 ديسمبر 2026: العضوية بالبطاقة فقط. الرمز الوحيد هو رمز البطاقة، ومعه ختم يتجدد كل دقيقة
        // يصدره الموقع، فلا ينفع رابط محفوظ أو صورة قديمة للرمز من خارج المحل.
        const key = `${body.token}:${body.stamp ?? ""}`;
        if (key === counterTokenRef.current) return;
        counterTokenRef.current = key;
        const link = stampedCardUrl(walletCardUrl(page), body.stamp);
        const image = await QRCode.toDataURL(link, { margin: 0, width: 220 });
        const cardImage = await QRCode.toDataURL(link, { margin: 0, width: 440 });
        if (!stop) {
          setCounterQr(image);
          setCardQr(cardImage);
        }
      }).catch(() => { if (!stop) { shownAt = Date.now(); setCardOnline(false); } });
    };
    void routingClient.rules().then((set) => { if (!stop) setStrictVerify(set.continueWithDiscount === false); }).catch(() => undefined);
    void fetch("/api/membership/config").then(async (response) => {
      if (!response.ok || stop) return;
      const body = await response.json() as { requireVerificationForSpecialPrices?: boolean };
      setMembershipRestrict(Boolean(body.requireVerificationForSpecialPrices));
    }).catch(() => undefined);
    loadCounterQr();
    // استطلاع العضوية لا يتراكم: طلب لم يرجع بعد لا يُرسل غيره (خلل 13 ديسمبر 2026: سيرفر متوقف
    // ملأ اتصالات المتصفح فبقي البيع على «جاري التحميل»).
    // فحص الأداء 20 ديسمبر 2026: كان «watch» يُرسل كل ثانية (تحقق من الجهاز + تعديل سطر في القاعدة + نشر للموقع)
    // مع أن محتواه لا يتغير إلا بتغير الفاتورة أو الزبون. الآن يُرسل عند التغيّر، ثم كل 30 ثانية ليبقى رمز النقطة
    // حياً على الموقع (يعدّه الموقع منتهياً بعد دقيقتين). وسؤال النتيجة يبقى كل ثانية ما دامت الشاشة ظاهرة، وكل
    // 5 ثوانٍ إذا كانت مخفية (نافذة مصغّرة أو تبويب آخر).
    let watching = false;
    let reading = false;
    let watchedKey = "";
    let watchedAt = 0;
    let readAt = 0;
    const timer = window.setInterval(() => {
      if (!counterTokenRef.current || shownDay !== hebronToday() || Date.now() - shownAt >= 60_000) loadCounterQr();
      const saleId = cartIdRef.current;
      if (!saleId || counterPausedRef.current) return;
      const now = Date.now();
      const customerId = saleCustomerRef.current?.customerId || null;
      // اسم الزبون يظهر على بطاقته عند مسح رمز الشاشة: لمن لا عضوية له تلقائياً، ولصاحب العضوية بعد «إضافة حساب آخر».
      const card = Boolean(saleCustomerRef.current) && (!memberMismatchRef.current(saleCustomerRef.current!.customerId) || memberAddRef.current === saleCustomerRef.current!.customerId);
      const watchKey = `${counterTokenRef.current}|${saleId}|${customerId ?? ""}|${card ? 1 : 0}`;
      if (!watching && (watchKey !== watchedKey || now - watchedAt >= COUNTER_WATCH_REFRESH_MS)) {
        watching = true;
        void fetch("/api/pos/membership-counter/watch", {
          method: "POST",
          credentials: "same-origin",
          headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
          body: JSON.stringify({ saleContextId: saleId, customerId, card }),
        }).then((response) => {
          if (response.ok) {
            watchedKey = watchKey;
            watchedAt = Date.now();
          }
        }).catch(() => undefined).finally(() => { watching = false; });
      }
      if (reading) return;
      if (document.hidden && now - readAt < COUNTER_HIDDEN_READ_MS) return;
      readAt = now;
      reading = true;
      void fetch("/api/pos/membership-counter/result", { credentials: "same-origin", headers: deviceHeaders(session) }).then(async (response) => {
        if (!response.ok) return;
        const body = await response.json() as { status?: string; customerId?: string; account?: string };
        if (!body.status || body.status === "Waiting") return;
        applyCounterResultRef.current(body.status, body.customerId, body.account);
      }).catch(() => undefined).finally(() => { reading = false; });
    }, 1000);
    return () => {
      stop = true;
      window.clearInterval(timer);
    };
  }, [session, routingClient]);
  const otpLive = cardOnline && Boolean(cart) && membershipMark !== "ok";

  // «توجيه التحقق»: عند إدخال زبون في البيع تُسأل القواعد مرة لكل فاتورة وزبون.
  const routingCustomerId = saleCustomer?.customerId ?? null;
  const routingCartId = cart?.cartId ?? "";
  // التسعير الأدنى قبل المسح لا يعني انتهاء التحقق؛ ينتهي بالتحقق أو بضغط «الزبون رفض».
  const routingSettled = !routingCustomerId || membershipVerifiedFor === routingCustomerId
    || (Boolean(cart?.pricingStepDown) && (routing === null || Boolean(routing.refused)));
  useEffect(() => {
    if (!routingCustomerId || !routingCartId) {
      setRouting(null);
      return;
    }
    const known = routingRef.current;
    if (known && known.customerId === routingCustomerId && known.cartId === routingCartId) return;
    if (routingSettled) return;
    let stop = false;
    setRouting(null);
    void inBackground(() => routingClient.decide(routingCustomerId))
      .then((decision) => {
        if (stop) return;
        setRouting({ cartId: routingCartId, customerId: routingCustomerId, decision, open: decision.action !== "None", skipped: false });
        if (decision.action !== "None") logRouting("Shown", { cartId: routingCartId, customerId: routingCustomerId, decision });
      })
      .catch(() => undefined);
    return () => { stop = true; };
  }, [routingClient, routingCustomerId, routingCartId, routingSettled]);
  useEffect(() => {
    // تم التحقق (أو رفض الزبون): تختفي الشاشة تلقائياً.
    if (routingSettled && routing?.open) setRouting((value) => value && { ...value, open: false });
  }, [routingSettled, routing?.open]);
  // سجل «توجيه التحقق» لتقرير «التدقيق والمراجعة ← التحقق»: كل نتيجة مرة واحدة لكل فاتورة وزبون.
  const routingLogged = useRef(new Set<string>());
  function logRouting(outcome: RoutingOutcome, asked: { cartId: string; customerId: string; decision: RoutingDecision } | null) {
    if (!asked || asked.decision.action === "None") return;
    const key = `${asked.cartId}:${asked.customerId}:${outcome}`;
    if (routingLogged.current.has(key)) return;
    routingLogged.current.add(key);
    inBackground(() => routingClient.record({
      customerId: asked.customerId,
      saleContextId: asked.cartId || null,
      ruleName: asked.decision.ruleName,
      action: asked.decision.action,
      required: asked.decision.required,
      outcome,
    }));
  }
  useEffect(() => {
    // مسح مطابق أثناء طلب التحقق: «تم التحقق» (أو «أُضيفت عضوية» لمن لم تكن له).
    if (!routing || routing.refused || routing.decision.action === "None") return;
    if (membershipVerifiedFor !== routing.customerId || routing.cartId !== routingCartId) return;
    logRouting(routing.decision.action === "Enroll" ? "Enrolled" : "Verified", routing);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [membershipVerifiedFor, routing, routingCartId]);
  // قرار المالك 19 ديسمبر 2026: زبون له بطاقة أُدخل رقمه تظهر للكاشير إشارة «يجب مسح بطاقة الزبون»،
  // ومع «متابعة البيع بالخصم» مفعّلة يتابع البيع بخصمه كاملاً دون مسح (لا تسعير أقل بدرجة ولا «الزبون رفض»).
  const softMember = !membershipRestrict && routing !== null && routing.decision.action === "Verify" && routing.decision.hasMembership === true;
  const memberNeedsScan = routing !== null && !softMember && !routingSettled && !routing.refused && routing.decision.action === "Verify"
    && routing.decision.required && routing.decision.hasMembership === true
    && routing.customerId === routingCustomerId && routing.cartId === routingCartId;
  const routingPending = routing !== null && !routingSettled && !routing.skipped && routing.decision.action !== "None"
    && routing.customerId === routingCustomerId && routing.cartId === routingCartId;
  const routingBlocks = routingPending && routing.decision.required && !softMember;
  // قرار المالك 26 ديسمبر 2026: «إتمام البيع» لا يغيّر الأسعار أبداً. التسعير الأدنى للتحقق الإجباري الذي لم يتم
  // يُطبَّق فور ضغط «متابعة البيع»، فيراه البائع قبل أن يعدّل الأسعار يدوياً، لا عند F9.
  const continuedUnverified = routingBlocks && !routing.open;
  useEffect(() => {
    // قرار المالك 15 ديسمبر 2026: زبون له عضوية أُدخل رقمه يدوياً لا يأخذ خصمه إلا بعد مسح يثبت أنه صاحب العضوية.
    // حتى ذلك يُسعَّر بصمت درجة أدنى، ويعود سعره عند التحقق (اختيار الزبون متحققاً يعيد التسعير الكامل).
    if ((!memberNeedsScan && !continuedUnverified) || pricingFrozen || !routing || cart?.customerId !== routing.customerId || cart?.pricingStepDown) return;
    void changeCustomer(routing.customerId, true);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [memberNeedsScan, continuedUnverified, pricingFrozen, cart?.customerId, cart?.pricingStepDown]);

  // «ربط الحساب» يعمل لزبون مُدخل عُرف أنه بلا عضوية ولم يُربط في هذا البيع.
  // قبل أول صنف لا فاتورة ولا قرار توجيه، فتُسأل حالة العضوية وحدها حتى يعمل الزر فور إدخال الزبون.
  useEffect(() => {
    if (!routingCustomerId) { setEarlyMember(null); return; }
    if (routingCartId || earlyMember?.customerId === routingCustomerId) return;
    let stop = false;
    void inBackground(() => routingClient.decide(routingCustomerId))
      .then((decision) => { if (!stop) setEarlyMember({ customerId: routingCustomerId, hasMembership: decision.hasMembership ?? null }); })
      .catch(() => undefined);
    return () => { stop = true; };
  }, [routingClient, routingCustomerId, routingCartId, earlyMember?.customerId]);
  const knownUnlinked = (routing?.customerId === saleCustomer?.customerId && routing?.decision.hasMembership === false)
    || (earlyMember?.customerId === saleCustomer?.customerId && earlyMember?.hasMembership === false);
  const linkable = Boolean(saleCustomer) && knownUnlinked && membershipVerifiedFor !== saleCustomer?.customerId;
  useEffect(() => {
    if (linkOffer && (!linkable || saleCustomer?.customerId !== linkOffer)) {
      setLinkOffer("");
      setLinkDialog(false);
    }
  }, [linkOffer, linkable, saleCustomer?.customerId]);

  /** طلب التحقق قائم لزبون له عضوية مسجلة (تحقق، لا إضافة). */
  memberMismatchRef.current = memberMismatch;
  function memberMismatch(customerId: string): boolean {
    const asked = routingRef.current;
    return Boolean(asked && asked.customerId === customerId && asked.decision.action === "Verify" && asked.decision.hasMembership === true);
  }

  async function refuseRouting(mismatch = false) {
    const asked = routingRef.current;
    if (!asked || !cart?.customerId || cart.customerId !== asked.customerId) {
      // التسعير الحالي عادي أصلاً (مثلاً التحقق مطلوب للأسعار الخاصة): لا شيء ينزل.
      setRouting((value) => value && { ...value, open: false, skipped: true });
      return;
    }
    setRouting((value) => value && { ...value, open: false, refused: true });
    logRouting(mismatch ? "Mismatch" : "Refused", asked);
    if (!cart.pricingStepDown) await changeCustomer(asked.customerId, true);
    if (mismatch) setMessage("الحساب الممسوح لا يطابق عضوية هذا الزبون: بقي التسعير أقل درجة دون إبلاغ الزبون.");
  }

  function skipRouting() {
    logRouting("Skipped", routingRef.current);
    setRouting((value) => value && { ...value, open: false, skipped: true });
  }

  async function startPay() {
    // تسعير جارٍ (زبون أُدخل للتو): يُفتح الدفع بعد أن يثبت المجموع.
    while (repricingRef.current) await repricingRef.current;
    if (routingBlocks) {
      // قرار المالك 17 ديسمبر 2026: البائع ضغط «متابعة البيع» ولم يتم المسح، ثم «إتمام البيع»: لا يُمنع البيع
      // ويُعتبر الزبون رافضاً. السعر الأدنى طُبّق عند «متابعة البيع»، فلا يُعاد التسعير هنا (قرار 26 ديسمبر 2026).
      logRouting("Refused", routing);
      setRouting((value) => value && { ...value, open: false, refused: true });
    }
    setPaying(true);
    setReceipt(null);
  }

  // شاشة بحث الزبون مفتوحة لربط بطاقة ممسوحة.
  const linkSearch = customerOpen && Boolean(unlinkedAccount) && pendingLinkRef.current === "existing";

  // شريط العضوية: يحل مكان اسم الزبون في شريط المجموع، ولا يغطي البيع (11 ديسمبر 2026).
  const linkDenied = canLinkAccounts ? undefined : "ليست لديك صلاحية إضافة زبون أو ربط حساب.";
  const memberBar: { tone: "warn" | "ask"; label?: string; text: ReactNode; error?: string; actions: { label: string; run: () => void; primary?: boolean; disabled?: boolean; title?: string }[] } | null =
    replaceAsk ? {
      tone: "ask",
      text: <>تحقق <strong>{replaceAsk.name}</strong> وفي الفاتورة زبون آخر</>,
      actions: [
        { label: "استبدال", primary: true, run: () => { const next = replaceAsk; setReplaceAsk(null); chooseCustomer(next, true); } },
        { label: "إبقاء الحالي", run: () => setReplaceAsk(null) },
      ],
    } : unlinkedAccount && !registerOpen && saleCustomer ? {
      // الزبون أُدخل بعد مسح البطاقة (أو تعذر ربطه تلقائياً): زر واحد يربط به، دون فتح شاشة البحث.
      tone: "ask",
      label: unlinkedAccount,
      text: <>{whatsAppUnknown ? "ربط رقم الواتساب بـ " : "ربط البطاقة بـ "}<strong>{saleCustomer.name}</strong>؟</>,
      error: linkError,
      actions: [
        { label: "ربط", primary: true, disabled: linkBusy, run: () => void linkToCustomer(saleCustomer, true) },
        { label: "زبون آخر", disabled: !canLinkAccounts || linkBusy, title: linkDenied, run: openLinkSearch },
        ...(whatsAppUnknown ? [{ label: "متابعة البيع", disabled: linkBusy, title: "يكمل البيع لهذا الزبون دون ربط الرقم، بتسعير أقل بدرجتين.", run: () => void continueUnknownWhatsApp() }] : []),
        { label: "إلغاء", run: endAccountLink },
      ],
    } : unlinkedAccount && !registerOpen ? {
      tone: "warn",
      label: whatsAppUnknown ? "رقم واتساب غير مسجل" : "بطاقة غير مربوطة",
      text: <strong dir="ltr">{unlinkedAccount}</strong>,
      error: linkError,
      actions: [
        { label: whatsAppUnknown ? "ربط بزبون موجود" : "ربط بزبون", primary: true, disabled: !canLinkAccounts || linkBusy, title: linkDenied, run: openLinkSearch },
        { label: whatsAppUnknown ? "تسجيل زبون جديد" : "زبون جديد", disabled: !canLinkAccounts || linkBusy, title: linkDenied, run: () => { pendingLinkRef.current = "new"; setEditCustomerId(undefined); setRegisterOpen(true); } },
        ...(whatsAppUnknown ? [{ label: "متابعة البيع", disabled: linkBusy, title: "يكمل البيع دون ربط الرقم. الزبون الذي يُدخل بعدها يُسعَّر أقل بدرجتين.", run: () => void continueUnknownWhatsApp() }] : []),
        { label: "إلغاء", run: endAccountLink },
      ],
    } : routingPending && !routing.open ? {
      tone: "warn",
      label: softMember && !whatsAppOn ? "له بطاقة" : softMember ? "تحقق" : routing.decision.required ? "تحقق إجباري" : "تحقق اختياري",
      text: <>{whatsAppOn ? "يجب التحقق من هذا الزبون بالواتساب" : softMember ? "يجب مسح بطاقة هذا الزبون" : routing.decision.action === "Enroll" ? "يجب إضافة عضوية لهذا الزبون" : "يجب التحقق من عضوية هذا الزبون"}</>,
      actions: [
        { label: "إظهار", primary: true, run: () => setRouting((value) => value && { ...value, open: true }) },
        softMember
          ? { label: "متابعة بالخصم", run: skipRouting }
          : routing.decision.required
          ? { label: "الزبون رفض", run: () => void refuseRouting() }
          : { label: "تخطي", run: skipRouting },
      ],
    } : null;

  if (cartRestore === "loading" || !cart) return <section className="card"><Waiting label="جاري استعادة السلة…" /></section>;
  const totals = cartTotals(cart);
  const lineOffer = (lineId: string) => (cart.offers ?? []).some((offer) => offer.lineIds.includes(lineId));
  const orderedResults = searchSort ? sortSearchResults(results, searchSort.column, searchSort.direction, (item) => item.resolvedPrice ?? null) : results;
  const shownResults = orderedResults.slice(0, visibleResults);
  const orderedCustomers = customerSort ? sortCustomers(customerResults, customerSort.column, customerSort.direction) : customerResults;

  function onWorkspacePointerDown(event: PointerEvent) {
    gesture.current = { x: event.clientX, y: event.clientY, moved: false, scrolled: false, cancelled: false };
  }

  function onWorkspacePointerMove(event: PointerEvent) {
    if (Math.abs(event.clientX - gesture.current.x) > 10 || Math.abs(event.clientY - gesture.current.y) > 10) {
      gesture.current.moved = true;
    }
  }

  function onWorkspacePointerCancel() {
    gesture.current.cancelled = true;
    gesture.current.moved = true;
  }

  function onCartScroll() {
    gesture.current.scrolled = true;
  }

  function onWorkspacePointerUp(event: PointerEvent) {
    if (event.pointerType === "touch" || event.pointerType === "pen") return;
    const pan = gesture.current.moved || gesture.current.scrolled || gesture.current.cancelled;
    if (pan || surfaceOpen) return;
    const target = event.target;
    if (!(target instanceof Element)) return;
    if (target.closest("button, input, textarea, select, a, [role='button'], [contenteditable='true'], [data-pos-interactive='true']")) return;
    requestAnimationFrame(() => focusEntry());
  }

  function pressPad(token: string) {
    const entryInput = entryRef.current;
    const active = document.activeElement;
    const target = active instanceof HTMLInputElement ? active : entryInput;
    if (!target) return;
    if (target === entryInput) {
      if (token === "Enter") { void submitEntry(); return; }
      if (token === "BS" || token === "Del" || /^[0-9]$/.test(token)) entryCaretPin.current = true;
      if (token === "BS") { setEntry((value) => value.slice(0, -1)); return; }
      if (token === "Del") { setEntry(""); return; }
      if (/^[0-9]$/.test(token)) { setEntry((value) => `${value}${token}`); return; }
      return;
    }
    const key = token === "BS" ? "Backspace" : token === "Del" ? "Delete" : token;
    if (target.readOnly || token === "Enter" || token === "BS" || token === "Del") {
      target.dispatchEvent(new KeyboardEvent("keydown", { key, bubbles: true, cancelable: true }));
      return;
    }
    const start = target.selectionStart ?? target.value.length;
    const end = target.selectionEnd ?? start;
    const next = `${target.value.slice(0, start)}${token}${target.value.slice(end)}`;
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")?.set?.call(target, next);
    target.dispatchEvent(new Event("input", { bubbles: true }));
  }

  const priceTier = [...new Set(cart.lines.flatMap((line) => line.lineType === "Fixed" ? [line.priceTypeCode] : []))].join("، ");

  const entryInput = (
    <input
      id="pos-fast-entry"
      ref={entryRef}
      dir="ltr"
      autoComplete="off"
      aria-autocomplete="none"
      aria-label="رقم الصنف"
      aria-describedby="pos-fast-help"
      inputMode={phone ? (phoneKeypad ? "decimal" : "none") : undefined}
      value={entry}
      onChange={(event) => setEntry(event.target.value)}
      placeholder="أدخل رقم الصنف أو امسح الباركود..."
    />
  );

  function togglePhoneKeypad() {
    const next = !phoneKeypad;
    setPhoneKeypad(next);
    writePhoneChoice(PHONE_KEYPAD_KEY, next);
    const field = entryRef.current;
    if (!field) return;
    // يتغيّر نوع لوحة المفاتيح فقط عند إعادة التركيز: نُفقد التركيز ثم نعيده بعد تطبيق القيمة الجديدة.
    field.inputMode = next ? "decimal" : "none";
    field.blur();
    requestAnimationFrame(() => {
      field.focus({ preventScroll: true });
      placeEntryCaret(field);
    });
  }

  function togglePhoneQuickItems() {
    const next = !phoneQuickItems;
    setPhoneQuickItems(next);
    writePhoneChoice(PHONE_QUICK_ITEMS_KEY, next);
  }

  // الوضع «ذكي» (المالك 20 ديسمبر 2026): أول صفين فقط من الإجراءات السريعة ظاهران، و«المزيد» يفتح الباقي فوق مؤشر النمو
  // ثم يُطوى وحده بعد اختيار أي إجراء أو النقر خارجه، فيبقى مؤشر النمو وأهداف البائع ولوحة الأرقام ظاهرة بلا قص.
  // على التابلت باللمس لا يوجد تصغير، لكن ترتيب «ذكي» (الأعمدة والإجراءات القابلة للسحب) يعمل أيضاً.
  const smartFit = smartLayout;
  /**
   * الأزرار الثمانية المختارة (SMART_QUICK_TOP) في الأعلى على الكمبيوتر والتابلت في كل الأوضاع (المالك 20 ديسمبر 2026).
   * في الوضع «ذكي» وحده تظهر هي فقط (data-top) والباقي بـ«المزيد». الموبايل بترتيبه كما هو.
   */
  const quickSlot = (label: string) => {
    if (phone) return {};
    const index = SMART_QUICK_TOP.indexOf(label);
    return { "data-top": smartFit && index >= 0 ? "1" : undefined, style: { order: index >= 0 ? index : SMART_QUICK_TOP.length } };
  };

  // التحديث التلقائي ينتقل إلى النسخة الجديدة من هنا فقط حين لا فاتورة ولا زبون ولا نافذة مفتوحة.
  const idleForUpdate = cart !== null && cart.lines.length === 0 && !cart.customerId && !entry.trim() && !checkoutPending
    && !surfaceOpen && !creditOpen && !registerOpen && !membershipOpen && !collectOpen && !purchasesOpen && !printSheet
    && !debtCustomer && !shortcutOverlayOpen;

  return (
    <section className="card pos-screen pos-workspace" data-idle-screen={idleForUpdate ? "pos" : undefined} onPointerDown={onWorkspacePointerDown} onPointerMove={onWorkspacePointerMove} onPointerUp={onWorkspacePointerUp} onPointerCancel={onWorkspacePointerCancel}>
      <SaleAttendanceNotice session={session} userId={user.userId} selling={cart.lines.length > 0} />
      <div className="pos-desktop-shell pos-sale-shell">
      <div className="pos-main-workspace">
      <div className="pos-top">
      {creditOpen || collectOpen || salesOpen || drawerOpen || purchasesOpen || registerOpen || inventoryOpen ? null : <ScreenHeader title={heldOpen ? "استرجاع المسودات المحفوظة" : "نقطة البيع"} badge={heldOpen ? undefined : <span className="topbar-station" title={`النقطة: ${session.stationName || "—"}`}><Store aria-hidden="true" />{session.stationName || "—"}</span>} onBack={heldOpen ? () => { setHeldOpen(false); setHeldGuard(null); } : onBack} />}
      <div className="pos-toolbar">
        <form className="pos-fast" onSubmit={(event) => { event.preventDefault(); void submitEntry(); }}>
          <label htmlFor="pos-fast-entry">رقم الصنف</label>
          {phone ? (
            <span className="pos-fast-field">
              {entryInput}
              <button
                type="button"
                className={`pos-fast-keypad${phoneKeypad ? " is-on" : ""}`}
                aria-pressed={phoneKeypad}
                aria-label={phoneKeypad ? "إخفاء لوحة الأرقام" : "إظهار لوحة الأرقام"}
                title={phoneKeypad ? "إخفاء لوحة الأرقام" : "إظهار لوحة الأرقام"}
                onMouseDown={(event) => event.preventDefault()}
                onClick={togglePhoneKeypad}
              >{phoneKeypad ? <KeyboardOff aria-hidden="true" /> : <Keyboard aria-hidden="true" />}</button>
              {/* الكاميرا: ما يُقرأ رقم صنف دائماً (# يمنع اعتبار 1..300 قيمة ميزان)، وبطاقة العضوية تبقى كما هي. */}
              <ScanButton className="pos-fast-scan" onScan={(code) => void submitEntry(!walletCardNumber(code) && /^\d+(?:\.\d+)?$/.test(code) && Number(code) <= 300 ? `#${code}` : code)} />
            </span>
          ) : entryInput}
          <button className="nav-button" type="submit"><CirclePlus className="pos-pro-icon" aria-hidden="true" />إضافة</button>
        </form>
        <button className="nav-button pos-item-search" type="button" aria-keyshortcuts={phone ? undefined : "F2"} onClick={() => setSearchOpen((open) => !open)}><Search className="pos-pro-icon" aria-hidden="true" />بحث عن صنف{phone ? null : <kbd className="pos-key-hint pos-key-hint-big" aria-hidden="true">F2</kbd>}</button>
        <p className="pos-meta">{!cart.customerId ? "الزبون: زبون عادي · " : customerIdentity ? `الزبون: ${customerIdentity} · ` : null}{session.follower
          ? centre.online ? <span className="status-ok">متصل بالمركز</span> : null
          : <span className={connected ? "status-ok" : "status-error"}>{connected ? "متصل بخادم الفرع" : "خادم الفرع غير متاح. السلة محفوظة."}</span>}</p>
      </div>
      <p id="pos-fast-help" className="pos-help">من 1 إلى 300 تُحسب قيمة ميزان. لإضافة صنف برقمه استخدم # مثل #224.</p>
      </div>
      {cart.status === "NeedsReprice" ? <p className="status-error">السلة تحتاج إعادة تسعير.</p> : null}
      <div className="pos-info pos-pro" aria-label="بيانات الزبون والتسعير">
        <div className="pos-original-total"><span><Coins className="pos-pro-icon" aria-hidden="true" />المجموع قبل الخصم</span><strong>{formatPosMoney(originalCartTotal(cart))}</strong></div>
        <div className="pos-customer-cell"><button type="button" className="pos-customer-number" aria-keyshortcuts={phone ? undefined : "F3"} onClick={openCustomerSearch}><span><UserRound className="pos-pro-icon" aria-hidden="true" />رقم الزبون</span><strong title={saleCustomer?.customerNumber ?? ""}>{membershipMark === "ok" ? <i className="pos-member-mark is-ok" aria-label="تم التحقق">✓</i> : null}{membershipMark === "bad" ? <i className="pos-member-mark is-bad" aria-label="فشل التحقق">✕</i> : null}{cart.pricingStepDown && cart.customerId ? <i className="pos-member-mark is-down" aria-label="رفض التحقق: تسعير أدنى" title={stepDownLevels(cart) === 2 ? "رقم واتساب غير مسجل: تسعير أدنى بدرجتين" : "رفض التحقق: تسعير أدنى بدرجة"}>↓</i> : null}{saleCustomer ? (saleCustomer.customerNumber ?? "—") : "—"}{membershipMark === "ok" && saleCustomer ? <small className="pos-member-ok-text">نجح التحقق</small> : null}</strong>{phone ? null : <kbd className="pos-key-hint pos-key-hint-f3" aria-hidden="true">F3</kbd>}</button><button type="button" className="pos-customer-history" aria-label="مشتريات الزبون السابقة" title="مشتريات الزبون السابقة في كل الفروع" disabled={!saleCustomer || saleCustomer.customerNumber === "1" || saleCustomer.customerNumber === "*"} onClick={() => setPurchasesOpen(true)}><ShoppingBasket aria-hidden="true" /></button><button type="button" className="pos-customer-clear" aria-label="حذف الزبون" title={phone ? "حذف الزبون" : "حذف الزبون (F4)"} aria-keyshortcuts={phone ? undefined : "F4"} disabled={!saleCustomer && !cart.customerId} onClick={setWalkInCustomer}><UserRoundX aria-hidden="true" />{phone ? null : <kbd className="pos-key-hint pos-key-hint-f4" aria-hidden="true">F4</kbd>}</button></div>
        <div className="pos-name-cell"><button type="button" onClick={openCustomerSearch} title={saleCustomer?.name ?? "زبون عادي"}><span className="pos-name-label">اسم الزبون:</span> <strong>{saleCustomer?.name ?? (cart.customerId ? "—" : "زبون عادي")}</strong></button></div>
        <div><span>نوع الزبون</span><strong>{regularPricing ? "عادي" : saleCustomer ? (saleCustomer.classificationName || "—") : cart.customerId ? "—" : "عادي"}</strong></div>
        <div><span><Tag className="pos-pro-icon" aria-hidden="true" />التسعيرة</span><strong dir="ltr">{regularPricing ? "Price0" : cart.pricingStepDown && cart.customerId ? (priceTier || "—") : saleCustomer?.priceCode || (cart.customerId ? (priceTier || "—") : "Price0")}</strong></div>
        <div><span><Percent className="pos-pro-icon" aria-hidden="true" />الخصم</span><strong>{regularPricing || !saleCustomer ? "0" : cart.pricingStepDown && cart.customerId ? (stepDownLevels(cart) === 2 ? "أقل بدرجتين" : "أقل بدرجة") : saleCustomer.variableValueDiscountPercent}</strong></div>
      </div>
      {routingPending && routing.open && !membershipOpen ? (
        <div className="membership-dialog-backdrop" role="presentation">
          <div className={`membership-dialog routing-dialog${routing.decision.required ? " is-required" : ""}`} role="dialog" aria-modal="true" aria-label="توجيه التحقق">
            <h2>{whatsAppOn ? "يجب التحقق من هذا الزبون بالواتساب" : softMember ? "يجب مسح بطاقة هذا الزبون" : routing.decision.action === "Enroll" ? "يجب إضافة عضوية لهذا الزبون" : "يجب التحقق من عضوية هذا الزبون"}</h2>
            <p className="routing-dialog-rule">{saleCustomer?.name ?? ""}{routing.decision.ruleName ? ` · ${routing.decision.ruleName}` : ""} · {softMember ? "المتابعة بالخصم مسموحة" : routing.decision.required ? "تحقق إجباري" : "تحقق اختياري"}</p>
            {memberAdd && memberAdd === routing.customerId
              ? (shownCardQr ? <img src={shownCardQr} alt={memberQrLabel} width={220} height={220} /> : <p>جاري إظهار الرمز…</p>)
              : (shownCounterQr ? <img src={shownCounterQr} alt={memberQrLabel} width={220} height={220} /> : <p>جاري إظهار الرمز…</p>)}
            <p>{whatsAppOn
              ? "اطلب من الزبون مسح الرمز بكاميرا هاتفه ثم الضغط على إرسال في واتساب. تختفي هذه الشاشة تلقائياً."
              : memberAdd && memberAdd === routing.customerId
              ? "حساب آخر لهذا الزبون (ابنه، زوجته…): يمسح صاحب الهاتف الجديد هذا الرمز ويفعّل بطاقته بالبصمة، فتُربط بهذا الزبون. الرمز يعمل لبطاقة واحدة."
              : routing.decision.action === "Enroll"
              ? "اطلب من الزبون مسح الرمز بهاتفه وتفعيل بطاقته بالبصمة، فتُربط بطاقته بهذا الزبون وتختفي هذه الشاشة تلقائياً."
              : "اطلب من الزبون فتح بطاقته: يمسح الرمز بهاتفه ويبصم، أو تمسح أنت رمز بطاقته، أو تُدخل رقم OTP الظاهر تحته. تختفي هذه الشاشة تلقائياً."}</p>
            <div className="routing-dialog-actions">
              {memberMismatch(routing.customerId) && !whatsAppOn
                ? <button type="button" className="ghost-button" onClick={() => setMemberAdd((value) => value === routing.customerId ? "" : routing.customerId)}>{memberAdd === routing.customerId ? "رجوع للتحقق" : "إضافة حساب آخر"}</button>
                : null}
              {softMember
                ? <button type="button" className="ghost-button" onClick={skipRouting}>متابعة البيع بالخصم</button>
                : routing.decision.required
                ? <button type="button" className="routing-refuse" onClick={() => void refuseRouting()}>الزبون رفض</button>
                : <button type="button" className="ghost-button" onClick={skipRouting}>تخطي</button>}
              {softMember ? null : <button type="button" className="ghost-button" onClick={() => setRouting((value) => value && { ...value, open: false })}>متابعة البيع</button>}
            </div>
          </div>
        </div>
      ) : null}
      {linkDialog && linkOffer && !membershipOpen ? (
        <div className="membership-dialog-backdrop" role="presentation">
          <div className="membership-dialog" role="dialog" aria-modal="true" aria-label="ربط الحساب">
            <h2>ربط حساب الزبون</h2>
            {shownCardQr ? <img src={shownCardQr} alt={whatsAppOn ? memberQrLabel : "رمز ربط العضوية"} width={220} height={220} /> : <p>جاري إظهار رمز الربط…</p>}
            <p>{whatsAppOn ? `الرمز ظاهر الآن على شاشة الزبون. يمسحه ${saleCustomer?.name ?? "الزبون"} بهاتفه ويضغط إرسال في واتساب، فيُربط رقمه به.` : null}</p>
            <p hidden={whatsAppOn}>الرمز ظاهر الآن على شاشة الزبون. يمسحه {saleCustomer?.name ?? "الزبون"} بهاتفه ويفعّل بطاقته بالبصمة، فتُربط برقمه تلقائياً. {membershipRestrict ? "خصمه يُفعَّل فور الربط («متابعة البيع بالخصم» ملغاة في الإعدادات)." : "الربط اختياري والبيع مستمر بخصمه المعتاد."}</p>
            <div>
              <button type="button" onClick={() => { setLinkOffer(""); setLinkDialog(false); }}>إخفاء الرمز</button>
              <button type="button" onClick={() => setLinkDialog(false)}>متابعة البيع</button>
            </div>
          </div>
        </div>
      ) : null}
      {membershipOpen ? (
        <div className="membership-dialog-backdrop" role="presentation">
          <div className="membership-dialog" role="dialog" aria-modal="true" aria-label="رمز التحقق">
            <h2>{whatsAppOn ? "رمز التحقق بالواتساب" : "رمز بطاقة العضوية"}</h2>
            {shownCounterQr ? <img src={shownCounterQr} alt={memberQrLabel} width={220} height={220} /> : <p>جاري إظهار الرمز…</p>}
            <p>{whatsAppOn
              ? "الزبون يمسح الرمز بكاميرا هاتفه ويضغط إرسال في واتساب، فيدخل الفاتورة تلقائياً. الرقم غير المسجل يُربط بزبون أو يُسجَّل به زبون جديد."
              : "الزبون يمسح الرمز بهاتفه ويبصم، فيدخل الفاتورة تلقائياً. أول مرة يفعّل بطاقته بالبصمة. الرمز يتجدد كل دقيقة."}</p>
            <div>
              {/* لاحقاً: طباعة الرمز الثابت على طابعة الوصولات. */}
              <button type="button" disabled title="قريباً">طباعة رمز التحقق</button>
              <button type="button" onClick={() => setMembershipOpen(false)}>إغلاق</button>
            </div>
          </div>
        </div>
      ) : null}
      <div className="pos-summary">
        <div>
          <div className="pos-total-label"><Coins className="pos-pro-icon" aria-hidden="true" />المجموع</div>
          <strong className="pos-total">{totals.total} ₪</strong>
        </div>
        <span><ShoppingBag className="pos-pro-icon" aria-hidden="true" />{totals.lineCount} أصناف</span>
        <span><Box className="pos-pro-icon" aria-hidden="true" />{addDecimals(totals.fixedQuantity, cart.lines.reduce((sum, line) => line.lineType === "VariableValueByWeight" ? addDecimals(sum, line.quantity) : sum, "0"))} وحدات</span>
        {memberBar ? (
          <section className={`pos-member-bar is-${memberBar.tone}`} role="status" aria-live="polite" aria-label="العضوية" onMouseDown={(event) => { if (event.target instanceof Element && event.target.closest("button")) event.preventDefault(); }}>
            <UserRound className="pos-pro-icon pos-member-bar-icon" aria-hidden="true" />
            <p className="pos-member-bar-text" title={unlinkedAccount ?? undefined}>{memberBar.label ? <small>{memberBar.label}</small> : null}<span>{memberBar.text}</span></p>
            {memberBar.error ? <small className="pos-member-bar-error">{memberBar.error}</small> : null}
            <div className="pos-member-bar-actions">
              {memberBar.actions.map((action) => (
                <button key={action.label} type="button" className={action.primary ? "is-primary" : undefined} disabled={action.disabled} title={action.title} onClick={action.run}>{action.label}</button>
              ))}
            </div>
          </section>
        ) : phone ? (
          <>
            <button type="button" className="pos-phone-customer" onClick={openCustomerSearch}><UserRound className="pos-pro-icon" aria-hidden="true" />{saleCustomer?.name ?? "زبون عادي"}</button>
            {saleCustomer && saleCustomer.customerNumber !== "1" && saleCustomer.customerNumber !== "*" ? (
              <button type="button" className="pos-phone-customer-history" aria-label="مشتريات الزبون السابقة" title="مشتريات الزبون السابقة في كل الفروع" onClick={() => setPurchasesOpen(true)}><ShoppingBasket aria-hidden="true" /></button>
            ) : null}
          </>
        ) : <span><UserRound className="pos-pro-icon" aria-hidden="true" />{saleCustomer?.name ?? "زبون عادي"}</span>}
      </div>
      <div className="pos-cart pos-cart-region" role="table" onScroll={onCartScroll}>
        <div className="pos-cart-head-bar">
          <div className="pos-cart-head" role="row">
            <span className="pos-col-item" role="columnheader">الصنف</span>
            <span className="pos-col-type" role="columnheader">النوع</span>
            <span className="pos-col-qty" role="columnheader">الكمية</span>
            <span className="pos-col-base" role="columnheader">السعر الأصلي</span>
            <span className="pos-col-price" role="columnheader">سعر الوحدة</span>
            <span className="pos-col-total" role="columnheader">الإجمالي</span>
            <span className="pos-col-action" role="columnheader">إجراء</span>
          </div>
        </div>
        <div className="pos-cart-rows" ref={cartRegionRef} onScroll={onCartScroll}>
        {cart.lines.length === 0 ? <p className="pos-empty pos-pro">لا توجد أصناف في السلة<small>أدخل رقم الصنف أو امسح الباركود للبدء</small></p> : null}
        {cart.lines.length === 0 ? <ActiveOffersNote offers={runningOffers(offers.offers, offersNow())} /> : null}
        {cart.lines.map((line) => (
          <div key={line.cartLineId} className={`pos-line${cart.failedLineIds.includes(line.cartLineId) ? " failed" : ""}${isReturnLine(line) ? " is-return" : ""}`} role="row">
            {line.lineType === "Fixed" ? (
              <>
                <div className="pos-item-name pos-col-item" role="cell"><strong className="pos-item-title">{line.itemName}</strong><span className="pos-item-number">{line.itemNumber}</span><span className="pos-inline-type">عادي</span>{isReturnLine(line) ? <span className="pos-return-badge">مرتجع</span> : null}{isSpecialPriceLine(line) ? <span className="pos-special-badge" role="status">سعر استثنائي</span> : null}{lineOffer(line.cartLineId) ? <span className="pos-offer-badge">عرض</span> : null}</div>
                <div className="pos-col-type" role="cell">عادي</div>
                <div className="pos-col-qty" role="cell"><QuantityStepper
                  label={line.itemName}
                  quantity={line.quantity}
                  onOpen={() => openQuantity(line.cartLineId, line.quantity)}
                  onStep={(direction, touch) => {
                    const next = stepSaleQuantity(line.quantity, direction, touch);
                    if (isNonZeroInteger(next)) void commitRepriced(updateFixedQuantity(cart, line.cartLineId, next), [line.cartLineId]).then(() => focusEntry());
                  }}
                /></div>
                <div className="pos-col-base" role="cell"><ReadonlyPriceBox value={line.originalUnitPrice == null ? "—" : formatPosMoney(line.originalUnitPrice)} /></div>
                <div className="pos-col-price" role="cell"><PriceBox value={formatPosMoney(line.unitPrice)} manual={line.priceOverrideMode !== "None"} onClick={() => openPrice(line.cartLineId, "unit", formatPosMoney(line.unitPrice))} /></div>
                <div className="pos-col-total" role="cell"><PriceBox value={formatPosMoney(line.lineTotal)} manual={line.priceOverrideMode !== "None"} onClick={() => openPrice(line.cartLineId, "total", formatPosMoney(line.lineTotal))} /></div>
              </>
            ) : (
              <>
                <div className="pos-item-name pos-col-item" role="cell">
                  <strong className="pos-item-title">{line.referenceItemName}</strong>
                  <span className="pos-item-number">{line.referenceItemNumber}</span>
                  <span className="pos-inline-type">وزن</span>
                  {isReturnLine(line) ? <span className="pos-return-badge">مرتجع</span> : null}
                  {lineOffer(line.cartLineId) ? <span className="pos-offer-badge">عرض</span> : null}
                  <p className="pos-weight">{roundDecimal(line.weightGrams, 2)} غ للوحدة</p>
                  {line.quantity !== "1" ? <p className="pos-weight">إجمالي الوزن: {roundDecimal(multiplyDecimals(line.weightGrams, line.quantity), 2)} غ</p> : null}
                </div>
                <div className="pos-col-type" role="cell">وزن</div>
                <div className="pos-col-qty" role="cell"><QuantityStepper
                  label={line.referenceItemName}
                  quantity={line.quantity}
                  onOpen={() => openQuantity(line.cartLineId, line.quantity)}
                  onStep={(direction, touch) => {
                    const next = stepSaleQuantity(line.quantity, direction, touch);
                    if (isNonZeroInteger(next)) void persist(updateVariableQuantity(cart, line.cartLineId, next)).then(() => focusEntry());
                  }}
                /></div>
                <div className="pos-col-base" role="cell" title="قيمة التوزين الأصلية"><ReadonlyPriceBox value={line.enteredScaleValue == null ? "—" : formatPosMoney(line.enteredScaleValue)} /></div>
                <div className="pos-col-price" role="cell"><PriceBox value={formatPosMoney(line.unitPrice)} manual={line.priceOverrideMode !== "None"} onClick={() => openPrice(line.cartLineId, "unit", formatPosMoney(line.unitPrice))} /></div>
                <div className="pos-col-total" role="cell"><PriceBox value={formatPosMoney(line.lineTotal)} manual={line.priceOverrideMode !== "None"} onClick={() => openPrice(line.cartLineId, "total", formatPosMoney(line.lineTotal))} /></div>
              </>
            )}
            <div className="pos-col-action" role="cell"><button type="button" onMouseDown={(event) => event.preventDefault()} onClick={() => void persist(removeLine(cart, line.cartLineId)).then(() => { focusEntry(); window.setTimeout(() => focusEntry(), 0); })}>حذف</button></div>
          </div>
        ))}
        <OfferRows applied={cart.offers ?? []} hint={offerHint(cart, offers.offers, offersNow())} onAdd={(itemNumber, quantity) => void addOfferItem(itemNumber, quantity)} />
        </div>
      </div>
      {receipt ? (
        <div className="status-ok pos-sale-done" role="status">
          <span className="pos-sale-done-title">تمت عملية البيع بنجاح · فاتورة {receipt.saleNumber}</span>
          <span className="pos-sale-done-figure"><small>المجموع</small><b>{formatPosMoney(receipt.total)} ₪</b></span>
          <span className="pos-sale-done-figure"><small>المدفوع</small><b>{formatPosMoney(receipt.payments.reduce((sum, payment) => addDecimals(sum, payment.tenderedAmount ?? payment.amount), "0"))} ₪</b></span>
          <span className="pos-sale-done-figure is-change"><small>الباقي</small><b>{formatPosMoney(receipt.payments.reduce((sum, payment) => Number(payment.changeAmount) > 0 ? addDecimals(sum, payment.changeAmount) : sum, "0"))} ₪</b></span>
        </div>
      ) : null}
      {message && !searchOpen ? <p className="status-error">{message}</p> : null}
      {showQuickItems ? <QuickItemsStrip session={session} onPick={(itemNumber) => void submitEntry(itemNumber)} /> : null}
      <div className="actions pos-action-bar" onMouseDown={(event) => { if (event.target instanceof Element && event.target.closest("button")) event.preventDefault(); }}>
        <button className="nav-button" type="button" onClick={() => void refreshPricesAndCosts()}><RefreshCw className="pos-pro-icon" aria-hidden="true" />تحديث الأسعار والتكاليف</button>
        {confirmClear ? (
          <button className="danger-button" type="button" aria-keyshortcuts="F8" onClick={() => { setConfirmClear(false); void persist(clearCart(cart)); }}>تأكيد مسح السلة<kbd className="pos-key-hint" aria-hidden="true">F8</kbd></button>
        ) : (
          <button className="nav-button" type="button" aria-keyshortcuts="F8" onClick={() => setConfirmClear(true)}><Trash2 className="pos-pro-icon" aria-hidden="true" />مسح السلة<kbd className="pos-key-hint" aria-hidden="true">F8</kbd></button>
        )}
        {phone ? (
          <button className="nav-button pos-phone-actions" type="button" aria-expanded={phoneActions} onClick={() => setPhoneActions((open) => !open)}><LayoutGrid className="pos-pro-icon" aria-hidden="true" />إجراءات</button>
        ) : null}
        <button className="primary-button pos-commit" type="button" disabled={cart.lines.length === 0 || checkoutPending} aria-keyshortcuts="F9" onClick={() => void startPay()}><ShoppingCart className="pos-pro-icon" aria-hidden="true" />إتمام البيع<kbd className="pos-key-hint pos-key-hint-f9" aria-hidden="true">F9</kbd></button>
      </div>
      </div>
      {phone && phoneActions ? <div className="pos-phone-sheet-backdrop" role="presentation" onClick={() => setPhoneActions(false)} /> : null}
      <aside
        className={`pos-sidebar pos-pro${phone && phoneActions ? " is-phone-open" : ""}`}
        aria-label="الشريط الجانبي"
        onMouseDown={(event) => { if (event.target instanceof Element && event.target.closest("button")) event.preventDefault(); }}
        onClick={(event) => {
          if (!(event.target instanceof Element) || !event.target.closest(".pos-quick-grid button")) return;
          if (phone) setPhoneActions(false);
          setQuickMore(false);
        }}
      >
        <section
          ref={quickCardRef}
          className={`pos-side-card${smartFit ? " pos-quick-card is-compact" : ""}${smartFit && quickMore ? " is-expanded" : ""}`}
          style={smartFit && quickMore && quickCardHeight ? { height: quickCardHeight } : undefined}
        >
          {phone && phoneActions ? (
            <button type="button" className="pos-phone-sheet-fold" onClick={() => setPhoneActions(false)}><ChevronDown aria-hidden="true" />طيّ القائمة</button>
          ) : null}
          <h3>
            إجراءات سريعة
            {smartFit ? (
              <button
                type="button"
                className="pos-quick-more"
                aria-expanded={quickMore}
                onClick={() => {
                  if (!quickMore) setQuickCardHeight(quickCardRef.current?.offsetHeight ?? 0);
                  setQuickMore(!quickMore);
                }}
              >{quickMore ? <><ChevronUp aria-hidden="true" />إخفاء</> : <><ChevronDown aria-hidden="true" />المزيد</>}</button>
            ) : null}
          </h3>
          <div className="pos-quick-grid">
            <button {...quickSlot("التحقق")} type="button" title="التحقق" onClick={() => setMembershipOpen(true)}><QrCode aria-hidden="true" /><span>التحقق</span></button>
            <button
              {...quickSlot("ربط الحساب")}
              hidden={!whatsAppOn && !smartMembership.enabled}
              type="button"
              className={linkable ? `pos-link-offer${linkOffer ? " is-on" : ""}` : undefined}
              disabled={!linkable}
              title={linkable ? "إظهار رمز ربط العضوية على شاشة الزبون (اختياري)" : "يعمل عند إدخال رقم زبون ليس له عضوية مربوطة."}
              onClick={() => {
                if (!saleCustomer) return;
                if (linkOffer === saleCustomer.customerId && !linkDialog) { setLinkOffer(""); return; }
                setLinkOffer(saleCustomer.customerId);
                setLinkDialog(true);
              }}
            ><Link2 aria-hidden="true" /><span>ربط الحساب</span></button>
            <button {...quickSlot("إدخال OTP")} type="button" className={smartMembership.enabled && !whatsAppOn && otpLive ? "pos-otp-live" : undefined} title="رمز من 6 خانات يظهر في تطبيق VELLPOS على هاتف زبون بلا إنترنت" onClick={() => { setOtpError(""); setOtpOpen(true); }}><KeyRound aria-hidden="true" /><span>إدخال OTP</span></button>
            <button {...quickSlot("إنترنت")} type="button" disabled={!wifi?.canManage} title={wifi?.canManage ? "الإنترنت للزبائن" : "للمدير والمشرف فقط."} onClick={() => setWifiOpen(true)}><Wifi aria-hidden="true" /><span>إنترنت</span></button>
            <button {...quickSlot("حفظ")} type="button" title="حفظ الطلب الحالي" onClick={() => void saveHeldInvoice()}><Save aria-hidden="true" /><span>حفظ</span></button>
            <button {...quickSlot("طباعة ومشاركة")} type="button" title="طباعة ومشاركة" onClick={openInvoicePreview}><Printer aria-hidden="true" /><span>طباعة ومشاركة</span></button>
            <button {...quickSlot("المحفوظات")} type="button" title="المحفوظات" data-screen="pos.held" onClick={() => setHeldOpen(true)}><Archive aria-hidden="true" /><span>المحفوظات</span></button>
            {QUICK_ACTIONS.map(({ label, icon: Icon, title }) => {
              const creditAction = label === "تأجيل الدفع";
              const salesAction = label === "المبيعات";
              const drawerAction = label === "الجرار";
              const receiptAction = label === "إيصال";
              const displayAction = label === "شاشة";
              const creditAllowed = creditEnabled && (user.permissions.includes("Credit.Create") || user.permissions.includes("System.Administer"));
              const collectionAllowed = collectionEnabled && (user.permissions.includes("Credit.Collect") || user.permissions.includes("System.Administer"));
              return (
                <span key={label} style={{ display: "contents" }}>
                  <button {...quickSlot(label)} type="button" data-screen={salesAction ? "pos.sales" : drawerAction ? "pos.drawer" : undefined} disabled={receiptAction ? false : displayAction ? !displayEnabled : drawerAction || salesAction ? false : !creditAction || !creditAllowed} title={receiptAction
                    ? lastReceipt && cart.lines.length === 0 ? "طباعة وصل آخر بيعة" : "طباعة وصل البيعة الحالية"
                    : displayAction && !displayEnabled ? "شاشة الزبون غير مفعّلة لهذه النقطة. فعّلها من الإعدادات، القيم الأولية للنقطة الحالية." : title} onClick={() => {
                    if (receiptAction) { void printReceiptButton(); return; }
                    if (drawerAction) {
                      // زر «الجرار» يعرض البطاقات أولاً؛ الدرج يُفتح فقط عند اختيار «عد الجرار».
                      setDrawerMenu(true);
                      return;
                    }
                    if (displayAction) {
                      void openCustomerDisplay().then((opened) => { if (!opened) setMessage("اسمح للمتصفح بفتح النوافذ المنبثقة لهذا الموقع لعرض شاشة الزبون."); });
                      return;
                    }
                    if (salesAction) { setSalesOpen(true); return; }
                    if (!creditAction || !creditAllowed) return;
                    if (routingBlocks) {
                      setRouting((value) => value && { ...value, open: true });
                      return;
                    }
                    if (cart.pricingStepDown) {
                      setMessage("البيع الآجل غير متاح لزبون رفض التحقق.");
                      return;
                    }
                    if (!creditOperationId) setCreditOperationId(crypto.randomUUID());
                    setCreditOpen(true);
                  }}><Icon aria-hidden="true" /><span>{label}</span></button>
                  {creditAction ? (
                    <button {...quickSlot("تسديد")} type="button" title="تسديد" disabled={!collectionAllowed} onClick={() => setCollectOpen(true)}>
                      <Banknote aria-hidden="true" /><span>تسديد</span>
                    </button>
                  ) : null}
                </span>
              );
            })}
            {phone && phonePortrait ? (
              <button type="button" className="pos-quick-items-toggle" aria-pressed={phoneQuickItems} title={phoneQuickItems ? "إخفاء الأصناف السريعة من شاشة البيع" : "إظهار الأصناف السريعة في شاشة البيع"} onClick={togglePhoneQuickItems}>
                {phoneQuickItems ? <ZapOff aria-hidden="true" /> : <Zap aria-hidden="true" />}<span>{phoneQuickItems ? "إخفاء الاختصارات" : "إظهار الاختصارات"}</span>
              </button>
            ) : null}
            <button {...quickSlot("ملاحظات الزبائن")} type="button" className="pos-feedback-action" title="ملاحظة زبون على الجودة أو السعر" data-screen="pos.feedback" onClick={() => setFeedbackOpen(true)}><MessageSquareWarning aria-hidden="true" /><span>ملاحظات الزبائن</span></button>
            <button {...quickSlot("الجرد")} type="button" disabled={!canOpenInventory(user.permissions)} title={canOpenInventory(user.permissions) ? "الجرد" : "ليست لديك صلاحية الجرد."} data-screen="pos.inventory" onClick={() => setInventoryOpen(true)}><PackageSearch aria-hidden="true" /><span>الجرد</span></button>
          </div>
          {smartFit && !quickMore ? (
            <button
              type="button"
              className="pos-quick-handle"
              aria-label="إظهار باقي الإجراءات"
              title="اسحب للأسفل أو اضغط لإظهار باقي الإجراءات"
              onPointerDown={(event) => { quickDragY.current = event.clientY; }}
              onPointerMove={(event) => {
                if (quickDragY.current !== null && event.clientY - quickDragY.current > 12) {
                  quickDragY.current = null;
                  setQuickCardHeight(quickCardRef.current?.offsetHeight ?? 0);
                  setQuickMore(true);
                }
              }}
              onPointerUp={() => { quickDragY.current = null; }}
              onClick={() => { setQuickCardHeight(quickCardRef.current?.offsetHeight ?? 0); setQuickMore(true); }}
            ><span aria-hidden="true" /></button>
          ) : null}
        </section>
        {growthConfig && !phone ? <SalesGrowthGauges session={session} config={growthConfig} refreshKey={growthRefresh} /> : null}
        <SalesTargetsGauge session={session} refreshKey={growthRefresh} />
        <PosPadCard
          className="pos-pad-sale"
          onKey={pressPad}
          extra={finePointerShell ? (
            <button
                type="button"
                className="pos-fit-toggle"
                title={`حجم العرض على هذا الجهاز. المساحة: ${typeof window === "undefined" ? "" : `${window.innerWidth}×${window.innerHeight}`}`}
                aria-label={`حجم العرض: ${scaleLabel(displayScale, appliedScale)}`}
                onMouseDown={(event) => event.preventDefault()}
                onClick={() => setDisplayScale(nextScale(displayScale))}
              >{scaleLabel(displayScale, appliedScale)}</button>
          ) : professionalShell && !phone ? (
            <button
                type="button"
                className="pos-fit-toggle"
                aria-label={`ترتيب الشاشة: ${displayScale === "smart" ? "ذكي" : "عادي"}`}
                onClick={() => setDisplayScale(displayScale === "smart" ? "auto" : "smart")}
              >{displayScale === "smart" ? "ذكي" : "عادي"}</button>
          ) : null}
        />
      </aside>
      </div>
      {printSheet ? (
        <InvoicePreview
          document={printSheet}
          shareUrl={publicHttpsBase(import.meta.env.VITE_PUBLIC_INVOICE_BASE as string | undefined) && completedShare ? `${publicHttpsBase(import.meta.env.VITE_PUBLIC_INVOICE_BASE as string | undefined)}/invoices/${completedShare.saleId}` : null}
          branchName={user.branchName}
          stationName={session.stationName}
          userName={user.displayName}
          onPrint={() => window.print()}
          onWhatsApp={sharePreview}
          onBack={() => setPrintSheet(null)}
        />
      ) : null}
      {heldOpen ? (
        <HeldDraftsScreen
          session={session}
          desktopKeyboard={desktopKeyboard}
          restoring={heldRestoring}
          guardMessage={heldGuard ? "الفاتورة الحالية غير محفوظة. ماذا تريد قبل استعادة المسودة؟" : null}
          onClose={() => { setHeldOpen(false); setHeldGuard(null); }}
          onRestore={requestRestore}
          onSaveThenRestore={() => { if (heldGuard) void saveHeldInvoice().then((saved) => { if (saved) void restoreHeld(heldGuard); }); }}
          onDiscardThenRestore={() => { if (heldGuard) void restoreHeld(heldGuard); }}
          onCancelGuard={() => setHeldGuard(null)}
        />
      ) : null}
      {missingItem ? (
        <div className="pos-overlay">
          <form className="pos-modal pos-missing-item" role="dialog" aria-label="تنبيه" onSubmit={(event) => { event.preventDefault(); dismissMissingItem(); }}>
            <h3><CircleAlert aria-hidden="true" />تنبيه</h3>
            <p>الصنف رقم {missingItem} غير موجود</p>
            <button className="primary-button" type="submit" autoFocus>موافق</button>
          </form>
        </div>
      ) : null}
      {debtCustomer && !debtRepay ? (
        <DebtAccountScreen session={session} customer={debtCustomer} canCollect={collectionEnabled && (user.permissions.includes("Credit.Collect") || user.permissions.includes("System.Administer"))} onBack={() => setDebtCustomer(null)} onRepay={() => setDebtRepay(true)} />
      ) : null}
      {debtCustomer && debtRepay ? (
        <DebtRepaymentScreen session={session} customer={debtCustomer} branchName={session.branchName} cashierName={user.displayName} cashSessionLabel={cashSession?.status === "Open" ? "مفتوحة" : "غير مفتوحة"} canReverse={reversalEnabled && (user.permissions.includes("Credit.Reverse") || user.permissions.includes("System.Administer"))} onBack={() => setDebtRepay(false)} />
      ) : null}
      {creditOpen && cart && creditOperationId ? (
        <CreditSaleScreen
          session={session}
          cart={cart}
          customerName={saleCustomer?.name ?? "زبون عادي"}
          customerNumber={saleCustomer?.customerNumber ?? null}
          cashSessionId={cashSession?.cashSessionId ?? null}
          branchName={session.branchName}
          userName={user.displayName}
          canCreate={user.permissions.includes("Credit.Create") || user.permissions.includes("System.Administer")}
          operationId={creditOperationId}
          onDeferredChange={setCreditDeferred}
          onRefused={() => void reloadOffers().then(() => setCart((current) => current && withOffers(current)))}
          onBack={(posted) => { setCreditOpen(false); setCreditDeferred(""); if (posted) setInvoicePrompt(true); }}
        />
      ) : null}
      {salesOpen ? <SalesInquiryScreen session={session} onBack={() => setSalesOpen(false)} /> : null}
      {inventoryOpen ? <InventoryScreen session={session} permissions={user.permissions} onBack={() => setInventoryOpen(false)} /> : null}
      {feedbackOpen ? (
        <CustomerFeedbackDialog
          session={session}
          customer={saleCustomer
            ? { customerId: saleCustomer.customerId, customerNumber: saleCustomer.customerNumber, name: saleCustomer.name }
            : null}
          onClose={() => setFeedbackOpen(false)}
        />
      ) : null}
      {purchasesOpen ? (
        <CustomerPurchasesScreen
          session={session}
          user={user}
          initialCustomer={saleCustomer
            ? { customerId: saleCustomer.customerId, customerNumber: saleCustomer.customerNumber, name: saleCustomer.name }
            : cart?.customerId ? { customerId: cart.customerId } : null}
          onBack={() => setPurchasesOpen(false)}
        />
      ) : null}
      {drawerOpen ? <CashDrawerScreen key={drawerOpen} session={session} start={drawerOpen} onBack={() => setDrawerOpen(false)} onCountTypeChosen={() => void openDrawerButton()} /> : null}
      {drawerMenu ? (
        <DrawerActionsMenu
          session={session}
          permissions={user.permissions}
          onClose={() => setDrawerMenu(false)}
          onChoose={(action: DrawerAction) => {
            setDrawerMenu(false);
            if (action === "count") {
              // الدرج يُفتح بعد اختيار نوع الجرد (استلام/إنهاء شيفت/دوري)، لا عند اختيار البطاقة.
              setDrawerOpen("count");
            } else if (action === "send" || action === "receive") {
              setDrawerTransfer(action);
            } else {
              setDrawerOpen(action);
            }
          }}
        />
      ) : null}
      {drawerTransfer === "send" ? <CashTransferSendDialog session={session} onClose={() => setDrawerTransfer(null)} onSent={() => undefined} /> : null}
      {drawerTransfer === "receive" ? <CashTransferReceiveDialog session={session} onClose={() => setDrawerTransfer(null)} onChanged={() => undefined} /> : null}
      {collectOpen ? (
        <PosCollectionScreen
          session={session}
          initialCustomerId={saleCustomer?.customerId ?? cart?.customerId ?? null}
          initialNumber={saleCustomer?.customerNumber ?? null}
          initialName={saleCustomer?.name ?? null}
          cashSessionId={cashSession?.cashSessionId ?? null}
          picked={collectionPick}
          onSearch={() => { setCustomerTarget("collection"); setCustomerQuery(""); setCustomerOpen(true); }}
          onBack={() => setCollectOpen(false)}
        />
      ) : null}
      {invoicePrompt && !printSheet ? (
        <div className="pos-overlay" role="dialog" aria-label="ترحيل الفاتورة">
          <div className="pos-modal">
            <h3>تم ترحيل الفاتورة بنجاح</h3>
            <p>هل ترغب بالطباعة؟</p>
            <button className="ghost-button" type="button" onClick={() => window.print()}>طباعة وصل</button>
            <button className="ghost-button" type="button" onClick={openInvoicePreview}>طباعة A4</button>
            <button className="primary-button" type="button" onClick={() => {
              setInvoicePrompt(false);
              if (cart) void persist({ ...clearCart(cart), cartId: crypto.randomUUID(), customerId: null });
              setCreditOperationId(crypto.randomUUID());
              regularPricingRef.current = false;
              setRegularPricing(false);
              setMembershipOpen(false);
              setMembershipVerifiedFor(null);
              setMembershipMark(null);
              holdSaleCustomer.current = false;
              setSaleCustomer(null);
              setReplaceAsk(null);
              endAccountLink();
            }}>إغلاق</button>
          </div>
        </div>
      ) : null}
      {wifiOpen ? (
        <CustomerWifiDialog
          session={session}
          current={wifi}
          onSaved={(next) => { setWifi(next); setWifiOpen(false); }}
          onClose={() => setWifiOpen(false)}
        />
      ) : null}
      {registerOpen ? (
        <NewCustomerScreen
          session={session}
          customerId={editCustomerId}
          permissions={user.permissions}
          title={editCustomerId ? "تعديل زبون" : "إضافة زبون جديد"}
          scannedAccount={!editCustomerId && pendingLinkRef.current === "new" && !whatsAppUnknown ? unlinkedAccount ?? "" : ""}
          whatsAppVerified={!editCustomerId && pendingLinkRef.current === "new" ? whatsAppUnknown ?? undefined : undefined}
          onBack={() => { setRegisterOpen(false); setEditCustomerId(undefined); if (pendingLinkRef.current === "new") endAccountLink(); }}
          onSaved={(customerId) => {
            const linking = pendingLinkRef.current === "new";
            setRegisterOpen(false);
            setEditCustomerId(undefined);
            void (async () => {
              // رقم الواتساب حُفظ مع الزبون الجديد محققاً، فلا ربط بعده.
              const linked = linking ? Boolean(whatsAppUnknownRef.current) || await linkAccount(customerId) : false;
              const customer = await customers.get(customerId);
              if (linking && linked) endAccountLink();
              if (customer) chooseCustomer(customer, linked);
            })();
          }}
        />
      ) : null}
      {customerOpen ? (
        <section className={desktopKeyboard && keyboardOpen ? "new-customer full-keyboard-screen has-keyboard" : "new-customer"} dir="rtl" aria-label="بحث عن زبون">
          <header className="new-customer-bar">
            <strong className="new-customer-brand">VellPOS</strong>
            <h2>{linkSearch ? (whatsAppUnknown ? "ربط رقم الواتساب بزبون" : "ربط البطاقة بزبون") : "بحث عن زبون"}</h2>
            <button type="button" className="new-customer-back" onClick={() => setCustomerOpen(false)}><ArrowLeft aria-hidden="true" />رجوع</button>
          </header>
          <form className={linkSearch ? "customer-search-content is-link" : "customer-search-content"} onSubmit={(event) => { event.preventDefault(); void searchCustomers(1); }}>
            {linkSearch ? <p className="customer-link-note" role="status">اكتب رقم الزبون أو اسمه، ثم اضغط على اسمه: تُربط البطاقة به فوراً.</p> : null}
            <div className="pos-search-row">
              <input ref={customerInputRef} autoFocus enterKeyHint="search" aria-label="بحث عن زبون" value={customerQuery} placeholder="اسم الزبون أو رقمه أو الهاتف..." onChange={(event) => { setCustomerQuery(event.target.value); setCustomerDone(false); setCustomerSort(null); }} onKeyDown={(event) => {
                if (event.key === "Enter") { event.preventDefault(); void searchCustomers(1); }
                if (event.key === "ArrowDown") { event.preventDefault(); setCustomerSelected((index) => Math.min(orderedCustomers.length - 1, Math.max(-1, index) + 1)); }
                if (event.key === "ArrowUp") { event.preventDefault(); setCustomerSelected((index) => index <= 0 ? 0 : index - 1); }
              }} />
              <button className="nav-button" type="submit">عرض النتائج</button>
            </div>
            {customerSyncLabel(customerSyncState) ? <p className="pos-search-count" aria-live="polite">{customerSyncLabel(customerSyncState)}</p> : null}
            {customerDone ? <p className="pos-search-count">{customerTotal} نتيجة</p> : null}
            {customerError ? <p className="status-error">{customerError}</p> : null}
            {customerMessage ? <p className="pos-search-count">{customerMessage}</p> : null}
            <div className="pos-search-table customer-search-grid" role="table" aria-label="نتائج الزبائن">
              <div className="pos-search-columns customer-search-header" role="row">
                {([
                  ["number", "رقم الزبون"],
                  ["name", "اسم الزبون"],
                  ["phone", "الهاتف"],
                  ["type", "نوع الزبون"],
                  ["price", "التسعيرة"],
                ] as const).map(([column, label]) => (
                  <button key={column} type="button" className="customer-search-column-header" role="columnheader" aria-sort={customerSort?.column === column ? (customerSort.direction === "asc" ? "ascending" : "descending") : "none"} onClick={() => setCustomerSort((current) => current?.column === column ? { column, direction: current.direction === "asc" ? "desc" : "asc" } : { column, direction: "asc" })}>
                    {label}
                    {customerSort?.column === column ? (customerSort.direction === "asc" ? <ArrowUp aria-hidden="true" /> : <ArrowDown aria-hidden="true" />) : <ArrowUpDown aria-hidden="true" />}
                  </button>
                ))}
              </div>
              <div className="pos-search-body">
                {customerLoading ? <WaitingText className="pos-search-empty">جاري البحث…</WaitingText> : null}
                {orderedCustomers.map((customer, index) => (
                  <button key={customer.customerId} type="button" className={index === customerSelected ? "customer-search-row is-selected" : "customer-search-row"} onClick={() => chooseCustomer(customer)}>
                    <span className="customer-search-cell" role="cell">{customer.customerNumber ?? "—"}</span>
                    <span className="customer-search-cell" role="cell" title={customer.name}>{customer.name}</span>
                    <span className="customer-search-cell" role="cell" dir="ltr">{customer.phone ?? "—"}</span>
                    <span className="customer-search-cell" role="cell">{customer.classificationName ?? "—"}</span>
                    <span className="customer-search-cell" role="cell">{customer.priceCode ? priceTypeArabicName(customer.priceCode) : "—"}</span>
                  </button>
                ))}
                {customerDone && !customerError && !customerLoading && orderedCustomers.length === 0 ? <p className="pos-search-empty">لا يوجد زبائن مطابقون للبحث</p> : null}
              </div>
            </div>
            {customerResults.length < customerTotal ? <button className="nav-button" type="button" onClick={() => void searchCustomers(customerPage + 1)}>المزيد</button> : null}
            <div className="pos-customer-actions">
              <button className="nav-button" type="button" onClick={() => { if (linkSearch) pendingLinkRef.current = "new"; setCustomerOpen(false); setEditCustomerId(undefined); setRegisterOpen(true); }}>زبون جديد</button>
              {linkSearch ? null : <>
              <button className="nav-button" type="button" disabled={!orderedCustomers[customerSelected]} onClick={() => { const customer = orderedCustomers[customerSelected]; if (!customer) return; setCustomerOpen(false); setEditCustomerId(customer.customerId); setRegisterOpen(true); }}>تعديل الزبون</button>
              <button className="nav-button" type="button" disabled={!orderedCustomers[customerSelected] || !(user.permissions.includes("Credit.View") || user.permissions.includes("System.Administer"))} onClick={() => { const customer = orderedCustomers[customerSelected]; if (!customer) return; setDebtCustomer({ customerId: customer.customerId, customerNumber: customer.customerNumber, name: customer.name, phone: customer.phone }); setDebtRepay(false); setCustomerOpen(false); }}>حساب ديون الزبون</button>
              <button className="nav-button" type="button" onClick={setWalkInCustomer}>استخدام زبون عادي</button>
              </>}
              <button className="primary-button" type="button" disabled={customerSelected < 0 || !orderedCustomers[customerSelected]} onClick={() => { const customer = orderedCustomers[customerSelected]; if (customer) chooseCustomer(customer); }}>{linkSearch ? "ربط بهذا الزبون" : "إدخال"}</button>
            </div>
          </form>
          {desktopKeyboard ? <KeyboardToggle /> : null}
          {desktopKeyboard && keyboardOpen ? <FullKeyboard onEnter={() => void searchCustomers(1)} /> : null}
        </section>
      ) : null}
      {searchOpen ? (
        <div className="pos-overlay">
          <div
            className={desktopKeyboard ? "pos-modal pos-search-dialog pos-search-desktop" : "pos-modal pos-search-dialog pos-search-touch"}
            role="dialog"
            aria-label="نافذة البحث"
            style={searchFrame ? { top: searchFrame.top, height: searchFrame.height, maxHeight: searchFrame.height } : undefined}
          >
          <form className="pos-search" onSubmit={(event) => { event.preventDefault(); void searchItems(1); }}>
            <header className="pos-search-headbar">
              <h3><Search aria-hidden="true" />بحث عن صنف</h3>
              <button type="button" className="pos-search-close" aria-label="إغلاق" onClick={closeSearch}><X aria-hidden="true" /></button>
            </header>
            <div className="pos-search-row">
              <ScanWrap onScan={(code) => { setSearch(code); setSearchDone(false); setSearchSort(null); }} then="submit">
                <input ref={searchInputRef} autoFocus enterKeyHint="search" aria-label="بحث عن صنف" value={search} placeholder="اسم الصنف أو رقم الصنف..." onChange={(event) => { setSearch(event.target.value); setSearchDone(false); setSearchSort(null); }} onKeyDown={(event) => {
                  if (event.key === "ArrowDown") { event.preventDefault(); setSelectedResult((index) => Math.min(shownResults.length - 1, Math.max(-1, index) + 1)); }
                  if (event.key === "ArrowUp") { event.preventDefault(); setSelectedResult((index) => index <= 0 ? 0 : index - 1); }
                }} />
              </ScanWrap>
              <button className="nav-button" type="submit">عرض النتائج</button>
            </div>
            {searchDone ? <p className="pos-search-count">{searchTotal} نتيجة</p> : null}
            {message ? <p className="status-error">{message}</p> : null}
            <div className="pos-search-table" role="table" aria-label="نتائج البحث">
              <div className="pos-search-columns" role="row">
                {([
                  ["number", "رقم الصنف"],
                  ["name", "اسم الصنف"],
                  ["price", "السعر"],
                ] as const).map(([column, label]) => (
                  <button key={column} type="button" role="columnheader" aria-sort={searchSort?.column === column ? (searchSort.direction === "asc" ? "ascending" : "descending") : "none"} onClick={() => toggleSearchSort(column)}>
                    {label}
                    {searchSort?.column === column
                      ? (searchSort.direction === "asc" ? <ArrowUp aria-hidden="true" /> : <ArrowDown aria-hidden="true" />)
                      : <ArrowUpDown aria-hidden="true" />}
                  </button>
                ))}
              </div>
              <div className="pos-search-body">
                {shownResults.map((item, index) => (
                  <button key={item.itemId} type="button" className={index === selectedResult ? "is-selected" : undefined} onClick={() => void selectSearchItem(item)}>
                    <span role="cell">{item.itemNumber}</span>
                    <span role="cell">{item.itemName}</span>
                    <span role="cell">{item.resolvedPrice === null || item.resolvedPrice === undefined ? "—" : formatPosMoney(String(item.resolvedPrice))}</span>
                  </button>
                ))}
                {searchDone && !message && shownResults.length === 0 ? <p className="pos-search-empty">لا توجد أصناف مطابقة للبحث</p> : null}
              </div>
            </div>
            {desktopKeyboard && keyboardOpen ? (
              <div className="pos-search-keys">
                <div className="pos-search-letters">
                  {(searchLang === "ar" ? ARABIC_KEY_ROWS : ENGLISH_KEY_ROWS).map((row) => (
                    <div key={row.join("")} style={{ gridTemplateColumns: `repeat(${row.length}, minmax(0, 1fr))` }}>
                      {row.map((key) => (
                        <button key={key} type="button" onMouseDown={(event) => event.preventDefault()} onClick={() => writeSearch(key)}>{key}</button>
                      ))}
                    </div>
                  ))}
                  <div className="is-actions">
                    <button type="button" onMouseDown={(event) => event.preventDefault()} onClick={() => setSearchLang(searchLang === "ar" ? "en" : "ar")}>{searchLang === "ar" ? "EN" : "AR"}</button>
                    <button type="button" className="is-space" onMouseDown={(event) => event.preventDefault()} onClick={() => writeSearch(" ")}>مسافة</button>
                    <button type="button" onMouseDown={(event) => event.preventDefault()} onClick={backspaceSearch}>BS</button>
                    <button type="button" className="is-enter" aria-label="تنفيذ البحث" onMouseDown={(event) => event.preventDefault()} onClick={() => void searchItems(1)}>إدخال</button>
                  </div>
                </div>
                <div className="pos-search-num" dir="ltr">
                  <button type="button" className="is-del" onMouseDown={(event) => event.preventDefault()} onClick={() => placeSearchCaret("", 0)}>Del</button>
                  <button type="button" onMouseDown={(event) => event.preventDefault()} onClick={backspaceSearch}>BS</button>
                  {["7", "8", "9", "4", "5", "6", "1", "2", "3", "0"].map((key) => (
                    <button key={key} type="button" className={key === "0" ? "is-wide" : undefined} onMouseDown={(event) => event.preventDefault()} onClick={() => writeSearch(key)}>{key}</button>
                  ))}
                  <button type="button" className="is-enter" onMouseDown={(event) => event.preventDefault()} onClick={() => void searchItems(1)}>Enter</button>
                </div>
              </div>
            ) : null}
            <div className="pos-search-foot">
              {desktopKeyboard ? <KeyboardToggle /> : null}
              {visibleResults < results.length || results.length < searchTotal ? (
                <button className="nav-button" type="button" onClick={showMoreResults}>المزيد</button>
              ) : null}
              <button className="primary-button" type="button" disabled={selectedResult < 0 || !shownResults[selectedResult]} onClick={() => { const item = shownResults[selectedResult]; if (item) void selectSearchItem(item); }}>إدخال</button>
            </div>
          </form>
          </div>
        </div>
      ) : null}
      {priceEdit ? (
        <NumericEditModal
          key={`${priceEdit.lineId}-${priceEdit.kind}`}
          title={priceEdit.kind === "unit" ? "سعر الوحدة" : "الإجمالي"}
          ariaLabel={priceEdit.kind === "unit" ? "تعديل سعر الوحدة" : "تعديل الإجمالي"}
          inputLabel="السعر"
          initialValue={priceEdit.value}
          allowDecimal
          error={priceError}
          resetLabel="إعادة السعر الأصلي"
          onConfirm={confirmPrice}
          onCancel={() => setPriceEdit(null)}
          onReset={() => { if (cart) void persist(clearPriceOverride(cart, priceEdit.lineId)); setPriceEdit(null); }}
        />
      ) : null}
      {otpOpen ? (
        <NumericEditModal
          title="إدخال OTP"
          ariaLabel="إدخال رمز OTP من تطبيق الزبون"
          inputLabel="الخانات الست في تطبيق الزبون"
          initialValue=""
          allowDecimal={false}
          error={otpError}
          onConfirm={(value) => {
            const digits = value.trim();
            // أربع خانات: رمز بطاقة العضوية الذكية القديمة، وهي ملغاة ما لم تُعَد من smartMembership.
            const oldCard = smartMembership.enabled && /^\d{4}$/.test(digits);
            if (!oldCard && !/^\d{6}$/.test(digits)) {
              setOtpError("اكتب الخانات الست الظاهرة في تطبيق الزبون.");
              return;
            }
            void (oldCard ? scanWalletCard(digits, true) : enterAppOtp(digits)).then((failure) => {
              if (failure) setOtpError(failure);
              else setOtpOpen(false);
            });
          }}
          onCancel={() => setOtpOpen(false)}
        />
      ) : null}
      {quantityTarget ? (
        <NumericEditModal
          key={quantityTarget}
          title="الكمية"
          ariaLabel="تعديل الكمية"
          inputLabel="الكمية"
          initialValue={quantityDraft}
          allowDecimal={false}
          allowNegative
          error={quantityError}
          onConfirm={confirmQuantity}
          onCancel={() => setQuantityTarget(null)}
        />
      ) : null}
      {paying ? (
        <div className={finePointer ? "pos-overlay pos-checkout-overlay" : "pos-overlay pos-overlay-top pos-checkout-overlay"}>
          <form className="pos-modal pos-checkout-modal" role="dialog" aria-label="إتمام البيع" onSubmit={(event) => { event.preventDefault(); void submitCheckout(); }}>
            <button className="pos-checkout-close" type="button" aria-label="إغلاق" onClick={() => { setPaying(false); setMessage(""); }}>×</button>
            <header className="pos-checkout-head">
              <h3 className="pos-checkout-title">إتمام البيع</h3>
              <p className="pos-checkout-count">{totals.lineCount} أصناف</p>
              <div className="pos-checkout-total">
                <span>المبلغ الإجمالي</span>
                <strong>{formatPosMoney(totals.total)} <span className="pos-checkout-currency">₪</span></strong>
              </div>
            </header>
            {compareDecimals(totals.total, "0") <= 0 ? (
              <div className="pos-checkout-body">
                <section className="pos-checkout-entry">
                  {compareDecimals(totals.total, "0") < 0
                    ? <p className="pos-checkout-change pos-checkout-refund">المبلغ المسترجع للزبون نقداً: <strong className="pos-checkout-amount">{formatPosMoney(totals.total.replace(/^-/, ""))} <span className="pos-checkout-currency">₪</span></strong></p>
                    : <p className="pos-checkout-note">الإجمالي صفر: تبديل أصناف بلا دفع.</p>}
                  {message ? <p className="status-error">{message}</p> : null}
                </section>
              </div>
            ) : (<>
            <div className="pos-segment pos-checkout-methods" role="group" aria-label="طريقة الدفع">
              {(["Cash", "Card", "Split"] as const).map((method) => (
                <button key={method} type="button" className={payMethod === method ? "is-selected" : ""} onClick={() => setPayMethod(method)}>
                  {method === "Cash" ? "نقدي" : method === "Card" ? "بطاقة" : "مختلط"}
                </button>
              ))}
            </div>
            <div className="pos-checkout-body">
              <section className="pos-checkout-entry">
                {payMethod === "Card" ? <p className="pos-checkout-note">المبلغ على البطاقة: <strong className="pos-checkout-amount">{formatPosMoney(totals.total)} <span className="pos-checkout-currency">₪</span></strong></p> : null}
                {payMethod === "Cash" ? (
                  <label className={payField === "tendered" ? "pos-checkout-field is-active" : "pos-checkout-field"}>المبلغ المستلم
                    <input autoFocus={finePointer} aria-label="المبلغ المستلم" inputMode="decimal" value={tendered} onFocus={() => { setPayField("tendered"); setPayFresh(true); }} onChange={(event) => { setPayFresh(false); setTendered(event.target.value.replace(",", ".")); }} />
                  </label>
                ) : null}
                {payMethod === "Split" ? (
                  <>
                    <label className={payField === "cashPart" ? "pos-checkout-field is-active" : "pos-checkout-field"}>المبلغ النقدي
                      <input autoFocus={finePointer} aria-label="المبلغ النقدي" inputMode="decimal" value={cashPart} onFocus={() => { setPayField("cashPart"); setPayFresh(true); }} onChange={(event) => { setPayFresh(false); setCashPart(event.target.value.replace(",", ".")); }} />
                    </label>
                    <label className={payField === "tendered" ? "pos-checkout-field is-active" : "pos-checkout-field"}>المبلغ المستلم نقداً
                      <input aria-label="المبلغ المستلم نقداً" inputMode="decimal" value={tendered} onFocus={() => { setPayField("tendered"); setPayFresh(true); }} onChange={(event) => { setPayFresh(false); setTendered(event.target.value.replace(",", ".")); }} />
                    </label>
                    {isPositiveDecimal(cashPart) ? <p className="pos-checkout-note">البطاقة: <strong className="pos-checkout-amount">{formatPosMoney(subtractDecimals(totals.total, cashPart))} <span className="pos-checkout-currency">₪</span></strong></p> : null}
                  </>
                ) : null}
                {payMethod === "Cash" && isNonNegativeMoney(tendered) ? <p className="pos-checkout-change">الباقي للزبون: <strong className="pos-checkout-amount">{formatPosMoney(subtractDecimals(tendered, totals.total))} <span className="pos-checkout-currency">₪</span></strong></p> : null}
                {payMethod === "Split" && isNonNegativeMoney(tendered) && isPositiveDecimal(cashPart) ? <p className="pos-checkout-change">الباقي للزبون: <strong className="pos-checkout-amount">{formatPosMoney(subtractDecimals(tendered, cashPart))} <span className="pos-checkout-currency">₪</span></strong></p> : null}
                {message ? <p className="status-error">{message}</p> : null}
              </section>
              {showCheckoutKeypad ? (
                <div className="pos-checkout-pad">
                  <NumericKeypad
                    allowDecimal
                    onDigit={pushPayDigit}
                    onClear={() => {
                      if (payField === "cashPart") setCashPart("");
                      else setTendered("");
                      setPayFresh(false);
                    }}
                  />
                </div>
              ) : null}
            </div>
            </>)}
            <div className="pos-modal-actions pos-checkout-actions">
              <button className="nav-button" type="button" onClick={() => { setPaying(false); setMessage(""); }}>إلغاء</button>
              <button className="primary-button" type="submit" autoFocus={payMethod === "Card" || compareDecimals(totals.total, "0") <= 0} disabled={checkoutPending} aria-keyshortcuts="F9">{compareDecimals(totals.total, "0") < 0 ? "تأكيد الإرجاع" : "تأكيد الدفع"}<kbd className="pos-key-hint pos-key-hint-f9" aria-hidden="true">F9</kbd></button>
            </div>
          </form>
        </div>
      ) : null}
    </section>
  );
}

function ReadonlyPriceBox({ value }: { value: string }) {
  return <span className="pos-money-value pos-money-readonly">{value}</span>;
}

function PriceBox({ value, manual, onClick }: { value: string; manual: boolean; onClick: () => void }) {
  return (
    <span>
      <button type="button" className="pos-money-value" onClick={onClick}>{value}</button>
      {manual ? <span className="pos-manual">تعديل يدوي</span> : null}
    </span>
  );
}

/** باللمس يتخطى الزر الصفر: 1 ثم -1 ثم -2 (مرتجع)، وبالعكس. بالماوس يقف عند 1 كما كان. */
function stepSaleQuantity(quantity: string, direction: "up" | "down", touch: boolean): string {
  const step = (value: string) => direction === "up" ? addDecimals(value, "1") : subtractDecimals(value, "1");
  const next = step(quantity);
  return touch && decimalEquals(next, "0") ? step(next) : next;
}

function QuantityStepper({
  label,
  quantity,
  onOpen,
  onStep,
}: {
  label: string;
  quantity: string;
  onOpen: () => void;
  onStep: (direction: "up" | "down", touch: boolean) => void;
}) {
  const touch = useRef(false);
  return (
    <div className="quantity-stepper pos-qty" dir="ltr" onPointerDown={(event) => { touch.current = event.pointerType === "touch" || event.pointerType === "pen"; }}>
      <button type="button" aria-label={`إنقاص ${label}`} onClick={() => onStep("down", touch.current)}>-</button>
      <button type="button" className="pos-qty-value" aria-label={`كمية ${label}`} onClick={onOpen}>{quantity}</button>
      <button type="button" aria-label={`زيادة ${label}`} onClick={() => onStep("up", touch.current)}>+</button>
    </div>
  );
}

