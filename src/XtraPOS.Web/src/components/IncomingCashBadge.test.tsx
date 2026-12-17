import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { IncomingCashBadge, incomingCashLabel, incomingCashVisible } from "./IncomingCashBadge";
import type { DeviceSession } from "../types/setup";

const session = { deviceId: "d1", deviceToken: "t1" } as DeviceSession;

afterEach(() => {
  cleanup();
  window.localStorage.clear();
  vi.unstubAllGlobals();
});

describe("incomingCashLabel", () => {
  it("names one or several waiting amounts with their total", () => {
    expect(incomingCashLabel({ incoming: 1, total: 150 })).toBe("مبلغ وارد بانتظار الاستلام: ₪ 150");
    expect(incomingCashLabel({ incoming: 3, total: 1250.5 })).toBe("3 مبالغ واردة بانتظار الاستلام: ₪ 1,250.5");
  });
});

describe("IncomingCashBadge", () => {
  it("shows the animated header sign with the total when money waits, as a background request", async () => {
    const fetchMock = vi.fn(async () => new Response(JSON.stringify({ incoming: 2, total: 300 }), { status: 200 }));
    vi.stubGlobal("fetch", fetchMock);
    render(<IncomingCashBadge session={session} />);
    const badge = await screen.findByRole("button", { name: "2 مبالغ واردة بانتظار الاستلام: ₪ 300" });
    expect(badge.className).toContain("incoming-cash");
    expect(badge.textContent).toContain("وارد ₪ 300");
    const calls = fetchMock.mock.calls as unknown as [string, RequestInit][];
    expect(calls[0][0]).toBe("/api/cash-transfers/incoming-count");
    expect((calls[0][1].headers as Record<string, string>)["X-XtraPOS-Background"]).toBe("1");
  });

  it("shows nothing when no money waits", async () => {
    const fetchMock = vi.fn(async () => new Response(JSON.stringify({ incoming: 0, total: 0 }), { status: 200 }));
    vi.stubGlobal("fetch", fetchMock);
    render(<IncomingCashBadge session={session} />);
    await vi.waitFor(() => expect(fetchMock).toHaveBeenCalled());
    expect(screen.queryByRole("button")).toBeNull();
  });

  it("stops asking when the user has no transfer permission", async () => {
    vi.useFakeTimers();
    try {
      const fetchMock = vi.fn(async () => new Response("", { status: 403 }));
      vi.stubGlobal("fetch", fetchMock);
      render(<IncomingCashBadge session={session} />);
      await vi.waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(1));
      await vi.advanceTimersByTimeAsync(60000);
      expect(fetchMock).toHaveBeenCalledTimes(1);
    } finally {
      vi.useRealTimers();
    }
  });

  it("opens the receive window on click", async () => {
    vi.stubGlobal("fetch", vi.fn(async (url: string) => new Response(
      JSON.stringify(url === "/api/cash-transfers" ? { incoming: [], recent: [] } : { incoming: 1, total: 50 }),
      { status: 200 },
    )));
    render(<IncomingCashBadge session={session} />);
    fireEvent.click(await screen.findByRole("button", { name: "مبلغ وارد بانتظار الاستلام: ₪ 50" }));
    expect(await screen.findByRole("dialog", { name: "استقبال مبلغ" })).toBeTruthy();
  });
});

describe("dismiss on click", () => {
  it("stays hidden for the same waiting amounts and returns only for a newer one", () => {
    const state = { incoming: 2, total: 300, latest: "2026-12-17T08:00:00.0000000" };
    expect(incomingCashVisible(state, "")).toBe(true);
    expect(incomingCashVisible(state, state.latest)).toBe(false);
    expect(incomingCashVisible({ ...state, incoming: 1, total: 100 }, state.latest)).toBe(false);
    expect(incomingCashVisible({ incoming: 3, total: 400, latest: "2026-12-17T08:05:00.0000000" }, state.latest)).toBe(true);
    expect(incomingCashVisible({ incoming: 0, total: 0, latest: null }, "")).toBe(false);
  });

  it("disappears once clicked even though the money is still not received", async () => {
    vi.stubGlobal("fetch", vi.fn(async (url: string) => new Response(
      JSON.stringify(url === "/api/cash-transfers" ? { incoming: [], recent: [] } : { incoming: 1, total: 50, latest: "2026-12-17T08:00:00.0000000" }),
      { status: 200 },
    )));
    render(<IncomingCashBadge session={session} />);
    fireEvent.click(await screen.findByRole("button", { name: "مبلغ وارد بانتظار الاستلام: ₪ 50" }));
    expect(screen.queryByRole("button", { name: "مبلغ وارد بانتظار الاستلام: ₪ 50" })).toBeNull();
    cleanup();
    render(<IncomingCashBadge session={session} />);
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(screen.queryByRole("button", { name: "مبلغ وارد بانتظار الاستلام: ₪ 50" })).toBeNull();
  });
});
