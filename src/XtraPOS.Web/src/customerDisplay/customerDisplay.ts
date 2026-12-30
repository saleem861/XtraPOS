import type { CompletedSale } from "../api/checkout";
import type { CartDraft } from "../cart/model";
import { cartTotals, originalCartTotal } from "../cart/model";
import { rememberPosScreen } from "./posWindowPlacement";
import { addDecimals, compareDecimals, formatPosMoney, isPositiveDecimal, subtractDecimals } from "../cart/decimal";

// The POS window and the customer display window run on the same computer and talk over this channel.
// Only what the customer may see goes on it: no cost, profit, debt balance, or credit limit.
export const customerDisplayChannel = "xtrapos-customer-display";
export const customerDisplayPath = "/customer-display";
export const THANKS_SECONDS = 20;
// ترحيب الزبون لحظة مسحه رمز الواتساب: يملأ الشاشة ثم يختفي وحده.
export const WELCOME_MS = 1500;

export interface DisplayLine {
  id: string;
  name: string;
  quantity: string;
  unitPrice: string;
  lineTotal: string;
  // Customer's own special price (سعر استثنائي) applied to this line.
  special?: boolean;
}

// A line sold at the customer's special price, not changed by hand at the till.
export function isSpecialPriceLine(line: CartDraft["lines"][number]) {
  return line.lineType === "Fixed" && line.priceSource === "CustomerItemSpecial" && line.priceOverrideMode === "None";
}

export type CustomerDisplayState =
  | { phase: "idle"; business: string; branch: string; memberQr: string }
  | { phase: "sale"; business: string; branch: string; customerName: string | null; lines: DisplayLine[]; lastLineId: string; pieces: string; beforeDiscount: string; discount: string; total: string; offers?: { name: string; count: number }[] }
  | { phase: "payment"; business: string; branch: string; customerName: string | null; total: string; paid: string; change: string; method: "Cash" | "Card" | "Split" }
  | { phase: "deferred"; business: string; branch: string; customerName: string | null; total: string; deferred: string; paidNow: string }
  | { phase: "thanks"; business: string; branch: string; saleNumber: number; change: string; qr: string; qrLabel: string; at: number };

export interface DisplayInput {
  business: string;
  branch: string;
  cart: CartDraft | null;
  customerName: string | null;
  paying: boolean;
  payMethod: "Cash" | "Card" | "Split";
  tendered: string;
  cashPart: string;
  creditOpen: boolean;
  deferred: string;
  receipt: CompletedSale | null;
  receiptAt: number;
  memberQr: string;
  /** رمز العضوية يفتح واتساب برسالة جاهزة (لا بطاقة). */
  whatsApp?: boolean;
  invoiceQr: string;
}

function isAmount(value: string | null | undefined): value is string {
  try {
    return value != null && isPositiveDecimal(value);
  } catch {
    return false;
  }
}

// Always two decimals on the customer screen: 21 → 21.00.
function money(value: string) {
  const rounded = formatPosMoney(isAmount(value) ? value : "0");
  const [whole, fraction = ""] = rounded.split(".");
  return `${whole}.${(fraction + "00").slice(0, 2)}`;
}

function positive(value: string | null | undefined) {
  return isAmount(value) ? value : "0";
}

export function buildDisplayState(input: DisplayInput): CustomerDisplayState {
  const { business, branch, cart } = input;
  const lines = cart?.lines ?? [];
  if (cart && lines.length > 0) {
    const total = cartTotals(cart).total;
    if (input.creditOpen) {
      const deferred = isAmount(input.deferred) && compareDecimals(input.deferred, total) <= 0 ? input.deferred : total;
      return { phase: "deferred", business, branch, customerName: input.customerName, total: money(total), deferred: money(deferred), paidNow: money(subtractDecimals(total, deferred)) };
    }
    if (input.paying) {
      if (input.payMethod === "Card") {
        return { phase: "payment", business, branch, customerName: input.customerName, total: money(total), paid: money(total), change: "0.00", method: "Card" };
      }
      if (input.payMethod === "Split") {
        const cash = positive(input.cashPart);
        const handed = positive(input.tendered);
        const change = compareDecimals(handed, cash) > 0 ? subtractDecimals(handed, cash) : "0";
        return { phase: "payment", business, branch, customerName: input.customerName, total: money(total), paid: money(addDecimals(handed, subtractDecimals(total, cash))), change: money(change), method: "Split" };
      }
      const handed = positive(input.tendered);
      const change = compareDecimals(handed, total) > 0 ? subtractDecimals(handed, total) : "0";
      return { phase: "payment", business, branch, customerName: input.customerName, total: money(total), paid: money(handed), change: money(change), method: "Cash" };
    }
    const before = originalCartTotal(cart);
    const discount = compareDecimals(before, total) > 0 ? subtractDecimals(before, total) : "0";
    const pieces = lines.reduce((sum, line) => line.lineType === "Fixed" ? addDecimals(sum, line.quantity) : addDecimals(sum, "1"), "0");
    return {
      phase: "sale",
      business,
      branch,
      customerName: input.customerName,
      lines: lines.map((line) => line.lineType === "Fixed"
        ? { id: line.cartLineId, name: line.itemName, quantity: line.quantity, unitPrice: money(line.unitPrice), lineTotal: money(line.lineTotal), special: isSpecialPriceLine(line) }
        : { id: line.cartLineId, name: line.referenceItemName, quantity: line.quantity, unitPrice: money(line.unitPrice), lineTotal: money(line.lineTotal) }),
      lastLineId: lines[lines.length - 1].cartLineId,
      pieces,
      beforeDiscount: money(compareDecimals(before, total) > 0 ? before : total),
      discount: money(discount),
      total: money(total),
      offers: (cart.offers ?? []).filter((offer) => offer.count > 0 && offer.discount !== "0").map((offer) => ({ name: offer.name, count: offer.count })),
    };
  }
  if (input.receipt && Date.now() - input.receiptAt < THANKS_SECONDS * 1000) {
    const change = input.receipt.payments.reduce((sum, payment) => addDecimals(sum, positive(payment.changeAmount)), "0");
    const qr = input.invoiceQr || input.memberQr;
    return {
      phase: "thanks",
      business,
      branch,
      saleNumber: input.receipt.saleNumber,
      change: money(change),
      qr,
      qrLabel: input.invoiceQr ? "امسح الرمز لفتح فاتورتك على هاتفك" : input.memberQr ? (input.whatsApp ? "امسح الرمز واضغط إرسال للانضمام إلى عضوية المحل" : "امسح الرمز للانضمام إلى عضوية المحل") : "",
      at: input.receiptAt,
    };
  }
  return { phase: "idle", business, branch, memberQr: input.memberQr };
}

