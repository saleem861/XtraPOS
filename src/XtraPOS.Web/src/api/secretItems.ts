import type { DeviceSession } from "../types/setup";
import { deviceHeaders, SetupClientError } from "./client";
import { BACKGROUND_HEADER } from "../components/waitingActivity";

/** «الأصناف السرية» (المالك 19 ديسمبر 2026): أصناف تُجرد يومياً ولكل صنف كمية قصوى في الفرع. */
export interface SecretItem {
  itemId: string;
  itemNumber: string;
  itemName: string | null;
  maxQuantity: number;
}

export interface SecretBranchStatus {
  branchId: string;
  branchName: string;
  lastCountAt: string | null;
  excessItems: number;
}

export interface SecretItemsView {
  items: SecretItem[];
  branches: SecretBranchStatus[];
}

export interface SecretExcessLine {
  itemId: string;
  itemNumber: string;
  itemName: string | null;
  /** المعدود في آخر جرد. */
  counted: number;
  /** كمية الفرع الآن، بعد البيع والتحويل منذ الجرد. يغيب من برنامج فرع أقدم. */
  quantity?: number;
  maxQuantity: number;
  excess: number;
}

export interface SecretExcessBranch {
  branchId: string;
  branchName: string;
  countedAt: string;
  countedBy: string | null;
  items: SecretExcessLine[];
}

export interface SecretAlerts {
  available: boolean;
  /** نقطة مخزن: ترى تجاوزات كل الفروع. */
  warehouse: boolean;
  count: number;
  branches: SecretExcessBranch[];
}

async function readJson<T>(response: Response, fallback: string): Promise<T> {
  if (response.status === 401) throw new SetupClientError("انتهت الجلسة. سجّل الدخول مرة أخرى.");
  if (!response.ok) {
    let message = fallback;
    try {
      const body = (await response.json()) as { message?: string };
      if (body.message?.trim()) message = body.message;
    } catch {
      message = response.status === 403 ? "ليست لديك صلاحية لهذه الشاشة." : fallback;
    }
    throw Object.assign(new SetupClientError(message), { status: response.status });
  }
  return (await response.json()) as T;
}

export function createSecretItemsClient(session: DeviceSession) {
  const headers = deviceHeaders(session);
  return {
    async load() {
      return readJson<SecretItemsView>(await fetch("/api/inventory/secret-items", { headers }), "تعذر تحميل الأصناف السرية.");
    },
    async save(items: { itemId: string; maxQuantity: number }[]) {
      const response = await fetch("/api/inventory/secret-items", {
        method: "PUT",
        headers: { ...headers, "Content-Type": "application/json" },
        body: JSON.stringify({ items }),
      });
      return readJson<SecretItemsView>(response, "تعذر حفظ الأصناف السرية.");
    },
    /** طلب خلفي كل دقيقة للإنذار في الهيدر؛ لا يظهر «يرجى الانتظار». */
    async alerts(): Promise<SecretAlerts | null> {
      const response = await fetch("/api/inventory/secret-items/alerts", { headers: { ...headers, [BACKGROUND_HEADER]: "1" } });
      // برنامج فرع أقدم بلا هذا المسار، أو جلسة منتهية: لا إنذار.
      if (response.status === 401 || response.status === 403 || response.status === 404) return null;
      if (!response.ok) throw new Error("secret alerts");
      const body = (await response.json()) as Partial<SecretAlerts> | null;
      const branches = Array.isArray(body?.branches) ? body.branches.filter((branch) => Array.isArray(branch?.items)) : [];
      return {
        available: Boolean(body?.available),
        warehouse: Boolean(body?.warehouse),
        count: branches.reduce((sum, branch) => sum + branch.items.length, 0),
        branches,
      };
    },
  };
}

/** نص التوصية لكل فرع متجاوز. */
export function withdrawAdvice(branch: SecretExcessBranch): string {
  return `يرجى سحب الكمية الزائدة من ${branch.branchName} إلى المخزن.`;
}

export function secretAlertLabel(alerts: SecretAlerts): string {
  const branches = alerts.branches.map((branch) => branch.branchName).join("، ");
  return `إنذار: ${alerts.count} صنف سري فوق الحد الأقصى في ${branches}`;
}
