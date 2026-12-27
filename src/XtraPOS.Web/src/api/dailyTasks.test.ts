import { afterEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
import { createDailyTasksClient, fileParts } from "./dailyTasks";

const session = { deviceId: "d1", deviceToken: "t1", branchId: "b1", branchName: "الفرع" } as DeviceSession;
afterEach(() => vi.unstubAllGlobals());

describe("task file upload", () => {
  it("splits a large file into parts that join back to the same text", () => {
    const data = "abcd".repeat(10) + "ef==";
    expect(fileParts(data, 100)).toEqual([data]);
    const parts = fileParts(data, 16);
    expect(parts.map((part) => part.length)).toEqual([16, 16, 12]);
    expect(parts.join("")).toBe(data);
  });

  it("sends a small photo in one request and a large video in ordered parts", async () => {
    const bodies: Record<string, any>[] = [];
    vi.stubGlobal("fetch", vi.fn((_: string, init?: RequestInit) => {
      bodies.push(JSON.parse(String(init?.body)));
      return Promise.resolve(new Response(JSON.stringify({ id: "k" })));
    }));
    const client = createDailyTasksClient(session);
    await client.upload("i1", { key: "k", field: "p", data: "small", thumb: "t", takenAt: "2026-12-27T07:00:00Z" });
    expect(bodies).toHaveLength(1);
    expect(bodies[0].parts).toBeUndefined();

    bodies.length = 0;
    const big = "A".repeat(1_500_000);
    await client.upload("i1", { key: "k2", field: "v", data: big, thumb: "t", takenAt: "2026-12-27T07:00:00Z" });
    expect(bodies.map((body) => [body.part, body.parts, body.data.length, body.thumb])).toEqual([[0, 3, 600_000, null], [1, 3, 600_000, null], [2, 3, 300_000, "t"]]);
    expect(bodies.every((body) => body.key === "k2")).toBe(true);
  });

  it("stops at the first part that fails, so the outbox retries later", async () => {
    let calls = 0;
    vi.stubGlobal("fetch", vi.fn(() => { calls += 1; return calls === 2 ? Promise.reject(new TypeError("network")) : Promise.resolve(new Response(JSON.stringify({ id: "k" }))); }));
    await expect(createDailyTasksClient(session).upload("i1", { key: "k", field: "v", data: "A".repeat(1_500_000), thumb: null, takenAt: "" })).rejects.toThrow("تعذر الاتصال");
    expect(calls).toBe(2);
  });
});
