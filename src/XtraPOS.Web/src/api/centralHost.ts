import type { CurrentUser, DeviceSession, SetupStreamEvent } from "../types/setup";
import { deviceHeaders, readSetupStream, DeviceStoppedError, SetupClientError } from "./client";
import { isGatewayFailure } from "../offline/connection";
import { offlinePasskeys, rememberPasskeyLogin } from "../offline/offlineLogin";

/** لم يصل الطلب إلى خادم المركز (لا إنترنت، أو الموقع متوقف)، لا رفض منه: الجهاز التابع يكمل من المحفوظ. */
export class CentralUnreachableError extends SetupClientError {
  constructor() {
    super("تعذر الاتصال بخادم المركز. تأكد من الإنترنت ثم أعد المحاولة.");
  }
}

/** شبكة ضعيفة تُبقي الطلب معلقاً: بعد المهلة يُعدّ الخادم غير متاح. */
export function orUnreachable<T>(work: Promise<T>, ms = 6000): Promise<T> {
  let timer = 0;
  return Promise.race([
    work,
    new Promise<never>((_, reject) => { timer = window.setTimeout(() => reject(new CentralUnreachableError()), ms); }),
  ]).finally(() => window.clearTimeout(timer));
}

/** الملاحظة 21: خادم المركز الذي يتصل به الموبايل «الجهاز التابع» مباشرة. */
export interface CentralHostStatus {
  mode: "CentralHost";
  configured: boolean;
  publicOrigin: string | null;
  databaseName: string | null;
  setupTokenPending: boolean;
  /** الموقع العام: الموبايل الجديد يُربط برمز شركته (مركز كل شركة من ترخيصها). */
  companyJoin?: boolean;
  /** الموقع العام: دخول الموظف برقم موبايله ورسالة واتساب متاح. */
  staffEntry?: boolean;
}

export interface CentralHostSetupInput {
  setupToken?: string;
  adminUsername?: string;
  adminPassword?: string;
  server: string;
  port: number | null;
  databaseName: string;
  username: string;
  password: string;
  publicOrigin: string;
}

export interface PairingBranch {
  branchId: string;
  branchName: string;
  businessName: string;
}

/** نقطة تابعة سابقة يعود إليها الجهاز بنفس الرقم والاسم. */
export interface PreviousPoint {
  deviceId: string;
  branchId: string;
  branchName: string;
  posNumber: number;
  deviceName: string;
  computer: boolean;
  lastSeenAt: string | null;
  lastUserName: string | null;
  /** آخر من دخل عليها هو من يربط الآن. */
  mine: boolean;
}

export interface Pairing {
  pairingToken: string;
  nextPosNumber: number;
  branches: PairingBranch[];
  previous?: PreviousPoint[];
  /** رمز الشركة الذي بدأ به الربط (يُرسل مع تسجيل الجهاز ليصل لمركز نفس الشركة). */
  joinCode?: string;
  /** اسم الشركة (يأتي مع QR ربط الجهاز). */
  companyName?: string;
}

/** رأس رمز الشركة: يحدد مركز الشركة قبل أن يُربط الجهاز. */
export const COMPANY_JOIN_HEADER = "X-Company-Join";

/** رمز الشركة من رابط QR (‎/?join=XJ-…‎)، إن وُجد. */
export function joinCodeFromUrl(search: string = window.location.search): string {
  try {
    return (new URLSearchParams(search).get("join") ?? "").trim().toUpperCase().slice(0, 20);
  } catch {
    return "";
  }
}

/** QR ربط الجهاز من صفحة البائع (‎/?link=XQ-…‎). حروفه كما هي (لا تُكبّر). */
export function linkTicketFromUrl(search: string = window.location.search): string {
  try {
    const value = (new URLSearchParams(search).get("link") ?? "").trim();
    return /^XQ-[A-Za-z0-9_-]{16,64}$/.test(value) ? value : "";
  } catch {
    return "";
  }
}

/** يُزال الرمز من شريط العنوان بعد استعماله، فلا يُعاد عند التحديث. */
export function clearLinkTicketFromUrl(): void {
  try {
    const url = new URL(window.location.href);
    if (!url.searchParams.has("link")) return;
    url.searchParams.delete("link");
    window.history.replaceState(window.history.state, "", url.pathname + url.search + url.hash);
  } catch {
    // لا شيء: الرمز لمرة واحدة على الخادم على أي حال.
  }
}

/** موبايل جديد: رمز الشركة ← اسمها. */
export function findCompany(joinCode: string): Promise<{ companyName: string }> {
  return send(
    "/api/central-host/company",
    { method: "POST", headers: json, body: JSON.stringify({ joinCode }) },
    "تعذر التحقق من رمز الشركة.",
  );
}

