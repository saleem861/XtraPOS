import { beforeEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
import { GRANT_KEY, refreshUploadGrant, saveBackgroundDevice, uploadGrantHeaders, withOutboxLock } from "./backgroundUpload";
import { setOfflineStoreForTests } from "./store";

const follower = { deviceId: "dev-1", deviceToken: "tok-1", follower: true } as unknown as DeviceSession;

beforeEach(() => {
  setOfflineStoreForTests();
});

describe("background upload (page side)", () => {
  it("saves the device for the service worker and keeps the newest grant from the centre", async () => {
    const store = setOfflineStoreForTests();
    await saveBackgroundDevice(follower);
    expect(await store.get("meta", "background:device")).toEqual({ deviceId: "dev-1", deviceToken: "tok-1" });

    const fetcher = vi.fn(async () => new Response(JSON.stringify({ grant: "G1", expiresAt: "2026-12-28T10:00:00Z", userId: "u1" }), { status: 200 }));
    expect(await refreshUploadGrant(follower, fetcher as unknown as typeof fetch)).toBe(true);
    const [url, init] = fetcher.mock.calls[0] as unknown as [string, RequestInit];
    expect(url).toBe("/api/auth/offline-upload-grant");
    expect(init.headers).toMatchObject({ "X-Device-Id": "dev-1", "X-Device-Kind": "Follower" });
    expect(await uploadGrantHeaders(new Date("2026-12-21T14:00:00Z"))).toEqual({ "X-Offline-Upload-Grant": "G1" });

    // دخول دون اتصال (لا كوكي): يبقى الإذن السابق.
    expect(await refreshUploadGrant(follower, (async () => new Response("", { status: 401 })) as unknown as typeof fetch)).toBe(false);
    expect(await store.get("meta", GRANT_KEY)).toMatchObject({ grant: "G1" });
  });

  it("does not send an expired grant and does nothing for a non-follower device", async () => {
    const store = setOfflineStoreForTests();
    await store.put("meta", GRANT_KEY, { grant: "OLD", expiresAt: "2026-12-20T00:00:00Z" });
    expect(await uploadGrantHeaders(new Date("2026-12-21T14:00:00Z"))).toEqual({});
    const main = { deviceId: "d", deviceToken: "t" } as unknown as DeviceSession;
    const fetcher = vi.fn();
    expect(await refreshUploadGrant(main, fetcher as unknown as typeof fetch)).toBe(false);
    expect(fetcher).not.toHaveBeenCalled();
  });

  it("runs directly when the browser has no Web Locks", async () => {
    expect(await withOutboxLock(async () => 7)).toBe(7);
  });
});
