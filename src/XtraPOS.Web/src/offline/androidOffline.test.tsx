import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ApplicationRoot } from "../ApplicationRoot";
import { CentralUnreachableError, fingerprintLogin, fingerprintOwner, offlineFingerprintLogin, orUnreachable } from "../api/centralHost";
import { createQuickItemsClient } from "../api/quickItems";
import { markInteractionForTests } from "../components/waitingActivity";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { isOnline, resetConnectionForTests } from "./connection";
import { requestPersistentStorage } from "./deviceReady";
import { confirmUserOnline, offlineLogin, offlinePasskeys, rememberOnlineLogin, rememberPasskeyLogin, saveSignedIn, signedInOffline } from "./offlineLogin";
import { installOfflineGuard, OnlineRequiredHost } from "./onlineRequired";
import { resetOutboxForTests } from "./outbox";
import { setOfflineStoreForTests } from "./store";

const device = {
  deviceId: "11111111-1111-1111-1111-111111111111", businessId: "b", branchId: "br", stationId: "s", deviceName: "موبايل 9",
  deviceType: "POS", deviceToken: "phone-token", registeredAt: "2026-12-01T00:00:00", businessName: "الشركة", branchName: "الفرع الرئيسي",
  branchType: "Retail", stationName: "موبايل 9", stationNumber: 9, follower: true,
} as DeviceSession;
const user: CurrentUser = {
  userId: "u1", username: "ahmad", displayName: "أحمد", roles: [], permissions: ["Items.View", "Inventory.Count"],
  businessName: "الشركة", branchName: "الفرع الرئيسي", stationName: "موبايل 9", deviceName: "موبايل 9",
};
const day = 86_400_000;

beforeEach(() => {
  setOfflineStoreForTests();
  resetOutboxForTests();
  resetConnectionForTests(true);
  localStorage.setItem("xtrapos.centralHost.device", JSON.stringify(device));
  Object.defineProperty(window.navigator, "userAgent", { value: "Mozilla/5.0 (Linux; Android 14; Pixel 8) Chrome/131.0 Mobile", configurable: true });
  Object.defineProperty(window.screen, "width", { value: 412, configurable: true });
  vi.stubGlobal("fetch", vi.fn(async () => { throw new TypeError("Failed to fetch"); }));
});
afterEach(() => {
  cleanup();
  vi.useRealTimers();
  vi.unstubAllGlobals();
  delete (window.navigator as unknown as Record<string, unknown>).userAgent;
  delete (window.navigator as unknown as Record<string, unknown>).credentials;
  delete (window.screen as unknown as Record<string, unknown>).width;
  localStorage.clear();
});

describe("Android phone without internet", () => {
  it("reopens on the signed-in employee and says it works from the saved data", async () => {
    await rememberOnlineLogin(device.deviceId, "ahmad", "secret", user);
    await saveSignedIn(device.deviceId, "u1");
    render(<ApplicationRoot development={false} pathname="/" />);
    expect((await screen.findAllByText(/أحمد/)).length).toBeGreaterThan(0);
    expect(screen.getByText(/دون اتصال — يعمل من المحفوظ/).getAttribute("role")).toBe("status");
  });

  it("signs in offline with the saved password, and keeps signed out after logout", async () => {
    await rememberOnlineLogin(device.deviceId, "ahmad", "secret", user);
    const typing = userEvent.setup();
    render(<ApplicationRoot development={false} pathname="/" />);
    await typing.type(await screen.findByLabelText("اسم المستخدم"), "ahmad");
    await typing.type(screen.getByLabelText("كلمة المرور"), "wrong");
    await typing.click(screen.getByRole("button", { name: "دخول" }));
    expect(await screen.findByText("كلمة المرور غير صحيحة.")).toBeTruthy();
    await typing.clear(screen.getByLabelText("كلمة المرور"));
    await typing.type(screen.getByLabelText("كلمة المرور"), "secret");
    await typing.click(screen.getByRole("button", { name: "دخول" }));
    await typing.click(await screen.findByRole("button", { name: "تسجيل خروج" }));
    await screen.findByLabelText("كلمة المرور");
    await waitFor(async () => expect(await signedInOffline(device.deviceId)).toBeNull());
  });
});

