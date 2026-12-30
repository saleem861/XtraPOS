import { SetupClientError } from "./client";

/** صفحة البائع /vendor (المسار 1 من تصميم الشركات المتعددة). */
export type LicenseKind = "Central" | "Standalone";
export type LicenseStatus = "Unused" | "Active" | "Suspended" | "Expired";

export interface VendorLicense {
  licenseId: string;
  companyName: string;
  kind: LicenseKind;
  status: LicenseStatus;
  codeHint: string;
  maxBranches: number;
  maxDevices: number;
  usedBranches: number;
  usedDevices: number;
  expiresAt: string | null;
  note: string | null;
  centralServer: string | null;
  centralPort: number | null;
  centralDatabase: string | null;
  createdAt: string;
  activatedAt: string | null;
}

export interface VendorEvent {
  eventId: number;
  occurredAt: string;
  licenseId: string | null;
  companyName: string | null;
  eventType: string;
  detail: string | null;
  address: string | null;
}

export interface CentralFields {
  centralServer: string;
  centralPort: number | null;
  centralDatabase: string;
  centralUser: string;
  centralPassword: string;
}

export interface NewLicense extends CentralFields {
  companyName: string;
  kind: LicenseKind;
  maxBranches: number;
  maxDevices: number;
  expiresAt: string | null;
  note: string;
}

export interface IssuedLicense {
  licenseId: string;
  code: string;
  whatsAppText: string;
}

export interface CentralTest {
  ok: boolean;
  databaseExists: boolean;
  isCentral: boolean;
  canCreate: boolean;
  message: string;
}

export class VendorUnauthorizedError extends SetupClientError {}

async function message(response: Response, fallback: string): Promise<string> {
  try {
    const body = (await response.json()) as { message?: string };
    return body.message?.trim() || fallback;
  } catch {
    return fallback;
  }
}

export async function send<T>(url: string, init: RequestInit, fallback: string): Promise<T> {
  let response: Response;
  try {
    response = await fetch(url, { credentials: "same-origin", ...init });
  } catch {
    throw new SetupClientError("تعذر الاتصال بالموقع. تأكد من الإنترنت ثم أعد المحاولة.");
  }
  if (response.status === 401) throw new VendorUnauthorizedError(await message(response, "يرجى تسجيل دخول البائع."));
  if (!response.ok) throw new SetupClientError(await message(response, fallback));
  if (response.status === 204) return undefined as T;
  return (await response.json()) as T;
}

export const json = { "Content-Type": "application/json", Accept: "application/json" };
export const accept = { Accept: "application/json" };

/** الدور الغائب (خادم أقدم) = المالك، كما كانت الصفحة قبل حسابات المبيعات. */
export interface VendorMe {
  username: string;
  displayName?: string;
  role?: "Owner" | "Sales";
  mfa?: boolean;
  passkeys?: number;
  permissions?: string[];
}

export const vendorMe = () => send<VendorMe>("/api/vendor/me", { headers: accept }, "تعذر قراءة الجلسة.");

export const vendorLogin = (username: string, password: string) =>
  send<{ username: string; passkey?: { challenge: string; rpId: string; credentials: string[] } }>("/api/vendor/login", { method: "POST", headers: json, body: JSON.stringify({ username, password }) }, "تعذر الدخول.");

/** الخطوة الثانية لمن سجّل مفتاح حماية. */
export const vendorLoginPasskey = (answer: unknown) =>
  send<{ username: string }>("/api/vendor/login/passkey", { method: "POST", headers: json, body: JSON.stringify(answer) }, "تعذر الدخول بمفتاح الحماية.");

export const vendorLogout = () => send<void>("/api/vendor/logout", { method: "POST" }, "تعذر الخروج.");

export const listLicenses = () => send<VendorLicense[]>("/api/vendor/licenses", { headers: accept }, "تعذر قراءة التراخيص.");

export function issueLicense(input: NewLicense) {
  const central = input.kind === "Central";
  return send<IssuedLicense>(
    "/api/vendor/licenses",
    {
      method: "POST",
      headers: json,
      body: JSON.stringify({
        companyName: input.companyName.trim(),
        kind: input.kind,
        maxBranches: input.maxBranches,
        maxDevices: input.maxDevices,
        expiresAt: input.expiresAt || null,
        note: input.note.trim() || null,
        centralServer: central ? input.centralServer.trim() : null,
        centralPort: central ? input.centralPort : null,
        centralDatabase: central ? input.centralDatabase.trim() : null,
        centralUser: central ? input.centralUser.trim() : null,
        centralPassword: central ? input.centralPassword : null,
      }),
    },
    "تعذر إصدار الترخيص.",
  );
}

export const updateLicense = (licenseId: string, maxBranches: number, maxDevices: number, expiresAt: string | null, note: string, reason: string) =>
  send<void>(
    `/api/vendor/licenses/${licenseId}`,
    { method: "PUT", headers: json, body: JSON.stringify({ maxBranches, maxDevices, expiresAt: expiresAt || null, note: note.trim() || null, reason: reason.trim() }) },
    "تعذر حفظ التعديل.",
  );

/** رمز شركة مفعّلة (عرض أو تجديد) من صفحة البائع — المالك 4 ديسمبر. */
export interface VendorJoinCode {
  companyName: string;
  joinCode: string;
  renewed: boolean;
}

