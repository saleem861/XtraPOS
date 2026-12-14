import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
import { AiAssistantScreen, describeEstimate } from "./AiAssistantScreen";

const session = {
  deviceId: "device",
  businessId: "business",
  branchId: "branch",
  stationId: "station",
  deviceName: "صندوق",
  deviceType: "POS",
  deviceToken: "token",
  registeredAt: "2026-11-20T00:00:00Z",
  businessName: "المحل",
  branchName: "الفرع",
  branchType: "Retail",
  stationName: "الصندوق",
  stationNumber: 1,
} as DeviceSession;

const cheap = { queries: 1, rows: 10, tokens: 4000, costUsd: 0.0005, level: "low", expensive: false };
const costly = { queries: 4, rows: 20000, tokens: 90000, costUsd: 0.02, level: "high", expensive: true };

function reply(body: unknown, ok = true) {
  return Promise.resolve({ ok, json: async () => body });
}

function routes(handlers: Record<string, unknown>) {
  const fetchMock = vi.fn((url: string) => reply(handlers[url] ?? {}));
  vi.stubGlobal("fetch", fetchMock);
  return fetchMock;
}

const ready = { ready: true, configured: true, keyHint: "…abcd", model: "claude-haiku-5-5", canSetKey: true };

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("AI assistant screen", () => {
  it("enables only «answer my question» before analysis, then the professional answer after", async () => {
    const fetchMock = routes({
      "/api/ai/status": ready,
      "/api/ai/analyze": { professionalQuestion: "ما أعلى 10 أصناف مبيعاً في آخر 30 يوماً؟", note: "حددت الفترة", original: costly, professional: cheap, usage: { inputTokens: 300, outputTokens: 80, costUsd: 0.0001 } },
      "/api/ai/ask": { answer: "القهوة أولاً.", pendingWrites: [], usage: { inputTokens: 5000, outputTokens: 200, costUsd: 0.0006 }, truncated: false },
    });
    render(<AiAssistantScreen session={session} onBack={() => undefined} />);
    await waitFor(() => expect(fetchMock).toHaveBeenCalledWith("/api/ai/status", expect.anything()));
    fireEvent.change(screen.getByLabelText("سؤال المستخدم"), { target: { value: "شو أكثر شي بنبيع" } });

    const professional = screen.getByRole("button", { name: "إجابة السؤال الاحترافي" }) as HTMLButtonElement;
    const original = screen.getByRole("button", { name: "إجابة سؤالي بدون تعديل" }) as HTMLButtonElement;
    await waitFor(() => expect(original.disabled).toBe(false));
    expect(professional.disabled).toBe(true);

    fireEvent.click(screen.getByRole("button", { name: "حلل السؤال" }));
    await waitFor(() => expect((screen.getByLabelText("السؤال بصيغة احترافية") as HTMLTextAreaElement).value).toContain("آخر 30 يوماً"));
    expect(professional.disabled).toBe(false);
    expect(screen.getByText(/سؤال مكلف/)).toBeTruthy();

    fireEvent.click(professional);
    expect(await screen.findByText("القهوة أولاً.")).toBeTruthy();
    const askCall = fetchMock.mock.calls.find(([url]) => url === "/api/ai/ask") as unknown as [string, RequestInit];
    expect(JSON.parse(String(askCall[1].body))).toEqual({ question: "ما أعلى 10 أصناف مبيعاً في آخر 30 يوماً؟", mode: "professional" });
  });

  it("warns before sending an expensive question without analysis", async () => {
    const fetchMock = routes({ "/api/ai/status": ready, "/api/ai/estimate": { estimate: costly } });
    render(<AiAssistantScreen session={session} onBack={() => undefined} />);
    fireEvent.change(screen.getByLabelText("سؤال المستخدم"), { target: { value: "اعرض كل المبيعات بالتفصيل" } });
    const original = screen.getByRole("button", { name: "إجابة سؤالي بدون تعديل" }) as HTMLButtonElement;
    await waitFor(() => expect(original.disabled).toBe(false));
    fireEvent.click(original);
    expect(await screen.findByText(/تنبيه: هذا السؤال مكلف/)).toBeTruthy();
    expect(fetchMock.mock.calls.some(([url]) => url === "/api/ai/ask")).toBe(false);
    expect(screen.getByRole("button", { name: "متابعة رغم التكلفة" })).toBeTruthy();
  });

  it("shows a proposed change and sends the approval", async () => {
    const write = { id: "w1", description: "إيقاف الصنف 125", sql: "UPDATE Items SET IsActive = 0 WHERE ItemCode = 125", table: "Items", affectedRows: 1 };
    const fetchMock = routes({
      "/api/ai/status": ready,
      "/api/ai/estimate": { estimate: cheap },
      "/api/ai/ask": { answer: "", pendingWrites: [write], usage: { inputTokens: 1, outputTokens: 1, costUsd: 0 }, truncated: false },
      "/api/ai/actions/w1/confirm": { message: "تم التعديل: إيقاف الصنف 125 (1 صف)." },
    });
    render(<AiAssistantScreen session={session} onBack={() => undefined} />);
    fireEvent.change(screen.getByLabelText("سؤال المستخدم"), { target: { value: "أوقف الصنف 125" } });
    const original = screen.getByRole("button", { name: "إجابة سؤالي بدون تعديل" }) as HTMLButtonElement;
    await waitFor(() => expect(original.disabled).toBe(false));
    fireEvent.click(original);
    expect(await screen.findByText("إيقاف الصنف 125")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "موافقة وتنفيذ" }));
    expect(await screen.findByText("تم التعديل: إيقاف الصنف 125 (1 صف).")).toBeTruthy();
    expect(fetchMock.mock.calls.some(([url]) => url === "/api/ai/actions/w1/confirm")).toBe(true);
  });

  it("describes the estimate in Arabic", () => {
    expect(describeEstimate(costly)).toBe("التكلفة المتوقعة عالية: نحو 90,000 رمز (≈ $0.020)");
  });
});