describe("offline fingerprint", () => {
  const credentialId = "AQID";
  function authenticator(flags: number) {
    Object.defineProperty(window.navigator, "credentials", {
      configurable: true,
      value: {
        get: vi.fn(async ({ publicKey }: { publicKey: { challenge: Uint8Array } }) => {
          const challenge = btoa(String.fromCharCode(...publicKey.challenge)).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
          const data = new Uint8Array(37);
          data[32] = flags;
          return {
            rawId: new Uint8Array([1, 2, 3]).buffer,
            response: {
              clientDataJSON: new TextEncoder().encode(JSON.stringify({ type: "webauthn.get", challenge, origin: window.location.origin })),
              authenticatorData: data.buffer,
            },
          };
        }),
      },
    });
  }

  it("opens for the employee who used it online, only when the phone verified the finger", async () => {
    expect(await offlineFingerprintLogin(device)).toBeNull();
    await rememberPasskeyLogin(device.deviceId, credentialId, user);
    authenticator(0x05);
    expect((await offlineFingerprintLogin(device))?.userId).toBe("u1");
    authenticator(0x01);
    await expect(offlineFingerprintLogin(device)).rejects.toThrow("لم يتم التحقق بالبصمة");
  });

  it("expires after 7 days without the central, and a password login keeps it", async () => {
    const now = new Date("2026-12-21T10:00:00Z");
    await rememberPasskeyLogin(device.deviceId, credentialId, user, now);
    expect((await offlineLogin(device.deviceId, "ahmad", "secret", now)).outcome).toBe("noPassword");
    await rememberOnlineLogin(device.deviceId, "ahmad", "secret", user, now);
    expect(await offlinePasskeys(device.deviceId, new Date(now.getTime() + 6 * day))).toHaveLength(1);
    expect(await offlinePasskeys(device.deviceId, new Date(now.getTime() + 8 * day))).toHaveLength(0);
  });

  it("no connection does not remove the fingerprint button", async () => {
    localStorage.setItem(`xtrapos.centralHost.passkey.${device.deviceId}`, "أحمد");
    await expect(fingerprintLogin(device)).rejects.toBeInstanceOf(CentralUnreachableError);
    expect(fingerprintOwner(device.deviceId)).toBe("أحمد");
  });
});

it("an employee already signed in before this version reopens offline too", async () => {
  await confirmUserOnline(device.deviceId, user);
  await saveSignedIn(device.deviceId, "u1");
  expect((await signedInOffline(device.deviceId))?.userId).toBe("u1");
});

it("keeps the last quick items for the sale screen", async () => {
  const lines = [{ itemNumber: "224", itemName: "معسل تفاحتين", classification: null }];
  await expect(createQuickItemsClient(device).current()).rejects.toThrow();
  vi.stubGlobal("fetch", vi.fn(async () => new Response(JSON.stringify({ lines }))));
  await createQuickItemsClient(device).current();
  vi.stubGlobal("fetch", vi.fn(async () => { throw new TypeError("Failed to fetch"); }));
  expect((await createQuickItemsClient(device).current()).lines).toEqual(lines);
});

it("asks for storage the browser does not clear", async () => {
  const persist = vi.fn(async () => true);
  expect(await requestPersistentStorage({ persisted: async () => false, persist } as unknown as StorageManager)).toBe(true);
  expect(persist).toHaveBeenCalledOnce();
  expect(await requestPersistentStorage(undefined)).toBe(false);
});

