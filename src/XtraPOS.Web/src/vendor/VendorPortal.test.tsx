import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { VendorApp } from "../components/VendorApp";
import { changes } from "./Security";

const reply = (status: number, body?: unknown) => Promise.resolve(new Response(body === undefined ? null : JSON.stringify(body), { status }));
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe("إضافات صفحة البائع", () => {
  it("موظف المبيعات يرى ما سمح به المالك فقط، ولا يطلب التراخيص", async () => {
    const urls: string[] = [];
    vi.stubGlobal("fetch", vi.fn((input: RequestInfo | URL) => {
      urls.push(String(input));
      if (String(input) === "/api/vendor/me") return reply(200, { username: "samer", displayName: "سامر", role: "Sales", permissions: ["Leads"] });
      return reply(200, []);
    }));
    render(<VendorApp />);
    expect(await screen.findByRole("button", { name: "عميل جديد" })).toBeTruthy();
    for (const hidden of ["التراخيص", "الباقات", "المدفوعات", "عمولاتي", "عملائي"]) expect(screen.queryByRole("button", { name: hidden })).toBeNull();
    expect(urls).not.toContain("/api/vendor/licenses");
  });

  it("الاسترداد يحتاج سبباً ويرسله", async () => {
    const sent: unknown[] = [];
    vi.stubGlobal("fetch", vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url === "/api/vendor/me") return reply(200, { username: "owner", role: "Owner" });
      if (url === "/api/vendor/payments/p1/refund") { sent.push(JSON.parse(String(init?.body))); return reply(204); }
      if (url === "/api/vendor/payments") return reply(200, [{ paymentId: "p1", orderId: "o1", orderNumber: 1001, orderType: "New", orderStatus: "Fulfilled", companyName: "محل الأمل", amountMinor: 120000, currency: "ILS", status: "Paid", reference: "VP-1", createdAt: "2026-12-24T10:00:00Z" }]);
      return reply(200, []);
    }));
    render(<VendorApp />);
    await userEvent.click(await screen.findByRole("button", { name: "المدفوعات" }));
    await userEvent.click(await screen.findByRole("button", { name: "استرداد" }));
    const confirm = screen.getAllByRole("button", { name: "استرداد" }).at(-1) as HTMLButtonElement;
    expect(confirm.disabled).toBe(true);
    await userEvent.type(screen.getByLabelText("السبب"), "طلب العميل");
    await userEvent.click(confirm);
    await waitFor(() => expect(sent).toEqual([{ reason: "طلب العميل" }]));
  });

  it("سجل التعديلات يعرض الفرق فقط", () => {
    expect(changes('{"PriceMinor":100,"NameAr":"أ"}', '{"PriceMinor":200,"NameAr":"أ"}')).toBe("PriceMinor: 100 → 200");
    expect(changes(undefined, '{"a":1}')).toBe("a: 1");
    expect(changes("[30,7]", "[30]")).toContain("[30]");
  });
});
