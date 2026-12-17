import type { DeviceSession } from "../types/setup";
import { deviceHeaders, SetupClientError } from "./client";
import { parseAmount } from "./purchases";

export type TransferStatus = "Draft" | "InTransit" | "Received";

export interface TransferBranch {
  branchId: string;
  branchName: string;
  isCurrent: boolean;
}

/** نقطة بيع في فرع: نقطة الاستلام التي يختارها المرسِل. */
export interface TransferPoint {
  branchId: string;
  posNumber: number;
  posName: string;
}

export interface TransferSetup {
  currentBranchId: string;
  currentPosNumber: number;
  points: TransferPoint[];
  requireReceipt: boolean;
  canManageSettings: boolean;
  branches: TransferBranch[];
}

/** صنف من البحث: كميته لدى الفرع المرسِل بوحدته، ووحدته الداخلية إن كان عبوة. */
export interface TransferItemInfo {
  itemId: string;
  itemNumber: string;
  itemName: string;
  valid: boolean;
  ownerItemNumber: string;
  ownerItemName: string;
  unitsPerItem: number;
  onHand: number | null;
}

export interface TransferHeader {
  transferId: string;
  transferNumber: number;
  fromBranchId: string;
  fromBranchName: string;
  toBranchId: string;
  toBranchName: string;
  toPosNumber: number | null;
  toPosName: string | null;
  status: TransferStatus;
  statusText: string;
  requiresReceipt: boolean;
  notes: string | null;
  totalQuantity: number;
  lineCount: number;
  hasDifference: boolean;
  everSent: boolean;
  createdAt: string;
  createdByName: string | null;
  sentAt: string | null;
  sentByName: string | null;
  receivedAt: string | null;
  receivedByName: string | null;
  pendingPostings: number;
  failedMessage: string | null;
  canReceive: boolean;
}

export interface TransferLine {
  lineId: string;
  lineNumber: number;
  itemId: string;
  itemNumber: string;
  itemName: string;
  quantity: number;
  receivedQuantity: number | null;
  unitsPerItem: number;
  ownerItemNumber: string;
  ownerItemName: string;
  fromQuantity: number;
  toQuantity: number;
  fromBefore: number | null;
  fromAfter: number | null;
  toBefore: number | null;
  toAfter: number | null;
}

export interface TransferDetail {
  transfer: TransferHeader;
  lines: TransferLine[];
}

export interface TransferSummary {
  transferId: string;
  transferNumber: number;
  createdAt: string;
  fromBranchId: string;
  fromBranchName: string;
  toBranchId: string;
  toBranchName: string;
  status: TransferStatus;
  statusText: string;
  requiresReceipt: boolean;
  totalQuantity: number;
  lineCount: number;
  hasDifference: boolean;
  createdByName: string | null;
  sentAt: string | null;
  sentByName: string | null;
  receivedAt: string | null;
  receivedByName: string | null;
  notes: string | null;
  waitingBranches: number;
  toPosNumber?: number | null;
  toPosName?: string | null;
}

export interface TransferFilters {
  from: string;
  to: string;
  /** الفرع المرسِل («من فرع»)، فارغ = كل الفروع. */
  fromBranchId: string;
  /** الفرع المستلِم («إلى فرع»)، فارغ = كل الفروع. */
  toBranchId: string;
  status: "" | TransferStatus;
}

export interface TransferSettings {
  requireReceipt: boolean;
  updatedAt: string | null;
  updatedByName: string | null;
  canManage: boolean;
}

export interface SaveTransferRequest {
  transferId: string | null;
  fromBranchId: string;
  toBranchId: string;
  toPosNumber: number | null;
  notes: string;
  lines: { itemId: string; quantity: number }[];
}

/** ما يُحفظ على هذا الجهاز من تحويل لم يصل الخادم بعد (الحفظ التلقائي). */
export interface TransferDraftBackup {
  transferId: string | null;
  transferNumber: number | null;
  fromBranchId: string;
  toBranchId: string;
  toPosNumber?: number | null;
  notes: string;
  lines: TransferDraftLine[];
}