export interface ManualCentralInput {
  server: string;
  port?: number;
  databaseName: string;
  username: string;
  password: string;
}

/**
 * «فرع تابع»: إدخال المركز يدوياً بدل رمز الترخيص. الرد اسم الشركة وتذكرة قصيرة (XT-)
 * تُرسل مكان رمز الشركة في دخول المدير وتسجيل النقطة.
 */
export function findCentralManually(input: ManualCentralInput): Promise<{ companyName: string; joinCode: string }> {
  return send(
    "/api/central-host/company/manual",
    { method: "POST", headers: json, body: JSON.stringify(input) },
    "تعذر التحقق من المركز.",
  );
}

const DEVICE_KEY = "xtrapos.centralHost.device";

async function message(response: Response, fallback: string): Promise<string> {
  try {
    const body = (await response.json()) as { message?: string };
    return body.message?.trim() || fallback;
  } catch {
    return fallback;
  }
}

async function send<T>(url: string, init: RequestInit, fallback: string): Promise<T> {
  let response: Response;
  try {
    response = await fetch(url, init);
  } catch {
    throw new CentralUnreachableError();
  }
  if (isGatewayFailure(response.status)) throw new CentralUnreachableError();
  if (!response.ok) throw new (response.status === 423 ? DeviceStoppedError : SetupClientError)(await message(response, fallback));
  if (response.status === 204) return undefined as T;
  return (await response.json()) as T;
}

const json = { "Content-Type": "application/json", Accept: "application/json" };

export function getCentralHostStatus(): Promise<CentralHostStatus> {
  return send("/api/central-host/status", { headers: { Accept: "application/json" } }, "تعذر قراءة حالة خادم المركز.");
}

export function saveCentralHostSetup(input: CentralHostSetupInput): Promise<{ configured: boolean; publicOrigin: string }> {
  return send("/api/central-host/setup", { method: "POST", headers: json, body: JSON.stringify(input) }, "تعذر حفظ إعداد المركز.");
}

function joinHeaders(joinCode?: string): Record<string, string> {
  return joinCode ? { ...json, [COMPANY_JOIN_HEADER]: joinCode } : json;
}

export async function startPairing(username: string, password: string, joinCode?: string): Promise<Pairing> {
  const pairing = await send<Pairing>(
    "/api/central-host/pairing",
    { method: "POST", headers: joinHeaders(joinCode), body: JSON.stringify({ username, password }) },
    "تعذر دخول المدير.",
  );
  return joinCode ? { ...pairing, joinCode } : pairing;
}

/** QR ربط الجهاز: رمز ربط كمدير المركز بلا اسم ولا كلمة مرور (لجهاز واحد). */
export async function startPairingByLink(ticket: string): Promise<Pairing> {
  const pairing = await send<Pairing>(
    "/api/central-host/pairing/link",
    { method: "POST", headers: joinHeaders(ticket), body: "{}" },
    "تعذر فتح رمز QR.",
  );
  return { ...pairing, joinCode: ticket };
}

export function registerFollower(
  pairingToken: string,
  branchId: string,
  deviceName: string,
  platform: string,
  joinCode?: string,
  posNumber?: number,
): Promise<DeviceSession> {
  return send(
    "/api/central-host/devices",
    { method: "POST", headers: joinHeaders(joinCode), body: JSON.stringify({ pairingToken, branchId, deviceName, platform, posNumber }) },
    "تعذر ربط هذا الجهاز.",
  );
}

/** يرجع الجهاز إلى نقطته السابقة: نفس الرقم والاسم والحركات، بلا نقطة جديدة. */
export function returnToPoint(pairingToken: string, point: PreviousPoint, platform: string, joinCode?: string): Promise<DeviceSession> {
  return send(
    "/api/central-host/devices",
    { method: "POST", headers: joinHeaders(joinCode), body: JSON.stringify({ pairingToken, branchId: point.branchId, previousDeviceId: point.deviceId, platform }) },
    "تعذر الرجوع إلى هذه النقطة.",
  );
}

/** ضاع الربط من تخزين المتصفح: يعود من كوكي الجهاز إن بقيت. null: لا شيء محفوظ، فيُكمل الإعداد. */
export async function restoreFollowerDevice(): Promise<DeviceSession | null> {
  return (await send<DeviceSession | undefined>("/api/central-host/devices/restore", { method: "POST", headers: json, body: "{}" }, "تعذر التحقق من هذا الجهاز.")) ?? null;
}

