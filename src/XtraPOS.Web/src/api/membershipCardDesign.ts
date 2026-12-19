import { deviceHeaders, SetupClientError } from "./client";
import type { DeviceSession } from "../types/setup";

/** «تصميم بطاقة العضوية»: ما يتحكم به المدير أو المشرف في بطاقة المحفظة. الفارغ = القيمة الافتراضية. */
export interface CardDesign {
  title: string | null;
  subtitle: string | null;
  address: string | null;
  background: string | null;
  showTier: boolean;
  /** لون البطاقة حسب تصنيف الزبون (ذهبي، فضي، برونزي…)؛ لغيرهم لون الخلفية. */
  colorByTier?: boolean;
  defaultTierText: string | null;
}

export interface CardDesignView {
  design: CardDesign;
  shopName: string;
  updatedAt: string | null;
  updatedByName: string | null;
  defaults: { background: string; subtitle: string; tier: string };
  /** أيقونة الشركة المرفوعة (صورة 192 كـ data URL)، أو null. */
  icon?: string | null;
  /** زبائن لهم حساب Google/Apple مربوط، وكم منهم صارت له بطاقة بصمة. */
  legacyMembers?: number;
  legacyConverted?: number;
}

/** ألوان جاهزة للخلفية؛ ويمكن اختيار أي لون آخر. */
export const cardBackgrounds = ["#1F3A5F", "#0B6B4F", "#7A1F2B", "#3B2A6B", "#1F1F1F", "#B8860B", "#0E7C86", "#F4E9D0"];

async function readJson<T>(response: Response, fallback: string): Promise<T> {
  if (response.status === 401) throw new SetupClientError("انتهت الجلسة. سجّل الدخول مرة أخرى.");
  if (response.status === 403) throw new SetupClientError("لا تملك صلاحية هذه الشاشة.");
  const body = await response.json().catch(() => ({})) as T & { message?: string };
  if (!response.ok) throw new SetupClientError(body.message?.trim() || fallback);
  return body;
}

export function createMembershipCardDesignClient(session: DeviceSession) {
  const headers = deviceHeaders(session);
  return {
    async read() {
      const response = await fetch("/api/customers/membership-card-design", { headers });
      return readJson<CardDesignView>(response, "تعذر قراءة تصميم البطاقة.");
    },
    async save(design: CardDesign) {
      const response = await fetch("/api/customers/membership-card-design", {
        method: "PUT",
        headers: { ...headers, "Content-Type": "application/json" },
        body: JSON.stringify(design),
      });
      return readJson<CardDesignView>(response, "تعذر حفظ تصميم البطاقة.");
    },
    async saveIcon(icon: { png192: string; png512: string }) {
      const response = await fetch("/api/customers/membership-card-icon", {
        method: "PUT",
        headers: { ...headers, "Content-Type": "application/json" },
        body: JSON.stringify(icon),
      });
      return readJson<CardDesignView>(response, "تعذر حفظ الأيقونة.");
    },
    async deleteIcon() {
      const response = await fetch("/api/customers/membership-card-icon", { method: "DELETE", headers });
      return readJson<CardDesignView>(response, "تعذر حذف الأيقونة.");
    },
  };
}

/** وجه البطاقة كما سيراه الزبون بهذا التصميم (المطابق في الخادم: MembershipWalletCardFace.From). */
export function previewFace(design: CardDesign, view: Pick<CardDesignView, "shopName" | "defaults">) {
  const clean = (value: string | null) => (value ?? "").trim();
  return {
    number: "",
    name: "اسم الزبون",
    title: clean(design.title) || view.shopName || "بطاقة عضوية",
    subtitle: clean(design.subtitle) || view.defaults.subtitle,
    address: clean(design.address) || null,
    background: /^#[0-9a-f]{6}$/i.test(clean(design.background)) ? clean(design.background) : view.defaults.background,
    tier: design.showTier ? clean(design.defaultTierText) || view.defaults.tier : null,
  };
}
