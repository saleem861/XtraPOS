import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { nextMonth, type SupplierStatement } from "../api/supplierPayments";
import type { DeviceSession } from "../types/setup";
import { PurchasesScreen } from "./PurchasesScreen";
import { SupplierPaymentsScreen } from "./SupplierPaymentsScreen";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const session = {
  deviceId: "d1", businessId: "b", branchId: "br", stationId: "s", deviceName: "المخزن", deviceType: "POS", deviceToken: "token",
  registeredAt: "2026-01-01", businessName: "المتجر", branchName: "المخزن", branchType: "Warehouse", stationName: "كاونتر 1", stationNumber: 1,
} as DeviceSession;

const bankOne = { bankId: "k1", name: "بنك فلسطين", lastChequeNumber: "1001", nextChequeNumber: "1002", books: [{ firstNumber: 1000, lastNumber: 1050 }] };

function statement(extra: Partial<SupplierStatement> = {}): SupplierStatement {
  return {
    supplierName: "مؤسسة الأمل",
    balance: 150,
    onAccount: 0,
    invoices: [
      { invoiceId: "a", invoiceNumber: 5, supplierInvoiceNumber: "X-9", invoiceDate: "2026-11-01", total: 100, allocated: 0, remaining: 100, status: "Unpaid" },
      { invoiceId: "b", invoiceNumber: 6, invoiceDate: "2026-11-20", total: 80, allocated: 30, remaining: 50, status: "Partial" },
    ],
    payments: [],
    banks: [bankOne],
    ...extra,
  };
}

type Call = { url: string; method: string; body: Record<string, unknown> | null };

function stub(calls: Call[], data: SupplierStatement = statement(), options: { failFirstPay?: boolean } = {}) {
  let pays = 0;
  vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
    const method = init?.method ?? "GET";
    calls.push({ url, method, body: init?.body ? JSON.parse(String(init.body)) : null });
    const reply = (body: unknown) => Promise.resolve({ ok: true, status: 200, json: async () => body, headers: new Headers() });
    if (url.startsWith("/api/purchases/suppliers")) return reply({ centralAvailable: true, suppliers: ["مؤسسة الأمل", "شركة النور"] });
    if (url.startsWith("/api/purchases/payments/statement")) return reply(data);
    if (url === "/api/purchases/payments/banks" && method === "POST") return reply({ bankId: "k2", banks: [bankOne, { bankId: "k2", name: "بنك القدس" }] });
    if (url === "/api/purchases/payments/banks") return reply({ banks: [bankOne] });
    if (url === "/api/purchases/payments" && method === "POST") {
      pays += 1;
      if (options.failFirstPay && pays === 1) {
        return Promise.resolve({ ok: false, status: 503, json: async () => ({ message: "المركز غير متاح الآن." }), headers: new Headers() });
      }
      return reply({ paymentId: "p1", replay: false, amount: 150, chequeNumber: "1002", balance: 0 });
    }
    if (url === "/api/cash-transfers") {
      return reply({ incoming: [{ transferId: "t1", reference: "TR-7", kind: "Transfer", direction: "in", amount: 120, note: null, fromBranch: "المخزن", fromStation: 2, fromStationName: "", toBranch: "", toStation: 1, toStationName: "", sentBy: "سليم", sentAt: "2026-12-17T08:00:00Z", status: "Pending", statusText: "", receivedBy: null, receivedAt: null, rejectReason: null, relayed: true, canReject: true }], recent: [] });
    }
    if (url.endsWith("/books")) return reply({ bankId: "k1", banks: [{ ...bankOne, books: [{ firstNumber: 1000, lastNumber: 1050 }, { firstNumber: 2000, lastNumber: 2049 }] }] });
    if (url.endsWith("/reverse")) return reply({ paymentId: "p1", status: "Reversed", balance: 150 });
    return reply({});
  }));
}

function today(): string {
  const now = new Date();
  return `${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, "0")}-${String(now.getDate()).padStart(2, "0")}`;
}

