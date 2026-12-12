import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
import { CashDenominationScreen } from "./CashDenominationScreen";

const session = { deviceId: "device", deviceToken: "token", branchId: "branch", stationId: "station" } as DeviceSession;

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("cash denominations card option", () => {
  it("shows the cards category and turns it on", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    const fetchMock = vi.fn((url: string, init?: RequestInit) => {
      if (String(url).endsWith("/denominations")) {
        return Promise.resolve({ ok: true, json: async () => [{ denominationId: "d", unitValue: 10, displayName: "عشرة", sortOrder: 1, isActive: true }] });
      }
      if (init?.method === "POST") {
        return Promise.resolve({ ok: true, json: async () => ({ cardsEnabled: true }) });
      }
      return Promise.resolve({ ok: true, json: async () => ({ cardsEnabled: false }) });
    });
    vi.stubGlobal("fetch", fetchMock);

    render(<CashDenominationScreen session={session} onBack={() => undefined} />);
    expect(await screen.findByText("بطاقات")).toBeTruthy();
    fireEvent.click(await screen.findByRole("button", { name: "تفعيل" }));
    expect(await screen.findByRole("button", { name: "إيقاف" })).toBeTruthy();
    const post = fetchMock.mock.calls.find((call) => call[1]?.method === "POST");
    expect(String(post?.[0])).toBe("/api/cash-drawer/settings");
    expect(JSON.parse(String(post?.[1]?.body))).toEqual({ cardsEnabled: true });
  });
});
