/** واجهة بوابة الاشتراك ‎/account. النصوص والأسعار والحالات كلها من الخادم. */
export type Language = "ar" | "en";

export interface PortalConfig {
  enabled: boolean;
  providers: string[];
  otpChannels: string[];
  payments: boolean;
  emailRequired: boolean;
  supportPhone?: string;
}

export interface Plan {
  planId: string;
  nameAr: string;
  nameEn: string;
  kind: "Central" | "Standalone";
  months: number;
  currency: string;
  priceMinor: number;
  includedBranches: number;
  includedDevices: number;
  maxBranches: number;
  maxDevices: number;
  extraBranchMinor: number;
  extraDeviceMinor: number;
  setupMinor: number;
  featuresAr?: string;
  featuresEn?: string;
  isActive: boolean;
  sortOrder: number;
}

export interface Quote {
  orderType: OrderType;
  currency: string;
  months: number;
  branches: number;
  devices: number;
  planMinor: number;
  extraBranchesMinor: number;
  extraDevicesMinor: number;
  setupMinor: number;
  discountMinor: number;
  offerName?: string;
  totalMinor: number;
}

export type OrderType = "New" | "Renewal" | "Upgrade";

export interface OrderInput {
  orderType: OrderType;
  planId?: string;
  subscriptionId?: string;
  branches: number;
  devices: number;
  withSetup: boolean;
  offerCode?: string;
  companyName?: string;
  email?: string;
  salesLink?: string;
}

export interface Order {
  orderId: string;
  orderNumber: number;
  orderType: OrderType;
  status: "AwaitingPayment" | "Paid" | "Fulfilled" | "Refunded";
  paymentStatus?: string;
  companyName: string;
  planNameAr: string;
  planNameEn: string;
  branches: number;
  devices: number;
  months: number;
  amountMinor: number;
  currency: string;
  quote: Quote;
  createdAt: string;
  paidAt?: string;
  subscriptionId?: string;
  canPay: boolean;
  delayed: boolean;
}

export interface Subscription {
  subscriptionId: string;
  companyName: string;
  kind: "Central" | "Standalone";
  status: "Unused" | "Active" | "Suspended" | "Expired";
  expiresAt?: string;
  daysLeft?: number;
  maxBranches: number;
  maxDevices: number;
  usedBranches: number;
  usedDevices: number;
  planId?: string;
  planNameAr?: string;
  planNameEn?: string;
  activated: boolean;
}

export interface PortalDevice {
  deviceId: string;
  name: string;
  kind: string;
  branchName?: string;
  active: boolean;
  canResume: boolean;
  lastSeenAt?: string;
}

export interface Profile {
  email?: string;
  notifyChannel: "WhatsApp" | "Sms" | "Email" | "None";
  language: Language;
  phone?: string;
  identities: Array<{ provider: string; display?: string }>;
  passkeys: number;
  sessions: number;
}

export interface Me {
  profile: Profile;
  notices: Array<{ noticeId: number; kind: string; companyName?: string; dueDate?: string; createdAt: string }>;
  fresh: boolean;
}

export interface OtpTicket {
  challengeId: string;
  expiresAt: string;
  resendAfterSeconds: number;
  phone: string;
  channel: string;
}

export interface CheckoutTicket {
  orderId: string;
  orderNumber: number;
  checkoutUrl: string;
}

export class PortalError extends Error {
  readonly code: string;
  readonly status: number;
  readonly data: Record<string, unknown>;

  constructor(code: string, message: string, status: number, data?: Record<string, unknown> | null) {
    super(message);
    this.code = code;
    this.status = status;
    this.data = data ?? {};
  }
}

let language: Language = "ar";
export function setApiLanguage(next: Language) {
  language = next;
}

async function send<T>(method: string, path: string, body?: unknown): Promise<T> {
  let response: Response;
  try {
    response = await fetch("/api/account" + path, {
      method,
      credentials: "same-origin",
      headers: { Accept: "application/json", "X-Portal-Language": language, ...(body === undefined ? {} : { "Content-Type": "application/json" }) },
      body: body === undefined ? undefined : JSON.stringify(body),
    });
  } catch {
    throw new PortalError("NETWORK", language === "en" ? "No connection. Check the internet and try again." : "لا اتصال. تأكد من الإنترنت ثم أعد المحاولة.", 0);
  }
  const text = await response.text();
  let value: unknown = undefined;
  try {
    value = text ? JSON.parse(text) : undefined;
  } catch {
    value = undefined;
  }
  if (!response.ok) {
    const problem = (value ?? {}) as { code?: string; message?: string; data?: Record<string, unknown> };
    throw new PortalError(problem.code ?? "SERVER", problem.message ?? (language === "en" ? "Something went wrong. Try again shortly." : "حدث خلل. حاول بعد قليل."), response.status, problem.data);
  }
  return value as T;
}

export const portal = {
  config: () => send<PortalConfig>("GET", "/config"),
  plans: () => send<Plan[]>("GET", "/plans"),
  quote: (input: OrderInput) => send<Quote>("POST", "/quote", { ...input, idempotencyKey: "00000000-0000-0000-0000-000000000000", expectedAmountMinor: 0 }),
  offer: (token: string) => send<{ companyName: string; planId?: string; branches?: number; devices?: number }>("GET", `/offer/${encodeURIComponent(token)}`),
  sendCode: (input: { purpose?: string; phone?: string; country?: string; channel: string }) => send<OtpTicket>("POST", "/otp/send", input),
  verifyCode: (input: { purpose?: string; challengeId: string; code: string }) => send<void>("POST", "/otp/verify", input),
  me: () => send<Me>("GET", "/me"),
  saveMe: (input: { email?: string; notifyChannel: string; language: Language }) => send<void>("PUT", "/me", input),
  logout: () => send<void>("POST", "/logout"),
  logoutOthers: () => send<void>("POST", "/logout-others"),
  passkeyLoginOptions: () => send<{ challenge: string; rpId: string }>("POST", "/passkeys/login-options"),
  passkeyLogin: (answer: unknown) => send<void>("POST", "/passkeys/login", answer),
  passkeyOptions: () => send<{ challenge: string; rpId: string; userId: string }>("POST", "/passkeys/options"),
  passkeySave: (answer: unknown) => send<void>("POST", "/passkeys", answer),
  passkeyRemove: () => send<void>("DELETE", "/passkeys"),
  subscriptions: () => send<Subscription[]>("GET", "/subscriptions"),
  code: (id: string) => send<{ code: string; expiresAt: string }>("POST", `/subscriptions/${id}/code`),
  devices: (id: string) => send<PortalDevice[]>("GET", `/subscriptions/${id}/devices`),
  setDevice: (id: string, deviceId: string, active: boolean) => send<void>("POST", `/subscriptions/${id}/devices/${deviceId}/${active ? "resume" : "stop"}`),
  transfer: (id: string) => send<{ url: string; expiresAt: string }>("POST", `/subscriptions/${id}/transfer`),
  claim: (token: string) => send<{ companyName: string }>("POST", "/claim", { token }),
  order: (input: OrderInput & { idempotencyKey: string; expectedAmountMinor: number; expectedCurrency: string }) => send<CheckoutTicket>("POST", "/orders", input),
  orders: () => send<Order[]>("GET", "/orders"),
  orderById: (id: string) => send<Order>("GET", `/orders/${id}`),
  pay: (id: string) => send<CheckoutTicket>("POST", `/orders/${id}/pay`),
};
