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

  it("replies to a customer's message when the site can send, and shows the reply under it", async () => {
    const sent: string[] = [];
    const incoming = { inboxId: 7, fromE164: "+970591111111", senderName: "أحمد", messageType: "text", body: "متى تفتحون؟", receivedAt: "2026-12-25T19:00:00Z", isRead: true };
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      if (String(url).endsWith("/api/customers/whatsapp-inbox/reply")) {
        sent.push(String(init?.body));
        return sent.length === 1 ? json({ code: "WindowClosed", message: "مرّ أكثر من 24 ساعة على آخر رسالة من هذا الزبون." }, 409) : json({ code: "Sent" });
      }
      return json({
        unread: 0,
        canReply: true,
        messages: sent.length > 1
          ? [{ inboxId: 8, fromE164: null, senderName: null, messageType: "text", body: "نفتح 9 صباحاً", receivedAt: "2026-12-25T19:05:00Z", isRead: true, direction: "Out", toE164: "+970591111111", sentBy: "طارق" }, incoming]
          : [incoming],
      });
    }));
    render(<WhatsAppInboxScreen session={session} onBack={() => undefined} />);
    fireEvent.click(await screen.findByRole("button", { name: "رد" }));
    fireEvent.click(screen.getByRole("button", { name: "إرسال الرد" }));
    expect(await screen.findByText("اكتب نص الرد أولاً.")).toBeTruthy();
    fireEvent.change(screen.getByRole("textbox", { name: "نص الرد" }), { target: { value: "نفتح 9 صباحاً" } });
    fireEvent.click(screen.getByRole("button", { name: "إرسال الرد" }));
    expect(await screen.findByText("مرّ أكثر من 24 ساعة على آخر رسالة من هذا الزبون.")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "إرسال الرد" }));
    expect(await screen.findByText("رد المحل · طارق")).toBeTruthy();
    expect(screen.getByText("نفتح 9 صباحاً")).toBeTruthy();
    expect(screen.queryByRole("textbox", { name: "نص الرد" })).toBeNull();
    expect(sent[1]).toBe('{"inboxId":7,"text":"نفتح 9 صباحاً"}');
  });

  it("offers no reply while the site has no sending token or the sender hides the number", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => json({ unread: 0, messages: [{ inboxId: 7, fromE164: "+970591111111", senderName: "أحمد", messageType: "text", body: "مرحبا", receivedAt: "2026-12-25T19:00:00Z", isRead: true }] })));
    render(<WhatsAppInboxScreen session={session} onBack={() => undefined} />);
    expect(await screen.findByText("مرحبا")).toBeTruthy();
    expect(screen.queryByRole("button", { name: "رد" })).toBeNull();
  });

  it("shows the server's reason when the messages cannot be read", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => json({ message: "تعذر قراءة رسائل واتساب. تأكد من الإنترنت وحاول مرة أخرى." }, 503)));
    render(<WhatsAppInboxScreen session={session} onBack={() => undefined} />);
    expect(await screen.findByText("تعذر قراءة رسائل واتساب. تأكد من الإنترنت وحاول مرة أخرى.")).toBeTruthy();
  });
});