export const companyJoinCode = (licenseId: string) =>
  send<VendorJoinCode>(`/api/vendor/licenses/${licenseId}/join-code`, { method: "GET" }, "تعذر قراءة رمز الشركة.");

export const renewCompanyJoinCode = (licenseId: string) =>
  send<VendorJoinCode>(`/api/vendor/licenses/${licenseId}/join-code/renew`, { method: "POST" }, "تعذر تجديد رمز الشركة.");

/** QR ربط جهاز: تذكرة لجهاز واحد ولمدة قصيرة، يُربط بها الجهاز بلا اسم مدير ولا كلمة مرور. */
export interface VendorLinkQr {
  companyName: string;
  ticket: string;
  expiresAt: string;
}

export const createLinkQr = (licenseId: string) =>
  send<VendorLinkQr>(`/api/vendor/licenses/${licenseId}/link-qr`, { method: "POST" }, "تعذر إنشاء QR الربط.");

/** رابط QR: يفتح الموقع على الجهاز الجديد مباشرة على اختيار الفرع. */
export function linkQrUrl(ticket: string, origin: string = window.location.origin): string {
  return `${origin}/?link=${encodeURIComponent(ticket)}`;
}

/** أجهزة شركة الترخيص كما يعرفها الموقع (للتأكد أن كل نقطة حية مسجّلة وتتصل). */
export interface VendorDevice {
  deviceId: string;
  kind: "Computer" | "Phone" | string;
  name: string;
  posNumber: number | null;
  branchName: string | null;
  isActive: boolean;
  registeredAt: string;
  lastSeenAt: string | null;
  lastSeenIp: string | null;
  fingerprintBound: boolean;
  duplicateFlaggedAt: string | null;
  /** Used = يُحسب من حد الأجهزة، وما عداه لا يُحسب. */
  slotState?: "Used" | "Pending" | "Stopped" | "Removed" | string;
}

export const listDevices = (licenseId: string) =>
  send<VendorDevice[]>(`/api/vendor/licenses/${licenseId}/devices`, { headers: accept }, "تعذر قراءة الأجهزة.");

export const setSuspended = (licenseId: string, suspended: boolean, reason: string) =>
  send<void>(`/api/vendor/licenses/${licenseId}/${suspended ? "suspend" : "resume"}?reason=${encodeURIComponent(reason.trim())}`, { method: "POST" }, "تعذر تنفيذ الطلب.");

export const testCentral = (fields: CentralFields) =>
  send<CentralTest>(
    "/api/vendor/central-test",
    {
      method: "POST",
      headers: json,
      body: JSON.stringify({
        server: fields.centralServer.trim(),
        port: fields.centralPort,
        database: fields.centralDatabase.trim(),
        user: fields.centralUser.trim(),
        password: fields.centralPassword,
      }),
    },
    "تعذر اختبار الاتصال.",
  );

export const listEvents = () => send<VendorEvent[]>("/api/vendor/events?take=200", { headers: accept }, "تعذر قراءة السجل.");

export const statusLabel: Record<LicenseStatus, string> = {
  Unused: "لم يُفعّل",
  Active: "فعّال",
  Suspended: "موقوف",
  Expired: "منتهٍ",
};

export const kindLabel: Record<LicenseKind, string> = {
  Central: "مركزي",
  Standalone: "مستقل",
};

export const eventLabel: Record<string, string> = {
  VendorLogin: "دخول البائع",
  VendorLoginFailed: "محاولة دخول فاشلة",
  LicenseIssued: "إصدار ترخيص",
  LicenseUpdated: "تعديل ترخيص",
  LicenseSuspended: "إيقاف ترخيص",
  LicenseResumed: "استئناف ترخيص",
  LicenseActivated: "تفعيل ترخيص",
  EulaAccepted: "موافقة على اتفاقية الترخيص",
  PhoneRegistered: "ربط موبايل",
  LicenseCodeRejected: "رمز ترخيص خاطئ",
  ActivationCentralMismatch: "تفعيل مرفوض: قاعدة مركز مختلفة",
  ActivationOverLimit: "تفعيل مرفوض: فوق الحد",
  JoinCodeRenewed: "تجديد رمز الشركة",
  JoinCodeViewedByVendor: "عرض رمز الشركة (البائع)",
  DeviceLinkQrIssued: "QR ربط جهاز (البائع)",
  JoinCodeRenewedByVendor: "تجديد رمز الشركة (البائع)",
  ComputerRegistered: "تسجيل حاسوب تلقائياً",
  FingerprintMismatch: "بصمة جهاز مختلفة",
  LimitReached: "رفض: حد الترخيص",
  PortalOtpBlocked: "حظر مؤقت: طلبات رموز كثيرة",
  PortalIdentityLinked: "ربط وسيلة دخول (عميل)",
  PortalPhoneChanged: "تغيير هاتف (عميل)",
  PortalDeviceStopped: "إيقاف جهاز (العميل)",
  PortalDeviceResumed: "تشغيل جهاز (العميل)",
  VendorPasskeyAdded: "إضافة مفتاح حماية",
  VendorPasskeyRemoved: "حذف مفتاح حماية",
  VendorPasskeysReset: "إعادة ضبط مفاتيح الحماية",
};