/** سطر في الشاشة: الصنف، والكمية كما كُتبت، والكمية المستلمة عند الاستلام. */
export interface TransferDraftLine {
  key: string;
  itemId: string;
  itemNumber: string;
  itemName: string;
  unitsPerItem: number;
  ownerItemNumber: string;
  quantity: string;
  received: string;
}

export const TRANSFER_STATUS_TEXT: Record<TransferStatus, string> = {
  Draft: "مسودة",
  InTransit: "مرسلة، بانتظار الاستلام",
  Received: "مثبتة",
};

/** اسم نقطة الاستلام كما يراه المستخدم: «كاونتر 5 (5)». */
export function pointText(posNumber: number | null | undefined, posName: string | null | undefined): string {
  if (posNumber == null) return "";
  return posName?.trim() ? `${posName.trim()} (${posNumber})` : `نقطة ${posNumber}`;
}

export function statusText(status: TransferStatus, requiresReceipt: boolean): string {
  if (status === "Received") return requiresReceipt ? "مستلمة" : "مثبتة";
  return TRANSFER_STATUS_TEXT[status];
}

export function draftLinesFrom(detail: TransferDetail): TransferDraftLine[] {
  return detail.lines.map((line) => ({
    key: line.lineId,
    itemId: line.itemId,
    itemNumber: line.itemNumber,
    itemName: line.itemName,
    unitsPerItem: line.unitsPerItem,
    ownerItemNumber: line.ownerItemNumber,
    quantity: String(line.quantity),
    received: String(line.receivedQuantity ?? line.quantity),
  }));
}

/** الكمية: أكبر من صفر، بأربع خانات عشرية على الأكثر. */
export function quantityError(line: Pick<TransferDraftLine, "itemNumber" | "quantity">): string {
  const value = parseAmount(line.quantity);
  if (value === null || value <= 0) return `الكمية للصنف ${line.itemNumber} يجب أن تكون أكبر من صفر.`;
  if (Math.abs(Math.round(value * 10000) - value * 10000) > 1e-6) return `الكمية للصنف ${line.itemNumber} بأربع خانات عشرية على الأكثر.`;
  return "";
}

/** الكمية المستلمة: صفر أو أكثر. */
export function receivedError(line: Pick<TransferDraftLine, "itemNumber" | "received">): string {
  const value = parseAmount(line.received);
  if (value === null || value < 0) return `الكمية المستلمة للصنف ${line.itemNumber} صفر أو أكثر.`;
  return "";
}

export function totalQuantity(lines: Pick<TransferDraftLine, "quantity">[]): number {
  return Math.round(lines.reduce((sum, line) => sum + (parseAmount(line.quantity) ?? 0), 0) * 10000) / 10000;
}

/** الفرق عند الاستلام: المستلَم − المرسَل. سالب = عجز، موجب = زيادة. */
export function receiveDifference(line: Pick<TransferDraftLine, "quantity" | "received">): number {
  const sent = parseAmount(line.quantity) ?? 0;
  const got = parseAmount(line.received) ?? 0;
  return Math.round((got - sent) * 10000) / 10000;
}

export function differenceText(value: number): string {
  if (value === 0) return "مطابق";
  return value < 0 ? `عجز ${Math.abs(value)}` : `زيادة ${value}`;
}

/** انقطاع الاتصال بالخادم أو المركز (لا رد، أو 5xx): العمل يستمر ويُعاد الطلب لاحقاً. */
export class TransferOfflineError extends SetupClientError {
  constructor(message = "لا اتصال بالمركز الآن.") {
    super(message);
    this.name = "TransferOfflineError";
  }
}

async function request(url: string, init?: RequestInit): Promise<Response> {
  try {
    return await fetch(url, init);
  } catch {
    throw new TransferOfflineError();
  }
}

async function readJson<T>(response: Response, fallback: string): Promise<T> {
  if (response.status >= 500) {
    let text = "لا اتصال بالمركز الآن.";
    try {
      const body = (await response.json()) as { message?: string };
      if (body.message?.trim()) text = body.message;
    } catch {
      // لا شيء.
    }
    throw new TransferOfflineError(text);
  }
  if (response.status === 401) throw new SetupClientError("انتهت الجلسة. سجّل الدخول مرة أخرى.");
  if (!response.ok) {
    let message = fallback;
    try {
      const body = (await response.json()) as { message?: string };
      if (body.message?.trim()) message = body.message;
    } catch {
      message = response.status === 403 ? "ليست لديك صلاحية لتحويل البضاعة." : fallback;
    }
    throw new SetupClientError(message);
  }
  return (await response.json()) as T;
}