describe("weak network", () => {
  it("gives up on a silent server", async () => {
    vi.useFakeTimers();
    const opened = expect(orUnreachable(new Promise(() => undefined))).rejects.toBeInstanceOf(CentralUnreachableError);
    await vi.advanceTimersByTimeAsync(8000);
    await opened;
  });

  it("cuts a hanging read or sale when the site does not answer, but never a hanging customer save", async () => {
    vi.useFakeTimers();
    vi.stubGlobal("fetch", vi.fn((url: string) => (url === "/health" ? Promise.reject(new TypeError("x")) : new Promise(() => undefined))));
    const remove = installOfflineGuard();
    const cut = expect(window.fetch("/api/items?search=a")).rejects.toBeInstanceOf(TypeError);
    const sale = expect(window.fetch("/api/pos/checkout", { method: "POST" })).rejects.toBeInstanceOf(TypeError);
    const customer = vi.fn();
    void window.fetch("/api/customers", { method: "POST" }).then(customer, customer);
    // رفع الطابور في الخلفية يُقطع أيضاً، وإلا حبس الطابور كله.
    const upload = expect(window.fetch("/api/customers", { method: "POST", headers: { "X-XtraPOS-Background": "1" } })).rejects.toBeInstanceOf(TypeError);
    await vi.advanceTimersByTimeAsync(6100);
    await upload;
    await cut;
    await sale;
    expect(customer).not.toHaveBeenCalled();
    expect(isOnline()).toBe(false);
    remove();
  });

  it("opening the sale screen offline does not show «needs connection», saving its settings does", async () => {
    const remove = installOfflineGuard();
    render(<OnlineRequiredHost />);
    markInteractionForTests();
    await window.fetch("/api/device-settings/current").catch(() => undefined);
    expect(screen.queryByRole("alertdialog")).toBeNull();
    await window.fetch("/api/device-settings/current", { method: "PUT" }).catch(() => undefined);
    expect(await screen.findByRole("alertdialog")).toBeTruthy();
    remove();
  });
});

describe("app page kept on the device (sw.js)", () => {
  type Handler = (event: Record<string, unknown>) => void;
  function worker(network: (path: string) => Promise<Response>) {
    const files = new Map<string, Response>();
    const handlers: Record<string, Handler> = {};
    const cache = {
      match: async (key: string) => files.get(key)?.clone(),
      put: async (key: string, value: Response) => { files.set(key, value); },
      keys: async () => [...files.keys()],
      delete: async (key: string) => files.delete(key),
    };
    const caches = { open: async (name: string) => (name === "vellpos-app-v1" ? cache : { match: async () => undefined }) };
    const self = { addEventListener: (name: string, handler: Handler) => { handlers[name] = handler; }, location: { origin: "https://app.test" } };
    const code = readFileSync(resolve(__dirname, "../../public/sw.js"), "utf8");
    new Function("self", "caches", "fetch", "importScripts", code)(self, caches, (input: string | { url: string }) =>
      network(typeof input === "string" ? input : new URL(input.url).pathname), () => { throw new Error("none"); });
    const open = async () => {
      let answer: Promise<Response> | undefined;
      const waits: Promise<unknown>[] = [];
      handlers.fetch({ request: { method: "GET", mode: "navigate", url: "https://app.test/" }, respondWith: (value: Promise<Response>) => { answer = value; }, waitUntil: (value: Promise<unknown>) => waits.push(value) });
      const text = await (await answer!).text();
      await Promise.all(waits);
      return text;
    };
    return { files, open };
  }
  const html = (release: string) => new Response(`<div id="root"></div><script src="/assets/${release}.js"></script>`, { headers: { "Content-Type": "text/html" } });

  it("replaces the saved page only when the new release's files are saved too", async () => {
    let release = "one";
    let assets = true;
    let up = true;
    const { files, open } = worker(async (path) => {
      if (!up) throw new TypeError("offline");
      if (path === "/") return html(release);
      if (!assets) throw new TypeError("cut");
      return new Response("js");
    });
    await open();
    expect(files.has("/assets/one.js")).toBe(true);
    release = "two";
    assets = false;
    expect(await open()).toContain("two.js");
    up = false;
    expect(await open()).toContain("one.js");
  });
});
