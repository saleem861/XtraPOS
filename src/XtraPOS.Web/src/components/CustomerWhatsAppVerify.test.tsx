import { act, cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
import { CustomerWhatsAppVerify } from "./CustomerWhatsAppVerify";
import { CustomerDisplayPage } from "./CustomerDisplayPage";
import { NewCustomerScreen } from "./NewCustomerScreen";

const session = { deviceId: "device", deviceToken: "token" } as DeviceSession;
const json = (body: unknown, status = 200) => Promise.resolve({ ok: status < 400, status, json: async () => body } as Response);
const tick = (ms: number) => act(async () => { await vi.advanceTimersByTimeAsync(ms); });

function server(options: { available?: boolean; views?: unknown[]; startStatus?: number }) {
  const views = [...(options.views ?? [])];
  const calls: { url: string; init?: RequestInit }[] = [];
  vi.stubGlobal("fetch", vi.fn((input: string, init?: RequestInit) => {
    const url = String(input);
    calls.push({ url, init });
    if (url.endsWith("/whatsapp-verification") && init?.method === "POST") return json({ id: "code-id", code: "VP-ABCD2345", link: "https://wa.me/972500000000?text=VP-ABCD2345" }, options.startStatus);
    if (url.endsWith("/whatsapp-verification")) return json({ available: options.available ?? true });
    if (url.includes("/whatsapp-verification/")) return json(views.length > 1 ? views.shift() : views[0]);
    if (url.endsWith("/classifications")) return json({ classifications: [{ customerClassificationId: "class", name: "عادي" }] });
    if (url.endsWith("/price-types")) return json([{ priceTypeId: "price", priceCode: "Price0", priceName: "السعر" }]);
    if (url.endsWith("/calling-codes")) return json([{ code: "972", name: "إسرائيل" }, { code: "970", name: "فلسطين" }]);
    if (url.includes("?")) return json({ customers: [] });
    return json({ customer: { customerId: "customer-1", name: "سليم", customerNumber: "100", rowVersion: "AQ==" } });
  }));
  return calls;
}

afterEach(() => {
  cleanup();
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe("تحقق الزبون برسالة واتساب", () => {
  it("opens a new customer from the sale with the sender's number already verified", async () => {
    const calls = server({ available: false });
    render(<NewCustomerScreen session={session} onBack={() => undefined} onSaved={() => undefined} whatsAppVerified={{ phoneE164: "+972593333333", verificationId: "sale-code" }} />);
    expect(await screen.findByText("تم التحقق من رقم الهاتف بنجاح")).toBeTruthy();
    expect((screen.getByLabelText("رقم الهاتف") as HTMLInputElement).value).toBe("593333333");
    fireEvent.change(screen.getByLabelText("رقم الزبون"), { target: { value: "200" } });
    expect((screen.getByLabelText("رقم الهاتف") as HTMLInputElement).value).toBe("593333333");
    fireEvent.change(screen.getByLabelText("اسم الزبون"), { target: { value: "رامي" } });
    fireEvent.click(screen.getByLabelText("نوع الزبون"));
    fireEvent.click(await screen.findByRole("option", { name: "عادي" }));
    const save = screen.getByRole("button", { name: "حفظ الزبون" }) as HTMLButtonElement;
    expect(save.disabled).toBe(false);
    await act(async () => { fireEvent.click(save); });
    await screen.findByRole("dialog", { name: "تم حفظ الزبون بنجاح" });
    const sent = calls.find((call) => call.url.endsWith("/api/customers") && call.init?.method === "POST");
    expect(JSON.parse(String(sent?.init?.body))).toMatchObject({ phone: "593333333", whatsAppCountryCode: "972", verificationId: "sale-code" });
  });

  it("stays hidden until WhatsApp is set up on the site", async () => {
    vi.useFakeTimers();
    server({ available: false });
    render(<CustomerWhatsAppVerify session={session} onVerified={() => undefined} />);
    await tick(10);
    expect(screen.queryByRole("button", { name: "تحقق بالواتساب" })).toBeNull();
  });

  it("shows the same code on the customer display and removes it when the employee closes", async () => {
    server({ views: [{ status: "Pending" }] });
    render(<CustomerDisplayPage />);
    render(<CustomerWhatsAppVerify session={session} onVerified={() => undefined} />);
    fireEvent.click(await screen.findByRole("button", { name: "تحقق بالواتساب" }));
    const onDisplay = await screen.findByAltText("رمز التحقق بالواتساب للزبون");
    expect(onDisplay.getAttribute("src")).toBe(screen.getByAltText("رمز واتساب للزبون").getAttribute("src"));
    expect(await screen.findByText("الرمز ظاهر أيضاً على شاشة الزبون.", {}, { timeout: 7000 })).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "إغلاق" }));
    await vi.waitFor(() => expect(screen.queryByAltText("رمز التحقق بالواتساب للزبون")).toBeNull());
  }, 10_000);

  it("greets the customer on the display once the message arrives", async () => {
    server({ views: [{ status: "Verified", phoneE164: "+970591111111", verificationId: "code-id" }] });
    render(<CustomerDisplayPage />);
    render(<CustomerWhatsAppVerify session={session} onVerified={() => undefined} />);
    fireEvent.click(await screen.findByRole("button", { name: "تحقق بالواتساب" }));
    expect(await screen.findByRole("status", { name: "ترحيب بالزبون" }, { timeout: 4000 })).toBeTruthy();
    // الترحيب وإزالة الرمز رسالتان منفصلتان إلى شاشة الزبون، فتصل الثانية بعد الأولى بلحظة.
    await vi.waitFor(() => expect(screen.queryByAltText("رمز التحقق بالواتساب للزبون")).toBeNull());
  }, 10_000);

  it("offers a new code when the old one expires and survives a lost connection", async () => {
    vi.useFakeTimers();
    const calls = server({ views: [{ status: "Offline" }, { status: "Expired" }] });
    render(<CustomerWhatsAppVerify session={session} onVerified={() => undefined} />);
    await tick(10);
    fireEvent.click(screen.getByRole("button", { name: "تحقق بالواتساب" }));
    await vi.waitFor(() => expect(screen.getByText("VP-ABCD2345")).toBeTruthy());
    await tick(2100);
    expect(screen.getByRole("status").textContent).toContain("الاتصال بالإنترنت ضعيف");
    await tick(2100);
    expect(screen.getByRole("status").textContent).toContain("انتهى وقت الرمز");
    expect(screen.queryByAltText("رمز واتساب للزبون")).toBeNull();
    const before = calls.length;
    await tick(6000);
    expect(calls.length).toBe(before);
    fireEvent.click(screen.getByRole("button", { name: "رمز جديد" }));
    await vi.waitFor(() => expect(screen.getByText("VP-ABCD2345")).toBeTruthy());
  });

  it("fills the sender's number with its own prefix and saves the customer with it", async () => {
    const calls = server({ views: [{ status: "Verified", phoneE164: "+970591111111", verificationId: "code-id" }] });
    render(<NewCustomerScreen session={session} onBack={() => undefined} onSaved={() => undefined} />);
    fireEvent.change(screen.getByLabelText("رقم الزبون"), { target: { value: "100" } });
    fireEvent.change(screen.getByLabelText("اسم الزبون"), { target: { value: "سليم" } });
    fireEvent.click(screen.getByLabelText("نوع الزبون"));
    fireEvent.click(await screen.findByRole("option", { name: "عادي" }));
    const save = screen.getByRole("button", { name: "حفظ الزبون" }) as HTMLButtonElement;
    expect(save.disabled).toBe(true);
    fireEvent.click(await screen.findByRole("button", { name: "تحقق بالواتساب" }));
    expect(await screen.findByText("تم التحقق من رقم الهاتف بنجاح", {}, { timeout: 4000 })).toBeTruthy();
    expect(screen.queryByRole("dialog")).toBeNull();
    expect((screen.getByLabelText("رقم الهاتف") as HTMLInputElement).value).toBe("591111111");
    expect(screen.getByLabelText("مقدمة الدولة").textContent).toContain("+970");
    expect(save.disabled).toBe(false);
    expect(screen.queryByRole("button", { name: /بطاقة بالبصمة/ })).toBeNull();
    await act(async () => { fireEvent.click(save); });
    await screen.findByRole("dialog", { name: "تم حفظ الزبون بنجاح" });
    const sent = calls.find((call) => call.url.endsWith("/api/customers") && call.init?.method === "POST");
    expect(JSON.parse(String(sent?.init?.body))).toMatchObject({ phone: "591111111", whatsAppCountryCode: "970", verificationId: "code-id" });
  });
});
