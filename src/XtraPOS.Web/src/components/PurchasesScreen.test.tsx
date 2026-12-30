import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { PurchaseInvoice, PurchaseItemInfo } from "../api/purchases";
import { resetPhoneUi } from "../centralHost/mobile";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { HomeScreen } from "./HomeScreen";
import { PurchasesScreen } from "./PurchasesScreen";

afterEach(() => {
  cleanup();
  resetPhoneUi();
  vi.unstubAllGlobals();
  window.localStorage.clear();
});

const session = {
  deviceId: "d1", businessId: "b", branchId: "br", stationId: "s", deviceName: "المخزن", deviceType: "POS", deviceToken: "token",
  registeredAt: "2026-01-01", businessName: "المتجر", branchName: "المخزن", branchType: "Warehouse", stationName: "كاونتر 1", stationNumber: 1,
} as DeviceSession;

function makeUser(permissions: string[]): CurrentUser {
  return {
    userId: "u", username: "sup", displayName: "مشرف", roles: [], permissions,
    businessName: "المتجر", branchName: "المخزن", stationName: "كاونتر 1", deviceName: "المخزن",
  } as CurrentUser;
}

const sugar: PurchaseItemInfo = {
  itemId: "i1", itemNumber: "100", itemName: "سكر 1 كغ", valid: true, ownerItemId: "i1", ownerItemNumber: "100", ownerItemName: "سكر 1 كغ",
  unitsPerItem: 1, currentCost: 9, onHand: 40, ownerOnHand: 40, salePrice: 12, lastCost: 9.5, lastSupplier: "مؤسسة الأمل", lastDate: "2026-11-01",
};

function invoice(status: PurchaseInvoice["status"], quantity: number, unitCost: number): PurchaseInvoice {
  return {
    invoiceId: "inv1", invoiceNumber: 7, supplierName: "مؤسسة الأمل", supplierInvoiceNumber: null, paymentMethod: "Credit",
    invoiceDate: "2026-12-05", notes: null, status, totalCost: quantity * unitCost, approvalRound: status === "Approved" ? 1 : 0,
    createdByName: "مشرف", createdAt: "2026-12-05T08:00:00Z", approvedByName: status === "Approved" ? "مشرف" : null,
    approvedAt: status === "Approved" ? "2026-12-05T08:05:00Z" : null, unapprovedByName: null, unapprovedAt: null,
    centralPending: 0, centralError: null,
    lines: [{
      lineId: "l1", lineNo: 1, itemId: "i1", itemNumber: "100", itemName: "سكر 1 كغ", quantity, unitCost, lineTotal: quantity * unitCost,
      costBefore: status === "Approved" ? 9 : null, costAfter: status === "Approved" ? 9.2 : null,
      previousCost: status === "Approved" ? 9.4 : null, costAfterLine: status === "Approved" ? 9.2 : null,
      companyQuantityBefore: status === "Approved" ? 90 : null, ownerQuantity: status === "Approved" ? quantity : null, item: sugar,
    }],
  };
}

function fresh(): PurchaseInvoice {
  return { ...invoice("Draft", 0, 0), supplierName: "", invoiceNumber: 125, lines: [], totalCost: 0 };
}

function stub(calls: { url: string; method: string; body: unknown }[], suppliers: string[] = ["مؤسسة الأمل", "شركة النور"], itemsDelay = 0) {
  vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
    const method = init?.method ?? "GET";
    calls.push({ url, method, body: init?.body ? JSON.parse(String(init.body)) : null });
    const reply = (body: unknown) => Promise.resolve({ ok: true, status: 200, json: async () => body, headers: new Headers() });
    if (url.startsWith("/api/purchases/payments/banks")) return reply({ banks: [] });
    if (url.startsWith("/api/purchases/payments/statement")) return reply({ supplierName: "مؤسسة الأمل", balance: 110, onAccount: 0, invoices: [], payments: [], banks: [] });
    if (url.startsWith("/api/purchases/suppliers/balance")) return reply({ supplierName: "مؤسسة الأمل", balance: 610, pendingTotal: 40, pending: [], entries: [] });
    if (url.startsWith("/api/purchases/suppliers")) return reply({ centralAvailable: true, suppliers });
    if (url.startsWith("/api/purchases/items")) return itemsDelay ? new Promise((resolve) => setTimeout(() => resolve({ ok: true, status: 200, json: async () => ({ items: [sugar] }), headers: new Headers() }), itemsDelay)) : reply({ items: [sugar] });
    if (url === "/api/purchases/invoices/new") return reply(fresh());
    if ((url === "/api/purchases/invoices" || url === "/api/purchases/invoices?quick=true") && method === "POST") return reply({ ...invoice("Draft", 10, 11), invoiceNumber: 125 });
    if (url.endsWith("/approve")) return reply({ ...invoice("Approved", 10, 11), invoiceNumber: 125 });
    if (method === "DELETE") return reply({ deleted: true });
    return reply({});
  }));
}

