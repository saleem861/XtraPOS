import { inBackground } from "../components/waitingActivity";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { readFollowerDevice, type PreviousPoint } from "./centralHost";
import { deviceHeaders, SetupClientError } from "./client";

// «افتح محلك» (المالك 30 ديسمبر 2026): تسجيل محل سحابي برسالة واتساب. الخادم: CentralHost/CloudEndpoints.cs.

export const cloudStartUrl = "/start";

export interface CloudStatus {
  /** التحقق والاشتراك يعملان. */
  available: boolean;
  /** إنشاء محلات جديدة متاح على الخادم. */
  newShops: boolean;
  pricePerDevice: number;
  trialDays: number;
  maxCount: number;
}

export interface CloudEntry {
  id: string;
  link: string;
}

export interface CloudOrder {
  orderId: string;
  number: number;
  kind: "Month" | "Add";
  points: number;
  devices: number;
  amount: number;
}

/** خدمة مدفوعة فُعّلت فوراً، وحوالتها لم تُفحص بعد. */
export interface CloudClaim {
  orderId: string;
  number: number;
  kind: "Month" | "Add";
  amount: number;
  claimedAt: string;
}

export interface CloudShop {
  shopName: string;
  state: "Creating" | "Trial" | "Active" | "Expired" | "Suspended";
  until?: string | null;
  daysLeft?: number | null;
  cancelled: boolean;
  points: number;
  devices: number;
  usedDevices: number;
  order?: CloudOrder | null;
  claim?: CloudClaim | null;
  /** يُفعَّل الطلب فوراً قبل وصول المبلغ. */
  trusted?: boolean;
}

/** محل من محلات صاحب الرقم. */
export interface CloudOwned {
  shopId: string;
  shop: CloudShop;
  cancelLink?: string | null;
  receiptLink?: string | null;
}

export interface CloudView {
  status: "Pending" | "NoNumber" | "Verified";
  phone?: string;
  shopId?: string | null;
  shop?: CloudShop | null;
  /** كل محلات صاحب الرقم الجاهزة. */
  shops?: CloudOwned[];
  /** محلات سجّل أصحابها هذا الرقم لموظف عندهم. */
  staffOf?: { shopId: string; shopName: string; /** شركته هو، ليست محلاً سحابياً. */ owner?: boolean }[];
  transferText?: string | null;
  cancelLink?: string | null;
  receiptLink?: string | null;
}

export interface CloudOpened {
  session?: DeviceSession;
  user?: CurrentUser;
  /** اكتمل عدد الأجهزة: يأخذ هذا الجهاز مكان واحد منها. */
  full?: boolean;
  points?: PreviousPoint[];
  /** isNew: لم يعمل عليه جهاز بعد. */
  branches?: (CloudPoint & { isNew?: boolean })[];
  /** صاحب المحل يسمّي فروعه من القائمة نفسها. */
  canRename?: boolean;
}

export interface CloudVendorShop {
  accountId: string;
  phone: string;
  createdAt: string;
  /** نقاط يعمل عليها جهاز الآن، من النقاط المسموحة. */
  usedPoints: number;
  lastSeenAt?: string | null;
  startsOn?: string | null;
  paid: boolean;
  shop: CloudShop;
}

export interface CloudVendorPage {
  available: boolean;
  canReply: boolean;
  transferText?: string | null;
  shops: CloudVendorShop[];
}

const entryKey = "vellpos-cloud-entry";
const entryLifetimeMs = 60 * 60 * 1000;

/** انتهت مهلة الدخول أو استُعمل: رسالة جديدة. */
export class CloudEntryExpiredError extends SetupClientError {}

export function savedCloudEntry(): CloudEntry | null {
  try {
    const saved = JSON.parse(localStorage.getItem(entryKey) ?? "null") as (CloudEntry & { at: number }) | null;
    return saved?.id && saved.link && Date.now() - saved.at < entryLifetimeMs ? { id: saved.id, link: saved.link } : null;
  } catch {
    return null;
  }
}

/** فُتح واتساب لإرسال الرسالة: آيفون قد يغلق التطبيق أثناءها ويعيد فتحه من «/»، فيكمل من هنا. */
export function markCloudEntrySent(): void {
  try {
    const saved = JSON.parse(localStorage.getItem(entryKey) ?? "null");
    if (saved) localStorage.setItem(entryKey, JSON.stringify({ ...saved, sent: true }));
  } catch {
    // بلا تخزين: يكتمل ما دامت الصفحة مفتوحة.
  }
}

export function cloudEntrySent(): boolean {
  try {
    return savedCloudEntry() !== null && JSON.parse(localStorage.getItem(entryKey)!).sent === true;
  } catch {
    return false;
  }
}

export function clearCloudEntry(): void {
  try {
    localStorage.removeItem(entryKey);
  } catch {
    // بلا تخزين: لا شيء محفوظ أصلاً.
  }
}

/** خادم متجمد لا يرد ولا يقطع: لا تبقى الشاشة «لحظة واحدة» بلا نهاية. إنشاء المحل أطول الطلبات وينتهي في ثوانٍ. */
const answerTimeoutMs = 60_000;

