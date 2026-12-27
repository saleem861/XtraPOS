import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
import { JaafarScreen } from "./JaafarScreen";

const session = { deviceId: "device", deviceToken: "token", branchName: "الفرع" } as DeviceSession;
const spending = { capUsd: 100, spentUsd: 12.5, level: "ok" };
const status = { configured: true, keyHint: "…abcd", spending, running: null };
const question = { id: 1, author: "user", body: "كم بعنا اليوم؟", createdAt: "2026-12-27T10:00:00Z" };
const answer = { id: 2, author: "jaafar", body: "بعنا 1500 شيكل.", createdAt: "2026-12-27T10:00:05Z" };

type Reply = { status?: number; body?: unknown };
let replies: Record<string, Reply | Reply[]>;
let fetchMock: ReturnType<typeof vi.fn>;

/** قائمة ردود لنفس المسار تُستهلك بالترتيب، ويبقى آخرها. */
function take(key: string): Reply {
  const reply = replies[key];
  if (!Array.isArray(reply)) return reply ?? { body: {} };
  return reply.length > 1 ? reply.shift()! : reply[0];
}

const sent = (key: string) => fetchMock.mock.calls.filter(([url, init]) => `${(init as RequestInit).method} ${url}` === key)
  .map(([, init]) => JSON.parse(String((init as RequestInit).body ?? "null")));

const show = () => render(<JaafarScreen session={session} onBack={() => undefined} pollMs={5} />);
const composer = () => screen.getByLabelText("رسالتك لجعفر") as HTMLTextAreaElement;

beforeEach(() => {
  replies = {
    "GET /api/ai/jaafar/status": { body: status },
    "GET /api/ai/jaafar/conversations": { body: { conversations: [] } },
  };
  fetchMock = vi.fn(async (url: string, init: RequestInit) => {
    const reply = take(`${init.method} ${url}`);
    const code = reply.status ?? 200;
    return { ok: code < 400, status: code, json: async () => reply.body ?? {} };
  });
  vi.stubGlobal("fetch", fetchMock);
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe("شاشة جعفر", () => {
  it("يرسل الرسالة ويعرض الجواب حين يجهز", async () => {
    replies["POST /api/ai/jaafar/messages"] = { body: { conversationId: "c1", turnId: "t1" } };
    replies["GET /api/ai/jaafar/turns/t1"] = [
      { body: { done: false, step: "أجمع المبيعات…", message: null, error: null } },
      { body: { done: true, step: "", message: answer, error: null } },
    ];
    show();
    await screen.findByText("أهلاً، أنا جعفر");
    fireEvent.change(composer(), { target: { value: " كم بعنا اليوم؟ " } });
    fireEvent.keyDown(composer(), { key: "Enter" });
    expect(await screen.findByText("بعنا 1500 شيكل.")).toBeTruthy();
    expect(screen.getByText("كم بعنا اليوم؟")).toBeTruthy();
    expect(composer().value).toBe("");
    expect(sent("POST /api/ai/jaafar/messages")).toEqual([{ conversationId: null, text: "كم بعنا اليوم؟" }]);
  });

  it("يفتح آخر محادثة، ويعيد المحاولة على رسالة بلا جواب دون كتابتها من جديد", async () => {
    replies["GET /api/ai/jaafar/conversations"] = { body: { conversations: [{ id: "c1", title: "كم بعنا اليوم؟", updatedAt: question.createdAt }] } };
    replies["GET /api/ai/jaafar/conversations/c1"] = { body: { messages: [question] } };
    replies["POST /api/ai/jaafar/messages"] = { body: { conversationId: "c1", turnId: "t1" } };
    replies["GET /api/ai/jaafar/turns/t1"] = { body: { done: true, step: "", message: answer, error: null } };
    show();
    fireEvent.click(await screen.findByRole("button", { name: "حاول مرة ثانية" }));
    expect(await screen.findByText("بعنا 1500 شيكل.")).toBeTruthy();
    expect(sent("POST /api/ai/jaafar/messages")).toEqual([{ conversationId: "c1", retry: true }]);
  });

  it("يكمل انتظار جواب بدأ قبل إغلاق الشاشة، ويقرأ المحادثة إذا انقطع", async () => {
    replies["GET /api/ai/jaafar/status"] = { body: { ...status, running: { turnId: "t1", conversationId: "c1" } } };
    replies["GET /api/ai/jaafar/conversations/c1"] = [{ body: { messages: [question] } }, { body: { messages: [question, answer] } }];
    replies["GET /api/ai/jaafar/turns/t1"] = { status: 404, body: { message: "انقطع الجواب." } };
    show();
    expect(await screen.findByText("بعنا 1500 شيكل.")).toBeTruthy();
    expect(screen.queryByRole("alert")).toBeNull();
  });

  it("يتوقف عند السقف، ويعمل بعد رفعه من الإعدادات", async () => {
    const stopped = { capUsd: 100, spentUsd: 100.2, level: "stopped" };
    replies["GET /api/ai/jaafar/status"] = { body: { ...status, spending: stopped } };
    replies["PUT /api/ai/jaafar/cap"] = { body: { spending: { ...stopped, capUsd: 150, level: "ok" } } };
    show();
    expect(await screen.findByText(/توقف جعفر حتى ترفع السقف/)).toBeTruthy();
    fireEvent.change(composer(), { target: { value: "مرحبا" } });
    expect((screen.getByRole("button", { name: "إرسال" }) as HTMLButtonElement).disabled).toBe(true);

    fireEvent.click(screen.getByRole("button", { name: "الإعدادات" }));
    fireEvent.change(screen.getByLabelText("السقف الشهري بالدولار"), { target: { value: "150" } });
    fireEvent.click(screen.getByRole("button", { name: "حفظ السقف" }));
    await screen.findByText("حُفظ السقف.");
    expect(sent("PUT /api/ai/jaafar/cap")).toEqual([{ capUsd: 150 }]);
    fireEvent.click(screen.getByRole("button", { name: "الإعدادات" }));
    expect(composer().value).toBe("مرحبا");
    expect((screen.getByRole("button", { name: "إرسال" }) as HTMLButtonElement).disabled).toBe(false);
  });

  it("يعرض الذاكرة ويمسح منها", async () => {
    replies["GET /api/ai/jaafar/memories"] = { body: { memories: [{ id: 7, body: "الجمعة إجازة", createdAt: question.createdAt }] } };
    replies["DELETE /api/ai/jaafar/memories/7"] = { status: 204 };
    show();
    fireEvent.click(await screen.findByRole("button", { name: "الذاكرة" }));
    fireEvent.click(await screen.findByRole("button", { name: "مسح الجمعة إجازة" }));
    await waitFor(() => expect(screen.queryByText("الجمعة إجازة")).toBeNull());
    expect(screen.getByText("الذاكرة فارغة.")).toBeTruthy();
  });
});
