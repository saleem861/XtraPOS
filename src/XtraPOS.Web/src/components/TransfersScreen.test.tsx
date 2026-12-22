import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { TransferDetail, TransferItemInfo, TransferSummary } from "../api/transfers";
import { resetPhoneUi } from "../centralHost/mobile";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { HomeScreen } from "./HomeScreen";
import { TransfersScreen } from "./TransfersScreen";
import { resetTransferOutboxForTests } from "../inventory/transferOutbox";

afterEach(() => {
  cleanup();
  resetPhoneUi();
  resetTransferOutboxForTests();
  vi.unstubAllGlobals();
  window.localStorage.clear();
});

const session = {
  deviceId: "d1", businessId: "b", branchId: "store", stationId: "s", deviceName: "المخزن", deviceType: "POS", deviceToken: "token",
  registeredAt: "2026-01-01", businessName: "المتجر", branchName: "المستودع", branchType: "Warehouse", stationName: "كاونتر 1", stationNumber: 1,
} as DeviceSession;

function makeUser(permissions: string[]): CurrentUser {
  return {
    userId: "u", username: "sup", displayName: "مشرف", roles: [], permissions,
    businessName: "المتجر", branchName: "المستودع", stationName: "كاونتر 1", deviceName: "المخزن",
  } as CurrentUser;
}

const sugar: TransferItemInfo = {
  itemId: "i1", itemNumber: "100", itemName: "سكر 1 كغ", valid: true, ownerItemNumber: "100", ownerItemName: "سكر 1 كغ", unitsPerItem: 1, onHand: 40,
};

const setup = {
  currentBranchId: "store",
  currentPosNumber: 1,
  points: [
    { branchId: "store", posNumber: 1, posName: "كاونتر 1" },
    { branchId: "nablus", posNumber: 5, posName: "كاونتر 5" },
    { branchId: "nablus", posNumber: 6, posName: "كاونتر 6" },
  ],
  requireReceipt: false,
  canManageSettings: true,
  branches: [
    { branchId: "store", branchName: "المستودع", isCurrent: true },
    { branchId: "nablus", branchName: "فرع نابلس", isCurrent: false },
  ],
};

function detail(status: TransferDetail["transfer"]["status"], quantity: number, requiresReceipt = false, canReceive = false): TransferDetail {
  const sent = status !== "Draft";
  return {
    transfer: {
      transferId: "t1", transferNumber: 12, fromBranchId: "store", fromBranchName: "المستودع", toBranchId: "nablus", toBranchName: "فرع نابلس",
      toPosNumber: requiresReceipt ? 5 : null, toPosName: requiresReceipt ? "كاونتر 5" : null,
      status, statusText: "", requiresReceipt, notes: null, totalQuantity: quantity, lineCount: 1, hasDifference: false, everSent: sent,
      createdAt: "2026-12-09T08:00:00Z", createdByName: "مشرف", sentAt: sent ? "2026-12-09T08:05:00Z" : null, sentByName: sent ? "مشرف" : null,
      receivedAt: status === "Received" ? "2026-12-09T08:05:00Z" : null, receivedByName: null, pendingPostings: 0, failedMessage: null, canReceive,
    },
    lines: [{
      lineId: "l1", lineNumber: 1, itemId: "i1", itemNumber: "100", itemName: "سكر 1 كغ", quantity, receivedQuantity: status === "Received" ? quantity : null,
      unitsPerItem: 1, ownerItemNumber: "100", ownerItemName: "سكر 1 كغ", fromQuantity: sent ? 40 - quantity : 40, toQuantity: sent && !requiresReceipt ? quantity : 0,
      fromBefore: sent ? 40 : null, fromAfter: sent ? 40 - quantity : null, toBefore: sent && !requiresReceipt ? 0 : null, toAfter: sent && !requiresReceipt ? quantity : null,
    }],
  };
}

type Call = { url: string; method: string; body: unknown };