async function call<T>(url: string, body?: unknown, headers: HeadersInit = {}): Promise<T> {
  let response: Response;
  try {
    response = await fetch(url, body === undefined
      ? { headers: { Accept: "application/json", ...headers }, cache: "no-store", signal: AbortSignal.timeout(answerTimeoutMs) }
      : { method: "POST", headers: { "Content-Type": "application/json", Accept: "application/json", ...headers }, body: JSON.stringify(body), signal: AbortSignal.timeout(answerTimeoutMs) });
  } catch {
    throw new SetupClientError(navigator.onLine === false ? "لا يوجد اتصال بالإنترنت. تأكد منه ثم أعد المحاولة." : "خادم VellPOS لا يرد الآن. انتظر دقيقة ثم أعد المحاولة.");
  }
  const answer = await response.json().catch(() => null) as (T & { message?: string }) | null;
  if (response.ok && answer) return answer;
  const message = answer?.message ?? "تعذر الوصول إلى VellPOS الآن. أعد المحاولة.";
  throw response.status === 410 ? new CloudEntryExpiredError(message) : new SetupClientError(message);
}

export const cloudStatus = () => call<CloudStatus>("/api/cloud/status");

export async function startCloudEntry(): Promise<CloudEntry> {
  const { id, link } = await call<CloudEntry>("/api/cloud/entries", {});
  try {
    localStorage.setItem(entryKey, JSON.stringify({ id, link, at: Date.now() }));
  } catch {
    // بلا تخزين: يكتمل ما دامت الصفحة مفتوحة.
  }
  return { id, link };
}

/** ينتظر وصول الرسالة على الخادم ثوانيَ، فتتبدل الشاشة لحظة وصولها. */
export const waitCloudEntry = (id: string) => inBackground(() => call<CloudView>(`/api/cloud/entries/${id}?wait=true`));

export const createCloudShop = (id: string, shop: { shopName: string; pointNames: string[]; points: number; devices: number; buy: boolean; another?: boolean }) =>
  call<CloudView>(`/api/cloud/entries/${id}/shop`, shop);

export const orderCloud = (id: string, points: number, devices: number, add = false, shopId?: string | null) =>
  call<CloudView>(`/api/cloud/entries/${id}/order`, { points, devices, add, shopId });

/** اسم الفرع الذي يعمل عليه هذا الجهاز. */
export const renameCloudBranch = (session: DeviceSession, name: string) =>
  call<CloudAccountInfo>("/api/cloud/account/branch", { branchId: session.branchId, name }, deviceHeaders({ ...session, follower: true }));

/** «اشتراكي» من داخل البرنامج: مدير المحل على جهازه. */
export interface CloudAccountInfo {
  shop: CloudShop;
  pricePerDevice: number;
  maxCount: number;
  transferText?: string | null;
  receiptLink?: string | null;
  cancelLink?: string | null;
}

export const cloudAccount = (session: DeviceSession, order?: { points: number; devices: number; add: boolean }) =>
  call<CloudAccountInfo>(order ? "/api/cloud/account/order" : "/api/cloud/account", order, deviceHeaders({ ...session, follower: true }));

export interface CloudPoint {
  branchId: string;
  branchName: string;
}

export const cloudPoints = (id: string, shopId?: string | null, rename?: { branchId: string; name: string }) =>
  call<{ points: CloudPoint[] }>(`/api/cloud/entries/${id}/points${shopId && !rename ? `?shopId=${shopId}` : ""}`, rename && { ...rename, shopId }).then((answer) => answer.points);

/** جهاز في منتصف الشهر يُدفع عن الأيام الباقية (CloudRules.AddAmount). */
export const cloudAddAmount = (price: number, added: number, daysLeft: number) =>
  added <= 0 ? 0 : Math.min(price * added, Math.max(1, Math.ceil(price * added * Math.max(1, daysLeft) / 30)));

const devicesKey = "vellpos-shop-devices";

/** نقطة هذا الجهاز في كل محل فُتح عليه: من يتنقل بين محلاته يعود إلى نقطته، ولا تُسجَّل نقطة جديدة كل مرة. */
function rememberedDevices(): Record<string, DeviceSession | undefined> {
  try {
    return JSON.parse(localStorage.getItem(devicesKey) ?? "{}") ?? {};
  } catch {
    return {};
  }
}

/** يُحفظ الجهاز المفتوح الآن، والجهاز الذي يحل محله. */
export function rememberShopDevice(shopId: string | null | undefined, session: DeviceSession): void {
  const before = readFollowerDevice();
  try {
    localStorage.setItem(devicesKey, JSON.stringify({
      ...rememberedDevices(),
      ...(before?.businessId ? { [before.businessId]: before } : {}),
      [shopId ?? session.businessId]: session,
    }));
  } catch {
    // بلا تخزين: يُسأل عن الفرع من جديد.
  }
}

export function openCloudShop(id: string, body: { platform: string; shopId?: string; branchId?: string; replaceDeviceId?: string }): Promise<CloudOpened> {
  const linked = (body.shopId ? rememberedDevices()[body.shopId] : undefined) ?? readFollowerDevice();
  return call(`/api/cloud/entries/${id}/open`, body, linked ? deviceHeaders({ ...linked, follower: true }) : {});
}

/** null: الجهاز ليس لمحل سحابي، أو تعذر السؤال. */
export async function cloudNotice(session: DeviceSession): Promise<{ state: CloudShop["state"]; daysLeft?: number | null; until?: string | null; waiting: boolean } | null> {
  try {
    const response = await inBackground(() => fetch("/api/cloud/notice", { headers: deviceHeaders({ ...session, follower: true }), cache: "no-store" }));
    return response.status === 200 ? await response.json() : null;
  } catch {
    return null;
  }
}

/** تاريخ الخادم «2027-01-06» كما يقرأه الناس: 6/1/2027. */
export function cloudDay(date: string | null | undefined): string {
  const [year, month, day] = (date ?? "").slice(0, 10).split("-").map(Number);
  return day ? `${day}/${month}/${year}` : "";
}