// Opens the customer display, on the second screen when Chrome may place windows there,
// sized to that whole screen. The display page itself then asks for full screen.
export async function openCustomerDisplay(): Promise<boolean> {
  const url = `${window.location.origin}${customerDisplayPath}`;
  // The screen this POS window is on now: the app returns here on its next start (posWindowPlacement).
  rememberPosScreen();
  let area: ScreenArea = { availLeft: 0, availTop: 0, availWidth: window.screen.availWidth, availHeight: window.screen.availHeight };
  try {
    const details = await (window as unknown as { getScreenDetails?: () => Promise<{ screens: ScreenArea[]; currentScreen: ScreenArea }> }).getScreenDetails?.();
    const other = details?.screens.find((screen) => screen !== details.currentScreen);
    if (other) area = other;
  } catch {
    // Without the window-placement permission the display opens here and can be dragged to the second screen.
  }
  const features = `popup=yes,left=${area.availLeft},top=${area.availTop},width=${area.availWidth},height=${area.availHeight}`;
  const opened = window.open(url, "xtrapos-customer-display", features);
  // A display that was already open keeps its old size when reused, so size it here too.
  try {
    opened?.moveTo(area.availLeft, area.availTop);
    opened?.resizeTo(area.availWidth, area.availHeight);
  } catch {
    // The display page fills its screen by itself anyway.
  }
  opened?.focus();
  return opened != null;
}

// Asks any open customer display to answer; resolves true if one answers in time.
export function isCustomerDisplayOpen(timeoutMs = 800): Promise<boolean> {
  if (typeof BroadcastChannel !== "function") return Promise.resolve(false);
  return new Promise((resolve) => {
    const channel = new BroadcastChannel(customerDisplayChannel);
    const done = (open: boolean) => {
      window.clearTimeout(timer);
      channel.close();
      resolve(open);
    };
    const timer = window.setTimeout(() => done(false), timeoutMs);
    channel.onmessage = (event: MessageEvent<{ type?: string }>) => {
      if (event.data?.type === "hello") done(true);
    };
    channel.postMessage({ type: "ping" });
  });
}

/**
 * «تحديث التطبيق» يغلق شاشة الزبون كي لا تبقى على النسخة القديمة، وشاشة البيع تفتحها من جديد عند فتحها.
 * reload: النسخة الجديدة جاهزة، فالنافذة التي لا يسمح المتصفح بإغلاقها تعيد تحميل نفسها.
 */
export function closeCustomerDisplay(reload = false) {
  if (typeof BroadcastChannel !== "function") return;
  const channel = new BroadcastChannel(customerDisplayChannel);
  channel.postMessage({ type: "close", reload });
  channel.close();
}

interface ScreenArea {
  availLeft: number;
  availTop: number;
  availWidth: number;
  availHeight: number;
}

/** م4: نص رمز الشبكة بالصيغة القياسية التي تفهمها كاميرا الموبايل: WIFI:T:WPA;S:<الاسم>;P:<الكلمة>;; */
export function wifiQrText(ssid: string, password: string, security: string): string {
  const escape = (value: string) => value.replace(/([\;,:"])/g, "\\$1");
  const type = security === "nopass" ? "nopass" : security === "WEP" ? "WEP" : "WPA";
  const pass = type === "nopass" ? "" : `P:${escape(password)};`;
  return `WIFI:T:${type};S:${escape(ssid)};${pass};`;
}

/**
 * رمز واتساب لتحقق زبون يُضاف أو يُعدَّل (قرار المالك 26 ديسمبر 2026): يظهر كبيراً على شاشة الزبون أيضاً. qr فارغ = إخفاء.
 * نافذة التحقق تعيد إرساله مع كل «hello» من شاشة الزبون (كل 5 ثوانٍ).
 */
export interface CustomerVerifyMessage {
  type: "verify";
  qr: string;
}

/** إن أُغلقت نافذة البرنامج فجأة ولم يعد أحد يرسل الرمز، تُخفيه شاشة الزبون بعد هذه المدة. */
export const VERIFY_STALE_MS = 16_000;

/** رسالة رمز الشبكة على قناة شاشة الزبون: qr فارغ = إخفاء. */
export interface CustomerWifiMessage {
  type: "wifi";
  qr: string;
  ssid: string;
}
