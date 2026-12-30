import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { PortalApp } from "./PortalApp";

const config = { enabled: true, providers: ["Google"], otpChannels: ["whatsapp", "sms"], payments: true, emailRequired: false };
const plan = { planId: "p1", nameAr: "محل واحد", nameEn: "Single shop", kind: "Standalone", months: 12, currency: "ILS", priceMinor: 120000, includedBranches: 1, includedDevices: 2, maxBranches: 1, maxDevices: 10, extraBranchMinor: 0, extraDeviceMinor: 15000, setupMinor: 0, isActive: true, sortOrder: 1 };
const quote = { orderType: "New", currency: "ILS", months: 12, branches: 1, devices: 2, planMinor: 120000, extraBranchesMinor: 0, extraDevicesMinor: 0, setupMinor: 0, discountMinor: 0, totalMinor: 120000 };
const me = { profile: { notifyChannel: "WhatsApp", language: "ar", phone: "0599 111 222", identities: [{ provider: "Phone" }], passkeys: 0, sessions: 1 }, notices: [], fresh: false };
const subscription = { subscriptionId: "s1", companyName: "محل الأمل", kind: "Standalone", status: "Active", expiresAt: "2027-01-05", daysLeft: 12, maxBranches: 1, maxDevices: 3, usedBranches: 1, usedDevices: 1, planId: "p1", planNameAr: "محل واحد", planNameEn: "Single shop", activated: true };
const order = { orderId: "o1", orderNumber: 1001, orderType: "New", status: "AwaitingPayment", paymentStatus: "Pending", companyName: "محل الأمل", planNameAr: "محل واحد", planNameEn: "Single shop", branches: 1, devices: 2, months: 12, amountMinor: 120000, currency: "ILS", quote, createdAt: "2026-12-24T10:00:00Z", canPay: true, delayed: false };

type Answer = { status?: number; body?: unknown };
type Handler = (body: Record<string, unknown>, call: number) => Answer;
let calls: Array<{ key: string; body: Record<string, unknown> }>;

function server(handlers: Record<string, Handler>) {
  calls = [];
  vi.stubGlobal("fetch", vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
    const key = `${init?.method ?? "GET"} ${String(input).replace("/api/account", "")}`;
    const body = init?.body ? (JSON.parse(String(init.body)) as Record<string, unknown>) : {};
    const count = calls.filter((item) => item.key === key).length;
    calls.push({ key, body });
    const { status = 200, body: value } = (handlers[key] ?? (() => ({ status: 404, body: { code: "NOT_FOUND", message: "?" } })))(body, count);
    return Promise.resolve(new Response(value === undefined ? null : JSON.stringify(value), { status: value === undefined && status === 200 ? 204 : status }));
  }));
}

const ok = (body?: unknown): Handler => () => ({ body });
const signedOut: Handler = () => ({ status: 401, body: { code: "SIGN_IN", message: "سجّل الدخول" } });

