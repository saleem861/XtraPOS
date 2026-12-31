import { act, cleanup, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { inBackground, markInteractionForTests } from "../components/waitingActivity";
import { connectionState, isOnline, reportReachable, resetConnectionForTests, startConnectionWatch } from "./connection";
import { FollowerConnectionBadge, followerConnectionLabel } from "./FollowerConnectionBadge";
import { useWorksOffline } from "./worksOffline";
import { installOfflineGuard, OnlineRequiredHost, ONLINE_REQUIRED_TITLE, requireOnline } from "./onlineRequired";

let remove = () => undefined as void;
beforeEach(() => resetConnectionForTests(true));
afterEach(() => {
  remove();
  cleanup();
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe("online required", () => {
  it("shows a clear popup with the reason", () => {
    render(<OnlineRequiredHost />);
    act(() => requireOnline("جلسة الجرد هذه غير محفوظة على هذا الجهاز."));
    const dialog = screen.getByRole("alertdialog", { name: ONLINE_REQUIRED_TITLE });
    expect(dialog.textContent).toContain("جلسة الجرد هذه غير محفوظة على هذا الجهاز.");
  });

  it("marks the device offline and explains when a request the user started cannot reach the centre", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => { throw new TypeError("Failed to fetch"); }));
    remove = installOfflineGuard();
    render(<OnlineRequiredHost />);

    markInteractionForTests();
    await act(async () => { await expect(fetch("/api/pos/cash-session/close", { method: "POST" })).rejects.toThrow(); });
    expect(isOnline()).toBe(false);
    expect(screen.getByRole("alertdialog", { name: ONLINE_REQUIRED_TITLE })).toBeTruthy();
  });

  it("does not interrupt for background loads, and marks the device online when the centre answers", async () => {
    let up = false;
    vi.stubGlobal("fetch", vi.fn(async () => { if (!up) throw new TypeError("Failed to fetch"); return new Response("{}"); }));
    remove = installOfflineGuard();
    render(<OnlineRequiredHost />);

    await act(async () => { await expect(fetch("/api/items/offline-snapshot", { headers: { "X-XtraPOS-Background": "1" } })).rejects.toThrow(); });
    expect(isOnline()).toBe(false);
    expect(screen.queryByRole("alertdialog")).toBeNull();

    up = true;
    await act(async () => { await fetch("/health"); });
    expect(isOnline()).toBe(true);
    expect(connectionState().lastReachableAt).not.toBeNull();
  });

  it("a poll started right after a tap does not interrupt", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => new Response("", { status: 502 })));
    remove = installOfflineGuard();
    render(<OnlineRequiredHost />);
    markInteractionForTests();
    await act(async () => { await inBackground(() => fetch("/api/pos/whatsapp-entry/1")); });
    expect(screen.queryByRole("alertdialog")).toBeNull();
  });

  it("a site restart is retried silently for a read, and explained for a save", async () => {
    vi.useFakeTimers();
    let restarting = true;
    const send = vi.fn(async () => new Response("{}", { status: restarting ? 502 : 200 }));
    vi.stubGlobal("fetch", send);
    remove = installOfflineGuard();
    render(<OnlineRequiredHost />);
    reportReachable();

    markInteractionForTests();
    const read = fetch("/api/reports/sales");
    await act(async () => { await vi.advanceTimersByTimeAsync(4000); });
    restarting = false;
    await act(async () => { await vi.advanceTimersByTimeAsync(5000); });
    expect((await read).status).toBe(200);
    expect(isOnline()).toBe(true);
    expect(screen.queryByRole("alertdialog")).toBeNull();

    restarting = true;
    send.mockClear();
    markInteractionForTests();
    await act(async () => { await fetch("/api/pos/wifi", { method: "PUT" }); });
    expect(send).toHaveBeenCalledTimes(1);
    expect(screen.getByRole("alertdialog").textContent).toContain("الإنترنت يعمل");
  });

  it("a slow report is not cut while the site answers other requests, even if the health check is late", async () => {
    vi.useFakeTimers();
    let finish: (response: Response) => void = () => undefined;
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      if (url === "/health") return Promise.reject(new DOMException("late", "AbortError"));
      if (url === "/api/reports/sales") return new Promise<Response>((resolve) => { finish = resolve; });
      return Promise.resolve(new Response("{}"));
    }));
    remove = installOfflineGuard();
    render(<OnlineRequiredHost />);
    markInteractionForTests();
    const report = fetch("/api/reports/sales");
    for (let second = 0; second < 20; second += 1) {
      await act(async () => {
        await vi.advanceTimersByTimeAsync(1000);
        await inBackground(() => fetch("/api/pos/membership-counter/result"));
      });
    }
    finish(new Response("{}"));
    expect((await report).status).toBe(200);
    expect(isOnline()).toBe(true);
    expect(screen.queryByRole("alertdialog")).toBeNull();
  });

  it("one late health check does not turn the badge offline, two do", async () => {
    vi.useFakeTimers();
    const probe = vi.fn().mockResolvedValueOnce(false).mockResolvedValueOnce(true).mockResolvedValue(false);
    const stop = startConnectionWatch(probe);
    await vi.advanceTimersByTimeAsync(3000);
    expect(isOnline()).toBe(true);
    await vi.advanceTimersByTimeAsync(63_000);
    expect(isOnline()).toBe(false);
    stop();
  });

  it("says nothing about the connection over a screen that sells offline", async () => {
    function Sale({ overlay }: { overlay: boolean }) { useWorksOffline(!overlay); return null; }
    vi.stubGlobal("fetch", vi.fn(async () => { throw new TypeError("Failed to fetch"); }));
    remove = installOfflineGuard();
    const view = (overlay: boolean) => <><Sale overlay={overlay} /><OnlineRequiredHost /><FollowerConnectionBadge /></>;
    const { rerender } = render(view(false));
    markInteractionForTests();
    await act(async () => { await fetch("/api/reports/sales").catch(() => undefined); });
    expect(isOnline()).toBe(false);
    expect(screen.queryByRole("alertdialog")).toBeNull();
    expect(screen.queryByText(/دون اتصال/)).toBeNull();

    rerender(view(true));
    expect(screen.getByText(/دون اتصال/)).toBeTruthy();
    markInteractionForTests();
    await act(async () => { await fetch("/api/reports/sales").catch(() => undefined); });
    expect(screen.getByRole("alertdialog")).toBeTruthy();
  });

  it("labels the connection with what waits to be sent", () => {
    expect(followerConnectionLabel(true, 0, 0)).toEqual({ tone: "connected", text: "متصل بالمركز" });
    expect(followerConnectionLabel(false, 3, 1).text).toBe("دون اتصال — يعمل من المحفوظ · 3 بانتظار الإرسال · 1 رفضها المركز");
  });
});