function stub(calls: Call[], options: { list?: TransferSummary[]; get?: TransferDetail; requireReceipt?: boolean } = {}) {
  vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
    const method = init?.method ?? "GET";
    calls.push({ url, method, body: init?.body ? JSON.parse(String(init.body)) : null });
    const reply = (body: unknown) => Promise.resolve({ ok: true, status: 200, json: async () => body, headers: new Headers() });
    if (url === "/api/transfers/setup") return reply({ ...setup, requireReceipt: options.requireReceipt ?? false });
    if (url.startsWith("/api/transfers/items")) return reply({ items: [sugar] });
    if (url.startsWith("/api/transfers/quantities")) return reply({ quantities: { i1: url.includes("branchId=nablus") ? 9 : 2 } });
    if (url === "/api/transfers" && method === "POST") return reply(detail("Draft", 5));
    if (url.endsWith("/send")) return reply(detail("Received", 5));
    if (url.endsWith("/receive")) return reply({ ...detail("Received", 5, true), transfer: { ...detail("Received", 5, true).transfer, hasDifference: true } });
    if (url.startsWith("/api/transfers?")) return reply({ transfers: options.list ?? [] });
    if (url === "/api/transfers/t1" && options.get) return reply(options.get);
    return reply({});
  }));
}

describe("TransfersScreen", () => {
  it("shows the transfer card on the home screen only with the permission", () => {
    const { unmount } = render(<HomeScreen session={session} user={makeUser([])} pending={false} onLogout={() => undefined} onReset={() => undefined} />);
    expect(screen.queryByRole("button", { name: /تحويل بضاعة/ })).toBeNull();
    unmount();
    render(<HomeScreen session={session} user={makeUser(["Transfers.Manage"])} pending={false} onLogout={() => undefined} onReset={() => undefined} />);
    expect(screen.getByRole("button", { name: /تحويل بضاعة/ })).toBeTruthy();
  });

  it("opens with two cards, adds an item by number, saves, then sends quantities only", async () => {
    const calls: Call[] = [];
    stub(calls);
    const user = userEvent.setup();
    render(<TransfersScreen session={session} userName="مشرف" onBack={() => undefined} />);
    expect(screen.getByRole("button", { name: /^استعراض/ })).toBeTruthy();
    await user.click(screen.getByRole("button", { name: /^تحويل بضاعة/ }));
    await screen.findByDisplayValue("عند الحفظ");
    await waitFor(() => expect((screen.getByLabelText("الفرع المرسِل") as HTMLSelectElement).value).toBe("store"));

    fireEvent.change(screen.getByLabelText("الفرع المستلِم"), { target: { value: "nablus" } });
    fireEvent.change(screen.getByLabelText("رقم الصنف"), { target: { value: "100" } });
    fireEvent.keyDown(screen.getByLabelText("رقم الصنف"), { key: "Enter" });
    const quantity = await screen.findByLabelText("كمية 100");
    fireEvent.change(quantity, { target: { value: "5" } });
    expect(screen.getByLabelText("مجموع الكميات").textContent).toContain("5");

    await user.click(screen.getByRole("button", { name: "تثبيت" }));
    const dialog = await screen.findByRole("dialog", { name: "تثبيت التحويل" });
    expect(dialog.textContent).toContain("تُخصم الكميات من المستودع وتُضاف إلى فرع نابلس الآن");
    await user.click(within(dialog).getByRole("button", { name: "تثبيت" }));

    await screen.findByText(/ثُبّت التحويل/);
    const save = calls.find((call) => call.url === "/api/transfers" && call.method === "POST");
    expect(save?.body).toEqual({ transferId: null, fromBranchId: "store", toBranchId: "nablus", toPosNumber: null, notes: "", lines: [{ itemId: "i1", quantity: 5 }] });
    expect(JSON.stringify(save?.body)).not.toContain("cost");
    expect(calls.some((call) => call.url === "/api/transfers/t1/send" && call.method === "POST")).toBe(true);
    expect(screen.getByRole("button", { name: "إلغاء التثبيت" })).toBeTruthy();
  });

  it("fills the receiver quantity in the background after the item is entered", async () => {
    const calls: Call[] = [];
    stub(calls);
    const user = userEvent.setup();
    render(<TransfersScreen session={session} userName="مشرف" onBack={() => undefined} />);
    await user.click(screen.getByRole("button", { name: /^تحويل بضاعة/ }));
    await waitFor(() => expect((screen.getByLabelText("الفرع المرسِل") as HTMLSelectElement).value).toBe("store"));
    fireEvent.change(screen.getByLabelText("الفرع المستلِم"), { target: { value: "nablus" } });
    fireEvent.change(screen.getByLabelText("رقم الصنف"), { target: { value: "100" } });
    fireEvent.keyDown(screen.getByLabelText("رقم الصنف"), { key: "Enter" });
    const quantity = await screen.findByLabelText("كمية 100");
    // الإدخال لا ينتظر الكمية: السطر جاهز والتركيز على كميته.
    expect(document.activeElement).toBe(quantity);
    const row = quantity.closest("tr") as HTMLTableRowElement;
    await waitFor(() => expect(row.cells[4].textContent).toBe("9"));
    const requests = calls.filter((call) => call.url.startsWith("/api/transfers/quantities"));
    expect(requests).toHaveLength(1);
    expect(requests[0].url).toContain("itemIds=i1");
  });

  it("without a connection, keeps working: the transfer waits on the device and is sent when the connection returns", async () => {
    const calls: Call[] = [];
    stub(calls);
    const online = globalThis.fetch as unknown as (url: string, init?: RequestInit) => Promise<unknown>;
    let offline = false;
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
      if (offline && url !== "/api/transfers/setup" && !url.startsWith("/api/transfers/items")) return Promise.reject(new TypeError("Failed to fetch"));
      return online(url, init);
    }));
    const user = userEvent.setup();
    render(<TransfersScreen session={session} userName="مشرف" onBack={() => undefined} />);
    await user.click(screen.getByRole("button", { name: /^تحويل بضاعة/ }));
    await waitFor(() => expect((screen.getByLabelText("الفرع المرسِل") as HTMLSelectElement).value).toBe("store"));
    fireEvent.change(screen.getByLabelText("الفرع المستلِم"), { target: { value: "nablus" } });
    fireEvent.change(screen.getByLabelText("رقم الصنف"), { target: { value: "100" } });
    fireEvent.keyDown(screen.getByLabelText("رقم الصنف"), { key: "Enter" });
    fireEvent.change(await screen.findByLabelText("كمية 100"), { target: { value: "5" } });

    offline = true;
    await user.click(screen.getByRole("button", { name: "تثبيت" }));
    await user.click(within(await screen.findByRole("dialog", { name: "تثبيت التحويل" })).getByRole("button", { name: "تثبيت" }));
    expect(await screen.findByText(/سيُثبَّت ويُرحَّل تلقائياً عند عودة الاتصال/)).toBeTruthy();
    expect(screen.queryByRole("alert")).toBeNull();
    expect(screen.getByRole("button", { name: "بانتظار الاتصال" })).toBeTruthy();
    expect(JSON.parse(window.localStorage.getItem("xtrapos.transfer.outbox") ?? "[]")).toHaveLength(1);

    offline = false;
    window.dispatchEvent(new Event("online"));
    expect(await screen.findByText(/ثُبّت التحويل/)).toBeTruthy();
    expect(calls.some((call) => call.url === "/api/transfers/t1/send" && call.method === "POST")).toBe(true);
    expect(window.localStorage.getItem("xtrapos.transfer.outbox")).toBeNull();
  });

  it("with receipt confirmation, asks for the receiving point and sends it with the transfer", async () => {
    const calls: Call[] = [];
    stub(calls, { requireReceipt: true });
    const user = userEvent.setup();
    render(<TransfersScreen session={session} userName="مشرف" onBack={() => undefined} />);
    await user.click(screen.getByRole("button", { name: /^تحويل بضاعة/ }));
    await screen.findByDisplayValue("عند الحفظ");
    fireEvent.change(screen.getByLabelText("الفرع المستلِم"), { target: { value: "nablus" } });
    fireEvent.change(screen.getByLabelText("رقم الصنف"), { target: { value: "100" } });
    fireEvent.keyDown(screen.getByLabelText("رقم الصنف"), { key: "Enter" });
    await screen.findByLabelText("كمية 100");

    await user.click(screen.getByRole("button", { name: "تثبيت" }));
    expect((await screen.findByRole("alert")).textContent).toContain("اختر نقطة الاستلام");
    expect(screen.queryByRole("dialog")).toBeNull();
    // نقاط الفرع المستلِم فقط.
    const point = screen.getByLabelText("نقطة الاستلام") as HTMLSelectElement;
    expect(Array.from(point.options).map((option) => option.textContent)).toEqual(["اختر النقطة", "كاونتر 5 (5)", "كاونتر 6 (6)"]);
    fireEvent.change(point, { target: { value: "5" } });

    await user.click(screen.getByRole("button", { name: "تثبيت" }));
    const dialog = await screen.findByRole("dialog", { name: "تثبيت التحويل" });
    expect(dialog.textContent).toContain("فرع نابلس — كاونتر 5 (5)");
    await user.click(within(dialog).getByRole("button", { name: "تثبيت" }));
    await waitFor(() => expect(calls.some((call) => call.url === "/api/transfers/t1/send")).toBe(true));
    const save = calls.find((call) => call.url === "/api/transfers" && call.method === "POST");
    expect((save?.body as { toPosNumber: number }).toPosNumber).toBe(5);
  });

  it("filters the review by sending and receiving branch, with «إلى» on this branch by default", async () => {
    resetPhoneUi(true);
    const calls: Call[] = [];
    stub(calls);
    const user = userEvent.setup();
    render(<TransfersScreen session={session} userName="مشرف" onBack={() => undefined} />);
    await user.click(screen.getByRole("button", { name: /^استعراض/ }));
    await waitFor(() => expect(calls.some((call) => call.url.startsWith("/api/transfers?"))).toBe(true));
    const lists = () => calls.filter((call) => call.url.startsWith("/api/transfers?"));
    // أول تحميل بعد معرفة الفرع: إلى = المستودع (فرع هذا الجهاز)، بلا «من».
    expect(lists()[0].url).toContain("toBranchId=store");
    expect(lists()[0].url).not.toContain("fromBranchId");
    expect((screen.getByLabelText("إلى") as HTMLSelectElement).value).toBe("store");
    expect(screen.getByRole("button", { name: /فلاتر/ }).classList.contains("is-active")).toBe(false);

    fireEvent.change(screen.getByLabelText("من"), { target: { value: "nablus" } });
    await waitFor(() => expect(lists().at(-1)?.url).toContain("fromBranchId=nablus"));
    expect(lists().at(-1)?.url).toContain("toBranchId=store");
    expect(screen.getByLabelText("من").closest(".floating-filters-main")).toBeTruthy();
    expect(screen.getByText("اليوم", { selector: "small" })).toBeTruthy();
    expect(screen.getByRole("button", { name: /فلاتر/ }).classList.contains("is-active")).toBe(true);

    fireEvent.change(screen.getByLabelText("إلى"), { target: { value: "" } });
    await waitFor(() => expect(lists().at(-1)?.url).not.toContain("toBranchId"));
  });

  it("after opening a transfer from the review, «رجوع» returns to the same filters and results", async () => {
    const calls: Call[] = [];
    const row: TransferSummary = {
      transferId: "t1", transferNumber: 12, createdAt: "2026-12-09T08:00:00Z", fromBranchId: "nablus", fromBranchName: "فرع نابلس",
      toBranchId: "store", toBranchName: "المستودع", status: "Received", statusText: "", requiresReceipt: false, totalQuantity: 5, lineCount: 1,
      hasDifference: false, createdByName: "مشرف", sentAt: "2026-12-09T08:05:00Z", sentByName: "مشرف", receivedAt: null, receivedByName: null,
      notes: null, waitingBranches: 0,
    };
    stub(calls, { list: [row], get: detail("Received", 5, true) });
    const user = userEvent.setup();
    render(<TransfersScreen session={session} userName="مشرف" onBack={() => undefined} />);
    await user.click(screen.getByRole("button", { name: /^استعراض/ }));
    const lists = () => calls.filter((call) => call.url.startsWith("/api/transfers?"));
    await waitFor(() => expect(lists().length).toBeGreaterThan(0));
    fireEvent.change(screen.getByLabelText("من"), { target: { value: "nablus" } });
    fireEvent.change(screen.getByLabelText("من تاريخ"), { target: { value: "2026-12-01" } });
    await waitFor(() => expect(lists().at(-1)?.url).toContain("from=2026-12-01"));
    await user.click(await screen.findByRole("button", { name: "اختر" }));
    await screen.findByLabelText("مجموع الكميات");
    const setups = calls.filter((call) => call.url === "/api/transfers/setup").length;

    await user.click(screen.getAllByRole("button", { name: /رجوع/ })[0]);
    expect(await screen.findByText("استعراض التحويلات")).toBeTruthy();
    // نفس الفلاتر والنتيجة فوراً، دون الرجوع إلى «اليوم» وفرع هذا الجهاز.
    expect((screen.getByLabelText("من") as HTMLSelectElement).value).toBe("nablus");
    expect((screen.getByLabelText("من تاريخ") as HTMLInputElement).value).toBe("2026-12-01");
    expect(screen.getByRole("button", { name: "اختر" })).toBeTruthy();
    await waitFor(() => expect(lists().at(-1)?.url).toContain("fromBranchId=nablus"));
    expect(lists().at(-1)?.url).toContain("from=2026-12-01");
    expect(calls.filter((call) => call.url === "/api/transfers/setup").length).toBe(setups);
  });

  it("receives an incoming transfer with the quantity that arrived", async () => {
    resetPhoneUi(true);
    const calls: Call[] = [];
    const incoming: TransferSummary = {
      transferId: "t1", transferNumber: 12, createdAt: "2026-12-09T08:00:00Z", fromBranchId: "nablus", fromBranchName: "فرع نابلس",
      toBranchId: "store", toBranchName: "المستودع", status: "InTransit", statusText: "", requiresReceipt: true, totalQuantity: 5, lineCount: 1,
      hasDifference: false, createdByName: "مشرف", sentAt: "2026-12-09T08:05:00Z", sentByName: "مشرف", receivedAt: null, receivedByName: null,
      notes: null, waitingBranches: 0,
    };
    stub(calls, { list: [incoming], get: detail("InTransit", 5, true, true) });
    const user = userEvent.setup();
    render(<TransfersScreen session={session} userName="مشرف" onBack={() => undefined} />);
    await user.click(screen.getByRole("button", { name: /^استعراض/ }));
    // على الموبايل الفلاتر مطوية خلف «فلاتر»، وسطر الملخّص يقول ما المعروض.
    const toggle = screen.getByRole("button", { name: /فلاتر/, expanded: false });
    expect(toggle.classList.contains("is-active")).toBe(false);
    await user.click(toggle);
    expect(toggle.getAttribute("aria-expanded")).toBe("true");
    expect(toggle.closest("form")?.classList.contains("is-open")).toBe(true);
    await user.click(screen.getByRole("button", { name: /الواردة إليّ/ }));
    await waitFor(() => expect(calls.some((call) => call.url.includes("incoming=true"))).toBe(true));
    expect(toggle.classList.contains("is-active")).toBe(true);
    expect(screen.getByText("اليوم · الواردة إليّ")).toBeTruthy();
    await user.click(await screen.findByRole("button", { name: "اختر" }));

    const received = await screen.findByLabelText("المستلمة 100");
    fireEvent.change(received, { target: { value: "4" } });
    expect(screen.getByText("عجز 1")).toBeTruthy();
    await user.click(screen.getByRole("button", { name: "تأكيد الاستلام" }));
    const dialog = await screen.findByRole("dialog", { name: "تأكيد الاستلام" });
    await user.click(within(dialog).getByRole("button", { name: "تأكيد الاستلام" }));
    await screen.findByText(/سُجّل الفرق/);
    expect(calls.find((call) => call.url.endsWith("/receive"))?.body).toEqual({ lines: [{ lineId: "l1", receivedQuantity: 4 }] });
  });
});

