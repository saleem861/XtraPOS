import { afterEach, describe, expect, it, vi } from "vitest";
import { retryDelay, runFinalizeJob, storedFinalizeJobs, saveFinalizeJob, takeFinalizeFailures, type FinalizeJob } from "./finalizeQueue";

const job: FinalizeJob = { sessionId: "s1", branchId: "", counts: [{ itemId: "i1", quantity: 2 }], createdAt: "2026-11-30T06:00:00Z" };

afterEach(() => window.localStorage.clear());

describe("instant inventory finalize in the background", () => {
  it("waits for the save in flight, retries a central outage, then forgets the job", async () => {
    saveFinalizeJob(job);
    const order: string[] = [];
    let release!: () => void;
    const before = new Promise<void>((resolve) => { release = () => { order.push("save"); resolve(); }; });
    const send = vi.fn()
      .mockImplementationOnce(async () => { order.push("finalize 1"); throw Object.assign(new Error("المركز غير متاح"), { status: 503 }); })
      .mockImplementationOnce(async () => { order.push("finalize 2"); return {}; });
    const done = runFinalizeJob(job, send, before, async () => undefined);
    release();
    expect(await done).toBe(true);
    expect(order).toEqual(["save", "finalize 1", "finalize 2"]);
    expect(storedFinalizeJobs()).toEqual([]);
  });

  it("keeps a final refusal to show it when the count opens", async () => {
    saveFinalizeJob(job);
    const send = vi.fn(async () => { throw Object.assign(new Error("الجرد غير مكتمل."), { status: 409 }); });
    expect(await runFinalizeJob(job, send, Promise.resolve(), async () => undefined)).toBe(false);
    expect(send).toHaveBeenCalledTimes(1);
    expect(storedFinalizeJobs()).toEqual([]);
    expect(takeFinalizeFailures()).toEqual([{ sessionId: "s1", message: "الجرد غير مكتمل." }]);
    expect(takeFinalizeFailures()).toEqual([]);
  });

  it("backs off 1, 2, 4, 8, 15 seconds then every 30", () => {
    expect([1, 2, 3, 4, 5, 6].map(retryDelay)).toEqual([1000, 2000, 4000, 8000, 15000, 30000]);
  });
});
