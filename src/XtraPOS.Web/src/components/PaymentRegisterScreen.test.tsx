import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { defaultRegisterFilters, registerQuery, registerState, type RegisterItem } from "../api/paymentRegister";
import type { DeviceSession } from "../types/setup";
import { PaymentRegisterScreen } from "./PaymentRegisterScreen";
import { PurchasesScreen } from "./PurchasesScreen";

const session = { deviceId: "device", deviceToken: "token", branchName: "الفرع" } as DeviceSession;

const cheque: RegisterItem = {
  id: "p1", kind: "Supplier", method: "Cheque", date: "2026-12-10", createdAt: "2026-12-10T08:00:00Z", party: "مؤسسة الأمل", amount: 1000,
  cancelled: false, internal: false, branchName: "الخليل", chequeNumber: "1045", bankName: "بنك فلسطين", dueDate: "2099-01-15", hasImage: false,
  invoices: [{ invoiceNumber: 7, amount: 600 }],
};
const expense: RegisterItem = { ...cheque, id: "e1", kind: "Expense", method: "Cash", party: "منظفات", amount: 25, chequeNumber: null, bankName: null, dueDate: null, invoices: [] };
const budget: RegisterItem = { ...expense, id: "b1", kind: "Budget", party: "البنك", amount: 500, internal: true };

const register = (scope = "all") => ({
  total: 3, truncated: false, totalsComplete: true, scope,
  summary: { count: 3, total: 1025, cash: 25, cheques: 1000, externalCheques: 0, upcomingCount: 1, upcoming: 1000, internalCount: 1, internal: 500, cancelledCount: 0, cancelled: 0 },
  items: [cheque, expense, budget],
  options: { branches: ["الخليل", "دورا"], banks: ["بنك فلسطين"], points: [], users: ["طارق"] },
});

function stub(scope?: string) {
  const urls: string[] = [];
  vi.stubGlobal("fetch", vi.fn((url: string) => {
    if (url.startsWith("/api/purchases/payments/register")) urls.push(decodeURIComponent(url));
    const body = url.startsWith("/api/purchases/payments/register") ? register(scope)
      : url.startsWith("/api/purchases/payments/statement") ? { supplierName: "مؤسسة الأمل", balance: 0, onAccount: 0, invoices: [], payments: [], banks: [] }
        : { suppliers: ["مؤسسة الأمل"], banks: [] };
    return Promise.resolve({ ok: true, status: 200, json: async () => body, headers: new Headers() });
  }));
  return urls;
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("الدفعات (الفواتير والتجار)", () => {
  it("defaults to this month and sends only the chosen filters", () => {
    const filters = defaultRegisterFilters(new Date(2026, 11, 26, 10));
    expect(registerQuery(filters).toString()).toBe("from=2026-12-01&to=2026-12-26");
    expect(decodeURIComponent(registerQuery({ ...filters, method: "Cheque", cheque: " 1045 ", min: "١٠٠", max: "12." }).toString()))
      .toBe("from=2026-12-01&to=2026-12-26&method=Cheque&cheque=1045&min=100");
  });

  it("marks a cheque due on its own due day", () => {
    const item = { ...cheque, dueDate: "2026-12-26" };
    expect(registerState(item, "2026-12-25")).toBe("upcoming");
    expect(registerState(item, "2026-12-26")).toBe("due");
    expect(registerState({ ...item, cancelled: true }, "2026-12-25")).toBe("cancelled");
    expect(registerState(expense)).toBe("paid");
  });

  it("shows every payment with its cheque and keeps internal moves out of the total", async () => {
    stub();
    render(<PaymentRegisterScreen session={session} onOpenSupplier={() => undefined} onBack={() => undefined} />);
    const table = await screen.findByRole("table");
    expect(table.textContent).toContain("1045 · بنك فلسطين · يستحق 15/01/2099");
    expect(table.textContent).toContain("7 (600.00)");
    const cards = screen.getByRole("group", { name: "الإجماليات" });
    expect(cards.textContent).toContain("إجمالي المدفوع1,025.00");
    expect(cards.textContent).toContain("حركات داخلية500.001 حركة، خارج الإجمالي");
  });

  it("filters by method and cheque number; cash clears the cheque filters", async () => {
    const urls = stub();
    render(<PaymentRegisterScreen session={session} onOpenSupplier={() => undefined} onBack={() => undefined} />);
    await screen.findByRole("table");
    fireEvent.change(screen.getByLabelText("رقم الشيك"), { target: { value: "1045" } });
    await waitFor(() => expect(urls.at(-1)).toContain("cheque=1045"));
    expect(screen.getByText("البحث برقم الشيك يشمل كل الفترات.")).toBeTruthy();
    fireEvent.change(screen.getByLabelText("طريقة الدفع"), { target: { value: "Cash" } });
    await waitFor(() => expect(urls.at(-1)).toContain("method=Cash"));
    expect(urls.at(-1)).not.toContain("cheque=");
    expect((screen.getByLabelText("رقم الشيك") as HTMLInputElement).disabled).toBe(true);
    fireEvent.click(screen.getByRole("button", { name: "شيكات 30 يوماً" }));
    await waitFor(() => expect(urls.at(-1)).toContain("dateBy=Due"));
    expect(urls.at(-1)).not.toContain("method=Cash");
  });

  it("tells a limited user what is not shown", async () => {
    stub("suppliers");
    render(<PaymentRegisterScreen session={session} onOpenSupplier={() => undefined} onBack={() => undefined} />);
    expect(await screen.findByText(/تظهر دفعات التجار فقط/)).toBeTruthy();
  });

  it("opens from its card, and coming back from the supplier keeps the filters", async () => {
    const urls = stub();
    render(<PurchasesScreen session={session} onBack={() => undefined} />);
    fireEvent.click(screen.getByRole("button", { name: /^الدفعات/ }));
    await screen.findByRole("table");
    fireEvent.change(screen.getByLabelText("طريقة الدفع"), { target: { value: "Cheque" } });
    await waitFor(() => expect(urls.at(-1)).toContain("method=Cheque"));
    fireEvent.click(screen.getByRole("button", { name: /^عرض دفعة تاجر/ }));
    const dialog = screen.getByRole("dialog", { name: "تفاصيل الدفعة" });
    expect(dialog.textContent).toContain("رقم الشيك1045");
    fireEvent.click(within(dialog).getByRole("button", { name: "كشف التاجر" }));
    fireEvent.click(await screen.findByRole("button", { name: /رجوع/ }));
    expect((await screen.findByLabelText("طريقة الدفع") as HTMLSelectElement).value).toBe("Cheque");
  });
});
