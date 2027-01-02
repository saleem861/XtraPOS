import { cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
import { CashDrawerScreen, splitDifference } from "./CashDrawerScreen";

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

/** نافذة نوع الجرد تظهر أولاً: يختار الموظف النوع ثم يؤكد. */
async function chooseType(label = "جرد طبيعي دوري") {
  fireEvent.click(await screen.findByRole("radio", { name: new RegExp(label) }));
  fireEvent.click(screen.getByRole("button", { name: "تأكيد" }));
}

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
    await chooseType();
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
    await chooseType();
    await screen.findByLabelText("كمية خمسمائة شيكل");
    const grid = view.container.querySelector(".drawer-grid") as HTMLElement;
    expect(grid.style.gridTemplateColumns).toBe("repeat(3, minmax(0, 1fr))");
    expect(grid.style.gridTemplateRows).toBe("repeat(2, minmax(0, 1fr))");
  });

  it("keeps the number pad fixed while the letters keyboard shows and hides", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: true, addEventListener() {}, removeEventListener() {} }));
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({
      ok: true,
      json: async () => ({ shiftOpen: true, denominations: [denomination] }),
    })));
    // jsdom بلا تخطيط: الخانة «ظاهرة» ليجدها ترتيب الحقول.
    const rects = vi.spyOn(HTMLElement.prototype, "getClientRects").mockReturnValue([{}] as unknown as DOMRectList);

    render(<CashDrawerScreen session={session} onBack={() => undefined} />);
    await chooseType();
    const quantity = await screen.findByLabelText("كمية شيكل") as HTMLInputElement;
    // بلا لمس الخانة أولاً: الرقم يُكتب في الخانة المحددة.
    fireEvent.click(screen.getByRole("button", { name: "مفتاح 7" }));
    expect(quantity.value).toBe("7");

    expect(screen.getByLabelText("لوحة المفاتيح").querySelector(".nc-pad")).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "إخفاء لوحة المفاتيح" }));
    expect(screen.queryByLabelText("لوحة المفاتيح")).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "مفتاح 5" }));
    expect(quantity.value).toBe("75");
    fireEvent.click(screen.getByRole("button", { name: "إظهار لوحة المفاتيح" }));
    expect(screen.getByLabelText("لوحة المفاتيح")).toBeTruthy();
    rects.mockRestore();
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
    await chooseType();
    fireEvent.change(await screen.findByLabelText("كمية عشرة"), { target: { value: "2" } });
    fireEvent.change(screen.getByLabelText("مبلغ مؤجل (ورقي)"), { target: { value: "37.555" } });
    expect((screen.getByLabelText("مبلغ مؤجل (ورقي)") as HTMLInputElement).value).toBe("37.55");
    expect(screen.getByText("₪ 57.55")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "تأكيد العد" }));
    expect(await screen.findByText("الجرد صحيح")).toBeTruthy();
    expect(screen.getByText("مطابق من التأكيد الأول")).toBeTruthy();
    expect(back).not.toHaveBeenCalled();
    await vi.waitFor(() => expect(back).toHaveBeenCalledTimes(1), { timeout: 4000 });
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
    await chooseType();
    fireEvent.change(await screen.findByLabelText("كمية عشرة"), { target: { value: "2" } });
    fireEvent.change(screen.getByLabelText("بطاقات ووصولات"), { target: { value: "120" } });
    expect(screen.getByText("₪ 140.00")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "تأكيد العد" }));
    await vi.waitFor(() => expect(back).toHaveBeenCalledTimes(1), { timeout: 4000 });
    const body = JSON.parse(String(fetchMock.mock.calls[1][1]?.body));
    expect(body.cardAmount).toBe(120);
  });

  it("has no card tile when cards are not enabled", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({ ok: true, json: async () => ({ shiftOpen: true, denominations: [{ ...denomination, unitValue: 10, displayName: "عشرة" }] }) })));
    render(<CashDrawerScreen session={session} onBack={() => undefined} />);
    await chooseType();
    await screen.findByLabelText("كمية عشرة");
    expect(screen.queryByLabelText("بطاقات ووصولات")).toBeNull();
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
    await chooseType();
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
    await chooseType();
    fireEvent.change(await screen.findByLabelText("كمية شيكل"), { target: { value: "4" } });
    fireEvent.click(screen.getByRole("button", { name: "تأكيد العد" }));
    expect(await screen.findByText("تعذر الاتصال ببرنامج الفرع. تحقق من الاتصال وأعد المحاولة.")).toBeTruthy();
  });

  it("the second confirm saves at once, then an optional reason has its own save, and «إنهاء» goes back", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    const bodies: Record<string, unknown>[] = [];
    const urls: string[] = [];
    const fetchMock = vi.fn((url: string, init?: RequestInit) => {
      if (String(url).endsWith("/context")) {
        return Promise.resolve({ ok: true, json: async () => ({ shiftOpen: true, denominations: [denomination] }) });
      }
      urls.push(String(url));
      const body = JSON.parse(String(init?.body)) as Record<string, unknown>;
      bodies.push(body);
      if (String(url).endsWith("/justification")) {
        return Promise.resolve({ ok: true, json: async () => ({ countId: "second", justification: body.justification }) });
      }
      const reply = bodies.length === 1
        ? { outcome: "Retry", attempt: 1, status: "Shortage", difference: -6, counted: 4, countId: "first", charged: false, message: sentence }
        : { outcome: "Saved", attempt: 2, status: "Shortage", difference: -5, counted: 5, expected: 10, countId: "second", countType: "Periodic", charged: true, message: "تم الجرد." };
      return Promise.resolve({ ok: true, json: async () => reply });
    });
    vi.stubGlobal("fetch", fetchMock);
    const back = vi.fn();

    render(<CashDrawerScreen session={session} onBack={back} />);
    await chooseType();
    fireEvent.change(await screen.findByLabelText("كمية شيكل"), { target: { value: "4" } });
    fireEvent.click(screen.getByRole("button", { name: "تأكيد العد" }));
    await screen.findByText(sentence);
    expect(bodies[0]).toMatchObject({ finish: true, countType: "Periodic" });

    fireEvent.change(screen.getByLabelText("كمية شيكل"), { target: { value: "5" } });
    fireEvent.click(screen.getByRole("button", { name: "تأكيد العد" }));
    const result = await screen.findByRole("group", { name: "نتيجة الجرد" });
    // العد الثاني يحفظ مباشرة (لا زر «حفظ الجرد»).
    expect(bodies[1]).toMatchObject({ parentCountId: "first", finish: true, justification: null });
    expect(screen.queryByRole("button", { name: "حفظ الجرد" })).toBeNull();
    expect(result.textContent).toContain("₪ 10.00");
    expect(result.textContent).toContain("₪ 5.00");
    expect(result.textContent).toContain("نقص");
    expect(screen.queryByText("الجرد صحيح")).toBeNull();
    expect(back).not.toHaveBeenCalled();
    // الجرد الدوري: لا تقرير شيفت.
    expect(screen.queryByRole("button", { name: "استعراض التقرير" })).toBeNull();

    expect(screen.queryByRole("button", { name: "حفظ التبرير" })).toBeNull();
    fireEvent.change(screen.getByLabelText("التبرير (اختياري)"), { target: { value: "أعطيت باقي زائد" } });
    fireEvent.click(screen.getByRole("button", { name: "حفظ التبرير" }));
    expect(await screen.findByText("تم حفظ التبرير.")).toBeTruthy();
    expect(urls[2]).toBe("/api/cash-drawer/counts/second/justification");
    expect(bodies[2]).toEqual({ justification: "أعطيت باقي زائد" });

    fireEvent.click(screen.getByRole("button", { name: "إنهاء" }));
    expect(back).toHaveBeenCalledTimes(1);
  });

  it("a matched second confirm shows the «الجرد صحيح» mark and stays until «إنهاء»", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    let calls = 0;
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      if (String(url).endsWith("/context")) {
        return Promise.resolve({ ok: true, json: async () => ({ shiftOpen: true, denominations: [denomination] }) });
      }
      calls += 1;
      const reply = calls === 1
        ? { outcome: "Retry", attempt: 1, status: "Shortage", difference: -6, counted: 4, countId: "first", charged: false, message: sentence }
        : { outcome: "Saved", attempt: 2, status: "Matched", difference: 0, counted: 10, expected: 10, countId: "second", countType: "Periodic", charged: false, message: "تم الجرد." };
      return Promise.resolve({ ok: true, json: async () => reply });
    }));
    const back = vi.fn();
    render(<CashDrawerScreen session={session} onBack={back} />);
    await chooseType();
    fireEvent.change(await screen.findByLabelText("كمية شيكل"), { target: { value: "4" } });
    fireEvent.click(screen.getByRole("button", { name: "تأكيد العد" }));
    await screen.findByText(sentence);
    fireEvent.change(screen.getByLabelText("كمية شيكل"), { target: { value: "10" } });
    fireEvent.click(screen.getByRole("button", { name: "تأكيد العد" }));
    expect(await screen.findByRole("status", { name: "الجرد صحيح" })).toBeTruthy();
    expect(screen.getByText("مطابق في التأكيد الثاني")).toBeTruthy();
    expect(screen.queryByLabelText("التبرير (اختياري)")).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "إنهاء" }));
    expect(back).toHaveBeenCalledTimes(1);
  });

  it("a shift end count keeps the result open with report view and print buttons", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    const bodies: Record<string, unknown>[] = [];
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
      if (String(url).endsWith("/context")) {
        return Promise.resolve({ ok: true, json: async () => ({ shiftOpen: true, denominations: [denomination] }) });
      }
      bodies.push(JSON.parse(String(init?.body)));
      return Promise.resolve({ ok: true, json: async () => ({ outcome: "Saved", attempt: 1, status: "Matched", difference: 0, counted: 10, expected: 10, countId: "end", countType: "ShiftEnd", charged: false, message: "تم الجرد." }) });
    }));
    const back = vi.fn();
    render(<CashDrawerScreen session={session} onBack={back} />);
    await chooseType("إنهاء شيفت");
    expect(screen.getByRole("button", { name: "نوع الجرد: إنهاء شيفت" })).toBeTruthy();
    fireEvent.change(await screen.findByLabelText("كمية شيكل"), { target: { value: "10" } });
    fireEvent.click(screen.getByRole("button", { name: "تأكيد العد" }));
    expect(await screen.findByRole("button", { name: "استعراض التقرير" })).toBeTruthy();
    expect(screen.getByRole("button", { name: "طباعة التقرير" })).toBeTruthy();
    expect(screen.getByRole("status", { name: "الجرد صحيح" })).toBeTruthy();
    expect(bodies[0]).toMatchObject({ countType: "ShiftEnd" });
    expect(back).not.toHaveBeenCalled();
    expect(screen.queryByRole("button", { name: "تأكيد العد" })).toBeNull();
  });

  it("back on the count type dialog leaves the drawer screen", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({ ok: true, json: async () => ({ shiftOpen: true, denominations: [denomination] }) })));
    const back = vi.fn();
    render(<CashDrawerScreen session={session} onBack={back} />);
    const dialog = await screen.findByRole("dialog", { name: "نوع الجرد" });
    expect(dialog.textContent).toContain("استلام شيفت");
    expect(dialog.textContent).toContain("جرد طبيعي دوري");
    expect((screen.getByRole("button", { name: "تأكيد" }) as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(within(dialog).getByRole("button", { name: "رجوع" }));
    expect(back).toHaveBeenCalledTimes(1);
  });

  it("asks the sale screen to open the drawer only once the count type is confirmed", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({ ok: true, json: async () => ({ shiftOpen: true, denominations: [denomination] }) })));
    const kick = vi.fn();
    render(<CashDrawerScreen session={session} onBack={() => undefined} onCountTypeChosen={kick} />);
    fireEvent.click(await screen.findByRole("radio", { name: /استلام شيفت/ }));
    expect(kick).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "تأكيد" }));
    expect(kick).toHaveBeenCalledTimes(1);
    // تغيير النوع لاحقاً لا يفتح الدرج مرة ثانية.
    fireEvent.click(screen.getByRole("button", { name: "نوع الجرد: استلام شيفت" }));
    await chooseType("إنهاء شيفت");
    expect(kick).toHaveBeenCalledTimes(1);
  });
});

describe("cash and receipts difference", () => {
  it("names where the difference is only when the receipts are off", () => {
    expect(splitDifference({ cashDifference: -150, receiptsDifference: 0 })).toBe("");
    expect(splitDifference({ cashDifference: 0, receiptsDifference: -600 })).toBe("بطاقات ووصولات: نقص ₪ 600.00");
    expect(splitDifference({ cashDifference: 50, receiptsDifference: -20 })).toBe("النقد: زيادة ₪ 50.00 · بطاقات ووصولات: نقص ₪ 20.00");
  });
});
