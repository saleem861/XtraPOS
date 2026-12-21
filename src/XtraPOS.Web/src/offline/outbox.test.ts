import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { dismissEntry, enqueue, flushOutbox, outboxCounts, pendingEntries, registerOutboxSender, rejectedEntries, resetOutboxForTests } from "./outbox";
import { setOfflineStoreForTests } from "./store";

beforeEach(() => {
  setOfflineStoreForTests();
  resetOutboxForTests();
});
afterEach(() => resetOutboxForTests());

const at = (minute: number) => new Date(Date.UTC(2026, 11, 21, 9, minute));

describe("outbox", () => {
  it("sends in the order saved (even if the device clock went back) and removes what was sent", async () => {
    await enqueue("sale", { n: 1 }, "u1", "b", at(2));
    await enqueue("sale", { n: 2 }, "u1", "a", at(1));
    // حفظ العملية نفسها مرة ثانية لا يكررها.
    await enqueue("sale", { n: 1 }, "u1", "b", at(3));
    expect(outboxCounts()).toEqual({ pending: 2, rejected: 0 });
    const seen: unknown[] = [];
    registerOutboxSender("sale", async (entry) => { seen.push(entry.payload); return { outcome: "sent" }; });

    expect(await flushOutbox()).toEqual({ sent: 2, rejected: 0, remaining: 0 });
    expect(seen).toEqual([{ n: 1 }, { n: 2 }]);
    expect(await pendingEntries()).toEqual([]);
    expect(outboxCounts()).toEqual({ pending: 0, rejected: 0 });
  });

  it("stops at the first entry that could not reach the centre, keeping the order", async () => {
    await enqueue("sale", 1, "u1", "a", at(1));
    await enqueue("sale", 2, "u1", "b", at(2));
    const sender = vi.fn(async () => { throw new TypeError("Failed to fetch"); });
    registerOutboxSender("sale", sender);

    expect(await flushOutbox()).toEqual({ sent: 0, rejected: 0, remaining: 2 });
    expect(sender).toHaveBeenCalledTimes(1);
    const [first] = await pendingEntries();
    expect(first.id).toBe("a");
    expect(first.attempts).toBe(1);
  });

  it("keeps a rejected entry for review and goes on with the rest", async () => {
    await enqueue("sale", 1, "u1", "a", at(1));
    await enqueue("sale", 2, "u1", "b", at(2));
    registerOutboxSender("sale", async (entry) => entry.id === "a" ? { outcome: "rejected", reason: "الصنف موقوف" } : { outcome: "sent" });

    expect(await flushOutbox()).toEqual({ sent: 1, rejected: 1, remaining: 0 });
    const [rejected] = await rejectedEntries();
    expect(rejected.lastError).toBe("الصنف موقوف");
    expect(outboxCounts()).toEqual({ pending: 0, rejected: 1 });

    // لا تُعاد تلقائياً.
    expect(await flushOutbox()).toEqual({ sent: 0, rejected: 0, remaining: 0 });
    await dismissEntry("a");
    expect(outboxCounts()).toEqual({ pending: 0, rejected: 0 });
  });

  it("waits when no sender is registered for the next entry yet", async () => {
    await enqueue("transfer", 1, "u1", "a", at(1));
    await enqueue("sale", 2, "u1", "b", at(2));
    const sale = vi.fn(async () => ({ outcome: "sent" as const }));
    registerOutboxSender("sale", sale);

    expect(await flushOutbox()).toEqual({ sent: 0, rejected: 0, remaining: 2 });
    expect(sale).not.toHaveBeenCalled();
  });
});