/** «إنشاء قاعدة بيانات خاصة (جهاز مبيعات وفوترة)»: كاونتر جديد للفرع بقاعدة محلية على هذا الحاسوب. */
export interface CounterDatabaseInput {
  pairingToken: string;
  branchId: string;
  posNumber: number;
  posName: string;
  branchAgentId: string;
  branchInstance: string;
  branchDatabaseName: string;
}

export async function createCounterDatabase(
  input: CounterDatabaseInput,
  joinCode: string | undefined,
  onEvent: (event: SetupStreamEvent) => void,
): Promise<void> {
  let response: Response;
  try {
    response = await fetch("/api/central-host/counter-database", {
      method: "POST",
      headers: { ...joinHeaders(joinCode), Accept: "application/x-ndjson" },
      body: JSON.stringify(input),
    });
  } catch {
    throw new SetupClientError("تعذر الاتصال بالموقع. تأكد من الإنترنت ثم أعد المحاولة.");
  }
  await readSetupStream(response, onEvent);
}

/** «إعادة تهيئة النقطة» على النقطة التابعة: مدير مسجّل الدخول يلغي ربط هذا الجهاز ويحرّر رقم نقطته. */
export async function releaseFollowerDevice(session: DeviceSession): Promise<void> {
  await send(
    "/api/central-host/devices/current/release",
    { method: "POST", headers: { ...json, ...deviceHeaders(session) }, body: "{}" },
    "تعذر إعادة تهيئة هذه النقطة.",
  );
}

/** null: الجهاز غير مربوط أو أُلغي ربطه. */
export async function currentFollower(session: DeviceSession): Promise<DeviceSession | null> {
  let response: Response;
  try {
    response = await fetch("/api/central-host/devices/current", { headers: { ...deviceHeaders(session), Accept: "application/json" } });
  } catch {
    throw new CentralUnreachableError();
  }
  if (isGatewayFailure(response.status)) throw new CentralUnreachableError();
  if (response.status === 401) return null;
  if (!response.ok) throw new (response.status === 423 ? DeviceStoppedError : SetupClientError)(await message(response, "تعذر التحقق من هذا الجهاز."));
  return (await response.json()) as DeviceSession;
}

export async function followerLogin(session: DeviceSession, username: string, password: string): Promise<CurrentUser> {
  const body = await send<{ user: CurrentUser }>(
    "/api/central-host/auth/login",
    { method: "POST", headers: { ...json, ...deviceHeaders(session) }, body: JSON.stringify({ username, password }) },
    "تعذر تسجيل الدخول.",
  );
  return body.user;
}

export async function followerMe(session: DeviceSession): Promise<CurrentUser | null> {
  let response: Response;
  try {
    response = await fetch("/api/central-host/auth/me", { headers: { ...deviceHeaders(session), Accept: "application/json" } });
  } catch {
    throw new CentralUnreachableError();
  }
  if (isGatewayFailure(response.status)) throw new CentralUnreachableError();
  if (!response.ok) return null;
  return (await response.json()) as CurrentUser;
}

export async function followerLogout(session: DeviceSession): Promise<void> {
  await fetch("/api/central-host/auth/logout", { method: "POST", headers: deviceHeaders(session) }).catch(() => undefined);
}

export function readFollowerDevice(): DeviceSession | null {
  try {
    const raw = localStorage.getItem(DEVICE_KEY);
    if (!raw) return null;
    const value = JSON.parse(raw) as DeviceSession;
    return value?.deviceId && value?.deviceToken ? value : null;
  } catch {
    return null;
  }
}

export function saveFollowerDevice(session: DeviceSession): void {
  try {
    localStorage.setItem(DEVICE_KEY, JSON.stringify(session));
  } catch {
    // التخزين غير متاح: يبقى الربط لهذه الجلسة فقط.
  }
}

export function clearFollowerDevice(): void {
  try {
    localStorage.removeItem(DEVICE_KEY);
  } catch {
    // لا شيء.
  }
}

// ------------------------------------------------------------------
// الدخول بالبصمة على الموبايل (WebAuthn، كما في تطبيق الجرد القديم)
// ------------------------------------------------------------------

const PASSKEY_KEY = (deviceId: string) => `xtrapos.centralHost.passkey.${deviceId}`;
const PASSKEY_DISMISSED_KEY = (deviceId: string) => `xtrapos.centralHost.passkeyDismissed.${deviceId}`;