function renderScreen(canReverse = true) {
  return render(<SupplierPaymentsScreen session={session} suppliers={["مؤسسة الأمل", "شركة النور"]} canReverse={canReverse} onBack={() => undefined} onOpenBalance={() => undefined} />);
}

async function pickSupplier() {
  fireEvent.change(screen.getByLabelText("التاجر"), { target: { value: "مؤسسة الأمل" } });
  await screen.findByText("الرصيد 150.00");
}

const amountField = () => screen.getByLabelText("مبلغ الدفعة") as HTMLInputElement;
const allocField = (id: string) => document.querySelector<HTMLInputElement>(`[data-alloc="${id}"]`);

describe("SupplierPaymentsScreen", () => {
  it("fills the amount from the selected invoices, pays with the allocation and moves to the next cheque", async () => {
    const calls: Call[] = [];
    stub(calls);
    const user = userEvent.setup();
    renderScreen();
    await pickSupplier();
    expect((screen.getByLabelText("رقم الشيك") as HTMLInputElement).value).toBe("1002");

    await user.click(screen.getByLabelText("تحديد الفاتورة 5"));
    expect(amountField().value).toBe("100");
    await user.click(screen.getByLabelText("تحديد الفاتورة 6"));
    expect(amountField().value).toBe("150");

    await user.click(screen.getByRole("button", { name: "دفع" }));
    const dialog = screen.getByRole("dialog", { name: "تأكيد الدفع" });
    expect(within(dialog).queryByText(/على حساب التاجر/)).toBeNull();
    await user.click(within(dialog).getByRole("button", { name: "تأكيد الدفع" }));

    await waitFor(() => expect(calls.some((call) => call.url === "/api/purchases/payments" && call.method === "POST")).toBe(true));
    const pay = calls.find((call) => call.url === "/api/purchases/payments" && call.method === "POST");
    expect(pay?.body).toMatchObject({
      supplierName: "مؤسسة الأمل",
      method: "Cheque",
      bankId: "k1",
      chequeNumber: "1002",
      amount: 150,
      allowOnAccount: false,
      allocations: [{ invoiceId: "a", amount: 100 }, { invoiceId: "b", amount: 50 }],
    });
    expect(typeof pay?.body?.clientRequestId).toBe("string");

    expect(await screen.findByText(/تم تسجيل الدفعة/)).toBeTruthy();
    expect((screen.getByLabelText("رقم الشيك") as HTMLInputElement).value).toBe("1003");
    expect((screen.getByLabelText("تاريخ الاستحقاق") as HTMLInputElement).value).toBe(nextMonth(today()));
    expect(amountField().value).toBe("");
    expect(allocField("a")).toBeNull();
  });

  it("distributes a typed amount over the oldest invoices first", async () => {
    stub([]);
    renderScreen();
    await pickSupplier();
    fireEvent.change(amountField(), { target: { value: "120" } });
    expect(allocField("a")?.value).toBe("100");
    expect(allocField("b")?.value).toBe("20");
  });

  it("lists the invoices newest first", async () => {
    stub([]);
    renderScreen();
    await pickSupplier();
    const boxes = screen.getAllByRole("checkbox", { name: /^تحديد الفاتورة/ });
    expect(boxes.map((box) => box.getAttribute("aria-label"))).toEqual(["تحديد الفاتورة 6", "تحديد الفاتورة 5"]);
  });

  it("asks for confirmation of the part that goes on account and sends the flag", async () => {
    const calls: Call[] = [];
    stub(calls);
    const user = userEvent.setup();
    renderScreen();
    await pickSupplier();
    await user.click(screen.getByLabelText("تحديد الفاتورة 6"));
    fireEvent.change(amountField(), { target: { value: "80" } });
    expect(allocField("b")?.value).toBe("50");

    await user.click(screen.getByRole("button", { name: "دفع" }));
    const dialog = screen.getByRole("dialog", { name: "تأكيد الدفع" });
    expect(within(dialog).getByText(/30\.00 على حساب التاجر/)).toBeTruthy();
    await user.click(within(dialog).getByRole("button", { name: "تأكيد الدفع" }));

    await waitFor(() => expect(calls.some((call) => call.url === "/api/purchases/payments" && call.method === "POST")).toBe(true));
    const pay = calls.find((call) => call.url === "/api/purchases/payments" && call.method === "POST");
    expect(pay?.body).toMatchObject({ amount: 80, allowOnAccount: true, allocations: [{ invoiceId: "b", amount: 50 }] });
  });

  it("refuses an allocation above the remaining of its invoice before sending anything", async () => {
    const calls: Call[] = [];
    stub(calls);
    const user = userEvent.setup();
    renderScreen();
    await pickSupplier();
    await user.click(screen.getByLabelText("تحديد الفاتورة 6"));
    fireEvent.change(allocField("b") as HTMLInputElement, { target: { value: "60" } });
    await user.click(screen.getByRole("button", { name: "دفع" }));
    expect(await screen.findByRole("alert")).toBeTruthy();
    expect(screen.queryByRole("dialog", { name: "تأكيد الدفع" })).toBeNull();
    expect(calls.some((call) => call.url === "/api/purchases/payments" && call.method === "POST")).toBe(false);
  });

  it("keeps the same request id when the payment is retried after a failure", async () => {
    const calls: Call[] = [];
    stub(calls, statement(), { failFirstPay: true });
    const user = userEvent.setup();
    renderScreen();
    await pickSupplier();
    await user.click(screen.getByLabelText("تحديد الفاتورة 5"));

    for (let attempt = 0; attempt < 2; attempt += 1) {
      await user.click(screen.getByRole("button", { name: "دفع" }));
      await user.click(within(screen.getByRole("dialog", { name: "تأكيد الدفع" })).getByRole("button", { name: "تأكيد الدفع" }));
      if (attempt === 0) expect(await screen.findByText("المركز غير متاح الآن.")).toBeTruthy();
    }

    await waitFor(() => expect(calls.filter((call) => call.url === "/api/purchases/payments" && call.method === "POST")).toHaveLength(2));
    const [first, second] = calls.filter((call) => call.url === "/api/purchases/payments" && call.method === "POST");
    expect(first?.body?.clientRequestId).toBe(second?.body?.clientRequestId);
  });

  it("cash disables the cheque fields, remembers the choice and pays from a point transfer", async () => {
    const calls: Call[] = [];
    stub(calls);
    window.localStorage.removeItem("xtrapos.supplierPayment.method");
    const user = userEvent.setup();
    const { unmount } = renderScreen();
    await pickSupplier();
    await user.click(screen.getByRole("radio", { name: "نقدي" }));
    expect((screen.getByLabelText("رقم الشيك") as HTMLInputElement).disabled).toBe(true);
    expect((screen.getByLabelText("تاريخ الاستحقاق") as HTMLInputElement).disabled).toBe(true);
    expect((screen.getByLabelText("البنك") as HTMLSelectElement).disabled).toBe(true);
    expect(screen.queryByRole("button", { name: /رفع صورة|تصوير الشيك/ })).toBeNull();

    await user.click(screen.getByRole("button", { name: "حوالة من نقطة" }));
    const list = await screen.findByRole("dialog", { name: "حوالة من نقطة" });
    await user.click(await within(list).findByText("120.00"));
    expect(amountField().value).toBe("120");
    await user.click(screen.getByRole("button", { name: "دفع" }));
    const dialog = screen.getByRole("dialog", { name: "تأكيد الدفع" });
    expect(dialog.textContent).toContain("TR-7");
    await user.click(within(dialog).getByRole("button", { name: "تأكيد الدفع" }));
    await waitFor(() => expect(calls.some((call) => call.url === "/api/purchases/payments" && call.method === "POST")).toBe(true));
    const body = calls.find((call) => call.url === "/api/purchases/payments" && call.method === "POST")?.body;
    expect(body).toMatchObject({ method: "Cash", cashTransferId: "t1", amount: 120 });
    expect(body?.bankId).toBeUndefined();
    expect(body?.chequeNumber).toBeUndefined();
    expect(await screen.findByText(/خُصمت من الجرار/)).toBeTruthy();

    unmount();
    renderScreen();
    expect((screen.getByRole("radio", { name: "نقدي" }) as HTMLElement).getAttribute("aria-checked")).toBe("true");
    window.localStorage.removeItem("xtrapos.supplierPayment.method");
  });

  it("opens the cheque book window for a cheque outside the registered books", async () => {
    const calls: Call[] = [];
    stub(calls);
    const user = userEvent.setup();
    renderScreen();
    await pickSupplier();
    fireEvent.change(screen.getByLabelText("رقم الشيك"), { target: { value: "2005" } });
    fireEvent.change(amountField(), { target: { value: "100" } });
    await user.click(screen.getByRole("button", { name: "دفع" }));
    const book = await screen.findByRole("dialog", { name: "إدخال دفتر شيكات" });
    expect((within(book).getByLabelText("رقم أول شيك") as HTMLInputElement).value).toBe("2005");
    fireEvent.change(within(book).getByLabelText("رقم أول شيك"), { target: { value: "2000" } });
    fireEvent.change(within(book).getByLabelText("رقم آخر شيك"), { target: { value: "2049" } });
    await user.click(within(book).getByRole("button", { name: "حفظ الدفتر" }));
    await waitFor(() => expect(calls.find((call) => call.url === "/api/purchases/payments/banks/k1/books")?.body).toEqual({ firstNumber: 2000, lastNumber: 2049 }));
    expect((screen.getByLabelText("رقم الشيك") as HTMLInputElement).value).toBe("2005");
    expect(calls.some((call) => call.url === "/api/purchases/payments" && call.method === "POST")).toBe(false);
  });

  it("external cheque has a free bank and a cheque source", async () => {
    const calls: Call[] = [];
    stub(calls);
    const user = userEvent.setup();
    renderScreen();
    await pickSupplier();
    await user.click(screen.getByRole("radio", { name: "شيك خارجي" }));
    fireEvent.change(screen.getByLabelText("بنك الشيك"), { target: { value: "بنك الأردن" } });
    fireEvent.change(screen.getByLabelText("رقم الشيك"), { target: { value: "A-77" } });
    fireEvent.change(screen.getByLabelText("مصدر الشيك"), { target: { value: "زبون أحمد" } });
    fireEvent.change(amountField(), { target: { value: "100" } });
    expect(screen.getByRole("button", { name: "رفع صورة" })).toBeTruthy();
    await user.click(screen.getByRole("button", { name: "دفع" }));
    await user.click(within(screen.getByRole("dialog", { name: "تأكيد الدفع" })).getByRole("button", { name: "تأكيد الدفع" }));
    await waitFor(() => expect(calls.some((call) => call.url === "/api/purchases/payments" && call.method === "POST")).toBe(true));
    expect(calls.find((call) => call.url === "/api/purchases/payments" && call.method === "POST")?.body).toMatchObject({
      method: "ExternalCheque", externalBankName: "بنك الأردن", chequeNumber: "A-77", chequeSource: "زبون أحمد",
    });
    window.localStorage.removeItem("xtrapos.supplierPayment.method");
  });

  it("adds a bank from the plus button and selects it", async () => {
    const calls: Call[] = [];
    stub(calls);
    const user = userEvent.setup();
    renderScreen();
    await user.click(screen.getByRole("button", { name: "إضافة بنك" }));
    const dialog = screen.getByRole("dialog", { name: "إضافة بنك" });
    await user.type(within(dialog).getByLabelText("اسم البنك"), "بنك القدس");
    await user.click(within(dialog).getByRole("button", { name: "حفظ" }));
    // أول وآخر شيك متوفر مطلوبان مع البنك الجديد.
    expect(within(dialog).getByRole("alert").textContent).toContain("أول شيك");
    await user.type(within(dialog).getByLabelText("رقم أول شيك متوفر"), "500");
    await user.type(within(dialog).getByLabelText("رقم آخر شيك في الدفتر"), "549");
    await user.click(within(dialog).getByRole("button", { name: "حفظ" }));
    await waitFor(() => expect(calls.some((call) => call.url === "/api/purchases/payments/banks" && call.method === "POST")).toBe(true));
    expect(calls.find((call) => call.url === "/api/purchases/payments/banks" && call.method === "POST")?.body).toEqual({ name: "بنك القدس", firstNumber: 500, lastNumber: 549 });
    await waitFor(() => expect((screen.getByLabelText("البنك") as HTMLSelectElement).value).toBe("k2"));
  });

  const payment = {
    paymentId: "p1", amount: 150, paymentDate: "2026-12-05", dueDate: "2026-12-30", chequeNumber: "1001", bankName: "بنك فلسطين",
    status: "Active" as const, createdByName: "مشرف", createdAt: "2026-12-05T08:00:00Z",
    allocations: [{ invoiceId: "a", invoiceNumber: 5, amount: 100 }, { invoiceId: "b", invoiceNumber: 6, amount: 50 }],
  };

  it("reverses an active payment only with a reason", async () => {
    const calls: Call[] = [];
    stub(calls, statement({ payments: [payment] }));
    const user = userEvent.setup();
    renderScreen(true);
    await pickSupplier();
    await user.click(screen.getByRole("button", { name: "إلغاء" }));
    const dialog = screen.getByRole("dialog", { name: "إلغاء الدفعة" });
    await user.click(within(dialog).getByRole("button", { name: "إلغاء الدفعة" }));
    expect((await within(dialog).findAllByRole("alert")).length).toBeGreaterThan(0);
    expect(calls.some((call) => call.url.endsWith("/reverse"))).toBe(false);

    await user.type(within(dialog).getByLabelText("سبب الإلغاء"), "شيك مرتجع");
    await user.click(within(dialog).getByRole("button", { name: "إلغاء الدفعة" }));
    await waitFor(() => expect(calls.some((call) => call.url === "/api/purchases/payments/p1/reverse")).toBe(true));
    expect(calls.find((call) => call.url.endsWith("/reverse"))?.body).toEqual({ reason: "شيك مرتجع", date: today() });
  });

  it("hides the reverse button without the reverse permission and for payments already reversed", async () => {
    stub([], statement({ payments: [payment, { ...payment, paymentId: "p0", status: "Reversed", reversedByName: "مدير", reverseReason: "خطأ" }] }));
    renderScreen(false);
    await pickSupplier();
    expect(screen.queryByRole("button", { name: "إلغاء" })).toBeNull();
    expect(screen.getByText(/ملغاة/)).toBeTruthy();
    cleanup();

    stub([], statement({ payments: [{ ...payment, status: "Reversed" }] }));
    renderScreen(true);
    await pickSupplier();
    expect(screen.queryByRole("button", { name: "إلغاء" })).toBeNull();
  });

  it("shows the payments newest first as the server sends them", async () => {
    const older = { ...payment, paymentId: "p0", chequeNumber: "0999", createdAt: "2026-12-01T08:00:00Z" };
    stub([], statement({ payments: [payment, older] }));
    renderScreen();
    await pickSupplier();
    const rows = screen.getAllByRole("row").map((row) => row.textContent ?? "");
    expect(rows.findIndex((text) => text.includes("1001"))).toBeLessThan(rows.findIndex((text) => text.includes("0999")));
  });

  it("opens from the purchases menu and gives the reverse permission to the screen", async () => {
    stub([]);
    const user = userEvent.setup();
    render(<PurchasesScreen session={session} userName="مشرف" canReversePayment onBack={() => undefined} />);
    await user.click(screen.getByRole("button", { name: /دفع التجار/ }));
    expect(await screen.findByRole("region", { name: "دفع التجار" })).toBeTruthy();
  });
});
