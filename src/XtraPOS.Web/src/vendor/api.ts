import { accept, json, send } from "../api/vendor";
import type { Plan } from "../portal/api";

/** إضافات بوابة المالك والمبيعات. الصلاحيات كلها على الخادم؛ الشاشة تخفي ما لا يخصه فقط. */
export type { Plan };

export interface MoneyTotal { currency: string; amountMinor: number; count: number }

export interface Dashboard {
  totals: {
    active: number; unused: number; expired: number; nearExpiry: number; suspended: number;
    month: MoneyTotal[]; year: MoneyTotal[]; payments: Record<string, number>;
    waitingLicense: number; openAlerts: number; pendingJobs: number;
  };
  readiness: Array<{ key: string; title: string; ready: boolean }>;
  alerts: Array<{ alertKey: string; message: string; createdAt: string }>;
}

export interface Payment {
  paymentId: string; orderId: string; orderNumber: number; orderType: string; orderStatus: string; companyName: string; phone?: string;
  amountMinor: number; currency: string; status: string; providerStatus?: string; reviewReason?: string; reference: string;
  createdAt: string; paidAt?: string; fulfillmentError?: string;
}

export interface Offer {
  offerId: string; name: string; code?: string; planId?: string; appliesTo: string; discountBasisPoints: number; startsAt: string; endsAt: string; isActive: boolean;
}

export interface SalesUser {
  id: string; username: string; displayName?: string; role: string; isActive: boolean; commissionBasisPoints: number; permissions: string[]; lastLoginAt?: string; passkeys: number;
}

export interface Lead {
  leadId: string; salespersonId: string; salesperson: string; companyName: string; phone?: string; note?: string; planId?: string; branches?: number; devices?: number;
  linkExpiresAt?: string; stage: "New" | "LinkSent" | "Ordered" | "Paid" | "Activated"; createdAt: string;
}

export interface SalesCustomer {
  companyName: string; orderNumber: number; orderType: string; status: string; paymentStatus?: string; amountMinor: number; currency: string; createdAt: string; expiresAt?: string; activated: boolean; salesperson: string;
}

export interface Commission {
  orderId: string; orderNumber: number; companyName: string; salesperson: string; amountMinor: number; currency: string; status: string; createdAt: string; paidAt?: string;
}

export interface AuditRow { auditId: number; occurredAt: string; actor: string; action: string; targetId?: string; reason?: string; beforeJson?: string; afterJson?: string; address?: string }
export interface LedgerRow { entryId: number; occurredAt: string; entryType: string; orderNumber?: number; amountMinor?: number; currency?: string; actor: string; detail?: string }
export interface VendorPasskey { id: string; name: string; createdAt: string; lastUsedAt?: string }

const get = <T,>(path: string) => send<T>(`/api/vendor${path}`, { headers: accept }, "تعذرت القراءة. أعد المحاولة.");
const write = <T,>(method: string, path: string, body: unknown = {}) => send<T>(`/api/vendor${path}`, { method, headers: json, body: JSON.stringify(body) }, "تعذر تنفيذ الطلب.");

export const vendorPortal = {
  dashboard: () => get<Dashboard>("/dashboard"),
  resolveAlert: (key: string) => write<void>("POST", "/alerts/resolve", { key }),
  payments: (status: string) => get<Payment[]>(`/payments${status ? `?status=${encodeURIComponent(status)}` : ""}`),
  paymentAction: (id: string, action: "accept" | "refund" | "dispute" | "undispute" | "check", reason?: string) => write<void>("POST", `/payments/${id}/${action}`, { reason }),
  plans: () => get<Plan[]>("/plans"),
  savePlan: (plan: Plan, reason: string) => write<{ id: string }>("POST", "/plans", { plan, reason }),
  offers: () => get<Offer[]>("/offers"),
  saveOffer: (offer: Offer, reason: string) => write<{ id: string }>("POST", "/offers", { offer, reason }),
  noticeDays: () => get<{ days: number[] }>("/notice-days"),
  saveNoticeDays: (days: number[]) => write<void>("PUT", "/notice-days", { days }),
  salesUsers: () => get<SalesUser[]>("/sales-users"),
  saveSalesUser: (input: { id?: string; username: string; displayName: string; password?: string; isActive: boolean; commissionBasisPoints: number; permissions: string[]; reason: string }) => write<{ id: string }>("POST", "/sales-users", input),
  leads: () => get<Lead[]>("/leads"),
  saveLead: (input: Partial<Lead>) => write<{ id: string }>("POST", "/leads", input),
  leadLink: (id: string) => write<{ url: string; expiresAt: string }>("POST", `/leads/${id}/link`),
  customers: () => get<SalesCustomer[]>("/sales-customers"),
  commissions: () => get<Commission[]>("/commissions"),
  payCommission: (orderId: string) => write<void>("POST", `/commissions/${orderId}/pay`),
  claimLink: (licenseId: string, reason: string) => write<{ url: string; expiresAt: string }>("POST", `/licenses/${licenseId}/claim-link`, { reason }),
  audit: () => get<AuditRow[]>("/audit"),
  ledger: () => get<LedgerRow[]>("/ledger"),
  passkeys: () => get<VendorPasskey[]>("/passkeys"),
  passkeyOptions: (password: string) => write<{ challenge: string; rpId: string; userId: string; userName: string }>("POST", "/passkeys/options", { password }),
  savePasskey: (name: string, answer: unknown) => write<void>("POST", "/passkeys", { name, answer }),
  removePasskey: (id: string) => write<void>("DELETE", `/passkeys/${encodeURIComponent(id)}`),
};

export const ZERO_ID = "00000000-0000-0000-0000-000000000000";
