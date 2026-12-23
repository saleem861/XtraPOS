import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
import { DrawerActionsMenu } from "./DrawerActionsMenu";
import { CashTransferReceiveDialog, CashTransferSendDialog, amountProblem, cashOf, cleanAmount, drawerSign, newRequestId, noteWithReason, receiptsOf, resendNote, splitProblem, transferReasons } from "./CashTransferDialogs";
import { CashDrawerScreen } from "./CashDrawerScreen";

const session = {
  deviceId: "device",
  businessId: "business",
  branchId: "branch",
  stationId: "station",
  deviceName: "صندوق",
  deviceType: "POS",
  deviceToken: "token",
  registeredAt: "2026-11-20T00:00:00Z",
  businessName: "المحل",
  branchName: "الفرع",
  branchType: "Retail",
  stationName: "الصندوق",
  stationNumber: 1,
} as DeviceSession;

const incoming = {
  transferId: "t1",
  reference: "MT-02-1-261211",
  kind: "Transfer",
  direction: "in",
  amount: 150,
  note: "تغذية",
  fromBranch: "الفرع ب",
  fromStation: 2,
  fromStationName: "صندوق ب",
  toBranch: "الفرع",
  toStation: 1,
  toStationName: "الصندوق",
  sentBy: "أحمد",
  sentAt: "2026-12-11T20:00:00Z",
  status: "Pending",
  statusText: "بانتظار الاستلام",
  receivedBy: null,
  receivedAt: null,
  rejectReason: null,
  relayed: true,
  canReject: true,
};

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("cash transfer helpers", () => {
  it("cleans typed amounts and checks the two entries", () => {
    expect(cleanAmount("١٢٣٫٥٦٧")).toBe("123.56");
    expect(cleanAmount("12a.5.7")).toBe("12.57");
    expect(amountProblem("", "")).toBe("أدخل المبلغ مرتين.");
    expect(amountProblem("10", "11")).toBe("المبلغ الأول لا يطابق المبلغ الثاني.");
    expect(amountProblem("0", "0")).toBe("المبلغ يجب أن يكون أكبر من صفر.");
    expect(amountProblem("10.5", "10.50")).toBeNull();
  });

  it("shows the drawer effect only where money moved", () => {
    expect(drawerSign({ direction: "out", kind: "Transfer", status: "Pending" })).toBe("−");
    expect(drawerSign({ direction: "out", kind: "Return", status: "Pending" })).toBe("");
    expect(drawerSign({ direction: "in", kind: "Transfer", status: "Accepted" })).toBe("+");
    expect(drawerSign({ direction: "in", kind: "Transfer", status: "Rejected" })).toBe("");
  });

  it("makes request keys that look like GUIDs", () => {
    expect(newRequestId()).toMatch(/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/);
  });
});

describe("cash drawer quick actions", () => {
  it("send and receive are cards of the sale-screen drawer button, with the waiting count, not count-screen buttons", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({ ok: true, json: async () => ({ incoming: [{}, {}] }) })));
    render(<DrawerActionsMenu session={session} permissions={["CashDrawer.Transfer"]} onChoose={() => undefined} onClose={() => undefined} />);
    expect(screen.getByRole("button", { name: /إرسال/ })).toBeTruthy();
    const receive = screen.getByRole("button", { name: /استقبال/ });
    await waitFor(() => expect(receive.textContent).toContain("2"));
  });

  it("hides the buttons without the transfer permission", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({ ok: true, json: async () => ({ shiftOpen: true, denominations: [] }) })));
    render(<CashDrawerScreen session={session} onBack={() => undefined} />);
    await screen.findByText("العد الأول");
    expect(screen.queryByRole("button", { name: /استقبال/ })).toBeNull();
  });
});

