import type { DeviceSession } from "../types/setup";
import { deviceHeaders, SetupClientError } from "./client";
import type {
  ItemCatalogClient,
  ItemDetail,
  ItemEditForm,
  ItemInventory,
  ItemMasterInput,
  ItemMovement,
  ItemPage,
  ItemPrice,
  ItemQuery,
  ItemReorderView,
  ItemStockBranch,
  ItemUnits,
  ItemWriteResult,
} from "../catalog/types";

async function readJson<T>(response: Response, fallback: string): Promise<T> {
  if (response.status === 401) {
    throw new SetupClientError("انتهت الجلسة. سجّل الدخول مرة أخرى.");
  }

  if (!response.ok) {
    let message = fallback;
    try {
      const body = (await response.json()) as { message?: string };
      if (body.message?.trim()) {
        message = body.message;
      }
    } catch {
      message = fallback;
    }
    if (import.meta.env.DEV) {
      console.error("Item request failed", response.status, response.url, message);
    }
    throw new SetupClientError(message);
  }

  return (await response.json()) as T;
}

function activityParam(activity: ItemQuery["activity"]): string {
  if (activity === "inactive") {
    return "false";
  }

  if (activity === "all") {
    return "all";
  }

  return "true";
}

export function createItemClient(session: DeviceSession): ItemCatalogClient {
  const headers = deviceHeaders(session);

  async function get<T>(path: string, fallback: string): Promise<T> {
    const response = await fetch(path, { credentials: "include", headers });
    return readJson<T>(response, fallback);
  }

  async function send<T>(path: string, method: string, body: unknown, fallback: string): Promise<T> {
    const response = await fetch(path, {
      method,
      credentials: "include",
      headers: { ...headers, "Content-Type": "application/json" },
      body: JSON.stringify(body),
    });
    return readJson<T>(response, fallback);
  }

  return {
    async loadItems(query) {
      const params = new URLSearchParams({
        search: query.search,
        isActive: activityParam(query.activity),
        page: String(query.page),
        pageSize: String(query.pageSize),
        sort: query.sort,
      });
      if (query.resolvePrice) {
        params.set("resolvePrice", "true");
      }
      if (query.customerId) {
        params.set("customerId", query.customerId);
      }
      if (query.exact) {
        params.set("exact", "true");
      }
      return get<ItemPage>(`/api/items?${params.toString()}`, "تعذر تحميل الأصناف.");
    },
    loadDetail: (itemId) => get<ItemDetail>(`/api/items/${itemId}`, "تعذر تحميل الصنف."),
    loadPrices: (itemId) => get<ItemPrice[]>(`/api/items/${itemId}/prices`, "تعذر تحميل الأسعار."),
    loadUnits: (itemId) => get<ItemUnits>(`/api/items/${itemId}/units`, "تعذر تحميل الوحدات."),
    loadInventory: (itemId, branchId) => get<ItemInventory>(`/api/items/${itemId}/inventory${branchId ? `?branchId=${branchId}` : ""}`, "تعذر تحميل المخزون."),
    loadMovements: (itemId, branchId) => get<ItemMovement[]>(`/api/items/${itemId}/stock-movements${branchId ? `?branchId=${branchId}` : ""}`, "تعذر تحميل الحركات."),
    loadStockBranches: () => get<ItemStockBranch[]>("/api/items/stock-branches", "تعذر تحميل الفروع."),
    loadReorder: (itemId) => get<ItemReorderView>(`/api/items/${itemId}/reorder`, "تعذر تحميل أرقام الطلب."),
    saveLeadTime: (itemId, days) => send<ItemReorderView>(`/api/items/${itemId}/reorder/lead-time`, "PUT", { days }, "تعذر حفظ مدة التوريد."),
    setActive: async (itemId, isActive) => {
      await send(`/api/items/${itemId}/active`, "PUT", { isActive }, isActive ? "تعذر إعادة الصنف." : "تعذر إيقاف الصنف.");
    },
    loadEditForm: (itemId) => get<ItemEditForm>(`/api/items/${itemId}/edit-form`, "تعذر تحميل نموذج الصنف."),
    saveMaster: (itemId, body: ItemMasterInput) => send<ItemWriteResult>(`/api/items/${itemId}`, "PUT", body, "تعذر حفظ البيانات الأساسية."),
    saveUnits: (itemId, body) => send<ItemWriteResult>(`/api/items/${itemId}/units`, "PUT", body, "تعذر حفظ الوحدات."),
    saveDefaultPrice: (itemId, body) => send<ItemWriteResult>(`/api/items/${itemId}/prices/default`, "PUT", body, "تعذر حفظ السعر الأساسي."),
    saveBranchPrice: async (itemId, body) => {
      await send(`/api/items/${itemId}/prices/branch`, "PUT", body, "تعذر حفظ سعر هذا الفرع.");
    },
    correctQuantity: async (itemId, body) => {
      await send(`/api/inventory/items/${itemId}/quantity`, "POST", body, "تعذر تصحيح الكمية. لم يتغير الرصيد.");
    },
    saveBranchState: async (itemId, body) => {
      await send(`/api/items/${itemId}/branch-state`, "PUT", body, "تعذر حفظ بيانات الفرع.");
    },
    async loadImage(itemId, size) {
      // cache: "no-cache" يعيد التحقق دائماً، فتظهر الصورة الجديدة فور حفظها لا القديمة من ذاكرة المتصفح.
      const response = await fetch(`/api/items/${itemId}/image?size=${size}`, { credentials: "include", headers, cache: "no-cache" });
      if (response.status === 401) throw new SetupClientError("انتهت الجلسة. سجّل الدخول مرة أخرى.");
      if (!response.ok) throw new SetupClientError("تعذر تحميل الصورة.");
      return response.blob();
    },
    async deleteImage(itemId) {
      const response = await fetch(`/api/items/${itemId}/image`, { method: "DELETE", credentials: "include", headers });
      if (response.status === 401) throw new SetupClientError("انتهت الجلسة. سجّل الدخول مرة أخرى.");
      if (!response.ok) {
        let message = "تعذر حذف الصورة.";
        try {
          const payload = (await response.json()) as { message?: string };
          if (payload.message?.trim()) message = payload.message;
        } catch {
          message = "تعذر حذف الصورة.";
        }
        throw new SetupClientError(message);
      }
    },
    async saveImage(itemId, body) {
      const response = await fetch(`/api/items/${itemId}/image`, {
        method: "PUT",
        credentials: "include",
        headers: { ...headers, "Content-Type": "application/json" },
        body: JSON.stringify(body),
      });
      if (response.status === 401) throw new SetupClientError("انتهت الجلسة. سجّل الدخول مرة أخرى.");
      if (!response.ok) {
        let message = "تعذر رفع الصورة.";
        try {
          const payload = (await response.json()) as { message?: string };
          if (payload.message?.trim()) message = payload.message;
        } catch {
          message = "تعذر رفع الصورة.";
        }
        throw new SetupClientError(message);
      }
    },
  };
}
