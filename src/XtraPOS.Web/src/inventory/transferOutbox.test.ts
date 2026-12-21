import { afterEach, beforeEach, describe, expect, it } from "vitest";
import type { TransferClient, TransferDetail } from "../api/transfers";
import { TransferOfflineError } from "../api/transfers";
import { pendingEntries, resetOutboxForTests } from "../offline/outbox";
import { offlineStore, setOfflineStoreForTests } from "../offline/store";
import { readDraftBackup, TRANSFER_BACKUP_KEY } from "./draftAutosave";
import {
  flushTransferOutbox,
  localTransferOutboxCount,
  queueTransferSend,
  readTransferOutbox,
  resetTransferOutboxForTests,
  subscribeTransferOutbox,
  type TransferOutboxEvent,
} from "./transferOutbox";

const request = { transferId: null, fromBranchId: "b1", toBranchId: "b2", toPosNumber: 3, notes: "", lines: [{ itemId: "i1", quantity: 5 }] };
const backup = { transferId: null, transferNumber: null, fromBranchId: "b1", toBranchId: "b2", toPosNumber: 3, notes: "", lines: [] };
const sentDetail = (transferId: string) => ({ transfer: { transferId, status: "InTransit" }, lines: [] }) as unknown as TransferDetail;

function offlineClient(get: (id: string) => Promise<TransferDetail> = async () => { throw new TransferOfflineError(); }): TransferClient {
  const fail = async () => { throw new TransferOfflineError(); };
  return { get, save: fail, sendTransfer: fail } as unknown as TransferClient;
}

async function settle() {
  for (let i = 0; i < 20; i += 1) await new Promise((resolve) => setTimeout(resolve, 0));
}

beforeEach(() => {
  window.localStorage.clear();
  setOfflineStoreForTests();
  resetOutboxForTests();
  resetTransferOutboxForTests();
});
afterEach(() => resetTransferOutboxForTests());

describe("transfer outbox on the follower (background upload)", () => {
  it("puts the transfer in the device queue under a device-chosen id the service worker can send", async () => {
    const id = queueTransferSend(offlineClient(), null, request, backup, { background: true });
    await settle();
    const [local] = readTransferOutbox();
    expect(local.id).toBe(id);
    expect(local.background).toBe(true);
    expect(local.transferId).toMatch(/^[0-9a-f-]{36}$/);
    const queued = await pendingEntries();
    expect(queued).toHaveLength(1);
    expect(queued[0]).toMatchObject({ id: `transfer-send:${local.transferId}`, kind: "transfer-send", payload: { transferId: local.transferId, request: { ...request, transferId: local.transferId } } });
    // يُعدّ في طابور الجهاز لا هنا (لا يُحسب مرتين في إشارة الاتصال).
    expect(localTransferOutboxCount()).toBe(0);
  });

  it("re-queuing the same transfer replaces the earlier copy", async () => {
    queueTransferSend(offlineClient(), null, request, backup, { background: true });
    await settle();
    const transferId = readTransferOutbox()[0].transferId;
    queueTransferSend(offlineClient(), transferId, { ...request, notes: "ثانية" }, backup, { background: true });
    await settle();
    expect(readTransferOutbox()).toHaveLength(1);
    const queued = await pendingEntries();
    expect(queued).toHaveLength(1);
    expect((queued[0].payload as { request: { notes: string } }).request.notes).toBe("ثانية");
  });

  it("reports sent with the centre's detail once the worker has uploaded it", async () => {
    const events: TransferOutboxEvent[] = [];
    subscribeTransferOutbox((event) => events.push(event));
    const id = queueTransferSend(offlineClient(), null, request, backup, { background: true });
    await settle();
    const transferId = readTransferOutbox()[0].transferId!;
    // ما يفعله عامل الخدمة بعد الرفع.
    await offlineStore().delete("outbox", `transfer-send:${transferId}`);
    await offlineStore().put("meta", `transfers:detail:${transferId}`, sentDetail(transferId));
    await flushTransferOutbox();
    expect(readTransferOutbox()).toHaveLength(0);
    expect(events).toContainEqual({ kind: "sent", id, detail: sentDetail(transferId) });
  });

  it("a rejection returns the transfer as a draft to fix, keeping the centre's draft id if it was saved", async () => {
    const events: TransferOutboxEvent[] = [];
    subscribeTransferOutbox((event) => events.push(event));
    let transferId = "";
    const client = offlineClient(async () => ({ transfer: { transferId, status: "Draft" }, lines: [] }) as unknown as TransferDetail);
    const id = queueTransferSend(client, null, request, backup, { background: true });
    await settle();
    transferId = readTransferOutbox()[0].transferId!;
    const key = `transfer-send:${transferId}`;
    const queued = await offlineStore().get<Record<string, unknown>>("outbox", key);
    await offlineStore().put("outbox", key, { ...queued, status: "rejected", lastError: "الكمية لا تكفي" });
    await flushTransferOutbox();
    expect(readTransferOutbox()).toHaveLength(0);
    expect(await pendingEntries()).toHaveLength(0);
    expect(events).toContainEqual({ kind: "failed", id, message: "الكمية لا تكفي", transferId });
    expect(readDraftBackup<{ transferId: string | null }>(TRANSFER_BACKUP_KEY)?.data.transferId).toBe(transferId);
  });

  it("branch PCs keep sending from this outbox as before", async () => {
    const client = offlineClient();
    queueTransferSend(client, null, request, backup);
    await settle();
    expect(readTransferOutbox()[0].background).toBeUndefined();
    expect(await pendingEntries()).toHaveLength(0);
    expect(localTransferOutboxCount()).toBe(1);
  });
});