describe("send dialog", () => {
  it("sends once with one request key and the amount entered twice", async () => {
    const bodies: Record<string, unknown>[] = [];
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
      if (String(url).endsWith("/destinations")) {
        return Promise.resolve({ ok: true, json: async () => ([
          { stationId: "s2", stationNumber: 2, stationName: "صندوق ب", branchId: "b2", branchName: "الفرع ب", sameBranch: false },
        ]) });
      }
      if (String(url).endsWith("/reasons")) return Promise.resolve({ ok: true, json: async () => ({ reasons: [] }) });
      bodies.push(JSON.parse(String(init?.body)));
      return Promise.resolve({ ok: true, json: async () => ({ transfer: { ...incoming, direction: "out", toBranch: "الفرع ب", toStation: 2 } }) });
    }));
    const sent = vi.fn();
    render(<CashTransferSendDialog session={session} onClose={() => undefined} onSent={sent} />);
    fireEvent.click(await screen.findByRole("radio", { name: /نقطة 2/ }));
    fireEvent.change(screen.getByLabelText("النقد"), { target: { value: "150" } });
    fireEvent.change(screen.getByLabelText("كرر النقد"), { target: { value: "15" } });
    expect(screen.getByText("مبلغا النقد غير متطابقين.")).toBeTruthy();
    expect((screen.getByRole("button", { name: "تحويل" }) as HTMLButtonElement).disabled).toBe(true);
    fireEvent.change(screen.getByLabelText("كرر النقد"), { target: { value: "150" } });
    fireEvent.click(screen.getByRole("button", { name: "تحويل" }));
    expect(await screen.findByText("تم التحويل")).toBeTruthy();
    expect(sent).toHaveBeenCalledTimes(1);
    expect(bodies).toHaveLength(1);
    expect(bodies[0]).toMatchObject({ toStationId: "s2", amount: 150, confirmAmount: 150, receiptsAmount: 0, confirmReceiptsAmount: 0 });
    expect(String(bodies[0].requestId)).toMatch(/^[0-9a-f-]{36}$/);
  });
});

describe("transfer reason", () => {
  function stub(bodies: Record<string, unknown>[]) {
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
      if (String(url).endsWith("/destinations")) {
        return Promise.resolve({ ok: true, json: async () => ([
          { stationId: "s2", stationNumber: 1, stationName: "جرار المخزن", branchId: "b2", branchName: "المخزن", sameBranch: false },
        ]) });
      }
      if (String(url).endsWith("/reasons")) return Promise.resolve({ ok: true, json: async () => ({ reasons: ["ضيافة", "منظفات"] }) });
      bodies.push({ url, ...JSON.parse(String(init?.body)) });
      return Promise.resolve({ ok: true, json: async () => ({ transfer: { ...incoming, direction: "out" } }) });
    }));
  }

  async function fill() {
    fireEvent.click(await screen.findByRole("radio", { name: /نقطة 1/ }));
    fireEvent.change(screen.getByLabelText("النقد"), { target: { value: "50" } });
    fireEvent.change(screen.getByLabelText("كرر النقد"), { target: { value: "50" } });
  }

  it("lists the budget reason first, then the expense destinations, then other", () => {
    expect(transferReasons(["ضيافة", "ميزانية", "ضيافة", " "])).toEqual(["ميزانية", "ضيافة", "أخرى"]);
    expect(transferReasons([])).toEqual(["ميزانية", "أخرى"]);
    expect(noteWithReason("ضيافة", " قهوة ")).toBe("ضيافة — قهوة");
    expect(noteWithReason("", "")).toBe("");
  });

  it("sends the chosen reason with the note as an ordinary transfer", async () => {
    const bodies: Record<string, unknown>[] = [];
    stub(bodies);
    render(<CashTransferSendDialog session={session} onClose={() => undefined} onSent={() => undefined} />);
    await fill();
    fireEvent.click(screen.getByRole("button", { name: /سبب التحويل/ }));
    fireEvent.change(screen.getByLabelText("بحث في أسباب التحويل"), { target: { value: "ضياف" } });
    expect(screen.queryByRole("radio", { name: "منظفات" })).toBeNull();
    fireEvent.click(await screen.findByRole("radio", { name: "ضيافة" }));
    fireEvent.change(screen.getByLabelText("توضيح"), { target: { value: "قهوة" } });
    fireEvent.click(screen.getByRole("button", { name: "تحويل" }));
    expect(await screen.findByText("تم التحويل")).toBeTruthy();
    expect(bodies).toHaveLength(1);
    expect(bodies[0]).toMatchObject({ url: "/api/cash-transfers", amount: 50, note: "ضيافة — قهوة" });
  });

  it("asks for the text when other is chosen", async () => {
    const bodies: Record<string, unknown>[] = [];
    stub(bodies);
    render(<CashTransferSendDialog session={session} onClose={() => undefined} onSent={() => undefined} />);
    await fill();
    fireEvent.click(screen.getByRole("button", { name: /سبب التحويل/ }));
    fireEvent.click(screen.getByRole("radio", { name: "أخرى" }));
    const send = screen.getByRole("button", { name: "تحويل" }) as HTMLButtonElement;
    expect(send.disabled).toBe(true);
    fireEvent.change(screen.getByLabelText("اكتب السبب"), { target: { value: "تصليح الباب" } });
    fireEvent.click(send);
    expect(await screen.findByText("تم التحويل")).toBeTruthy();
    expect(bodies[0]).toMatchObject({ note: "تصليح الباب" });
  });
});

