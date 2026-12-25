import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { DEVICE_TYPE_POS, type DeviceSession } from "../types/setup";
import { inboxText, WhatsAppInboxScreen } from "./WhatsAppInboxScreen";

const session = {
  deviceId: "device", businessId: "business", branchId: "branch", stationId: "station", deviceName: "صندوق", deviceType: DEVICE_TYPE_POS,
  deviceToken: "token", registeredAt: "2026-12-25", businessName: "Smoker World", branchName: "فرع", branchType: "Retail", stationName: "كاونتر 1", stationNumber: 1,
} satisfies DeviceSession;

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });

describe("رسائل واتساب", () => {
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  it("names a message that is not text by its type", () => {
    expect(inboxText({ messageType: "text", body: "مرحبا" })).toBe("مرحبا");
    expect(inboxText({ messageType: "image", body: null })).toBe("(صورة)");
    expect(inboxText({ messageType: "order", body: null })).toBe("(رسالة غير نصية)");
  });

  it("lists messages newest first and marks the new ones read", async () => {
    const reads: string[] = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      if (String(url).endsWith("/api/customers/whatsapp-inbox/read")) {
        reads.push(String(init?.body));
        return new Response(null, { status: 204 });
      }
      return json({
        unread: 1,
        messages: [
          { inboxId: 7, fromE164: "+970591111111", senderName: "أحمد", messageType: "text", body: "متى تفتحون؟", receivedAt: "2026-12-25T19:00:00Z", isRead: false },
          { inboxId: 5, fromE164: null, senderName: null, messageType: "audio", body: null, receivedAt: "2026-12-24T19:00:00Z", isRead: true },
        ],
      });
    }));
    render(<WhatsAppInboxScreen session={session} onBack={() => undefined} />);
    expect(await screen.findByText("متى تفتحون؟")).toBeTruthy();
    expect(screen.getByText("أحمد")).toBeTruthy();
    expect(screen.getByText("+970591111111")).toBeTruthy();
    expect(screen.getByText("(رسالة صوتية)")).toBeTruthy();
    expect(screen.getByText("رقم مخفي")).toBeTruthy();
    expect(screen.getByText("1 رسالة جديدة")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "تعليم الكل مقروء" }));
    await waitFor(() => expect(screen.getByText("لا رسائل جديدة")).toBeTruthy());
    expect(reads).toEqual(['{"upTo":7}']);
    expect(screen.queryByRole("button", { name: "تعليم الكل مقروء" })).toBeNull();
  });

  it("shows the server's reason when the messages cannot be read", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => json({ message: "تعذر قراءة رسائل واتساب. تأكد من الإنترنت وحاول مرة أخرى." }, 503)));
    render(<WhatsAppInboxScreen session={session} onBack={() => undefined} />);
    expect(await screen.findByText("تعذر قراءة رسائل واتساب. تأكد من الإنترنت وحاول مرة أخرى.")).toBeTruthy();
  });
});
