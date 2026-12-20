import { cleanup, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
import { CashDenominationScreen } from "./CashDenominationScreen";

const session = { deviceId: "device", deviceToken: "token", branchId: "branch", stationId: "station" } as DeviceSession;

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("cash denominations card option", () => {
  it("always shows «بطاقات ووصولات» as active, with no switch", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    const fetchMock = vi.fn((url: string) => {
      if (String(url).endsWith("/denominations")) {
        return Promise.resolve({ ok: true, json: async () => [{ denominationId: "d", unitValue: 10, displayName: "عشرة", sortOrder: 1, isActive: true }] });
      }
      return Promise.resolve({ ok: true, json: async () => ({}) });
    });
    vi.stubGlobal("fetch", fetchMock);

    render(<CashDenominationScreen session={session} onBack={() => undefined} />);
    expect(await screen.findByText("بطاقات ووصولات")).toBeTruthy();
    expect(screen.getByText("فعّالة دائماً")).toBeTruthy();
    expect(screen.queryByRole("button", { name: "تفعيل" })).toBeNull();
    expect(fetchMock.mock.calls.some((call) => (call[1] as RequestInit | undefined)?.method === "POST")).toBe(false);
  });
});
