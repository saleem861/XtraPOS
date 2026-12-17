import type { DeviceSession } from "../types/setup";
import { deviceHeaders, SetupClientError } from "./client";

/** «نقاط إرسال واستقبال المال»: نقطة بيع ومفتاحا الإرسال والاستقبال (محفوظة في المركز). */
export interface MoneyPoint {
  branchId: string;
  branchName: string;
  stationNumber: number;
  stationName: string;
  /** جهاز آخر يحمل رقم النقطة نفسه في الفرع (مثل موبايل المالك 1 مع جرار المخزن 1): يشتركان في المفتاحين. */
  sharedWith?: string | null;
  canSend: boolean;
  canReceive: boolean;
  current: boolean;
}

async function readJson<T>(response: Response, fallback: string): Promise<T> {
  if (response.status === 401) throw new SetupClientError("انتهت الجلسة. سجّل الدخول مرة أخرى.");
  if (response.status === 403) throw new SetupClientError("إعداد نقاط المال للمدير والمشرف فقط.");
  if (!response.ok) {
    let message = fallback;
    try {
      const body = (await response.json()) as { message?: string };
      if (body.message?.trim()) message = body.message;
    } catch {
      // الرسالة العامة تكفي.
    }
    throw new SetupClientError(message);
  }
  return (await response.json()) as T;
}

export function createMoneyPointsClient(session: DeviceSession) {
  const headers = deviceHeaders(session);
  return {
    async list() {
      const response = await fetch("/api/cash-transfers/points", { headers });
      return readJson<{ points: MoneyPoint[]; notice: string | null }>(response, "تعذر تحميل النقاط.");
    },
    async save(point: Pick<MoneyPoint, "branchId" | "stationNumber" | "canSend" | "canReceive">) {
      const response = await fetch("/api/cash-transfers/points", {
        method: "PUT",
        headers: { ...headers, "Content-Type": "application/json" },
        body: JSON.stringify(point),
      });
      return readJson<{ saved: boolean }>(response, "تعذر حفظ إعداد النقطة.");
    },
  };
}

/** بحث بالاسم: يوحّد الهمزات والتاء المربوطة والألف المقصورة والأرقام العربية، ويطابق كل الكلمات. */
export function searchKey(text: string): string {
  return text
    .toLowerCase()
    .replace(/[\u064B-\u0652\u0640]/g, "")
    .replace(/[أإآ]/g, "ا")
    .replace(/ة/g, "ه")
    .replace(/ى/g, "ي")
    .replace(/[٠-٩]/g, (digit) => String(digit.charCodeAt(0) - 0x0660))
    .replace(/\s+/g, " ")
    .trim();
}

export function matchesPoint(point: MoneyPoint, query: string): boolean {
  const words = searchKey(query).split(" ").filter(Boolean);
  if (words.length === 0) return true;
  const haystack = searchKey(`${point.stationName} ${point.sharedWith ?? ""} ${point.branchName} ${point.stationNumber}`);
  return words.every((word) => haystack.includes(word));
}
