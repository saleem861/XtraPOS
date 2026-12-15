import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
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

const denomination = { denominationId: "coin", unitValue: 1, displayName: "شيكل", sortOrder: 1 };
const sentence = "المجموع المعدود لا يطابق الرصيد المتوقع. أعد العد.";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("cash drawer recount", () => {
  it("places the recount note once between the first and second totals", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    let releaseCount: (value: unknown) => void = () => undefined;
    const countResult = new Promise((resolve) => { releaseCount = resolve; });
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
      if (String(url).endsWith("/context")) {
        return Promise.resolve({ ok: true, json: async () => ({ shiftOpen: true, denominations: [denomination] }) });
      }
      expect(init?.method).toBe("POST");
      return countResult;
    }));

    render(<CashDrawerScreen session={session} onBack={() => undefined} />);
    const quantity = await screen.findByLabelText("كمية شيكل");
    fireEvent.change(quantity, { target: { value: "4" } });
    fireEvent.click(screen.getByRole("button", { name: "تأكيد العد" }));
    expect((await screen.findByRole("status")).textContent).toContain("جاري حفظ العد");

    releaseCount({
      ok: true,
      json: async () => ({ outcome: "Retry", attempt: 1, status: "Shortage", difference: -1, counted: 4, countId: "first", charged: false, message: sentence }),
    });
    const note = await screen.findByText(sentence);
    expect(screen.queryByRole("status")).toBeNull();
    expect(screen.getAllByText(sentence)).toHaveLength(1);
    const stack = note.parentElement;
    const labels = [...stack!.querySelectorAll("span, p")].map((node) => node.textContent);
    expect(labels).toEqual(["العد الأول", sentence, "العد الثاني"]);
  });

  it("splits every denomination into equal rows inside the space above the keypad", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    const items = ["نصف شيكل", "شيكل", "شيكلان", "خمسمائة شيكل"].map((name, index) => ({
      denominationId: `coin-${index}`,
      unitValue: index + 1,
      displayName: name,
      sortOrder: index,
    }));
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({
      ok: true,
      json: async () => ({ shiftOpen: true, denominations: items }),
    })));

    const view = render(<CashDrawerScreen session={session} onBack={() => undefined} />);
    await screen.findByLabelText("كمية خمسمائة شيكل");
    const grid = view.container.querySelector(".drawer-grid") as HTMLElement;
    expect(grid.style.gridTemplateColumns).toBe("repeat(3, minmax(0, 1fr))");
    expect(grid.style.gridTemplateRows).toBe("repeat(2, minmax(0, 1fr))");
  });

  it("adds the deferred paper amount by value to the counted total and sends it", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    const fetchMock = vi.fn((url: string, init?: RequestInit) => {
      if (String(url).endsWith("/context")) {
        return Promise.resolve({ ok: true, json: async () => ({ shiftOpen: true, denominations: [{ ...denomination, unitValue: 10, displayName: "عشرة" }] }) });
      }
      return Promise.resolve({
        ok: true,
        json: async () => ({ outcome: "Saved", attempt: 1, status: "Matched", difference: 0, counted: 57.5, deferred: 37.5, countId: "c", charged: false, message: "تم الجرد." }),
      });
    });
    vi.stubGlobal("fetch", fetchMock);

    const back = vi.fn();
    render(<CashDrawerScreen session={session} onBack={back} />);
    fireEvent.change(await screen.findByLabelText("كمية عشرة"), { target: { value: "2" } });
    fireEvent.change(screen.getByLabelText("مبلغ مؤجل (ورقي)"), { target: { value: "37.555" } });
    expect((screen.getByLabelText("مبلغ مؤجل (ورقي)") as HTMLInputElement).value).toBe("37.55");
    expect(screen.getByText("₪ 57.55")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "تأكيد العد" }));
    await vi.waitFor(() => expect(back).toHaveBeenCalledTimes(1));
    const body = JSON.parse(String(fetchMock.mock.calls[1][1]?.body));
    expect(body.deferredAmount).toBe(37.55);
    expect(body.lines).toEqual([{ denominationId: "coin", quantity: 2 }]);
    expect(screen.queryByText("تم الجرد")).toBeNull();
  });

  it("shows the card tile only when cards are enabled and sends the card amount", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    const fetchMock = vi.fn((url: string) => {
      if (String(url).endsWith("/context")) {
        return Promise.resolve({ ok: true, json: async () => ({ shiftOpen: true, cardsEnabled: true, denominations: [{ ...denomination, unitValue: 10, displayName: "عشرة" }] }) });
      }
      return Promise.resolve({
        ok: true,
        json: async () => ({ outcome: "Saved", attempt: 1, status: "Matched", difference: 0, counted: 140, card: 120, countId: "c", charged: false, message: "تم الجرد." }),
      });
    });
    vi.stubGlobal("fetch", fetchMock);

    const back = vi.fn();
    render(<CashDrawerScreen session={session} onBack={back} />);
    fireEvent.change(await screen.findByLabelText("كمية عشرة"), { target: { value: "2" } });
    fireEvent.change(screen.getByLabelText("بطاقات"), { target: { value: "120" } });
    expect(screen.getByText("₪ 140.00")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "تأكيد العد" }));
    await vi.waitFor(() => expect(back).toHaveBeenCalledTimes(1));
    const body = JSON.parse(String(fetchMock.mock.calls[1][1]?.body));
    expect(body.cardAmount).toBe(120);
  });

  it("has no card tile when cards are not enabled", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({ ok: true, json: async () => ({ shiftOpen: true, denominations: [{ ...denomination, unitValue: 10, displayName: "عشرة" }] }) })));
    render(<CashDrawerScreen session={session} onBack={() => undefined} />);
    await screen.findByLabelText("كمية عشرة");
    expect(screen.queryByLabelText("بطاقات")).toBeNull();
  });

  it("shows a reason when the server answers without JSON instead of doing nothing", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      if (String(url).endsWith("/context")) {
        return Promise.resolve({ ok: true, json: async () => ({ shiftOpen: true, denominations: [denomination] }) });
      }
      return Promise.resolve({ ok: false, status: 500, json: async () => { throw new SyntaxError("Unexpected end of JSON input"); } });
    }));
    render(<CashDrawerScreen session={session} onBack={() => undefined} />);
    fireEvent.change(await screen.findByLabelText("كمية شيكل"), { target: { value: "4" } });
    fireEvent.click(screen.getByRole("button", { name: "تأكيد العد" }));
    expect(await screen.findByText(/تعذر حفظ الجرد \(رمز 500\)/)).toBeTruthy();
  });

  it("shows a reason when the branch program cannot be reached", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      if (String(url).endsWith("/context")) {
        return Promise.resolve({ ok: true, json: async () => ({ shiftOpen: true, denominations: [denomination] }) });
      }
      return Promise.reject(new TypeError("Failed to fetch"));
    }));
    render(<CashDrawerScreen session={session} onBack={() => undefined} />);
    fireEvent.change(await screen.findByLabelText("كمية شيكل"), { target: { value: "4" } });
    fireEvent.click(screen.getByRole("button", { name: "تأكيد العد" }));
    expect(await screen.findByText("تعذر الاتصال ببرنامج الفرع. تحقق من الاتصال وأعد المحاولة.")).toBeTruthy();
  });

  it("after the second confirm shows expected, difference and status, then saves with an optional reason and goes back", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    const bodies: Record<string, unknown>[] = [];
    const fetchMock = vi.fn((url: string, init?: RequestInit) => {
      if (String(url).endsWith("/context")) {
        return Promise.resolve({ ok: true, json: async () => ({ shiftOpen: true, denominations: [denomination] }) });
      }
      const body = JSON.parse(String(init?.body)) as Record<string, unknown>;
      bodies.push(body);
      const reply = bodies.length === 1
        ? { outcome: "Retry", attempt: 1, status: "Shortage", difference: -6, counted: 4, countId: "first", charged: false, message: sentence }
        : body.finish
          ? { outcome: "Saved", attempt: 2, status: "Shortage", difference: -5, counted: 5, expected: 10, countId: "second", charged: true, message: "تم الجرد." }
          : { outcome: "Review", attempt: 2, status: "Shortage", difference: -5, counted: 5, expected: 10, countId: "first", charged: false, message: "" };
      return Promise.resolve({ ok: true, json: async () => reply });
    });
    vi.stubGlobal("fetch", fetchMock);
    const back = vi.fn();

    render(<CashDrawerScreen session={session} onBack={back} />);
    fireEvent.change(await screen.findByLabelText("كمية شيكل"), { target: { value: "4" } });
    fireEvent.click(screen.getByRole("button", { name: "تأكيد العد" }));
    await screen.findByText(sentence);
    expect(bodies[0].finish).toBe(true);

    fireEvent.change(screen.getByLabelText("كمية شيكل"), { target: { value: "5" } });
    fireEvent.click(screen.getByRole("button", { name: "تأكيد العد" }));
    const result = await screen.findByRole("group", { name: "نتيجة الجرد" });
    expect(bodies[1]).toMatchObject({ parentCountId: "first", finish: false, justification: null });
    expect(result.textContent).toContain("مبلغ الجرار المفترض");
    expect(result.textContent).toContain("₪ 10.00");
    expect(result.textContent).toContain("₪ 5.00");
    expect(result.textContent).toContain("نقص");
    expect(back).not.toHaveBeenCalled();

    // التبرير اختياري: الحفظ يعمل دون كتابة شيء.
    const save = screen.getByRole("button", { name: "حفظ الجرد" }) as HTMLButtonElement;
    expect(save.disabled).toBe(false);
    fireEvent.click(save);
    await vi.waitFor(() => expect(back).toHaveBeenCalledTimes(1));
    expect(bodies[2]).toMatchObject({ parentCountId: "first", finish: true, justification: null });
  });

  it("changing a quantity after the result hides it so the count is confirmed again", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    let calls = 0;
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      if (String(url).endsWith("/context")) {
        return Promise.resolve({ ok: true, json: async () => ({ shiftOpen: true, denominations: [denomination] }) });
      }
      calls += 1;
      const reply = calls === 1
        ? { outcome: "Retry", attempt: 1, status: "Surplus", difference: 2, counted: 12, countId: "first", charged: false, message: sentence }
        : { outcome: "Review", attempt: 2, status: "Surplus", difference: 2, counted: 12, expected: 10, countId: "first", charged: false, message: "" };
      return Promise.resolve({ ok: true, json: async () => reply });
    }));
    render(<CashDrawerScreen session={session} onBack={() => undefined} />);
    fireEvent.change(await screen.findByLabelText("كمية شيكل"), { target: { value: "12" } });
    fireEvent.click(screen.getByRole("button", { name: "تأكيد العد" }));
    await screen.findByText(sentence);
    fireEvent.change(screen.getByLabelText("كمية شيكل"), { target: { value: "12" } });
    fireEvent.click(screen.getByRole("button", { name: "تأكيد العد" }));
    expect((await screen.findByRole("group", { name: "نتيجة الجرد" })).textContent).toContain("زيادة");
    fireEvent.change(screen.getByLabelText("التبرير (اختياري)"), { target: { value: "خطأ في الباقي" } });
    fireEvent.change(screen.getByLabelText("كمية شيكل"), { target: { value: "11" } });
    expect(screen.queryByRole("group", { name: "نتيجة الجرد" })).toBeNull();
    expect(screen.getByRole("button", { name: "تأكيد العد" })).toBeTruthy();
  });
});