describe("enter key in the send dialog", () => {
  it("moves through the boxes in order, then to the send button, and sends only from the button", async () => {
    const bodies: Record<string, unknown>[] = [];
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
      if (String(url).endsWith("/destinations")) {
        return Promise.resolve({ ok: true, json: async () => ([
          { stationId: "s2", stationNumber: 2, stationName: "صندوق ب", branchId: "b2", branchName: "الفرع ب", sameBranch: false },
        ]) });
      }
      if (String(url).endsWith("/reasons")) return Promise.resolve({ ok: true, json: async () => ({ reasons: [] }) });
      bodies.push(JSON.parse(String(init?.body)));
      return Promise.resolve({ ok: true, json: async () => ({ transfer: { ...incoming, direction: "out" } }) });
    }));
    render(<CashTransferSendDialog session={session} onClose={() => undefined} onSent={() => undefined} />);
    fireEvent.click(await screen.findByRole("radio", { name: /نقطة 2/ }));
    await waitFor(() => expect(document.activeElement).toBe(screen.getByLabelText("النقد")));
    const order = ["النقد", "كرر النقد", "الوصولات", "كرر الوصولات", "توضيح"];
    fireEvent.change(screen.getByLabelText("النقد"), { target: { value: "150" } });
    fireEvent.change(screen.getByLabelText("كرر النقد"), { target: { value: "150" } });
    for (let index = 0; index < order.length - 1; index += 1) {
      fireEvent.keyDown(screen.getByLabelText(order[index]), { key: "Enter" });
      expect(document.activeElement).toBe(screen.getByLabelText(order[index + 1]));
    }
    expect(bodies).toHaveLength(0);
    fireEvent.keyDown(screen.getByLabelText("توضيح"), { key: "Enter" });
    expect(document.activeElement).toBe(screen.getByRole("button", { name: "تحويل" }));
    expect(bodies).toHaveLength(0);
  });

  it("shows why when Enter reaches a send button that is not ready", async () => {
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({ ok: true, json: async () => ([
      { stationId: "s2", stationNumber: 2, stationName: "صندوق ب", branchId: "b2", branchName: "الفرع ب", sameBranch: false },
    ]) })));
    render(<CashTransferSendDialog session={session} onClose={() => undefined} onSent={() => undefined} />);
    await screen.findByRole("radio", { name: /نقطة 2/ });
    fireEvent.keyDown(screen.getByLabelText("توضيح"), { key: "Enter" });
    expect(screen.getByText("اختر وجهة التحويل.")).toBeTruthy();
  });
});