async function openNew(user: ReturnType<typeof userEvent.setup>) {
  await user.click(screen.getByRole("button", { name: /إضافة فاتورة/ }));
  await screen.findByDisplayValue("عند الحفظ");
}

describe("PurchasesScreen", () => {
  it("على الهاتف: رقم الصنف مكتوب داخل الخانة بلا تسمية خارجها", async () => {
    resetPhoneUi(true);
    stub([]);
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} onBack={() => undefined} />);
    await openNew(user);
    expect(screen.getByLabelText("رقم الصنف").getAttribute("placeholder")).toBe("رقم الصنف");
    expect(document.querySelector('label[for="purchase-entry"]')).toBeNull();
  });

  it("reserves the invoice number, enters an invoice for a supplier from the record, then saves and approves it", async () => {
    const calls: { url: string; method: string; body: unknown }[] = [];
    stub(calls);
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} userName="مشرف" onBack={() => undefined} />);
    await openNew(user);
    expect((screen.getByLabelText("رقم الفاتورة") as HTMLInputElement).readOnly).toBe(true);
    expect(screen.getByLabelText("رقم فاتورة التاجر (اختياري)")).toBeTruthy();

    fireEvent.change(screen.getByLabelText("التاجر"), { target: { value: "مؤسسه الامل" } });
    await user.click(await screen.findByRole("option", { name: "مؤسسة الأمل" }));

    await user.type(screen.getByLabelText("رقم الصنف"), "100");
    await user.click(screen.getByRole("button", { name: /^إضافة$/ }));
    expect(await screen.findByText("سكر 1 كغ")).toBeTruthy();
    expect(screen.getByLabelText("آخر تكلفة 100").textContent).toContain("9.50");

    const quantity = screen.getByLabelText("كمية 100");
    await user.clear(quantity);
    await user.type(quantity, "10");
    await user.type(screen.getByLabelText("تكلفة 100"), "11");
    expect(within(screen.getByLabelText("مجموع الفاتورة")).getByText("110.00")).toBeTruthy();

    await user.click(screen.getByRole("button", { name: "تثبيت" }));
    const dialog = screen.getByRole("dialog", { name: "تثبيت الفاتورة" });
    await user.click(within(dialog).getByRole("button", { name: "تثبيت" }));

    await waitFor(() => expect(calls.some((call) => call.url.endsWith("/approve"))).toBe(true));
    const save = calls.find((call) => call.url.startsWith("/api/purchases/invoices") && call.method === "POST");
    expect(save?.body).toMatchObject({
      invoiceId: null,
      supplierName: "مؤسسة الأمل",
      paymentMethod: "Credit",
      lines: [{ itemId: "i1", quantity: 10, unitCost: 11 }],
    });
    expect(await screen.findByText(/ثُبّتت الفاتورة/)).toBeTruthy();
    expect(screen.getByRole("button", { name: "إلغاء التثبيت" })).toBeTruthy();
    expect(screen.getByText("9.20")).toBeTruthy();
    // «التكلفة قبل»: آخر تكلفة شراء للصنف قبل الفاتورة، لا تكلفة الفرع (9).
    expect(screen.getByText(/9\.40 ←/)).toBeTruthy();
  });

  it("lets the line total be typed freely: decimals, a third of a number, and clearing", async () => {
    const calls: { url: string; method: string; body: unknown }[] = [];
    stub(calls);
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} userName="مشرف" onBack={() => undefined} />);
    await openNew(user);
    fireEvent.change(screen.getByLabelText("التاجر"), { target: { value: "مؤسسه الامل" } });
    await user.click(await screen.findByRole("option", { name: "مؤسسة الأمل" }));
    await user.type(screen.getByLabelText("رقم الصنف"), "100");
    await user.click(screen.getByRole("button", { name: /^إضافة$/ }));
    await screen.findByText("سكر 1 كغ");

    const quantity = screen.getByLabelText("كمية 100");
    await user.clear(quantity);
    await user.type(quantity, "3");
    const total = screen.getByLabelText("إجمالي 100") as HTMLInputElement;
    await user.click(total);
    await user.type(total, "100.5");
    expect(total.value).toBe("100.5");
    expect((screen.getByLabelText("تكلفة 100") as HTMLInputElement).value).toBe("33.5");
    await user.clear(total);
    expect(total.value).toBe("");
    await user.type(total, "100");
    expect(total.value).toBe("100");
    await user.type(total, "{Backspace}");
    expect(total.value).toBe("10");
    expect((screen.getByLabelText("تكلفة 100") as HTMLInputElement).value).toBe("3.3333");
  });

  it("keeps the typed total (150) after leaving the field and sends it with the invoice", async () => {
    const calls: { url: string; method: string; body: unknown }[] = [];
    stub(calls);
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} userName="مشرف" onBack={() => undefined} />);
    await openNew(user);
    fireEvent.change(screen.getByLabelText("التاجر"), { target: { value: "مؤسسه الامل" } });
    await user.click(await screen.findByRole("option", { name: "مؤسسة الأمل" }));
    await user.type(screen.getByLabelText("رقم الصنف"), "100");
    await user.click(screen.getByRole("button", { name: /^إضافة$/ }));
    await screen.findByText("سكر 1 كغ");

    const quantity = screen.getByLabelText("كمية 100");
    await user.clear(quantity);
    await user.type(quantity, "7");
    const total = screen.getByLabelText("إجمالي 100") as HTMLInputElement;
    await user.type(total, "150");
    await user.tab();
    expect(document.activeElement).not.toBe(total);
    expect(total.value).toBe("150");
    expect((screen.getByLabelText("تكلفة 100") as HTMLInputElement).value).toBe("21.4286");
    expect(within(screen.getByLabelText("مجموع الفاتورة")).getByText("150.00")).toBeTruthy();

    await user.click(screen.getByRole("button", { name: "تثبيت" }));
    await user.click(within(screen.getByRole("dialog", { name: "تثبيت الفاتورة" })).getByRole("button", { name: "تثبيت" }));
    await waitFor(() => expect(calls.some((call) => call.url.endsWith("/approve"))).toBe(true));
    const save = calls.find((call) => call.url.startsWith("/api/purchases/invoices") && call.method === "POST");
    expect(save?.body).toMatchObject({ lines: [{ itemId: "i1", quantity: 7, unitCost: 21.4286, lineTotal: 150 }] });
  });

  it("«إجراء دفع» saves the invoice and opens the payment screen on its supplier", async () => {
    const calls: { url: string; method: string; body: unknown }[] = [];
    stub(calls);
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} userName="مشرف" onBack={() => undefined} />);
    await openNew(user);
    fireEvent.change(screen.getByLabelText("التاجر"), { target: { value: "مؤسسه الامل" } });
    await user.click(await screen.findByRole("option", { name: "مؤسسة الأمل" }));
    await user.type(screen.getByLabelText("رقم الصنف"), "100");
    await user.click(screen.getByRole("button", { name: /^إضافة$/ }));
    await screen.findByText("سكر 1 كغ");

    await user.click(screen.getByRole("button", { name: "إجراء دفع" }));
    expect(await screen.findByRole("region", { name: "دفع التجار" })).toBeTruthy();
    expect(calls.some((call) => call.url === "/api/purchases/invoices" && call.method === "POST")).toBe(true);
    await waitFor(() => expect(calls.some((call) => call.url.startsWith("/api/purchases/payments/statement?supplier=" + encodeURIComponent("مؤسسة الأمل")))).toBe(true));
  });

  it("«جديد» opens a new empty purchase invoice", async () => {
    const calls: { url: string; method: string; body: unknown }[] = [];
    stub(calls);
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} userName="مشرف" onBack={() => undefined} />);
    await openNew(user);
    fireEvent.change(screen.getByLabelText("التاجر"), { target: { value: "مؤسسه الامل" } });
    await user.click(await screen.findByRole("option", { name: "مؤسسة الأمل" }));
    await user.type(screen.getByLabelText("رقم الصنف"), "100");
    await user.click(screen.getByRole("button", { name: /^إضافة$/ }));
    await screen.findByText("سكر 1 كغ");

    await user.click(screen.getByRole("button", { name: "جديد" }));
    await waitFor(() => expect(screen.queryByText("سكر 1 كغ")).toBeNull());
    expect((screen.getByLabelText("التاجر") as HTMLInputElement).value).toBe("");
    expect(calls.some((call) => call.url === "/api/purchases/invoices" && call.method === "POST")).toBe(true);
  });

  it("starts on the supplier and moves with Enter: item number, quantity, unit cost, then the item number again", async () => {
    stub([]);
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} onBack={() => undefined} />);
    await openNew(user);
    await waitFor(() => expect(document.activeElement).toBe(screen.getByLabelText("التاجر")));
    fireEvent.change(screen.getByLabelText("التاجر"), { target: { value: "شركة النور" } });
    await user.keyboard("{Enter}");
    expect(document.activeElement).toBe(screen.getByLabelText("رقم فاتورة التاجر (اختياري)"));
    await user.click(screen.getByLabelText("رقم الصنف"));
    await user.keyboard("100{Enter}");
    const quantity = await screen.findByLabelText("كمية 100");
    await waitFor(() => expect(document.activeElement).toBe(quantity));
    await user.keyboard("10{Enter}");
    expect((quantity as HTMLInputElement).value).toBe("10");
    expect(document.activeElement).toBe(screen.getByLabelText("تكلفة 100"));
    await user.keyboard("11{Enter}");
    expect(document.activeElement).toBe(screen.getByLabelText("رقم الصنف"));
    expect(within(screen.getByLabelText("مجموع الفاتورة")).getByText("110.00")).toBeTruthy();
  });

  it("moves to the quantity even when the server answers late (the line is drawn after the reply)", async () => {
    stub([], undefined, 80);
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} onBack={() => undefined} />);
    await openNew(user);
    fireEvent.change(screen.getByLabelText("التاجر"), { target: { value: "شركة النور" } });
    await user.click(screen.getByLabelText("رقم الصنف"));
    await user.keyboard("100{Enter}");
    const quantity = await screen.findByLabelText("كمية 100");
    await waitFor(() => expect(document.activeElement).toBe(quantity));
    await user.keyboard("5{Enter}");
    expect(document.activeElement).toBe(screen.getByLabelText("تكلفة 100"));
    await user.keyboard("2{Enter}");
    expect(document.activeElement).toBe(screen.getByLabelText("رقم الصنف"));
  });

  it("does not reserve an invoice number when the screen opens; the number comes with the first save", async () => {
    const calls: { url: string; method: string; body: unknown }[] = [];
    stub(calls);
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} onBack={() => undefined} />);
    await openNew(user);
    expect(calls.some((call) => call.url === "/api/purchases/invoices/new")).toBe(false);
    expect((screen.getByLabelText("رقم الفاتورة") as HTMLInputElement).value).toBe("عند الحفظ");
    fireEvent.change(screen.getByLabelText("التاجر"), { target: { value: "شركة النور" } });
    await user.type(screen.getByLabelText("رقم الصنف"), "100{Enter}");
    await screen.findByLabelText("كمية 100");
    await user.click(screen.getByRole("button", { name: "حفظ" }));
    await waitFor(() => expect((screen.getByLabelText("رقم الفاتورة") as HTMLInputElement).value).toBe("125"));
  });

  it("shows the supplier's previous balance outside the field navigation once a supplier is chosen", async () => {
    const calls: { url: string; method: string; body: unknown }[] = [];
    stub(calls);
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} userName="مشرف" onBack={() => undefined} />);
    await openNew(user);
    expect(screen.queryByRole("status", { name: "رصيد التاجر السابق" })).toBeNull();
    const supplier = screen.getByLabelText("التاجر") as HTMLInputElement;
    fireEvent.change(supplier, { target: { value: "مؤسسة الأمل" } });
    const box = await screen.findByRole("status", { name: "رصيد التاجر السابق" });
    await waitFor(() => expect(box.textContent).toContain("650.00"));
    expect(box.textContent).toContain("بعد هذه الفاتورة 650.00");
    expect(box.querySelector("input, select, button, [tabindex], [data-step]")).toBeNull();
    expect(calls.some((call) => call.url.startsWith("/api/purchases/suppliers/balance?name="))).toBe(true);
  });

  it("refuses items until a supplier is entered", async () => {
    stub([]);
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} onBack={() => undefined} />);
    await openNew(user);
    await user.type(screen.getByLabelText("رقم الصنف"), "100{Enter}");
    expect((await screen.findByRole("alert")).textContent).toContain("قبل إدخال الأصناف");
    expect(screen.queryByLabelText("كمية 100")).toBeNull();
    await user.click(screen.getByRole("button", { name: /بحث عن صنف/ }));
    expect(screen.queryByRole("dialog", { name: "بحث عن صنف" })).toBeNull();
  });

  it("accepts only the exact item number in the item number field, not a similar one", async () => {
    stub([]);
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} onBack={() => undefined} />);
    await openNew(user);
    fireEvent.change(screen.getByLabelText("التاجر"), { target: { value: "شركة النور" } });
    await user.type(screen.getByLabelText("رقم الصنف"), "10{Enter}");
    expect((await screen.findByRole("alert")).textContent).toContain("لا يوجد صنف برقم 10");
    expect(screen.queryByLabelText("كمية 100")).toBeNull();
    await user.clear(screen.getByLabelText("رقم الصنف"));
    await user.type(screen.getByLabelText("رقم الصنف"), "١٠٠{Enter}");
    expect(await screen.findByLabelText("كمية 100")).toBeTruthy();
  });

  it("shows only the letters keyboard under the items table, next to the always-visible number pad", async () => {
    vi.stubGlobal("matchMedia", (query: string) => ({ matches: true, media: query, addEventListener: () => undefined, removeEventListener: () => undefined, addListener: () => undefined, removeListener: () => undefined }));
    stub([]);
    const user = userEvent.setup();
    const { container } = render(<PurchasesScreen session={session} onBack={() => undefined} />);
    await openNew(user);
    expect(container.querySelector(".purchase-main .sales-keyboard")).toBeTruthy();
    expect(container.querySelector(".sales-keyboard .nc-pad")).toBeNull();
    expect(screen.getByRole("button", { name: "مفتاح 7" })).toBeTruthy();
    await user.click(screen.getByRole("button", { name: /إخفاء لوحة المفاتيح/ }));
    expect(container.querySelector(".sales-keyboard")).toBeNull();
    expect(screen.getByRole("button", { name: "مفتاح 7" })).toBeTruthy();
    await user.click(screen.getByRole("button", { name: /إظهار لوحة المفاتيح/ }));
  });

  it("suggests supplier names while typing without filling the text", async () => {
    stub([]);
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} onBack={() => undefined} />);
    await openNew(user);
    const supplier = screen.getByLabelText("التاجر") as HTMLInputElement;
    fireEvent.change(supplier, { target: { value: "شر" } });
    expect(supplier.value).toBe("شر");
    expect(screen.getByRole("option", { name: "شركة النور" })).toBeTruthy();
  });

  it("adds an item from the search window with Enter, without leaving a blank screen", async () => {
    stub([]);
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} onBack={() => undefined} />);
    await openNew(user);
    fireEvent.change(screen.getByLabelText("التاجر"), { target: { value: "شركة النور" } });
    await user.click(screen.getByRole("button", { name: /بحث عن صنف/ }));
    const dialog = screen.getByRole("dialog", { name: "بحث عن صنف" });
    await user.type(within(dialog).getByLabelText("نص البحث"), "سكر{Enter}");
    expect(await within(dialog).findByRole("button", { name: /سكر 1 كغ/ })).toBeTruthy();
    await user.keyboard("{Enter}");
    expect(screen.queryByRole("dialog", { name: "بحث عن صنف" })).toBeNull();
    expect(screen.getByLabelText("كمية 100")).toBeTruthy();
  });

  it("keeps the number pad always visible", async () => {
    stub([]);
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} onBack={() => undefined} />);
    await openNew(user);
    expect(screen.getByRole("button", { name: "مفتاح 7" })).toBeTruthy();
    expect(screen.queryByRole("button", { name: /إخفاء لوحة الأرقام/ })).toBeNull();
  });

  it("leaves a new untouched invoice without creating or deleting anything", async () => {
    const calls: { url: string; method: string; body: unknown }[] = [];
    stub(calls);
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} onBack={() => undefined} />);
    await openNew(user);
    await user.click(screen.getByRole("button", { name: "رجوع" }));
    expect(await screen.findByRole("button", { name: /إضافة فاتورة/ })).toBeTruthy();
    expect(calls.some((call) => call.method === "DELETE" || call.url === "/api/purchases/invoices/new" || (call.url === "/api/purchases/invoices" && call.method === "POST"))).toBe(false);
  });

  it("saves a draft whose cost is still empty", async () => {
    const calls: { url: string; method: string; body: unknown }[] = [];
    stub(calls);
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} onBack={() => undefined} />);
    await openNew(user);
    fireEvent.change(screen.getByLabelText("التاجر"), { target: { value: "شركة النور" } });
    await user.type(screen.getByLabelText("رقم الصنف"), "100");
    await user.click(screen.getByRole("button", { name: /^إضافة$/ }));
    await screen.findByLabelText("كمية 100");
    await user.click(screen.getByRole("button", { name: "حفظ" }));
    await waitFor(() => expect(calls.some((call) => call.url === "/api/purchases/invoices" && call.method === "POST")).toBe(true));
    const save = calls.find((call) => call.url === "/api/purchases/invoices" && call.method === "POST");
    expect(save?.body).toMatchObject({ supplierName: "شركة النور", lines: [{ itemId: "i1", quantity: 1, unitCost: 0 }] });
    expect(await screen.findByText("تم الحفظ بنجاح.")).toBeTruthy();
  });

  it("a negative quantity opens the item's invoices from the same supplier on Enter and links the return to them", async () => {
    const calls: { url: string; method: string; body: unknown }[] = [];
    const base = vi.fn();
    stub(calls);
    const inner = (globalThis.fetch as unknown as ReturnType<typeof vi.fn>);
    base.mockImplementation(inner.getMockImplementation()!);
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
      if (url.startsWith("/api/purchases/returns/sources")) {
        calls.push({ url, method: "GET", body: null });
        return Promise.resolve({ ok: true, status: 200, headers: new Headers(), json: async () => ({
          itemId: "i1", itemNumber: "100", itemName: "سكر 1 كغ", unitsPerItem: 1,
          sources: [
            { invoiceId: "s-new", invoiceNumber: 12, supplierInvoiceNumber: "A-9", invoiceDate: "2026-12-10", legacy: false, quantity: 5, returned: 0, available: 5, unitCost: 4 },
            { invoiceId: "s-old", invoiceNumber: 9, supplierInvoiceNumber: null, invoiceDate: "2026-11-02", legacy: false, quantity: 10, returned: 2, available: 8, unitCost: 2 },
          ],
        }) });
      }
      return base(url, init);
    }));
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} onBack={() => undefined} />);
    await openNew(user);
    fireEvent.change(screen.getByLabelText("التاجر"), { target: { value: "مؤسسه الامل" } });
    await user.click(await screen.findByRole("option", { name: "مؤسسة الأمل" }));
    await user.click(screen.getByLabelText("رقم الصنف"));
    await user.keyboard("100{Enter}");
    const quantity = await screen.findByLabelText("كمية 100");
    await waitFor(() => expect(document.activeElement).toBe(quantity));
    await user.keyboard("-6{Enter}");

    const dialog = await screen.findByRole("dialog", { name: "فواتير الصنف المرتجع" });
    const sourcesCall = calls.find((call) => call.url.startsWith("/api/purchases/returns/sources"));
    expect(sourcesCall?.url).toContain("itemId=i1");
    expect(decodeURIComponent(sourcesCall!.url.replace(/\+/g, " "))).toContain("supplier=مؤسسة الأمل");
    // الأحدث أولاً.
    const boxes = await within(dialog).findAllByRole("checkbox");
    expect(boxes[0].getAttribute("aria-label")).toBe("فاتورة 12");
    await user.click(boxes[0]);
    await user.click(boxes[1]);
    expect((within(dialog).getByLabelText("كمية الإرجاع من فاتورة 12") as HTMLInputElement).value).toBe("5");
    expect((within(dialog).getByLabelText("كمية الإرجاع من فاتورة 9") as HTMLInputElement).value).toBe("1");
    await user.click(within(dialog).getByRole("button", { name: /ربط/ }));

    expect(screen.queryByRole("dialog", { name: "فواتير الصنف المرتجع" })).toBeNull();
    expect((screen.getByLabelText("تكلفة 100") as HTMLInputElement).value).toBe("3.6667");
    expect(screen.getByText("مرتجع")).toBeTruthy();
    expect(screen.getByRole("button", { name: "12 (5)" })).toBeTruthy();

    await user.click(screen.getByRole("button", { name: "حفظ" }));
    await waitFor(() => expect(calls.some((call) => call.url === "/api/purchases/invoices" && call.method === "POST")).toBe(true));
    const save = calls.find((call) => call.url === "/api/purchases/invoices" && call.method === "POST");
    expect(save?.body).toMatchObject({
      lines: [{ itemId: "i1", quantity: -6, unitCost: 3.6667, links: [{ sourceInvoiceId: "s-new", quantity: 5 }, { sourceInvoiceId: "s-old", quantity: 1 }] }],
    });
  });

  it("refuses a line without a positive quantity before saving", async () => {
    stub([], []);
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} onBack={() => undefined} />);
    await openNew(user);
    fireEvent.change(screen.getByLabelText("التاجر"), { target: { value: "تاجر جديد" } });
    expect(screen.getByText(/تاجر جديد: يُضاف إلى السجل/)).toBeTruthy();
    await user.type(screen.getByLabelText("رقم الصنف"), "100");
    await user.click(screen.getByRole("button", { name: /^إضافة$/ }));
    await user.clear(await screen.findByLabelText("كمية 100"));
    await user.click(screen.getByRole("button", { name: "حفظ" }));
    expect((await screen.findByRole("alert")).textContent).toBe("أدخل كمية صحيحة.");
  });

  it("shows cheque details and covered invoices on payment lines, and the invoice filter keeps its payments", async () => {
    const base = { supplierInvoiceNumber: null, paymentMethod: "Cheque", branchName: "المخزن", createdAt: "2026-12-06T09:00:00Z" };
    const balance = {
      supplierName: "مؤسسة الأمل",
      balance: 700,
      pendingTotal: 0,
      pending: [],
      entries: [
        {
          ...base, entryId: "p1", entryType: "Payment", amount: -300, balance: 700, invoiceId: null, invoiceNumber: null,
          entryDate: "2026-12-06", createdByName: "مشرف",
          payment: {
            paymentId: "x", method: "Cheque", bankName: "بنك فلسطين", chequeNumber: "1045", dueDate: "2027-01-15",
            receiverName: "أحمد", status: "Active", reverseReason: null,
            invoices: [{ invoiceId: "inv7", invoiceNumber: 7, supplierInvoiceNumber: "A-9", amount: 300 }],
          },
        },
        { ...base, entryId: "i8", entryType: "Invoice", amount: 500, balance: 1000, invoiceId: "inv8", invoiceNumber: 8, entryDate: "2026-12-05", createdByName: "مشرف", payment: null },
        { ...base, entryId: "i7", entryType: "Invoice", amount: 500, balance: 500, invoiceId: "inv7", invoiceNumber: 7, entryDate: "2026-12-04", createdByName: "مشرف", payment: null },
      ],
    };
    resetPhoneUi(true);
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      const reply = (body: unknown) => Promise.resolve({ ok: true, status: 200, json: async () => body, headers: new Headers() });
      if (url.startsWith("/api/purchases/suppliers/balance")) return reply(balance);
      if (url.startsWith("/api/purchases/suppliers")) return reply({ centralAvailable: true, suppliers: ["مؤسسة الأمل"] });
      return reply({});
    }));
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} userName="مشرف" onBack={() => undefined} />);
    await user.click(screen.getByRole("button", { name: /رصيد التاجر/ }));
    fireEvent.change(screen.getByLabelText("التاجر"), { target: { value: "مؤسسة الأمل" } });
    await user.click(screen.getByRole("button", { name: "عرض" }));

    const detail = await screen.findByText(/بنك فلسطين/);
    expect(detail.textContent).toContain("يستحق 15/01/2027");
    expect(detail.textContent).toContain("الفواتير: 7 (300.00)");
    expect(detail.textContent).toContain("المستلم: أحمد");
    expect(screen.getByText(/دفعة شيك 1045/)).toBeTruthy();

    const toggle = screen.getByRole("button", { name: /فلاتر/, expanded: false });
    await user.click(toggle);
    expect(toggle.getAttribute("aria-expanded")).toBe("true");
    expect(toggle.closest("form")?.classList.contains("is-open")).toBe(true);

    fireEvent.change(screen.getByPlaceholderText("رقمنا أو رقم التاجر"), { target: { value: "7" } });
    expect(toggle.classList.contains("is-active")).toBe(true);
    const rows = screen.getAllByRole("row").slice(1);
    expect(rows.length).toBe(2);
    expect(rows[0].textContent).toContain("دفعة شيك 1045");
    expect(rows[1].textContent).toContain("فاتورة 7");
  });

  it("فاتورة أُدخلت على جهاز آخر: تظهر في القائمة بعلامتها وتُفتح للعرض بلا حذف ولا حفظ ولا إلغاء تثبيت", async () => {
    const other = { ...invoice("Approved", 10, 11), otherDevice: true };
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      const body = url.startsWith("/api/purchases/invoices/inv1") ? other
        : url.startsWith("/api/purchases/invoices") ? { invoices: [{ ...other, lineCount: 1 }] }
          : url.startsWith("/api/purchases/suppliers") ? { centralAvailable: true, suppliers: [] } : {};
      return Promise.resolve({ ok: true, status: 200, json: async () => body, headers: new Headers() });
    }));
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} onBack={() => undefined} />);
    await user.click(screen.getByRole("button", { name: /استعراض/ }));
    await user.click(await screen.findByText("من جهاز آخر"));
    expect(await screen.findByText(/أُدخلت على جهاز آخر/)).toBeTruthy();
    for (const name of ["حذف", "حفظ", "إلغاء التثبيت", "تحويل الفاتورة"]) {
      expect((screen.getByRole("button", { name }) as HTMLButtonElement).disabled).toBe(true);
    }
    expect((screen.getByRole("button", { name: "طباعة" }) as HTMLButtonElement).disabled).toBe(false);
  });

  it("shows the home card only with the purchases permission", () => {
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({ ok: true, status: 200, json: async () => ({}), headers: new Headers() })));
    const { unmount } = render(<HomeScreen session={session} user={makeUser([])} pending={false} onLogout={() => undefined} onReset={() => undefined} />);
    expect(screen.queryByRole("button", { name: /الفواتير والتجار/ })).toBeNull();
    unmount();
    render(<HomeScreen session={session} user={makeUser(["Purchases.Manage"])} pending={false} onLogout={() => undefined} onReset={() => undefined} />);
    expect(screen.getByRole("button", { name: /الفواتير والتجار/ })).toBeTruthy();
  });
});