beforeEach(() => {
  sessionStorage.clear();
  localStorage.clear();
  window.history.replaceState(null, "", "/account");
  window.scrollTo = vi.fn() as unknown as typeof window.scrollTo;
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe("بوابة الاشتراك", () => {
  it("من «اشترك الآن» إلى السعر: رمز خاطئ ثم صحيح، والسعر من الخادم", async () => {
    let signedIn = false;
    server({
      "GET /config": ok(config),
      "GET /me": (body, call) => (signedIn ? ok(me) : signedOut)(body, call),
      "POST /otp/send": ok({ challengeId: "c1", expiresAt: "", resendAfterSeconds: 45, phone: "0599 111 222", channel: "whatsapp" }),
      "POST /otp/verify": (body) => {
        if (body.code !== "246810") return { status: 400, body: { code: "CODE_WRONG", message: "الرمز غير صحيح." } };
        signedIn = true;
        return { body: { signedIn: true } };
      },
      "GET /plans": ok([plan]),
      "POST /quote": ok(quote),
    });
    render(<PortalApp />);
    await userEvent.click(await screen.findByRole("button", { name: "اشترك الآن" }));
    await userEvent.type(screen.getByLabelText("رقم الهاتف"), "0599111222");
    await userEvent.click(screen.getByRole("button", { name: "أرسل الرمز على واتساب" }));
    const code = await screen.findByLabelText("الرمز من 6 أرقام");
    await userEvent.type(code, "١١١١١١");
    expect((await screen.findByRole("alert")).textContent).toBe("الرمز غير صحيح.");
    await userEvent.type(screen.getByLabelText("الرمز من 6 أرقام"), "246810");
    expect(await screen.findByRole("button", { name: "ادفع 1,200 شيكل" })).toBeTruthy();
    expect(calls.find((item) => item.key === "POST /otp/verify")?.body.code).toBe("111111");
  });

  it("تغيّر السعر لا يفتح صفحة الدفع: يعرض السعر الجديد وينتظر الضغط", async () => {
    sessionStorage.setItem("vellpos.portal-pending", JSON.stringify({ subscribe: true }));
    server({
      "GET /config": ok(config), "GET /me": ok(me), "GET /plans": ok([plan]), "POST /quote": ok(quote),
      "POST /orders": () => ({ status: 409, body: { code: "PRICE_CHANGED", message: "تغيّر السعر. راجع المبلغ الجديد ثم أكمل.", data: { quote: { ...quote, planMinor: 130000, totalMinor: 130000 } } } }),
    });
    render(<PortalApp />);
    await userEvent.type(await screen.findByLabelText("اسم الشركة أو المحل"), "محل الأمل");
    await userEvent.click(await screen.findByRole("button", { name: "ادفع 1,200 شيكل" }));
    expect(await screen.findByRole("button", { name: "ادفع 1,300 شيكل" })).toBeTruthy();
    const sent = calls.find((item) => item.key === "POST /orders")!.body;
    expect(sent.expectedAmountMinor).toBe(120000);
    expect(String(sent.idempotencyKey)).toMatch(/^[0-9a-f-]{36}$/);
  });

  it("العودة من الدفع لا تُعرض نجاحاً حتى يؤكد الخادم", async () => {
    window.history.replaceState(null, "", "/account?order=o1&status=success");
    server({ "GET /config": ok(config), "GET /me": ok(me), "GET /orders/o1": ok(order) });
    render(<PortalApp />);
    expect(await screen.findByRole("heading", { name: "بانتظار الدفع" })).toBeTruthy();
    expect(screen.queryByText("تم الاشتراك")).toBeNull();
    expect(window.location.search).toBe("");
  });

  it("دُفع ولم يصدر الترخيص بعد: لا زر دفع، ونقول له ألا يدفع مرة أخرى", async () => {
    window.history.replaceState(null, "", "/account?order=o1");
    server({ "GET /config": ok(config), "GET /me": ok(me), "GET /orders/o1": ok({ ...order, status: "Paid", paymentStatus: "Paid", canPay: false, delayed: true }) });
    render(<PortalApp />);
    expect(await screen.findByText(/لا تدفع مرة أخرى/)).toBeTruthy();
    expect(screen.queryByRole("button", { name: "فتح صفحة الدفع" })).toBeNull();
  });

  it("إيقاف جهاز يطلب تأكيد الهوية ثم يكمل العملية نفسها", async () => {
    let fresh = false;
    server({
      "GET /config": ok(config), "GET /me": ok(me), "GET /subscriptions": ok([subscription]), "GET /orders": ok([]),
      "GET /subscriptions/s1/devices": ok([{ deviceId: "d1", name: "كاشير 1", kind: "Computer", active: true, canResume: false }]),
      "POST /subscriptions/s1/devices/d1/stop": () => (fresh ? {} : { status: 403, body: { code: "VERIFY_AGAIN", message: "أكّد" } }),
      "POST /otp/send": ok({ challengeId: "c2", expiresAt: "", resendAfterSeconds: 45, phone: "0599 111 222", channel: "whatsapp" }),
      "POST /otp/verify": () => { fresh = true; return { body: {} }; },
    });
    render(<PortalApp />);
    await userEvent.click(await screen.findByRole("button", { name: "إدارة الأجهزة" }));
    await userEvent.click(await screen.findByRole("button", { name: "إيقاف" }));
    await userEvent.click(screen.getAllByRole("button", { name: "إيقاف" }).at(-1)!);
    await screen.findByRole("dialog", { name: "أكّد أنك أنت" });
    await userEvent.click(screen.getByRole("button", { name: "أرسل الرمز على واتساب" }));
    await userEvent.type(await screen.findByLabelText("الرمز من 6 أرقام"), "246810");
    await waitFor(() => expect(calls.filter((item) => item.key === "POST /subscriptions/s1/devices/d1/stop")).toHaveLength(2));
    expect(calls.find((item) => item.key === "POST /otp/send")?.body).toMatchObject({ purpose: "StepUp" });
  });

  it("تبديل اللغة يقلب الاتجاه ويبقى محفوظاً", async () => {
    server({ "GET /config": ok(config), "GET /me": ok(me), "GET /subscriptions": ok([subscription]), "GET /orders": ok([]), "PUT /me": ok() });
    render(<PortalApp />);
    await userEvent.click(await screen.findByRole("button", { name: "English" }));
    expect(await screen.findByRole("button", { name: "Manage devices" })).toBeTruthy();
    expect(document.documentElement.dir).toBe("ltr");
    expect(localStorage.getItem("vellpos.portal-language")).toBe("en");
  });

  it("البوابة المغلقة لا تعرض تسجيلاً ولا دفعاً", async () => {
    server({ "GET /config": ok({ ...config, enabled: false, providers: [], otpChannels: [], payments: false }) });
    render(<PortalApp />);
    expect(await screen.findByText(/الاشتراك الإلكتروني غير متاح بعد/)).toBeTruthy();
    expect(screen.queryByRole("button", { name: "اشترك الآن" })).toBeNull();
  });
});
