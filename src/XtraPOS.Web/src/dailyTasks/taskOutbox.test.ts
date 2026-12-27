import { beforeEach, describe, expect, it, vi } from "vitest";
import { DailyTaskError, type MyTasks } from "../api/dailyTasks";
import { createTaskOutbox, keepTyping, memoryStores, recallMine, rememberMine, typedValues } from "./taskOutbox";

const day = { enabled: true, now: "2026-12-26T08:00:00Z", today: "2026-12-26", day: "2026-12-26", tasks: [] } as unknown as MyTasks;
const file = (key = "f1") => ({ key, item: "t1", field: "p", video: false, data: "QUJD", type: "image/jpeg", thumb: null, takenAt: "2026-12-26T08:00:00Z" });
const act = { item: "t1", title: "الزجاج", action: "done" as const, values: { p: { list: ["f1"] } }, version: 2, key: "k1", time: Date.now() - 60_000 };
const lost = () => Promise.reject(new DailyTaskError("لا اتصال", 0));

beforeEach(() => localStorage.clear());

describe("task outbox", () => {
  it("keeps the photo and the finish through a restart, then sends the photo first and once", async () => {
    const stores = memoryStores();
    const sent: string[] = [];
    const down = createTaskOutbox({ upload: lost, act: lost }, "e1", stores);
    await down.addFile(file());
    await down.queue(act);
    expect(await down.flush()).toBeNull();
    expect(down.state().acts[0].error).toBeUndefined();

    const up = vi.fn(async (_: string, input: { agoSeconds?: number; key: string }) => { sent.push(`act:${input.key}`); return day; });
    const back = createTaskOutbox({ upload: async (_, input) => { sent.push(`file:${input.key}`); return { id: input.key }; }, act: up }, "e1", stores);
    await Promise.all([back.flush(), back.flush()]);
    expect(sent).toEqual(["file:f1", "act:k1"]);
    expect(up.mock.calls[0][1].agoSeconds).toBeGreaterThanOrEqual(60);
    expect(back.state()).toEqual({ files: [], acts: [] });
    expect(await stores.acts.all()).toHaveLength(0);
  });

  it("keeps what the server refused, with its reason, and does not send it again by itself", async () => {
    const refuse = vi.fn(() => Promise.reject(new DailyTaskError("تغيرت المهمة", 409)));
    const box = createTaskOutbox({ upload: lost, act: refuse }, "e1", memoryStores());
    await box.queue(act);
    await box.flush();
    await box.flush();
    expect(refuse).toHaveBeenCalledTimes(1);
    expect(box.state().acts[0]).toMatchObject({ error: "تغيرت المهمة", values: act.values });
  });

  it("does not send one employee's work under another employee", async () => {
    const stores = memoryStores();
    await createTaskOutbox({ upload: lost, act: lost }, "e1", stores).queue(act);
    const sent = vi.fn(async () => day);
    const other = createTaskOutbox({ upload: lost, act: sent }, "e2", stores);
    await other.flush();
    expect(sent).not.toHaveBeenCalled();
    expect(await stores.acts.all()).toHaveLength(1);
  });

  it("drops a refused photo, and reports a photo that is neither sent nor saved", async () => {
    const refused = createTaskOutbox({ upload: () => Promise.reject(new DailyTaskError("كبير", 400)), act: lost }, "e1", memoryStores());
    await expect(refused.addFile(file())).rejects.toThrow("كبير");
    expect(refused.state().files).toHaveLength(0);
    const stores = memoryStores();
    stores.files.put = () => Promise.reject(new Error("full"));
    const full = createTaskOutbox({ upload: lost, act: lost }, "e1", stores);
    await expect(full.addFile(file())).rejects.toThrow("لا اتصال");
    expect(full.state().files).toHaveLength(0);
  });

  it("remembers the day per employee and typing per version", () => {
    rememberMine("e1", day);
    expect(recallMine("e1")?.day).toBe("2026-12-26");
    expect(recallMine("e2")).toBeNull();
    keepTyping("t1", 2, { p: { text: "أ" } });
    expect(typedValues("t1", 2)).toEqual({ p: { text: "أ" } });
    expect(typedValues("t1", 3)).toBeNull();
  });
});