describe("TransfersScreen autosave", () => {
  it("keeps a copy on the device, saves to the server in the background, and offers to restore a copy that never arrived", async () => {
    const calls: Call[] = [];
    stub(calls);
    const user = userEvent.setup();
    const view = render(<TransfersScreen session={session} userName="مشرف" onBack={() => undefined} />);
    await user.click(screen.getByRole("button", { name: /^تحويل بضاعة/ }));
    await waitFor(() => expect((screen.getByLabelText("الفرع المرسِل") as HTMLSelectElement).value).toBe("store"));
    fireEvent.change(screen.getByLabelText("الفرع المستلِم"), { target: { value: "nablus" } });
    fireEvent.change(screen.getByLabelText("رقم الصنف"), { target: { value: "100" } });
    fireEvent.keyDown(screen.getByLabelText("رقم الصنف"), { key: "Enter" });
    fireEvent.change(await screen.findByLabelText("كمية 100"), { target: { value: "7" } });

    expect(JSON.parse(window.localStorage.getItem("xtrapos.draft.transfer") ?? "null").data).toMatchObject({ toBranchId: "nablus", lines: [{ quantity: "7" }] });
    await waitFor(() => expect(calls.some((call) => call.url === "/api/transfers" && call.method === "POST")).toBe(true), { timeout: 4000 });
    expect(calls.find((call) => call.url === "/api/transfers" && call.method === "POST")?.body).toMatchObject({ transferId: null, lines: [{ itemId: "i1", quantity: 7 }] });
    expect(await screen.findByText(/حُفظ تلقائياً/)).toBeTruthy();
    // الأسطر كما كتبها المستخدم، والرقم من الخادم.
    expect((screen.getByLabelText("كمية 100") as HTMLInputElement).value).toBe("7");
    expect(screen.getByDisplayValue("12")).toBeTruthy();
    await waitFor(() => expect(window.localStorage.getItem("xtrapos.draft.transfer")).toBeNull());

    fireEvent.change(screen.getByLabelText("كمية 100"), { target: { value: "8" } });
    await user.click(screen.getByRole("button", { name: "رجوع" }));
    expect(await screen.findByRole("button", { name: /^استعراض/ })).toBeTruthy();
    const posts = calls.filter((call) => call.url === "/api/transfers" && call.method === "POST");
    expect(posts.at(-1)?.body).toMatchObject({ transferId: "t1", lines: [{ quantity: 8 }] });
    view.unmount();

    window.localStorage.setItem("xtrapos.draft.transfer", JSON.stringify({
      savedAt: "2026-12-15T07:10:00Z",
      data: {
        transferId: null, transferNumber: null, fromBranchId: "store", toBranchId: "nablus", notes: "",
        lines: [{ key: "k1", itemId: "i1", itemNumber: "100", itemName: "سكر 1 كغ", unitsPerItem: 1, ownerItemNumber: "100", quantity: "3", received: "3" }],
      },
    }));
    render(<TransfersScreen session={session} userName="مشرف" onBack={() => undefined} />);
    expect((await screen.findByRole("alert")).textContent).toContain("1 صنف");
    await user.click(screen.getByRole("button", { name: "استعادة" }));
    await waitFor(() => expect((screen.getByLabelText("كمية 100") as HTMLInputElement).value).toBe("3"));
    expect((screen.getByLabelText("الفرع المستلِم") as HTMLSelectElement).value).toBe("nablus");
  }, 15000);
});
