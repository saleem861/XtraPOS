import { afterEach, describe, expect, it, vi } from "vitest";
import { isApplePhone, prepareAppleInstall, takeInstalledLink } from "./iosInstall";
import type { DeviceSession } from "../types/setup";

const code = "XI-" + "a".repeat(32);

afterEach(() => {
  vi.unstubAllGlobals();
  sessionStorage.clear();
  window.history.replaceState(null, "", "/");
});

describe("iPhone home-screen app keeps the device link", () => {
  it("recognises iPhone and iPad", () => {
    expect(isApplePhone("Mozilla/5.0 (iPhone; CPU iPhone OS 18_7 like Mac OS X)", 5)).toBe(true);
    expect(isApplePhone("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7)", 5)).toBe(true);
    expect(isApplePhone("Mozilla/5.0 (Linux; Android 10; K)", 5)).toBe(false);
  });

  it("takes the device from the install code on the first open and clears the address", async () => {
    window.history.replaceState(null, "", `/?install=${code}`);
    const fetchMock = vi.fn(async () => new Response(JSON.stringify({ deviceId: "d1", deviceToken: "t1" }), { status: 200 }));
    vi.stubGlobal("fetch", fetchMock);
    const save = vi.fn();

    expect(await takeInstalledLink(false, save)).toBe(true);
    expect(String(fetchMock.mock.calls[0]?.[0 as never])).toBe(`/api/central-host/install/${code}`);
    expect(save).toHaveBeenCalledWith({ deviceId: "d1", deviceToken: "t1" });
    expect(window.location.search).toBe("");
  });

  it("does not redeem when the app is already linked", async () => {
    window.history.replaceState(null, "", `/?install=${code}`);
    const fetchMock = vi.fn();
    vi.stubGlobal("fetch", fetchMock);

    expect(await takeInstalledLink(true, vi.fn())).toBe(false);
    expect(fetchMock).not.toHaveBeenCalled();
    expect(window.location.search).toBe("");
  });

  it("does nothing outside an iPhone", async () => {
    const fetchMock = vi.fn();
    vi.stubGlobal("fetch", fetchMock);
    await prepareAppleInstall({ deviceId: "d1", deviceToken: "t1" } as DeviceSession);
    expect(fetchMock).not.toHaveBeenCalled();
  });
});