export function toBase64Url(buffer: ArrayBuffer): string {
  const bytes = new Uint8Array(buffer);
  let text = "";
  for (const byte of bytes) text += String.fromCharCode(byte);
  return btoa(text).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

export function fromBase64Url(value: string): ArrayBuffer {
  const padded = value.replace(/-/g, "+").replace(/_/g, "/").padEnd(Math.ceil(value.length / 4) * 4, "=");
  const text = atob(padded);
  const bytes = new Uint8Array(text.length);
  for (let index = 0; index < text.length; index += 1) bytes[index] = text.charCodeAt(index);
  return bytes.buffer;
}

/** هل يدعم هذا الجهاز البصمة أو الوجه (مُصادِق الجهاز مع تأكيد المستخدم)؟ */
export async function fingerprintSupported(): Promise<boolean> {
  try {
    if (typeof window === "undefined" || !window.PublicKeyCredential || !navigator.credentials) return false;
    return await PublicKeyCredential.isUserVerifyingPlatformAuthenticatorAvailable();
  } catch {
    return false;
  }
}

/** اسم من فعّل البصمة على هذا الموبايل (يظهر على زر الدخول)، أو null. */
export function fingerprintOwner(deviceId: string): string | null {
  try {
    return localStorage.getItem(PASSKEY_KEY(deviceId));
  } catch {
    return null;
  }
}

export function fingerprintDismissed(deviceId: string): boolean {
  try {
    return localStorage.getItem(PASSKEY_DISMISSED_KEY(deviceId)) === "1";
  } catch {
    return false;
  }
}

export function dismissFingerprint(deviceId: string): void {
  try {
    localStorage.setItem(PASSKEY_DISMISSED_KEY(deviceId), "1");
  } catch {
    // لا شيء.
  }
}

function forgetFingerprint(deviceId: string): void {
  try {
    localStorage.removeItem(PASSKEY_KEY(deviceId));
  } catch {
    // لا شيء.
  }
}

/** بعد الدخول بكلمة المرور: تسجيل بصمة هذا الموبايل لهذا المستخدم. */
export async function enableFingerprint(session: DeviceSession, user?: CurrentUser): Promise<void> {
  const options = await send<{ challenge: string; rpId: string; userHandle: string; userName: string; displayName: string }>(
    "/api/central-host/passkey/register/options",
    { method: "POST", headers: { ...json, ...deviceHeaders(session) }, body: "{}" },
    "تعذر بدء تفعيل البصمة.",
  );
  let credential: PublicKeyCredential | null;
  try {
    credential = (await navigator.credentials.create({
      publicKey: {
        challenge: fromBase64Url(options.challenge),
        rp: { id: options.rpId, name: "VellPOS" },
        user: { id: fromBase64Url(options.userHandle), name: options.userName, displayName: options.displayName },
        pubKeyCredParams: [{ type: "public-key", alg: -7 }],
        authenticatorSelection: { authenticatorAttachment: "platform", userVerification: "required", residentKey: "discouraged" },
        attestation: "none",
        timeout: 60000,
      },
    })) as PublicKeyCredential | null;
  } catch {
    throw new SetupClientError("لم يُفعَّل الدخول بالبصمة. أعد المحاولة.");
  }
  if (!credential) throw new SetupClientError("لم يُفعَّل الدخول بالبصمة.");
  const response = credential.response as AuthenticatorAttestationResponse;
  await send(
    "/api/central-host/passkey/register",
    {
      method: "POST",
      headers: { ...json, ...deviceHeaders(session) },
      body: JSON.stringify({
        challenge: options.challenge,
        clientDataJSON: toBase64Url(response.clientDataJSON),
        attestationObject: toBase64Url(response.attestationObject),
      }),
    },
    "تعذر تفعيل الدخول بالبصمة.",
  );
  // البصمة نفسها تفتح البرنامج دون اتصال.
  if (user) await rememberPasskeyLogin(session.deviceId, toBase64Url(credential.rawId), user).catch(() => undefined);
  try {
    localStorage.setItem(PASSKEY_KEY(session.deviceId), options.displayName || options.userName);
  } catch {
    // لا شيء.
  }
}

/** الدخول بالبصمة على هذا الموبايل. */
export async function fingerprintLogin(session: DeviceSession): Promise<CurrentUser> {
  let options: { challenge: string; rpId: string; credentials: string[] };
  try {
    options = await send("/api/central-host/passkey/login/options", { method: "POST", headers: { ...json, ...deviceHeaders(session) }, body: "{}" }, "تعذر الدخول بالبصمة.");
  } catch (error) {
    // لا اتصال ليس رفضاً: يبقى زر البصمة.
    if (!(error instanceof CentralUnreachableError)) forgetFingerprint(session.deviceId);
    throw error;
  }
  let credential: PublicKeyCredential | null;
  try {
    credential = (await navigator.credentials.get({
      publicKey: {
        challenge: fromBase64Url(options.challenge),
        rpId: options.rpId,
        allowCredentials: options.credentials.map((id) => ({ type: "public-key" as const, id: fromBase64Url(id) })),
        userVerification: "required",
        timeout: 60000,
      },
    })) as PublicKeyCredential | null;
  } catch {
    throw new SetupClientError("لم يتم التحقق بالبصمة. أعد المحاولة أو ادخل بكلمة المرور.");
  }
  if (!credential) throw new SetupClientError("لم يتم التحقق بالبصمة.");
  const response = credential.response as AuthenticatorAssertionResponse;
  const body = await send<{ user: CurrentUser }>(
    "/api/central-host/passkey/login",
    {
      method: "POST",
      headers: { ...json, ...deviceHeaders(session) },
      body: JSON.stringify({
        challenge: options.challenge,
        credentialId: toBase64Url(credential.rawId),
        clientDataJSON: toBase64Url(response.clientDataJSON),
        authenticatorData: toBase64Url(response.authenticatorData),
        signature: toBase64Url(response.signature),
      }),
    },
    "تعذر الدخول بالبصمة.",
  );
  await rememberPasskeyLogin(session.deviceId, toBase64Url(credential.rawId), body.user).catch(() => undefined);
  return body.user;
}

/**
 * الدخول بالبصمة دون اتصال: الجهاز نفسه يتحقق من البصمة أو الوجه (WebAuthn، بلا خادم)، ويُقبل فقط مفتاح
 * دخل به المستخدم على هذا الجهاز وهو متصل خلال آخر 7 أيام. null: لا بصمة محفوظة صالحة.
 */
export async function offlineFingerprintLogin(session: DeviceSession): Promise<CurrentUser | null> {
  const known = await offlinePasskeys(session.deviceId);
  if (known.length === 0) return null;
  const challenge = crypto.getRandomValues(new Uint8Array(32));
  let credential: PublicKeyCredential | null;
  try {
    credential = (await navigator.credentials.get({
      publicKey: {
        challenge,
        allowCredentials: known.map((entry) => ({ type: "public-key" as const, id: fromBase64Url(entry.credentialId) })),
        userVerification: "required",
        timeout: 60000,
      },
    })) as PublicKeyCredential | null;
  } catch {
    throw new SetupClientError("لم يتم التحقق بالبصمة. أعد المحاولة أو ادخل بكلمة المرور.");
  }
  if (!credential) throw new SetupClientError("لم يتم التحقق بالبصمة.");
  const response = credential.response as AuthenticatorAssertionResponse;
  const client = JSON.parse(new TextDecoder().decode(response.clientDataJSON)) as { type?: string; challenge?: string; origin?: string };
  // البايت 32: الإشارة 0x04 = تحقق الجهاز من المستخدم نفسه (بصمة أو وجه أو قفل الشاشة).
  const verified = (new Uint8Array(response.authenticatorData)[32] & 0x04) !== 0;
  const id = toBase64Url(credential.rawId);
  const match = known.find((entry) => entry.credentialId === id);
  if (!match || !verified || client.type !== "webauthn.get" || client.challenge !== toBase64Url(challenge.buffer) || client.origin !== window.location.origin) {
    throw new SetupClientError("لم يتم التحقق بالبصمة. أعد المحاولة أو ادخل بكلمة المرور.");
  }
  return match.user;
}

/** iPhone في Safari: رمز لمرة واحدة تحمله الأيقونة المثبتة لتأخذ ربط هذا الجهاز. */
export async function requestInstallTicket(session: DeviceSession): Promise<string> {
  const body = await send<{ code: string }>(
    "/api/central-host/devices/current/install-ticket",
    { method: "POST", headers: { ...json, ...deviceHeaders(session) }, body: "{}" },
    "تعذر تجهيز التثبيت.",
  );
  return body.code;
}

/** أول فتح للأيقونة المثبتة على iPhone: الرمز يُستبدل بمعرّف الجهاز ومفتاحه (مرة واحدة). */
export async function redeemInstallTicket(code: string): Promise<{ deviceId: string; deviceToken: string } | null> {
  try {
    const response = await fetch(`/api/central-host/install/${encodeURIComponent(code)}`, { method: "POST", headers: json, body: "{}" });
    if (!response.ok) return null;
    const body = (await response.json()) as { deviceId?: string; deviceToken?: string };
    return body.deviceId && body.deviceToken ? { deviceId: body.deviceId, deviceToken: body.deviceToken } : null;
  } catch {
    return null;
  }
}
