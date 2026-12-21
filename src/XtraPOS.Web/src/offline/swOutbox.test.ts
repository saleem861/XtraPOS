import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, expect, it, vi } from "vitest";

type Entry = { id: string; kind: string; payload: unknown; status: string; seq: number; createdAt: string; attempts: number; lastError?: string };

interface Uploader {
  flush(): Promise<{ sent: number; rejected: number; remaining: number; stop: string | null }>;
  handleSync(lastChance: boolean, register?: () => Promise<void>): Promise<{ stop: string | null }>;
}

// public/sw-outbox.js كما يحمّله عامل الخدمة (importScripts)، في «self» مزيف.
function loadUploader(options: Record<string, unknown>): Uploader {
  const code = readFileSync(resolve(__dirname, "../../public/sw-outbox.js"), "utf8");
  const scope: Record<string, unknown> = {};
  new Function("self", code)(scope);
  return (scope.VellposOutbox as { createOutboxUploader(o: unknown): Uploader }).createOutboxUploader(options);
}

function memory(initial: { meta?: Record<string, unknown>; outbox?: Entry[]; customers?: Record<string, unknown> }) {
  const areas: Record<string, Map<string, unknown>> = {
    meta: new Map(Object.entries(initial.meta ?? {})),
    outbox: new Map((initial.outbox ?? []).map((entry) => [entry.id, entry])),
    customers: new Map(Object.entries(initial.customers ?? {})),
  };
  return {
    areas,
    storage: {
      open: async () => ({
        ready: true,
        get: async (area: string, key: string) => structuredClone(areas[area].get(key)),
        all: async (area: string) => [...areas[area].values()].map((value) => structuredClone(value)),
        put: async (area: string, key: string, value: unknown) => { areas[area].set(key, structuredClone(value)); },
        delete: async (area: string, key: string) => { areas[area].delete(key); },
        close: () => undefined,
      }),
    },
  };
}

const device = { deviceId: "dev-1", deviceToken: "tok-1" };
const grant = { grant: "G1", expiresAt: "2026-12-28T10:00:00Z" };
const now = () => Date.parse("2026-12-21T14:00:00Z");
const entry = (id: string, seq: number, kind = "sale", payload: unknown = { body: `{"cartId":"${id}"}` }): Entry => ({
  id, kind, payload, status: "pending", seq, createdAt: "2026-12-21T09:00:00Z", attempts: 0,
});
const json = (status: number, body: unknown = {}) => new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });

describe("service worker outbox upload", () => {
  it("sends in saved order with device headers and the upload grant, then removes what was sent", async () => {
    const { storage, areas } = memory({ meta: { "background:device": device, "background:grant": grant }, outbox: [entry("b", 2), entry("a", 1)] });
    const calls: { url: string; init: RequestInit }[] = [];
    const fetch = vi.fn(async (url: string, init: RequestInit) => { calls.push({ url, init }); return json(200, { saleNumber: 500 + calls.length }); });
    const notify = vi.fn(async () => undefined);
    const uploader = loadUploader({ storage, fetch, locks: null, now, notify });

    expect(await uploader.flush()).toEqual({ sent: 2, rejected: 0, remaining: 0, stop: null });
    expect(calls.map((call) => call.init.body)).toEqual(['{"cartId":"a"}', '{"cartId":"b"}']);
    expect(calls[0].url).toBe("/api/pos/checkout");
    expect(calls[0].init.headers).toMatchObject({
      "X-Device-Id": "dev-1", "X-Device-Token": "tok-1", "X-Device-Kind": "Follower", "X-Offline-Upload-Grant": "G1", "Content-Type": "application/json",
    });
    expect(areas.outbox.size).toBe(0);
    // رقم الفاتورة التالي يتقدم كما في الصفحة.
    expect(areas.meta.get("saleNumber:dev-1")).toBe(503);
    expect(notify).toHaveBeenCalledOnce();
  });

  it("sends a goods transfer confirmed offline to its offline-send route and keeps the centre's detail", async () => {
    const request = { transferId: "4f1c", fromBranchId: "b1", toBranchId: "b2", toPosNumber: 3, notes: "", lines: [{ itemId: "i1", quantity: 5 }] };
    const { storage, areas } = memory({ meta: { "background:device": device, "background:grant": grant }, outbox: [entry("transfer-send:4f1c", 1, "transfer-send", { transferId: "4f1c", request })] });
    const calls: { url: string; init: RequestInit }[] = [];
    const fetch = vi.fn(async (url: string, init: RequestInit) => { calls.push({ url, init }); return json(200, { transfer: { transferId: "4f1c", status: "InTransit" } }); });
    const uploader = loadUploader({ storage, fetch, locks: null, now, notify: async () => undefined });

    expect(await uploader.flush()).toMatchObject({ sent: 1, remaining: 0 });
    expect(calls[0].url).toBe("/api/transfers/4f1c/offline-send");
    expect(JSON.parse(calls[0].init.body as string)).toEqual(request);
    expect(areas.meta.get("transfers:detail:4f1c")).toEqual({ transfer: { transferId: "4f1c", status: "InTransit" } });
  });

  it("stops at the first entry that did not reach the centre and keeps the rest in order", async () => {
    const { storage, areas } = memory({ meta: { "background:device": device }, outbox: [entry("a", 1), entry("b", 2)] });
    const fetch = vi.fn(async () => { throw new TypeError("Failed to fetch"); });
    const uploader = loadUploader({ storage, fetch, locks: null, now, notify: async () => undefined });

    expect(await uploader.flush()).toMatchObject({ sent: 0, remaining: 2, stop: "network" });
    expect(fetch).toHaveBeenCalledOnce();
    expect((areas.outbox.get("a") as Entry).attempts).toBe(1);
    expect((areas.outbox.get("a") as Entry).status).toBe("pending");
  });

  it("keeps a clearly rejected entry for review and continues; an expired grant is not sent", async () => {
    const { storage, areas } = memory({
      meta: { "background:device": device, "background:grant": { grant: "OLD", expiresAt: "2026-12-20T00:00:00Z" } },
      outbox: [entry("a", 1), entry("c", 2, "customer", { customerId: "c1", body: { name: "x" } })],
      customers: { c1: { id: "c1", pendingUpload: true } },
    });
    const fetch = vi.fn(async (url: string) => (url === "/api/pos/checkout" ? json(400, { message: "الصنف غير موجود" }) : json(200)));
    const uploader = loadUploader({ storage, fetch, locks: null, now, notify: async () => undefined });

    expect(await uploader.flush()).toEqual({ sent: 1, rejected: 1, remaining: 0, stop: null });
    expect(areas.outbox.get("a")).toMatchObject({ status: "rejected", lastError: "الصنف غير موجود" });
    expect(areas.customers.get("c1")).toMatchObject({ pendingUpload: false });
    const headers = (fetch.mock.calls[0] as unknown as [string, RequestInit])[1].headers as Record<string, string>;
    expect(headers["X-Offline-Upload-Grant"]).toBeUndefined();
    expect(JSON.parse((fetch.mock.calls[1] as unknown as [string, RequestInit])[1].body as string)).toEqual({ name: "x", offlineCustomerId: "c1" });
  });

  it("a 401 waits for an online login instead of retrying", async () => {
    const { storage } = memory({ meta: { "background:device": device }, outbox: [entry("a", 1)] });
    const wait = vi.fn(async () => undefined);
    const uploader = loadUploader({ storage, fetch: async () => json(401), locks: null, now, wait, notify: async () => undefined });

    expect(await uploader.handleSync(false)).toMatchObject({ stop: "auth" });
    expect(wait).not.toHaveBeenCalled();
  });

  it("retries inside the sync event, lets the browser retry later, and re-registers on the last chance", async () => {
    const { storage } = memory({ meta: { "background:device": device }, outbox: [entry("a", 1)] });
    const wait = vi.fn(async () => undefined);
    const fetch = vi.fn(async () => json(503));
    const uploader = loadUploader({ storage, fetch, locks: null, now, wait, notify: async () => undefined });

    await expect(uploader.handleSync(false)).rejects.toThrow();
    expect(fetch).toHaveBeenCalledTimes(4);

    const register = vi.fn(async () => undefined);
    await uploader.handleSync(true, register);
    expect(register).toHaveBeenCalledOnce();

    // تعود الشبكة أثناء المحاولات: يُرسل ولا يُعاد الحدث.
    fetch.mockResolvedValueOnce(json(503)).mockResolvedValueOnce(json(200));
    expect(await uploader.handleSync(false)).toMatchObject({ sent: 1, stop: null });
  });

  it("takes the shared outbox lock so the page and the worker never send together", async () => {
    const { storage } = memory({ meta: { "background:device": device }, outbox: [] });
    const request = vi.fn(async (_name: string, action: () => Promise<unknown>) => action());
    const uploader = loadUploader({ storage, fetch: vi.fn(), locks: { request }, now, notify: async () => undefined });
    await uploader.flush();
    expect(request).toHaveBeenCalledWith("vellpos-outbox", expect.any(Function));
  });
});