export function createTransferClient(session: DeviceSession) {
  const headers = deviceHeaders(session);
  const json = { ...headers, "Content-Type": "application/json" };
  const get = async <T,>(url: string, fallback: string) => readJson<T>(await request(url, { headers }), fallback);
  const send = async <T,>(url: string, body: unknown, fallback: string, method = "POST") =>
    readJson<T>(await request(url, { method, headers: json, body: JSON.stringify(body ?? {}) }), fallback);
  const id = (transferId: string) => encodeURIComponent(transferId);
  return {
    setup: () => get<TransferSetup>("/api/transfers/setup", "تعذر تحميل الفروع."),
    list: (filters: TransferFilters, incoming = false) => {
      const params = new URLSearchParams();
      if (incoming) params.set("incoming", "true");
      else {
        if (filters.from) params.set("from", filters.from);
        if (filters.to) params.set("to", filters.to);
        if (filters.fromBranchId) params.set("fromBranchId", filters.fromBranchId);
        if (filters.toBranchId) params.set("toBranchId", filters.toBranchId);
        if (filters.status) params.set("status", filters.status);
      }
      return get<{ transfers: TransferSummary[] }>(`/api/transfers?${params}`, "تعذر تحميل التحويلات.");
    },
    get: (transferId: string) => get<TransferDetail>(`/api/transfers/${id(transferId)}`, "تعذر تحميل التحويل."),
    save: (request: SaveTransferRequest) => send<TransferDetail>("/api/transfers", request, "تعذر حفظ التحويل."),
    remove: (transferId: string) => send<{ deleted: boolean }>(`/api/transfers/${id(transferId)}`, {}, "تعذر حذف التحويل.", "DELETE"),
    sendTransfer: (transferId: string) => send<TransferDetail>(`/api/transfers/${id(transferId)}/send`, {}, "تعذر تثبيت التحويل."),
    receive: (transferId: string, lines: { lineId: string; receivedQuantity: number }[]) =>
      send<TransferDetail>(`/api/transfers/${id(transferId)}/receive`, { lines }, "تعذر تأكيد الاستلام."),
    unsend: (transferId: string) => send<TransferDetail>(`/api/transfers/${id(transferId)}/unsend`, {}, "تعذر إلغاء التثبيت."),
    items: (search: string, fromBranchId?: string) => {
      const params = new URLSearchParams({ search });
      if (fromBranchId) params.set("fromBranchId", fromBranchId);
      return get<{ items: TransferItemInfo[] }>(`/api/transfers/items?${params}`, "تعذر البحث عن الصنف.");
    },
    /** كمية فرعٍ (المستلِم) الحالية لأصناف معينة، بوحدة كل صنف. يُطلب بالخلفية. */
    quantities: (branchId: string, itemIds: string[]) => {
      const params = new URLSearchParams({ branchId, itemIds: itemIds.join(",") });
      return get<{ quantities: Record<string, number | null> }>(`/api/transfers/quantities?${params}`, "تعذر تحميل كميات المستلِم.");
    },
    settings: () => get<TransferSettings>("/api/transfers/settings", "تعذر تحميل إعداد التحويل."),
    saveSettings: (requireReceipt: boolean) =>
      send<TransferSettings>("/api/transfers/settings", { requireReceipt }, "تعذر حفظ إعداد التحويل.", "PUT"),
    exportExcel: async (transferId: string) => {
      const response = await fetch(`/api/transfers/${id(transferId)}/export`, { headers });
      if (!response.ok) await readJson(response, "تعذر تصدير التحويل.");
      const name = response.headers.get("X-Export-File-Name");
      return { blob: await response.blob(), fileName: name ? decodeURIComponent(name) : "تحويل.xlsx" };
    },
  };
}

export type TransferClient = ReturnType<typeof createTransferClient>;