describe("cash and receipts", () => {
  it("checks the cash and receipts entries, each typed twice", () => {
    expect(splitProblem("", "", "", "")).toBe("أدخل مبلغ النقد أو الوصولات.");
    expect(splitProblem("100", "10", "", "")).toBe("مبلغ النقد الأول لا يطابق الثاني.");
    expect(splitProblem("", "", "50", "5")).toBe("مبلغ الوصولات الأول لا يطابق الثاني.");
    expect(splitProblem("", "", "50", "50")).toBeNull();
    expect(splitProblem("100", "100", "50", "50.0")).toBeNull();
    expect(cashOf({ amount: 150, receiptsAmount: 40 })).toBe(110);
    expect(receiptsOf({})).toBe(0);
  });

  it("sends cash and receipts apart and shows the split before sending", async () => {
    const bodies: Record<string, unknown>[] = [];
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
      if (String(url).endsWith("/destinations")) {
        return Promise.resolve({ ok: true, json: async () => ([
          { stationId: "s2", stationNumber: 1, stationName: "جرار المخزن", branchId: "b2", branchName: "المخزن", sameBranch: false },
        ]) });
      }
      if (String(url).endsWith("/reasons")) return Promise.resolve({ ok: true, json: async () => ({ reasons: [] }) });
      bodies.push(JSON.parse(String(init?.body)));
      return Promise.resolve({ ok: true, json: async () => ({ transfer: { ...incoming, amount: 2000, cashAmount: 1400, receiptsAmount: 600, direction: "out" } }) });
    }));
    render(<CashTransferSendDialog session={session} onClose={() => undefined} onSent={() => undefined} />);
    fireEvent.click(await screen.findByRole("radio", { name: /نقطة 1/ }));
    fireEvent.change(screen.getByLabelText("النقد"), { target: { value: "1400" } });
    fireEvent.change(screen.getByLabelText("كرر النقد"), { target: { value: "1400" } });
    fireEvent.change(screen.getByLabelText("الوصولات"), { target: { value: "600" } });
    fireEvent.change(screen.getByLabelText("كرر الوصولات"), { target: { value: "60" } });
    expect(screen.getByText("مبلغا الوصولات غير متطابقين.")).toBeTruthy();
    fireEvent.change(screen.getByLabelText("كرر الوصولات"), { target: { value: "600" } });
    expect(screen.getByText(/نقد ₪ 1,400.00 \+ وصولات ₪ 600.00/)).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "تحويل" }));
    expect(await screen.findByText("تم التحويل")).toBeTruthy();
    expect(bodies[0]).toMatchObject({ amount: 1400, confirmAmount: 1400, receiptsAmount: 600, confirmReceiptsAmount: 600 });
    expect(screen.getByText("نقد ₪ 1,400.00 · وصولات ₪ 600.00")).toBeTruthy();
  });

  it("asks the receiver to tick the cash and the receipts before taking them", async () => {
    const calls: string[] = [];
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
      calls.push(`${init?.method ?? "GET"} ${url}`);
      if (init?.method === "POST") return Promise.resolve({ ok: true, json: async () => ({ transfer: { ...incoming, status: "Accepted" }, message: "تم الاستلام." }) });
      return Promise.resolve({ ok: true, json: async () => ({ incoming: [{ ...incoming, amount: 2000, cashAmount: 1400, receiptsAmount: 600 }], recent: [] }) });
    }));
    render(<CashTransferReceiveDialog session={session} onClose={() => undefined} onChanged={() => undefined} />);
    expect(await screen.findByText("نقد ₪ 1,400.00 · وصولات ₪ 600.00")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "استلام" }));
    const accept = screen.getByRole("button", { name: "تأكيد استلام ₪ 2,000.00" }) as HTMLButtonElement;
    expect(accept.disabled).toBe(true);
    fireEvent.click(screen.getByLabelText(/عددت النقد/));
    expect(accept.disabled).toBe(true);
    fireEvent.click(screen.getByLabelText(/راجعت الوصولات/));
    expect(accept.disabled).toBe(false);
    fireEvent.click(accept);
    await waitFor(() => expect(calls.some((call) => call === "POST /api/cash-transfers/t1/accept")).toBe(true));
  });
});