describe("PurchasesScreen autosave", () => {
  async function enterLine(user: ReturnType<typeof userEvent.setup>) {
    fireEvent.change(screen.getByLabelText("التاجر"), { target: { value: "شركة النور" } });
    await user.type(screen.getByLabelText("رقم الصنف"), "100");
    await user.click(screen.getByRole("button", { name: /^إضافة$/ }));
    const quantity = await screen.findByLabelText("كمية 100");
    await user.clear(quantity);
    await user.type(quantity, "4");
  }

  it("keeps a copy on the device at once and saves to the server in the background without a waiting screen", async () => {
    const calls: { url: string; method: string; body: unknown }[] = [];
    stub(calls);
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} onBack={() => undefined} />);
    await openNew(user);
    await enterLine(user);

    const backup = JSON.parse(window.localStorage.getItem("xtrapos.draft.purchase") ?? "null");
    expect(backup.data).toMatchObject({ supplier: "شركة النور", lines: [{ quantity: "4" }] });
    expect(calls.some((call) => call.url.startsWith("/api/purchases/invoices") && call.method === "POST")).toBe(false);

    await waitFor(() => expect(calls.some((call) => call.url === "/api/purchases/invoices?quick=true")).toBe(true), { timeout: 4000 });
    expect(screen.queryByText("يرجى الانتظار…")).toBeNull();
    expect(await screen.findByText(/حُفظ تلقائياً/)).toBeTruthy();
    expect(calls.find((call) => call.url === "/api/purchases/invoices?quick=true")?.body).toMatchObject({
      invoiceId: null, supplierName: "شركة النور", lines: [{ itemId: "i1", quantity: 4, unitCost: 0 }],
    });
    expect(screen.getByDisplayValue("125")).toBeTruthy();
    await waitFor(() => expect(window.localStorage.getItem("xtrapos.draft.purchase")).toBeNull());

    // التعديل التالي يُحفظ على نفس الفاتورة: لا تُنشأ فاتورة ثانية ولا يُحجز رقم آخر.
    await user.type(screen.getByLabelText("تكلفة 100"), "3");
    await waitFor(() => expect(calls.filter((call) => call.url === "/api/purchases/invoices?quick=true")).toHaveLength(2), { timeout: 4000 });
    expect(calls.filter((call) => call.url === "/api/purchases/invoices?quick=true")[1].body).toMatchObject({ invoiceId: "inv1", lines: [{ unitCost: 3 }] });
  }, 15000);

  it("saves on the way back instead of asking, and offers to restore a copy that never reached the server", async () => {
    const calls: { url: string; method: string; body: unknown }[] = [];
    stub(calls);
    const user = userEvent.setup();
    const view = render(<PurchasesScreen session={session} onBack={() => undefined} />);
    await openNew(user);
    await enterLine(user);
    await user.click(screen.getByRole("button", { name: "رجوع" }));
    expect(await screen.findByRole("button", { name: /إضافة فاتورة/ })).toBeTruthy();
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(calls.some((call) => call.url === "/api/purchases/invoices?quick=true")).toBe(true);
    expect(window.localStorage.getItem("xtrapos.draft.purchase")).toBeNull();
    view.unmount();

    // انقطاع كهرباء قبل وصول الحفظ: النسخة على الجهاز تُعرض عند فتح الشاشة وتُستعاد.
    window.localStorage.setItem("xtrapos.draft.purchase", JSON.stringify({
      savedAt: "2026-12-15T07:10:00Z",
      data: {
        invoiceId: null, invoiceNumber: null, supplier: "مؤسسة الأمل", supplierInvoice: "", payment: "Cash", date: "2026-12-15", notes: "",
        lines: [{ key: "k1", item: sugar, quantity: "6", unitCost: "8" }],
      },
    }));
    render(<PurchasesScreen session={session} onBack={() => undefined} />);
    expect((await screen.findByRole("alert")).textContent).toContain("مؤسسة الأمل، 1 صنف");
    await user.click(screen.getByRole("button", { name: "استعادة" }));
    expect(((await screen.findByLabelText("كمية 100")) as HTMLInputElement).value).toBe("6");
    expect((screen.getByLabelText("تكلفة 100") as HTMLInputElement).value).toBe("8");
    await waitFor(() => expect(calls.filter((call) => call.url === "/api/purchases/invoices?quick=true").at(-1)?.body).toMatchObject({
      supplierName: "مؤسسة الأمل", paymentMethod: "Cash", lines: [{ quantity: 6, unitCost: 8 }],
    }), { timeout: 4000 });
  }, 15000);
});
