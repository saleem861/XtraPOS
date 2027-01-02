import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { SECRET_ITEMS_CHANGED, SecretItemsAlarm, SecretItemsPanel } from "./SecretItems";
import { createShortageClient } from "../api/shortages";
import { withdrawAdvice } from "../api/secretItems";
import type { DeviceSession } from "../types/setup";

const session = { deviceId: "d1", deviceToken: "t1", branchId: "b1", branchName: "الفرع الاول" } as DeviceSession;

const alerts = {
  available: true,
  warehouse: true,
  count: 2,
  branches: [{
    branchId: "b1",
    branchName: "الفرع الاول",
    countedAt: "2026-12-19T10:00:00Z",
    countedBy: "طارق",
    items: [
      { itemId: "i1", itemNumber: "1001", itemName: "صنف أ", counted: 8, quantity: 7, maxQuantity: 5, excess: 2 },
      { itemId: "i2", itemNumber: "1002", itemName: "صنف ب", counted: 2.5, maxQuantity: 0, excess: 2.5 },
    ],
  }],
};

function reply(body: unknown, status = 200) {
  return Promise.resolve(new Response(JSON.stringify(body), { status }));
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("SecretItemsAlarm", () => {
  it("blinks in the header when secret items are over the maximum, and opens the report with the withdraw advice", async () => {
    const fetchMock = vi.fn(() => reply(alerts));
    vi.stubGlobal("fetch", fetchMock);
    render(<SecretItemsAlarm session={session} />);
    const alarm = await screen.findByRole("button", { name: /إنذار: 2 صنف سري فوق الحد الأقصى في الفرع الاول/ });
    expect(alarm.className).toContain("secret-alarm");
    const calls = fetchMock.mock.calls as unknown as [string, RequestInit][];
    expect(calls[0][0]).toBe("/api/inventory/secret-items/alerts");
    expect((calls[0][1].headers as Record<string, string>)["X-XtraPOS-Background"]).toBe("1");

    await userEvent.click(alarm);
    const report = await screen.findByRole("dialog", { name: "تقرير الأصناف السرية" });
    expect(within(report).getByText("تجاوزت الأصناف السرية الحد الأقصى في الفرع الاول")).toBeTruthy();
    expect(within(report).getByText("1001")).toBeTruthy();
    // الكمية الحالية (7) لا المعدود القديم (8).
    expect(within(report).getByText("7")).toBeTruthy();
    expect(within(report).queryByText("8")).toBeNull();
    expect(within(report).getByText(/يرجى سحب الكمية الزائدة من الفرع الاول/)).toBeTruthy();
    await userEvent.click(within(report).getAllByRole("button", { name: "إغلاق" }).at(-1)!);
    expect(screen.queryByRole("dialog")).toBeNull();
    // لا يختفي بالنقر: يبقى ما دامت الكمية فوق الحد.
    expect(screen.getByRole("button", { name: /إنذار/ })).toBeTruthy();
  });

  it("shows nothing when no item is over the maximum", async () => {
    const fetchMock = vi.fn(() => reply({ ...alerts, count: 0, branches: [] }));
    vi.stubGlobal("fetch", fetchMock);
    render(<SecretItemsAlarm session={session} />);
    await vi.waitFor(() => expect(fetchMock).toHaveBeenCalled());
    expect(screen.queryByRole("button")).toBeNull();
  });

  it("disappears by itself when the quantity comes back within the maximum", async () => {
    let body: unknown = alerts;
    vi.stubGlobal("fetch", vi.fn(() => reply(body)));
    render(<SecretItemsAlarm session={session} />);
    await screen.findByRole("button", { name: /إنذار/ });
    body = { ...alerts, count: 0, branches: [] };
    window.dispatchEvent(new Event(SECRET_ITEMS_CHANGED));
    await vi.waitFor(() => expect(screen.queryByRole("button")).toBeNull());
  });

  it("stops asking on an older branch program without the route", async () => {
    vi.useFakeTimers();
    try {
      const fetchMock = vi.fn(() => reply({}, 404));
      vi.stubGlobal("fetch", fetchMock);
      render(<SecretItemsAlarm session={session} />);
      await vi.waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(1));
      await vi.advanceTimersByTimeAsync(180000);
      expect(fetchMock).toHaveBeenCalledTimes(1);
    } finally {
      vi.useRealTimers();
    }
  });

  it("names the branch in the advice", () => {
    expect(withdrawAdvice(alerts.branches[0])).toBe("يرجى سحب الكمية الزائدة من الفرع الاول إلى المخزن.");
  });
});

describe("SecretItemsPanel", () => {
  it("adds a searched item with its maximum quantity and saves the list", async () => {
    const calls: { method: string; url: string; body?: unknown }[] = [];
    const view = {
      items: [{ itemId: "i1", itemNumber: "1001", itemName: "صنف أ", maxQuantity: 5 }],
      branches: [{ branchId: "b1", branchName: "الفرع الاول", lastCountAt: null, excessItems: 0 }],
    };
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
      calls.push({ method: init?.method ?? "GET", url, body: init?.body ? JSON.parse(String(init.body)) : undefined });
      if (url.startsWith("/api/shortages/custom-inventories/items")) return reply({ truncated: false, items: [{ itemId: "i2", itemNumber: "2002", itemName: "صنف ج" }] });
      if (url === "/api/inventory/secret-items" && init?.method === "PUT") {
        return reply({ ...view, items: [...view.items, { itemId: "i2", itemNumber: "2002", itemName: "صنف ج", maxQuantity: 3 }] });
      }
      if (url === "/api/inventory/secret-items") return reply(view);
      return reply({});
    }));
    const messages: string[] = [];
    render(<SecretItemsPanel session={session} shortageClient={createShortageClient(session)} onMessage={(text) => messages.push(text)} onBusy={() => undefined} />);
    expect(await screen.findByText("1001")).toBeTruthy();
    expect(screen.getByText("لم يُجرد بعد")).toBeTruthy();
    const save = screen.getByRole("button", { name: "حفظ الأصناف السرية" }) as HTMLButtonElement;
    expect(save.disabled).toBe(true);

    await userEvent.type(screen.getByRole("textbox", { name: "اسم أو رقم الصنف" }), "صنف");
    await userEvent.click(screen.getByRole("button", { name: "بحث" }));
    await userEvent.click(await screen.findByRole("button", { name: /2002/ }));
    // بلا كمية قصوى لا يُحفظ.
    await userEvent.click(save);
    expect(messages.at(-1)).toContain("2002");
    expect(calls.some((call) => call.method === "PUT")).toBe(false);

    await userEvent.type(screen.getByRole("textbox", { name: "الكمية القصوى 2002" }), "3");
    await userEvent.click(save);
    const put = calls.find((call) => call.method === "PUT");
    expect(put?.body).toEqual({ items: [{ itemId: "i2", maxQuantity: 3 }, { itemId: "i1", maxQuantity: 5 }] });
    expect(await screen.findByText(/تم حفظ 2 صنفاً سرياً/)).toBeTruthy();
  });
});
