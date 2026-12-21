import { act, cleanup, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { markInteractionForTests } from "../components/waitingActivity";
import { connectionState, isOnline, resetConnectionForTests } from "./connection";
import { followerConnectionLabel } from "./FollowerConnectionBadge";
import { installOfflineGuard, OnlineRequiredHost, ONLINE_REQUIRED_TITLE, requireOnline } from "./onlineRequired";

let remove = () => undefined as void;
beforeEach(() => resetConnectionForTests(true));
afterEach(() => {
  remove();
  cleanup();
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

  it("labels the connection with what waits to be sent", () => {
    expect(followerConnectionLabel(true, 0, 0)).toEqual({ tone: "connected", text: "متصل بالمركز" });
    expect(followerConnectionLabel(false, 3, 1).text).toBe("دون اتصال — يعمل من المحفوظ · 3 بانتظار الإرسال · 1 رفضها المركز");
  });
});
