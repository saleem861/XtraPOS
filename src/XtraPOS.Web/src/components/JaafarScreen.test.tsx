import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
import { JaafarScreen } from "./JaafarScreen";

const session = { deviceId: "device", deviceToken: "token", branchName: "الفرع" } as DeviceSession;
const spending = { capUsd: 100, spentUsd: 12.5, level: "ok" };
const status = { configured: true, keyHint: "…abcd", spending, running: null };
const question = { id: 1, author: "user", body: "كم بعنا اليوم؟", createdAt: "2026-12-27T10:00:00Z" };
const answer = { id: 2, author: "jaafar", body: "بعنا 1500 شيكل.", createdAt: "2026-12-27T10:00:05Z" };

const command = {
  id: "k1", conversationId: "c1", messageId: 2, title: "تصحيح كمية معسل في الأول", rows: [{ label: "الكمية", before: "10", after: "12" }],
  note: null, needsProof: false, status: "Pending", canUndo: false, result: null, createdAt: answer.createdAt,
};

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
      { body: { done: true, step: "", message: answer, commands: [], error: null } },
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
    replies["GET /api/ai/jaafar/conversations/c1"] = { body: { messages: [question], commands: [] } };
    replies["POST /api/ai/jaafar/messages"] = { body: { conversationId: "c1", turnId: "t1" } };
    replies["GET /api/ai/jaafar/turns/t1"] = { body: { done: true, step: "", message: answer, commands: [], error: null } };
    show();
    fireEvent.click(await screen.findByRole("button", { name: "حاول مرة ثانية" }));
    expect(await screen.findByText("بعنا 1500 شيكل.")).toBeTruthy();
    expect(sent("POST /api/ai/jaafar/messages")).toEqual([{ conversationId: "c1", retry: true }]);
  });

  it("يكمل انتظار جواب بدأ قبل إغلاق الشاشة، ويقرأ المحادثة إذا انقطع", async () => {
    replies["GET /api/ai/jaafar/status"] = { body: { ...status, running: { turnId: "t1", conversationId: "c1" } } };
    replies["GET /api/ai/jaafar/conversations/c1"] = [{ body: { messages: [question], commands: [] } }, { body: { messages: [question, answer], commands: [] } }];
    replies["GET /api/ai/jaafar/turns/t1"] = { status: 404, body: { message: "انقطع الجواب." } };
    show();
    expect(await screen.findByText("بعنا 1500 شيكل.")).toBeTruthy();
    expect(screen.queryByRole("alert")).toBeNull();
  });

  describe("بطاقات الأوامر", () => {
    const openWith = (card: object) => {
      replies["GET /api/ai/jaafar/conversations"] = { body: { conversations: [{ id: "c1", title: "أوامر", updatedAt: question.createdAt }] } };
      replies["GET /api/ai/jaafar/conversations/c1"] = { body: { messages: [question, answer], commands: [card] } };
      show();
    };

    it("تظهر تحت الجواب، وتُنفَّذ بالموافقة ثم يُتراجع عنها", async () => {
      replies["POST /api/ai/jaafar/commands/k1/confirm"] = { body: { ok: true, message: "صُحّحت الكمية.", command: { ...command, status: "Done", canUndo: true, result: "صُحّحت الكمية." } } };
      replies["POST /api/ai/jaafar/commands/k1/undo"] = { body: { ok: true, message: "تراجعت.", command: { ...command, status: "Undone", result: "تراجعت." } } };
      openWith(command);
      expect(await screen.findByText("10")).toBeTruthy();
      expect(screen.getByText("12")).toBeTruthy();
      fireEvent.click(screen.getByRole("button", { name: "موافق" }));
      fireEvent.click(await screen.findByRole("button", { name: "تراجع" }));
      expect(await screen.findByText("تراجعت عنه")).toBeTruthy();
      expect(screen.queryByRole("button", { name: "تراجع" })).toBeNull();
      expect(sent("POST /api/ai/jaafar/commands/proof")).toEqual([]);
    });

    it("رقم تغيّر قبل الموافقة: لا تنفيذ، والبطاقة بالرقم الجديد تنتظر", async () => {
      replies["POST /api/ai/jaafar/commands/k1/confirm"] = { body: { ok: false, message: "تغيّر الرقم منذ الاقتراح.", command: { ...command, rows: [{ label: "الكمية", before: "9", after: "12" }] } } };
      openWith(command);
      fireEvent.click(await screen.findByRole("button", { name: "موافق" }));
      expect((await screen.findByRole("alert")).textContent).toContain("تغيّر الرقم");
      expect(screen.getByText("9")).toBeTruthy();
      expect(screen.getByRole("button", { name: "موافق" })).toBeTruthy();
    });

    it("أمر المال يطلب كلمة المرور على جهاز بلا بصمة", async () => {
      const money = { ...command, needsProof: true };
      replies["POST /api/ai/jaafar/commands/proof"] = { body: { available: false, enabled: false } };
      replies["POST /api/ai/jaafar/commands/k1/confirm"] = [
        { status: 403, body: { message: "كلمة المرور غير صحيحة." } },
        { body: { ok: true, message: "تغيّر السعر.", command: { ...money, status: "Done", canUndo: true, result: "تغيّر السعر." } } },
      ];
      openWith(money);
      fireEvent.click(await screen.findByRole("button", { name: "موافق" }));
      const field = await screen.findByLabelText("هذا أمر مال، أكّده بكلمة مرورك");
      expect(sent("POST /api/ai/jaafar/commands/k1/confirm")).toEqual([]);
      fireEvent.change(field, { target: { value: "one" } });
      fireEvent.click(screen.getByRole("button", { name: "أكّد التنفيذ" }));
      expect(await screen.findByText("كلمة المرور غير صحيحة.")).toBeTruthy();
      fireEvent.change(field, { target: { value: "two" } });
      fireEvent.click(screen.getByRole("button", { name: "أكّد التنفيذ" }));
      expect(await screen.findByText("تغيّر السعر.")).toBeTruthy();
      expect(sent("POST /api/ai/jaafar/commands/k1/confirm")).toEqual([{ password: "one" }, { password: "two" }]);
    });

    it("السجل يعرض كل الأوامر", async () => {
      replies["GET /api/ai/jaafar/commands"] = { body: { commands: [{ ...command, status: "Cancelled", result: "أُلغيت." }] } };
      show();
      fireEvent.click(await screen.findByRole("button", { name: "السجل" }));
      expect(await screen.findByText(command.title)).toBeTruthy();
      expect(screen.getByText("أُلغي")).toBeTruthy();
    });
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