describe("receive dialog", () => {
  it("asks to confirm before adding the money, and needs a reason to reject", async () => {
    const calls: string[] = [];
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
      calls.push(`${init?.method ?? "GET"} ${url} ${init?.body ?? ""}`);
      if (init?.method === "POST") {
        return Promise.resolve({ ok: true, json: async () => ({ transfer: { ...incoming, status: "Rejected" }, message: "تم الرفض وأُعيد المبلغ إلى المرسل." }) });
      }
      return Promise.resolve({ ok: true, json: async () => ({ incoming: [incoming], recent: [] }) });
    }));
    const changed = vi.fn();
    render(<CashTransferReceiveDialog session={session} onClose={() => undefined} onChanged={changed} />);
    expect(await screen.findByText("₪ 150.00")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "استلام" }));
    expect(screen.getByRole("button", { name: "تأكيد استلام ₪ 150.00" })).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "تراجع" }));

    fireEvent.click(screen.getByRole("button", { name: "رفض" }));
    const confirm = screen.getByRole("button", { name: "تأكيد الرفض" }) as HTMLButtonElement;
    expect(confirm.disabled).toBe(true);
    fireEvent.change(screen.getByLabelText("سبب الرفض"), { target: { value: "المبلغ ناقص" } });
    fireEvent.click(confirm);
    await waitFor(() => expect(changed).toHaveBeenCalledTimes(1));
    expect(calls.some((call) => call.startsWith("POST /api/cash-transfers/t1/reject") && call.includes("المبلغ ناقص"))).toBe(true);
    expect(await screen.findByText("تم الرفض وأُعيد المبلغ إلى المرسل.")).toBeTruthy();
  });

  it("does not offer reject on returned money", async () => {
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({
      ok: true,
      json: async () => ({ incoming: [{ ...incoming, kind: "Return", canReject: false }], recent: [] }),
    })));
    render(<CashTransferReceiveDialog session={session} onClose={() => undefined} onChanged={() => undefined} />);
    expect(await screen.findByText("مبلغ مُرجَع")).toBeTruthy();
    expect(screen.queryByRole("button", { name: "رفض" })).toBeNull();
    expect(screen.getByRole("button", { name: "استلام" })).toBeTruthy();
  });

  it("resends returned money: new point, same amount and notes, then closes the return", async () => {
    const calls: { url: string; body: Record<string, unknown> | null }[] = [];
    let accepted = false;
    const returned = { ...incoming, transferId: "r1", kind: "Return" as const, canReject: false, amount: 40, fromBranch: "المخزن", fromStation: 14, fromStationName: "موبايل طارق", note: "إرجاع تحويل مرفوض: أعد إرسالها", originalNote: "دفعة الصباح" };
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
      const body = init?.body ? JSON.parse(String(init.body)) as Record<string, unknown> : null;
      if (init?.method === "POST") calls.push({ url: String(url), body });
      if (String(url).endsWith("/destinations")) {
        return Promise.resolve({ ok: true, json: async () => ([
          { stationId: "s14", stationNumber: 14, stationName: "موبايل طارق", branchId: "b4", branchName: "المخزن", sameBranch: false },
          { stationId: "s3", stationNumber: 3, stationName: "جرار 3", branchId: "b4", branchName: "المخزن", sameBranch: false },
        ]) });
      }
      if (String(url).endsWith("/r1/accept")) {
        accepted = true;
        return Promise.resolve({ ok: true, json: async () => ({ transfer: { ...returned, status: "Accepted" } }) });
      }
      if (init?.method === "POST") {
        return Promise.resolve({ ok: true, json: async () => ({ transfer: { ...returned, transferId: "n1", kind: "Transfer", direction: "out", toBranch: "المخزن", toStation: 3 } }) });
      }
      return Promise.resolve({ ok: true, json: async () => ({ incoming: accepted ? [] : [returned], recent: [] }) });
    }));
    const changed = vi.fn();
    render(<CashTransferReceiveDialog session={session} onClose={() => undefined} onChanged={changed} />);
    fireEvent.click(await screen.findByRole("button", { name: "إعادة إرسال" }));
    expect(await screen.findByText("رفضت هذا المبلغ")).toBeTruthy();
    expect((screen.getByLabelText("توضيح") as HTMLInputElement).value).toBe("دفعة الصباح");
    expect(screen.queryByLabelText("كرر المبلغ")).toBeNull();
    fireEvent.click(screen.getByRole("radio", { name: /نقطة 3/ }));
    const dialog = screen.getByRole("dialog", { name: "إعادة إرسال مبلغ" });
    fireEvent.click(within(dialog).getByRole("button", { name: "إعادة إرسال" }));
    expect(await screen.findByText("أُغلق المبلغ المُرجَع وأُرسل من جديد.")).toBeTruthy();
    expect(calls.map((call) => call.url)).toEqual(["/api/cash-transfers", "/api/cash-transfers/r1/accept"]);
    expect(calls[0].body).toMatchObject({ toStationId: "s3", amount: 40, confirmAmount: 40, note: "دفعة الصباح" });
    expect(changed).toHaveBeenCalled();
    await waitFor(() => expect(screen.queryByText("مبلغ مُرجَع")).toBeNull());
  });

  it("carries the return note when the original transfer had none", () => {
    expect(resendNote({ note: "إرجاع تحويل مرفوض: x", originalNote: null })).toBe("إرجاع تحويل مرفوض: x");
    expect(resendNote({ note: "إرجاع", originalNote: " أصل " })).toBe("أصل");
  });
});
